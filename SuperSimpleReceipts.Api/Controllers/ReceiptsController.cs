using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using SuperSimpleReceipts.Api.Models;
using SuperSimpleReceipts.Api.Services;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using System.Text.RegularExpressions;

namespace SuperSimpleReceipts.Api.Controllers
{
    [ApiController]
    [Route("api/receipts")]
    public class ReceiptsController : ControllerBase
    {
        private readonly AppDbContext _db;
        private readonly KashFlowClient _kf;
        private readonly GoogleDriveService _gdrive;
        private readonly ReceiptIngestService _ingest;
        private readonly InboxService _inbox;
        private readonly IPurchaseInvoiceWebhook _webhook;
        private readonly IConfiguration _config;

        public ReceiptsController(AppDbContext db, KashFlowClient kf, GoogleDriveService gdrive, ReceiptIngestService ingest, InboxService inbox, IPurchaseInvoiceWebhook webhook, IConfiguration config)
        {
            _db = db;
            _kf = kf;
            _gdrive = gdrive;
            _ingest = ingest;
            _inbox = inbox;
            _webhook = webhook;
            _config = config;
        }

        [HttpGet("metadata")]
        public async Task<IActionResult> GetMetadata()
        {
            Console.WriteLine("📡 API: Fetching metadata...");
            var suppliers = await _kf.GetSuppliersAsync();
            var nominals = await _kf.GetNominalCodesAsync();
            var vatRates = await _kf.GetVATRatesAsync();
            var currencies = await _kf.GetCurrenciesAsync();

            return Ok(new { 
                suppliers = suppliers.Select(s => new { id = (int)s.SupplierID, name = (string)s.Name, code = (string)s.Code }),
                nominals = nominals.Select(n => new { id = (int)n.ID, name = (string)n.Name, code = (string)n.Code }),
                vat_rates = vatRates.Select(v => new { id = (int)v.ID, name = (string)v.Name, rate = (decimal)v.Rate }),
                currencies = currencies.Select(c => new { id = (int)c.ID, name = (string)c.Name, code = (string)c.Code })
            });
        }

        [HttpGet("inbox")]
        public async Task<IActionResult> GetInbox()
        {
            var items = await _inbox.ListAsync();
            return Ok(items.Select(i => new {
                id = i.Id,
                filename = i.Filename,
                data = i.Data,
                mimeType = i.MimeType,
                date = i.DateAdded,
                file_hash = i.FileHash,
                extracted_data = !string.IsNullOrEmpty(i.ExtractedData) ? JsonConvert.DeserializeObject<dynamic>(i.ExtractedData) : null,
                model_used = i.ExtractedModel,
                instructions = i.Instructions
            }));
        }

        [HttpPost("analyze")]
        public async Task<IActionResult> Analyze([FromBody] dynamic request)
        {
            try {
                string filename = (string)request.filename;
                string base64Data = (string)request.data;
                string mimeType = (string)request.mimeType;

                if (string.IsNullOrEmpty(base64Data)) return BadRequest("No file data provided.");
                byte[] fileBytes = Convert.FromBase64String(base64Data);

                var body = (JObject)request;
                string? instructions = body["instructions"]?.Type == JTokenType.String
                    ? body["instructions"]!.ToString()
                    : null;

                var result = await _ingest.IngestAsync(
                    fileBytes,
                    filename,
                    mimeType,
                    (string)request.id,
                    (int?)request.model_id,
                    (bool?)request.force_reprocess == true,
                    instructions
                );

                if (result.Error != null) return Ok(new { error = result.Error });
                if (result.Duplicate)
                {
                    return Ok(new {
                        is_duplicate = true,
                        location = result.Location,
                        receipt_id = result.ReceiptId,
                        data = result.Data,
                        model_used = result.ModelUsed
                    });
                }

                return Ok(new {
                    id = result.Id,
                    data = result.Data,
                    model_used = result.ModelUsed
                });
            } catch (Exception e) {
                Console.WriteLine($"❌ API: Analysis failed: {e.Message}");
                return Ok(new { error = e.Message });
            }
        }

        [HttpGet("match-supplier")]
        public async Task<IActionResult> MatchSupplier(string name)
        {
            if (string.IsNullOrEmpty(name)) return Ok(new { matched = false });

            var match = await FuzzyMatchSupplier(name);
            if (match == null) return Ok(new { matched = false });

            var sId = (int)match.id;
            var defaults = await _db.SupplierDefaults.FirstOrDefaultAsync(sd => sd.SupplierId == sId);

            return Ok(new {
                matched = true,
                supplier_id = sId,
                nominal_code_id = defaults?.DefaultNominalId ?? 5000,
                learned_description = defaults?.DefaultDescription ?? ""
            });
        }

        [HttpPost("suppliers")]
        public async Task<IActionResult> CreateSupplier([FromBody] dynamic request)
        {
            try {
                string name = ((string)request.name)?.Trim() ?? "";
                string code = ((string)request.code)?.Trim() ?? "";
                if (string.IsNullOrEmpty(name)) return BadRequest(new { error = "Supplier name is required." });
                if (string.IsNullOrEmpty(code)) return BadRequest(new { error = "Supplier code is required." });

                Console.WriteLine($"📡 API: Creating supplier '{name}' ({code})...");
                int supplierId;
                try {
                    supplierId = await _kf.InsertSupplierAsync(
                        name,
                        code,
                        (string)request.vat ?? "",
                        (string)request.email ?? "",
                        (string)request.address ?? "",
                        (string)request.website ?? "",
                        (string)request.telephone ?? "",
                        (string)request.postcode ?? "",
                        (int)(request.currency_id ?? 0),
                        (int)(request.nominal_id ?? 0)
                    );
                } catch (Exception kfEx) {
                    return StatusCode(502, new { error = kfEx.Message });
                }

                if (supplierId <= 0) {
                    return StatusCode(502, new { error = "KashFlow did not return a supplier ID." });
                }

                // Seed local learning with the chosen default nominal
                int nominalId = (int)(request.nominal_id ?? 0);
                if (nominalId > 0) {
                    var pref = await _db.SupplierDefaults.FindAsync(supplierId);
                    if (pref == null) {
                        _db.SupplierDefaults.Add(new SupplierDefault {
                            SupplierId = supplierId,
                            DefaultNominalId = nominalId,
                            DefaultDescription = ""
                        });
                        await _db.SaveChangesAsync();
                    }
                }

                return Ok(new { supplier_id = supplierId, name, code });
            } catch (Exception e) {
                Console.WriteLine($"❌ API: Create supplier failed: {e.Message}");
                return StatusCode(500, new { error = e.Message });
            }
        }

        [HttpPost("learn-supplier")]
        public async Task<IActionResult> LearnSupplier([FromBody] dynamic request)
        {
            try {
                string name = (string)request.alias;
                int sId = (int)request.supplier_id;
                string desc = (string)request.description;
                int? nominal = (int?)request.nominal_id;

                if (!string.IsNullOrEmpty(name) && sId > 0) {
                    Console.WriteLine($"💾 API: Learning mapping '{name}' -> {sId}...");
                    var existingAlias = await _db.SupplierAliases.FindAsync(name);
                    if (existingAlias != null) {
                        existingAlias.SupplierId = sId;
                    } else {
                        _db.SupplierAliases.Add(new SupplierAlias { AliasName = name, SupplierId = sId });
                    }
                }

                if (sId > 0 && (desc != null || nominal.HasValue)) {
                    Console.WriteLine($"💾 API: Learning defaults for Supplier {sId} (Desc: {desc}, Nom: {nominal})...");
                    var pref = await _db.SupplierDefaults.FindAsync(sId);
                    if (pref != null) {
                        if (desc != null) pref.DefaultDescription = desc;
                        if (nominal.HasValue) pref.DefaultNominalId = nominal.Value;
                        pref.UsageCount++;
                    } else {
                        _db.SupplierDefaults.Add(new SupplierDefault { 
                            SupplierId = sId, 
                            DefaultNominalId = nominal ?? 5000, 
                            DefaultDescription = desc ?? "" 
                        });
                    }
                }

                await _db.SaveChangesAsync();
                return Ok();
            } catch (Exception e) {
                return StatusCode(500, new { error = e.Message });
            }
        }

        private async Task<dynamic> FuzzyMatchSupplier(string extractedName)
        {
            var name = extractedName.ToLower().Trim();
            var suppliers = await _kf.GetSuppliersAsync();
            
            // 1. Direct Alias Match (Highest Priority)
            var alias = await _db.SupplierAliases.FirstOrDefaultAsync(a => a.AliasName.ToLower() == name);
            if (alias != null)
            {
                var matchedSupplier = suppliers.FirstOrDefault(s => (int)s.SupplierID == alias.SupplierId);
                if (matchedSupplier != null) return new { id = (int)matchedSupplier.SupplierID, name = (string)matchedSupplier.Name };
            }

            // 2. Direct Name Match
            var match = suppliers.FirstOrDefault(s => ((string)s.Name).ToLower().Trim() == name);
            if (match != null) return new { id = (int)match.SupplierID, name = (string)match.Name };

            // 3. Normalized Fuzzy Match
            string Normalize(string s) => Regex.Replace(s.ToLower(), @"\b(services|ltd|limited|plc|uk|group|llp|accounting|accountancy|solutions|intl|international)\b", "").Trim();
            var normalizedExt = Normalize(name);
            if (string.IsNullOrEmpty(normalizedExt)) return null;

            match = suppliers.FirstOrDefault(s => {
                var normS = Normalize((string)s.Name);
                return normS == normalizedExt || normS.Contains(normalizedExt) || normalizedExt.Contains(normS);
            });

            return match != null ? new { id = (int)match.SupplierID, name = (string)match.Name } : null;
        }

        [HttpDelete("inbox/{id}")]
        public async Task<IActionResult> DeleteInboxItem(string id)
        {
            await _inbox.RemoveAsync(id);
            return Ok(new { status = "success" });
        }

        [HttpPost("confirm")]
        public async Task<IActionResult> Confirm([FromBody] dynamic request)
        {
            try {
                var invoice = request.invoice;
                if (invoice == null) return BadRequest("Invoice data is missing.");

                // FETCH METADATA TO GET VAT PERCENTAGE
                var vatRates = await _kf.GetVATRatesAsync();

                Console.WriteLine($"🚀 API: Posting receipt to KashFlow for supplier {invoice.supplier_id ?? invoice.SupplierID}...");
                
                // Add the percentage rate to each line
                var lines = invoice.lines as JArray ?? invoice.Lines as JArray;
                if (lines != null)
                {
                    foreach (var line in lines)
                    {
                        int vId = (int)(line["vat_rate_id"] ?? line["VatRateId"] ?? 0);
                        var rateObj = vatRates.FirstOrDefault(r => (int)r.ID == vId);
                        
                        // FALLBACK: If ID lookup failed but we have a default (1), try finding the 20% rate
                        if (rateObj == null && vId == 1) rateObj = vatRates.FirstOrDefault(r => (decimal)r.Rate == 20m);
                        
                        decimal rate = rateObj?.Rate ?? 0;
                        line["vat_rate_percentage"] = rate;
                        
                        Console.WriteLine($"   - Line: Net={line["unit_net"]}, VAT={line["vat_total"]}, Rate={rate}% (ID: {vId})");
                    }
                }

                var res = await _kf.InsertReceiptAsync(invoice);

                if (res > 0)
                {
                    Console.WriteLine("✅ API: Receipt accepted by KashFlow. Processing persistence...");
                    string fHash = (string)request.file_hash;
                    string filename = (string)request.filename;
                    string inboxId = (string)request.inbox_id;

                    // Recovery if frontend didn't have hash (older cached items)
                    if (string.IsNullOrEmpty(fHash) && !string.IsNullOrEmpty(inboxId))
                    {
                        var item = await _db.InboxItems.FindAsync(inboxId);
                        if (item != null)
                        {
                            fHash = item.FileHash;
                            if (string.IsNullOrEmpty(filename)) filename = item.Filename;
                        }
                    }

                    int sId = (int)(invoice.supplier_id ?? invoice.SupplierID);
                    string sName = (string)invoice.supplier_name ?? (string)invoice.SupplierName;
                    
                    // 🛡️ RECOVERY: If name is still missing, lookup from KashFlow
                    if (string.IsNullOrEmpty(sName)) {
                        try {
                            var allSuppliers = await _kf.GetSuppliersAsync();
                            var match = allSuppliers.FirstOrDefault(s => (int)s.SupplierID == sId);
                            if (match != null) sName = (string)match.Name;
                        } catch {}
                    }

                    DateTime? confirmedInvoiceDate = null;
                    string dateStr = (string)invoice.date ?? (string)invoice.Date;
                    if (DateTime.TryParse(dateStr, out var parsedInvDate)) confirmedInvoiceDate = parsedInvDate;

                    // Construct a clean display object for the log
                    var logData = new JObject(invoice as JObject);
                    logData["supplier_name"] = sName; // Ensure it's never null
                    
                    string extJson = JsonConvert.SerializeObject(logData);
                    
                    string userDesc = (lines != null && lines.Count > 0) ? (string)(lines[0]["description"] ?? lines[0]["Description"]) : "No description";
                    int nominalId = (lines != null && lines.Count > 0) ? (int)(lines[0]["nominal_code_id"] ?? lines[0]["ChargeType"] ?? 5000) : 5000;

                    Console.WriteLine($"💾 API: Saving processed record for hash: {fHash}...");
                    if (string.IsNullOrEmpty(fHash)) throw new Exception("Critical: File hash missing, cannot save to processed history.");

                    var existingRecord = await _db.ProcessedInvoices.FindAsync(fHash);
                    if (existingRecord != null)
                    {
                        existingRecord.Filename = filename;
                        existingRecord.KashflowReceiptId = res;
                        existingRecord.ExtractedData = extJson;
                        existingRecord.ExtractedModel = (string)invoice?._stats?.model;
                        existingRecord.SupplierName = sName;
                        existingRecord.InvoiceDate = confirmedInvoiceDate;
                        existingRecord.ProcessedAt = DateTime.UtcNow;
                    }
                    else
                    {
                        _db.ProcessedInvoices.Add(new ProcessedInvoice {
                            FileHash = fHash,
                            Filename = filename,
                            KashflowReceiptId = res,
                            ExtractedData = extJson,
                            ExtractedModel = (string)invoice?._stats?.model,
                            SupplierName = sName,
                            InvoiceDate = confirmedInvoiceDate,
                            ProcessedAt = DateTime.UtcNow
                        });
                    }

                    if (!string.IsNullOrEmpty(sName)) {
                        Console.WriteLine($"💾 API: Updating alias for '{sName}' -> {sId}...");
                        var existingAlias = await _db.SupplierAliases.FindAsync(sName);
                        if (existingAlias != null)
                        {
                            existingAlias.SupplierId = sId;
                        }
                        else
                        {
                            _db.SupplierAliases.Add(new SupplierAlias { AliasName = sName, SupplierId = sId });
                        }
                    }

                    var pref = await _db.SupplierDefaults.FindAsync(sId);
                    if (pref != null) {
                        pref.DefaultNominalId = nominalId;
                        pref.DefaultDescription = userDesc;
                        pref.UsageCount++;
                    } else {
                        _db.SupplierDefaults.Add(new SupplierDefault { 
                            SupplierId = sId, 
                            DefaultNominalId = nominalId, 
                            DefaultDescription = userDesc 
                        });
                    }

                    InboxItem? inboxItem = null;
                    if (!string.IsNullOrEmpty(inboxId)) {
                        inboxItem = await _db.InboxItems.FindAsync(inboxId);
                    }

                    string sCode = "UNK";
                    try {
                        var allSuppliers = await _kf.GetSuppliersAsync();
                        var matchedS = allSuppliers.FirstOrDefault(s => (int)s.SupplierID == sId);
                        if (matchedS != null) sCode = (string)matchedS.Code;
                    } catch {}

                    string archiveReference = "NOREF";
                    var postedInvoice = invoice as JObject;
                    if (postedInvoice != null)
                    {
                        var rawReference = postedInvoice["reference"] ?? postedInvoice["Reference"];
                        if (rawReference != null && rawReference.Type != JTokenType.Null && !string.IsNullOrWhiteSpace(rawReference.ToString()))
                            archiveReference = rawReference.ToString();
                    }

                    byte[]? pdfBytes = null;
                    string? pdfMime = "application/pdf";
                    string? originalName = filename;
                    string? fileBase64 = (string)request.file_base64;

                    if (inboxItem != null && !string.IsNullOrEmpty(inboxItem.Data))
                    {
                        pdfBytes = Convert.FromBase64String(inboxItem.Data);
                        pdfMime = inboxItem.MimeType ?? pdfMime;
                        originalName = inboxItem.Filename ?? originalName;
                    }
                    else if (!string.IsNullOrEmpty(fileBase64))
                    {
                        pdfBytes = Convert.FromBase64String(fileBase64);
                    }

                    string? driveError = null;
                    bool driveAuthError = false;
                    if (pdfBytes != null)
                    {
                        try
                        {
                            string formattedFilename = GoogleDriveService.BuildArchiveFilename(sCode, confirmedInvoiceDate, archiveReference, originalName);

                            Console.WriteLine($"📤 API: Uploading to Google Drive as {formattedFilename}...");
                            string driveId = await _gdrive.UploadFileAsync(pdfBytes, formattedFilename, pdfMime!, confirmedInvoiceDate);
                            Console.WriteLine($"✅ API: Google Drive upload successful.");

                            var rec = await _db.ProcessedInvoices.FindAsync(fHash);
                            if (rec != null) rec.GoogleDriveFileId = driveId;
                        }
                        catch (Exception gEx)
                        {
                            driveError = gEx.Message;
                            driveAuthError = GoogleDriveService.IsAuthFailure(gEx);
                            Console.WriteLine($"⚠️ API: Google Drive upload failed: {gEx.Message}");
                        }
                    }
                    else
                    {
                        driveError = "PDF bytes were not available for Google Drive upload.";
                        Console.WriteLine("⚠️ API: Skipping Google Drive upload — no inbox item or file_base64.");
                    }

                    if (inboxItem != null)
                    {
                        Console.WriteLine($"🗑️ API: Removing {inboxItem.Id} from inbox queue...");
                        _db.InboxItems.Remove(inboxItem);
                    }

                    await _db.SaveChangesAsync();
                    Console.WriteLine("✅ API: All persistence tasks successful.");
                    PublishAcceptedWebhook(
                        invoice as JObject,
                        lines,
                        inboxId,
                        filename,
                        res,
                        sCode,
                        sName,
                        confirmedInvoiceDate,
                        dateStr,
                        archiveReference == "NOREF" ? null : archiveReference,
                        inboxItem?.Instructions);
                    return Ok(new { status = "success", receipt_id = res, drive_uploaded = driveError == null, drive_error = driveError, drive_auth_error = driveAuthError });
                }

                string errorMessage = res switch
                {
                    -101 => "Duplicate Reference: This invoice number has already been used for this supplier in KashFlow.",
                    -100 => "Invalid Supplier: The selected supplier was not recognized by KashFlow.",
                    -102 => "Invalid Date: KashFlow rejected the invoice date format.",
                    -103 => "Invalid Currency: The currency code is not supported.",
                    -1 => "KashFlow Authentication Failed: Please check your API credentials.",
                    _ => $"KashFlow Rejected the Invoice (Error Code: {res})."
                };

                Console.WriteLine($"❌ API: KashFlow rejection: {errorMessage}");
                return BadRequest(new { error = errorMessage });
            } catch (Exception e) {
                Console.WriteLine($"❌ API: Confirmation failed: {e.Message}\n{e.StackTrace}");
                return StatusCode(500, new { error = e.Message });
            }
        }

        private void PublishAcceptedWebhook(
            JObject? invoice,
            JArray? lines,
            string? inboxId,
            string? filename,
            int receiptNumber,
            string? supplierCode,
            string? supplierName,
            DateTime? invoiceDate,
            string? rawInvoiceDate,
            string? invoiceReference,
            string? instructions)
        {
            try
            {
                decimal? net = SumMoney(lines, "unit_net", "UnitNet")
                    ?? Money(invoice?["net_total"] ?? invoice?["NetAmount"]);
                decimal? vat = Money(invoice?["vat_total"] ?? invoice?["VATAmount"])
                    ?? SumMoney(lines, "vat_total", "VatAmount");
                decimal? gross = Money(invoice?["total"] ?? invoice?["GrossAmount"]);
                if (gross == null && net != null && vat != null) gross = net.Value + vat.Value;

                string? currency = null;
                var currencyToken = invoice?["currency_code"] ?? invoice?["CurrencyCode"];
                if (currencyToken != null && currencyToken.Type != JTokenType.Null)
                    currency = currencyToken.ToString();

                var code = string.IsNullOrWhiteSpace(supplierCode) || supplierCode == "UNK" ? null : supplierCode;
                var body = PurchaseInvoiceWebhookPayload.Accepted(
                    inboxId,
                    filename,
                    receiptNumber,
                    kashflowReceiptId: null,
                    code,
                    supplierName,
                    PurchaseInvoiceWebhookPayload.FormatInvoiceDate(invoiceDate, rawInvoiceDate),
                    invoiceReference,
                    net,
                    vat,
                    gross,
                    currency,
                    instructions,
                    DateTime.UtcNow);
                _webhook.Publish(body);
            }
            catch (Exception ex)
            {
                Console.WriteLine($"⚠️ API: Webhook was not queued: {ex.Message}");
            }
        }

        private static decimal? SumMoney(JArray? lines, string snake, string pascal)
        {
            if (lines == null) return null;
            decimal sum = 0;
            var any = false;
            foreach (var line in lines)
            {
                var value = Money(line[snake] ?? line[pascal]);
                if (value == null) continue;
                sum += value.Value;
                any = true;
            }
            return any ? sum : null;
        }

        private static decimal? Money(JToken? token)
        {
            if (token == null || token.Type == JTokenType.Null || token.Type == JTokenType.Undefined)
                return null;
            try
            {
                return token.Type switch
                {
                    JTokenType.Integer or JTokenType.Float => token.Value<decimal>(),
                    _ => decimal.TryParse(token.ToString(), NumberStyles.Number, CultureInfo.InvariantCulture, out var parsed)
                        ? parsed
                        : null
                };
            }
            catch (Exception)
            {
                return null;
            }
        }

        [HttpGet("prompts")]
        public async Task<IActionResult> GetPrompts()
        {
            Console.WriteLine("📝 API: Fetching AI prompts...");
            var prompts = await _db.PromptConfigs.ToListAsync();
            
            if (prompts.Count == 0)
            {
                var defaults = new List<PromptConfig>
                {
                    new PromptConfig { FieldKey = "supplier_name", FieldLabel = "Supplier Name", Prompt = "Find the name of the company that issued this receipt. Return just the name." },
                    new PromptConfig { FieldKey = "supplier_vat", FieldLabel = "Supplier VAT Number", Prompt = "Find the supplier's VAT registration number if present." },
                    new PromptConfig { FieldKey = "supplier_email", FieldLabel = "Supplier Email", Prompt = "Find the supplier's contact or billing email address if present." },
                    new PromptConfig { FieldKey = "supplier_website", FieldLabel = "Supplier Website", Prompt = "Find the supplier's website URL if present." },
                    new PromptConfig { FieldKey = "supplier_telephone", FieldLabel = "Supplier Telephone", Prompt = "Find the supplier's contact telephone number." },
                    new PromptConfig { FieldKey = "supplier_address", FieldLabel = "Supplier Address", Prompt = "Find the supplier's physical business address (Street/Town)." },
                    new PromptConfig { FieldKey = "supplier_postcode", FieldLabel = "Supplier PostCode", Prompt = "Find the supplier's postal code or zip code." },
                    new PromptConfig { FieldKey = "date", FieldLabel = "Invoice Date", Prompt = "Find the invoice or receipt date. Return in YYYY-MM-DD format." },
                    new PromptConfig { FieldKey = "reference", FieldLabel = "Reference Number", Prompt = "Find the invoice number, reference number or order ID." },
                    new PromptConfig { FieldKey = "description", FieldLabel = "Description", Prompt = "Describe the main items or services on this receipt in one short sentence." },
                    new PromptConfig { FieldKey = "net_total", FieldLabel = "Net Amount", Prompt = "Find the subtotal or net amount before tax. Return as a number." },
                    new PromptConfig { FieldKey = "vat_total", FieldLabel = "VAT Amount", Prompt = "Find the total VAT (tax) amount. Return as a number." },
                    new PromptConfig { FieldKey = "total", FieldLabel = "Grand Total", Prompt = "Find the grand total amount including tax. Return as a number." },
                    new PromptConfig { FieldKey = "currency_code", FieldLabel = "Currency", Prompt = "Find the 3-letter ISO currency code (e.g. GBP, USD, EUR). If there is more than one currency, use GBP values." },
                    new PromptConfig { FieldKey = ExchangeRatePrompt.FieldKey, FieldLabel = "Exchange Rate", Prompt = ExchangeRatePrompt.Current },
                    new PromptConfig { FieldKey = "nominal_code_id", FieldLabel = "Nominal Category", Prompt = "Based on the items, which accounting category fits best from the provided list?" },
                    new PromptConfig { FieldKey = "purchase_range_start", FieldLabel = "Purchase Range Start", Prompt = "5000" },
                    new PromptConfig { FieldKey = "purchase_range_end", FieldLabel = "Purchase Range End", Prompt = "10000" }
                };
                _db.PromptConfigs.AddRange(defaults);
                await _db.SaveChangesAsync();
                prompts = defaults;
            }

            await ExchangeRatePrompt.EnsureAsync(_db);
            prompts = await _db.PromptConfigs.ToListAsync();

            return Ok(prompts.Select(p => new { field_key = p.FieldKey, field_label = p.FieldLabel, prompt = p.Prompt }));
        }

        private string ConfiguredKey(params string[] names)
        {
            foreach (var name in names)
            {
                var value = _config[name];
                if (!string.IsNullOrWhiteSpace(value))
                    return value;
            }
            return "";
        }

        private static object PublicModel(AiModelConfig model) => new
        {
            model.Id,
            model.ProviderName,
            model.HostUrl,
            model.ModelName,
            model.IsDefault,
            model.UseReasoning
        };

        [HttpGet("models")]
        public async Task<IActionResult> GetModels()
        {
            Console.WriteLine("🤖 API: Fetching AI models...");
            var models = await _db.AiModels.ToListAsync();
            
            // Seed defaults if empty. Keys come from configuration or the environment
            // (GEMINI_API_KEY / XAI_API_KEY, or Ai:Google:ApiKey / Ai:Xai:ApiKey).
            if (models.Count == 0)
            {
                var googleKey = ConfiguredKey("GEMINI_API_KEY", "Ai:Google:ApiKey");
                var xaiKey = ConfiguredKey("XAI_API_KEY", "Ai:Xai:ApiKey");
                var defaults = new List<AiModelConfig> {
                    new AiModelConfig {
                        ProviderName = "Google",
                        ModelName = "gemini-3-flash-preview",
                        IsDefault = true,
                        HostUrl = "https://generativelanguage.googleapis.com",
                        ApiKey = googleKey
                    },
                    new AiModelConfig {
                        ProviderName = "Google",
                        ModelName = "gemini-3.1-pro-preview",
                        HostUrl = "https://generativelanguage.googleapis.com",
                        ApiKey = googleKey
                    },
                    new AiModelConfig {
                        ProviderName = "X.AI",
                        ModelName = "grok-4.3",
                        HostUrl = "https://api.x.ai",
                        ApiKey = xaiKey,
                        UseReasoning = true
                    }
                };
                _db.AiModels.AddRange(defaults);
                await _db.SaveChangesAsync();
                models.AddRange(defaults);
            }

            return Ok(models.Select(PublicModel));
        }

        [HttpPost("models")]
        public async Task<IActionResult> UpsertModel([FromBody] AiModelConfig model)
        {
            try {
                if (model.IsDefault)
                {
                    var others = await _db.AiModels.Where(m => m.IsDefault).ToListAsync();
                    foreach(var o in others) o.IsDefault = false;
                }

                if (model.Id > 0) {
                    // GET /models no longer returns the key, so an edit that leaves it blank keeps the stored one.
                    if (string.IsNullOrWhiteSpace(model.ApiKey))
                    {
                        var existingKey = await _db.AiModels.AsNoTracking()
                            .Where(m => m.Id == model.Id)
                            .Select(m => m.ApiKey)
                            .FirstOrDefaultAsync();
                        if (!string.IsNullOrEmpty(existingKey))
                            model.ApiKey = existingKey;
                    }
                    _db.AiModels.Update(model);
                } else {
                    _db.AiModels.Add(model);
                }
                await _db.SaveChangesAsync();
                return Ok(PublicModel(model));
            } catch (Exception e) {
                return StatusCode(500, new { error = e.Message });
            }
        }

        [HttpDelete("models/{id}")]
        public async Task<IActionResult> DeleteModel(int id)
        {
            var m = await _db.AiModels.FindAsync(id);
            if (m != null) {
                _db.AiModels.Remove(m);
                await _db.SaveChangesAsync();
            }
            return Ok();
        }

        [HttpPost("prompts")]
        public async Task<IActionResult> UpdatePrompt([FromBody] dynamic request)
        {
            try {
                string key = (string)request.field_key;
                string prompt = (string)request.prompt;
                var config = await _db.PromptConfigs.FindAsync(key);
                if (config != null)
                {
                    config.Prompt = prompt;
                    config.UpdatedAt = DateTime.UtcNow;
                    await _db.SaveChangesAsync();
                }
                return Ok();
            } catch (Exception e) {
                return StatusCode(500, new { error = e.Message });
            }
        }

        [HttpGet("log")]
        public async Task<IActionResult> GetLog()
        {
            Console.WriteLine("📥 API: Fetching processing logs...");
            var logs = await _db.ProcessedInvoices.OrderByDescending(p => p.ProcessedAt).ToListAsync();
            return Ok(logs.Select(p => new {
                hash = p.FileHash,
                filename = p.Filename,
                receipt_id = p.KashflowReceiptId,
                date = p.ProcessedAt,
                invoice_date = p.InvoiceDate,
                supplier_name = p.SupplierName,
                data = JsonConvert.DeserializeObject<dynamic>(p.ExtractedData ?? "{}"),
                drive_id = p.GoogleDriveFileId
            }));
        }
    }
}
