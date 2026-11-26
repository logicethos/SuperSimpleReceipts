using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Newtonsoft.Json.Linq;
using SuperSimpleReceipts.Api.Models;
using SuperSimpleReceipts.Api.Services;

namespace SuperSimpleReceipts.Api.Controllers
{
    [ApiController]
    [Route("api/google-drive")]
    public class GoogleDriveController : ControllerBase
    {
        private readonly AppDbContext _db;
        private readonly GoogleDriveService _gdrive;
        private readonly KashFlowClient _kf;

        public GoogleDriveController(AppDbContext db, GoogleDriveService gdrive, KashFlowClient kf)
        {
            _db = db;
            _gdrive = gdrive;
            _kf = kf;
        }

        private string RedirectUri => $"{Request.Scheme}://{Request.Host}/api/google-drive/callback";

        [HttpGet("authorize")]
        public async Task<IActionResult> Authorize()
        {
            var creds = await _gdrive.GetCredentialsAsync();
            if (string.IsNullOrEmpty(creds.clientId) || string.IsNullOrEmpty(creds.clientSecret))
            {
                return BadRequest("Google Client ID or Secret is missing. Please configure them in Settings.");
            }

            var requestUrl = new Google.Apis.Auth.OAuth2.Requests.GoogleAuthorizationCodeRequestUrl(new Uri("https://accounts.google.com/o/oauth2/v2/auth"))
            {
                ClientId = creds.clientId,
                RedirectUri = RedirectUri,
                Scope = Google.Apis.Drive.v3.DriveService.Scope.DriveFile,
                AccessType = "offline",
                Prompt = "consent",
                ResponseType = "code"
            };

            return Ok(new { url = requestUrl.Build().ToString() });
        }

        [HttpGet("callback")]
        public async Task<IActionResult> Callback(string code)
        {
            var flow = await _gdrive.CreateFlowAsync();
            var token = await flow.ExchangeCodeForTokenAsync("user", code, RedirectUri, System.Threading.CancellationToken.None);

            if (token != null && !string.IsNullOrEmpty(token.RefreshToken))
            {
                return Redirect("/?google_drive=connected");
            }

            return BadRequest("Failed to obtain refresh token. Reconnect from Settings and approve offline access.");
        }

        [HttpGet("status")]
        public async Task<IActionResult> GetStatus()
        {
            var creds = await _gdrive.GetCredentialsAsync();
            var hasToken = await _gdrive.HasRefreshTokenAsync();
            bool usable = false;
            if (hasToken)
            {
                usable = await _gdrive.IsUsableAsync();
            }

            return Ok(new {
                is_connected = usable,
                needs_config = string.IsNullOrEmpty(creds.clientId) || string.IsNullOrEmpty(creds.clientSecret),
                // Never echo OAuth client id/secret to the browser; env secrets preferred.
                client_id_set = !string.IsNullOrEmpty(creds.clientId),
                token_invalid = hasToken && !usable
            });
        }

        [HttpPost("config")]
        public async Task<IActionResult> UpdateConfig([FromBody] dynamic request)
        {
            try {
                string clientId = (string)request.client_id;
                string clientSecret = (string)request.client_secret;

                if (!string.IsNullOrWhiteSpace(clientId) && !clientId.Contains('•'))
                {
                    var cId = await _db.AppConfigs.FindAsync("GoogleDrive_ClientId");
                    if (cId != null) cId.Value = clientId;
                    else _db.AppConfigs.Add(new AppConfig { Key = "GoogleDrive_ClientId", Value = clientId });
                }

                if (!string.IsNullOrWhiteSpace(clientSecret) && !clientSecret.Contains('•'))
                {
                    var cSec = await _db.AppConfigs.FindAsync("GoogleDrive_ClientSecret");
                    if (cSec != null) cSec.Value = clientSecret;
                    else _db.AppConfigs.Add(new AppConfig { Key = "GoogleDrive_ClientSecret", Value = clientSecret });
                }

                await _db.SaveChangesAsync();
                return Ok(new { ok = true });
            } catch (Exception e) {
                return BadRequest(e.Message);
            }
        }

        [HttpDelete("disconnect")]
        public async Task<IActionResult> Disconnect()
        {
            await _gdrive.ClearTokensAsync();
            return Ok();
        }

        public class BackfillRequest
        {
            public string? SourceFolder { get; set; }
        }

        [HttpPost("backfill")]
        public async Task<IActionResult> Backfill([FromBody] BackfillRequest request)
        {
            // Local-only tool: never expose arbitrary filesystem reads in cloud.
            if (!string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("DATABASE_URL"))
                || !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("CURSOR_APP_ID"))
                || !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("VERCEL")))
            {
                return StatusCode(403, new { error = "Backfill is disabled in cloud hosting." });
            }

            var folder = request.SourceFolder;
            if (string.IsNullOrWhiteSpace(folder) || !Directory.Exists(folder))
            {
                return BadRequest(new { error = "Source folder does not exist." });
            }

            if (!await _gdrive.IsUsableAsync())
            {
                return StatusCode(401, new { error = "Google Drive is not connected. Reconnect in Settings first." });
            }

            var missing = await _db.ProcessedInvoices
                .Where(p => p.GoogleDriveFileId == null || p.GoogleDriveFileId == "")
                .OrderBy(p => p.ProcessedAt)
                .ToListAsync();

            Dictionary<int, string> supplierCodes = new();
            try
            {
                var suppliers = await _kf.GetSuppliersAsync();
                foreach (var s in suppliers)
                {
                    supplierCodes[(int)s.SupplierID] = (string)s.Code ?? "UNK";
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine($"⚠️ Backfill: could not load KashFlow suppliers ({ex.Message}); using UNK codes.");
            }

            var filesByName = Directory.GetFiles(folder)
                .GroupBy(p => Path.GetFileName(p), StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);

            var uploaded = new List<object>();
            var missingFiles = new List<object>();
            var failed = new List<object>();

            foreach (var rec in missing)
            {
                if (string.IsNullOrEmpty(rec.Filename) || !filesByName.TryGetValue(rec.Filename, out var path))
                {
                    missingFiles.Add(new { filename = rec.Filename, receipt_id = rec.KashflowReceiptId });
                    continue;
                }

                try
                {
                    var data = string.IsNullOrEmpty(rec.ExtractedData) ? new JObject() : JObject.Parse(rec.ExtractedData);
                    int sId = data.Value<int?>("supplier_id") ?? data.Value<int?>("SupplierID") ?? 0;
                    string? reference = (string?)data["reference"] ?? (string?)data["Reference"];
                    supplierCodes.TryGetValue(sId, out var sCode);

                    DateTime? invoiceDate = rec.InvoiceDate;
                    if (invoiceDate == null)
                    {
                        string? dateStr = (string?)data["date"] ?? (string?)data["Date"];
                        if (DateTime.TryParse(dateStr, out var parsed)) invoiceDate = parsed;
                    }

                    string archiveName = GoogleDriveService.BuildArchiveFilename(sCode, invoiceDate, reference, rec.Filename);
                    byte[] bytes = await System.IO.File.ReadAllBytesAsync(path);
                    Console.WriteLine($"📤 Backfill: {rec.Filename} -> {archiveName}");
                    string driveId = await _gdrive.UploadFileAsync(bytes, archiveName, "application/pdf", invoiceDate);
                    rec.GoogleDriveFileId = driveId;
                    await _db.SaveChangesAsync();
                    uploaded.Add(new { filename = rec.Filename, archive = archiveName, drive_id = driveId, receipt_id = rec.KashflowReceiptId });
                }
                catch (Exception ex)
                {
                    Console.WriteLine($"❌ Backfill failed for {rec.Filename}: {ex.Message}");
                    failed.Add(new { filename = rec.Filename, error = ex.Message, receipt_id = rec.KashflowReceiptId });
                }
            }

            return Ok(new {
                uploaded = uploaded.Count,
                missing_files = missingFiles.Count,
                failed = failed.Count,
                details = new { uploaded, missing_files = missingFiles, failed }
            });
        }
    }
}
