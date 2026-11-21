using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Google.Apis.Auth.OAuth2;
using Google.Apis.Auth.OAuth2.Flows;
using Google.Apis.Auth.OAuth2.Responses;
using Google.Apis.Drive.v3;
using Google.Apis.Services;
using Google.Apis.Util.Store;
using Microsoft.EntityFrameworkCore;
using Newtonsoft.Json;
using SuperSimpleReceipts.Api.Models;

namespace SuperSimpleReceipts.Api.Services
{
    public class GoogleDriveService
    {
        private readonly AppDbContext _db;

        public GoogleDriveService(AppDbContext db)
        {
            _db = db;
        }

        public async Task<(string clientId, string clientSecret)> GetCredentialsAsync()
        {
            var clientId = Environment.GetEnvironmentVariable("GOOGLE_CLIENT_ID") ?? (await _db.AppConfigs.FindAsync("GoogleDrive_ClientId"))?.Value;
            var clientSecret = Environment.GetEnvironmentVariable("GOOGLE_CLIENT_SECRET") ?? (await _db.AppConfigs.FindAsync("GoogleDrive_ClientSecret"))?.Value;
            return (clientId ?? "", clientSecret ?? "");
        }

        public async Task<GoogleAuthorizationCodeFlow> CreateFlowAsync()
        {
            var creds = await GetCredentialsAsync();
            return new GoogleAuthorizationCodeFlow(new GoogleAuthorizationCodeFlow.Initializer
            {
                ClientSecrets = new ClientSecrets
                {
                    ClientId = creds.clientId,
                    ClientSecret = creds.clientSecret
                },
                Scopes = new[] { DriveService.Scope.DriveFile },
                DataStore = new AppConfigTokenStore(_db)
            });
        }

        public async Task<bool> HasRefreshTokenAsync()
        {
            if (!string.IsNullOrEmpty(Environment.GetEnvironmentVariable("GOOGLE_REFRESH_TOKEN")))
                return true;
            var refreshToken = (await _db.AppConfigs.FindAsync("GoogleDrive_RefreshToken"))?.Value;
            if (!string.IsNullOrEmpty(refreshToken)) return true;
            var stored = (await _db.AppConfigs.FindAsync("GoogleDrive_Token:user"))?.Value;
            return !string.IsNullOrEmpty(stored);
        }

        public async Task ClearTokensAsync()
        {
            foreach (var key in new[] { "GoogleDrive_RefreshToken", "GoogleDrive_Token:user" })
            {
                var row = await _db.AppConfigs.FindAsync(key);
                if (row != null) _db.AppConfigs.Remove(row);
            }
            await _db.SaveChangesAsync();
        }

        public static bool IsAuthFailure(Exception ex)
        {
            if (ex is TokenResponseException) return true;
            var msg = ex.Message ?? "";
            return msg.Contains("invalid_grant", StringComparison.OrdinalIgnoreCase)
                || msg.Contains("not authorized", StringComparison.OrdinalIgnoreCase)
                || msg.Contains("unauthorized", StringComparison.OrdinalIgnoreCase)
                || msg.Contains("credentials missing", StringComparison.OrdinalIgnoreCase)
                || msg.Contains("reconnect", StringComparison.OrdinalIgnoreCase);
        }

        public async Task<bool> IsUsableAsync()
        {
            try
            {
                var service = await GetDriveServiceAsync();
                var request = service.About.Get();
                request.Fields = "user(emailAddress)";
                await request.ExecuteAsync();
                return true;
            }
            catch (TokenResponseException)
            {
                await ClearTokensAsync();
                return false;
            }
            catch (Exception ex) when (ex.Message.Contains("invalid_grant", StringComparison.OrdinalIgnoreCase)
                                       || ex.Message.Contains("not authorized", StringComparison.OrdinalIgnoreCase))
            {
                await ClearTokensAsync();
                return false;
            }
            catch
            {
                return false;
            }
        }

        public async Task<DriveService> GetDriveServiceAsync()
        {
            var creds = await GetCredentialsAsync();
            if (string.IsNullOrEmpty(creds.clientId) || string.IsNullOrEmpty(creds.clientSecret))
            {
                throw new Exception("Google Drive credentials missing. Please configure in Settings.");
            }

            var flow = await CreateFlowAsync();
            var token = await flow.LoadTokenAsync("user", CancellationToken.None);

            if (token == null || string.IsNullOrEmpty(token.RefreshToken))
            {
                var legacy = FirstNonEmpty(
                    Environment.GetEnvironmentVariable("GOOGLE_REFRESH_TOKEN"),
                    (await _db.AppConfigs.FindAsync("GoogleDrive_RefreshToken"))?.Value);
                if (string.IsNullOrEmpty(legacy))
                {
                    throw new Exception("Google Drive not authorized. Please connect in Settings.");
                }
                token = new TokenResponse { RefreshToken = legacy };
            }

            var credential = new UserCredential(flow, "user", token);
            if (credential.Token.IsStale || string.IsNullOrEmpty(credential.Token.AccessToken))
            {
                var refreshed = await credential.RefreshTokenAsync(CancellationToken.None);
                if (!refreshed)
                {
                    throw new Exception("Google Drive not authorized. Please reconnect in Settings.");
                }
            }

            return new DriveService(new BaseClientService.Initializer
            {
                HttpClientInitializer = credential,
                ApplicationName = "Super Simple Receipts"
            });
        }

        public static string BuildArchiveFilename(string? supplierCode, DateTime? invoiceDate, string? reference, string? originalFilename)
        {
            string sCode = string.IsNullOrWhiteSpace(supplierCode) ? "UNK" : supplierCode.Trim();
            string datePart = invoiceDate?.ToString("yyyy-MM-dd") ?? "NODATE";
            string safeRef = string.IsNullOrWhiteSpace(reference) ? "NOREF" : reference.Trim();
            string extension = Path.GetExtension(originalFilename ?? "");
            if (string.IsNullOrEmpty(extension)) extension = ".pdf";
            string formatted = $"{sCode}-{datePart}-{safeRef}{extension}";
            return Regex.Replace(formatted, @"[\\/:*?""<>|]", "_");
        }

        public async Task<string> GetOrCreateFolderAsync(DriveService service, string folderName, string? parentId = null)
        {
            var escaped = folderName.Replace("'", "\\'");
            var query = $"name = '{escaped}' and mimeType = 'application/vnd.google-apps.folder' and trashed = false";
            if (parentId != null) query += $" and '{parentId}' in parents";

            var request = service.Files.List();
            request.Q = query;
            request.Fields = "files(id, name)";
            request.Spaces = "drive";
            var result = await request.ExecuteAsync();

            var folder = result.Files.FirstOrDefault();
            if (folder != null) return folder.Id;

            var newFolder = new Google.Apis.Drive.v3.Data.File
            {
                Name = folderName,
                MimeType = "application/vnd.google-apps.folder",
                Parents = parentId != null ? new List<string> { parentId } : null
            };

            var createRequest = service.Files.Create(newFolder);
            createRequest.Fields = "id";
            var createdFolder = await createRequest.ExecuteAsync();
            return createdFolder.Id;
        }

        private static string? FirstNonEmpty(params string?[] values)
            => values.FirstOrDefault(v => !string.IsNullOrWhiteSpace(v));

        public async Task<string> UploadFileAsync(byte[] fileBytes, string filename, string mimeType, DateTime? invoiceDate = null)
        {
            var service = await GetDriveServiceAsync();
            var targetDate = invoiceDate ?? DateTime.Now;

            var rootId = await GetOrCreateFolderAsync(service, "SS Receipts");
            var yearId = await GetOrCreateFolderAsync(service, targetDate.Year.ToString(), rootId);
            var monthId = await GetOrCreateFolderAsync(service, targetDate.ToString("MM - MMMM"), yearId);

            var fileMetadata = new Google.Apis.Drive.v3.Data.File
            {
                Name = filename,
                Parents = new List<string> { monthId }
            };

            if (string.IsNullOrWhiteSpace(mimeType)) mimeType = "application/pdf";

            using (var stream = new MemoryStream(fileBytes))
            {
                var uploadRequest = service.Files.Create(fileMetadata, stream, mimeType);
                uploadRequest.Fields = "id";
                var uploadProgress = await uploadRequest.UploadAsync();

                if (uploadProgress.Status == Google.Apis.Upload.UploadStatus.Failed)
                {
                    throw new Exception($"Google Drive upload failed: {uploadProgress.Exception?.Message}");
                }

                return uploadRequest.ResponseBody?.Id ?? throw new Exception("Google Drive upload returned no file ID.");
            }
        }

        private class AppConfigTokenStore : IDataStore
        {
            private readonly AppDbContext _db;
            public AppConfigTokenStore(AppDbContext db) { _db = db; }

            private static string ConfigKey(string key) => $"GoogleDrive_Token:{key}";

            public async Task StoreAsync<T>(string key, T value)
            {
                var json = JsonConvert.SerializeObject(value);
                var row = await _db.AppConfigs.FindAsync(ConfigKey(key));
                if (row == null) _db.AppConfigs.Add(new AppConfig { Key = ConfigKey(key), Value = json });
                else row.Value = json;

                if (value is TokenResponse token && !string.IsNullOrEmpty(token.RefreshToken))
                {
                    var rt = await _db.AppConfigs.FindAsync("GoogleDrive_RefreshToken");
                    if (rt == null) _db.AppConfigs.Add(new AppConfig { Key = "GoogleDrive_RefreshToken", Value = token.RefreshToken });
                    else rt.Value = token.RefreshToken;
                }

                await _db.SaveChangesAsync();
            }

            public async Task DeleteAsync<T>(string key)
            {
                var row = await _db.AppConfigs.FindAsync(ConfigKey(key));
                if (row != null)
                {
                    _db.AppConfigs.Remove(row);
                    await _db.SaveChangesAsync();
                }
            }

            public async Task<T?> GetAsync<T>(string key)
            {
                var row = await _db.AppConfigs.FindAsync(ConfigKey(key));
                if (row?.Value == null) return default;
                return JsonConvert.DeserializeObject<T>(row.Value);
            }

            public async Task ClearAsync()
            {
                var rows = await _db.AppConfigs.Where(c => c.Key.StartsWith("GoogleDrive_Token:")).ToListAsync();
                _db.AppConfigs.RemoveRange(rows);
                await _db.SaveChangesAsync();
            }
        }
    }
}
