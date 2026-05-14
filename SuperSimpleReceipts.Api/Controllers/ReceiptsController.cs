using System;
using System.Collections.Generic;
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
        private readonly AiProcessor _ai;

        public ReceiptsController(AppDbContext db, KashFlowClient kf, AiProcessor ai)
        {
            _db = db;
            _kf = kf;
            _ai = ai;
        }

        [HttpGet("metadata")]
        public async Task<IActionResult> GetMetadata()
        {
            try {
                Console.WriteLine("📡 API: Fetching metadata from KashFlow...");
                var suppliers = await _kf.GetSuppliersAsync();
                var nominals = await _kf.GetNominalCodesAsync();
                var vatRates = await _kf.GetVATRatesAsync();
                var currencies = await _kf.GetCurrenciesAsync();

                var supplierList = new List<object>();
                foreach (var s in suppliers)
                {
                    int sId = (int)s.SupplierID;
                    var learned = await _db.SupplierDefaults.FirstOrDefaultAsync(sd => sd.SupplierId == sId);
                    supplierList.Add(new {
                        id = sId,
                        name = (string)s.Name,
                        code = (string)s.Code,
                        nominal_id = learned?.DefaultNominalId ?? (int)s.DefaultNominalCode,
                        default_description = learned?.DefaultDescription
                    });
                }

                Console.WriteLine($"✅ API: Metadata loaded: {supplierList.Count} suppliers, {nominals.Count} nominals.");
                return Ok(new {
                    suppliers = supplierList,
                    nominals = nominals.Select(n => new { id = (int)n.ID, name = (string)n.Name, code = (string)n.Code }).ToList(),
                    vat_rates = vatRates.Select(r => new { id = (int)r.ID, name = (string)r.Name, rate = (decimal)r.Rate }).ToList(),
                    currencies = currencies.Select(c => new { id = (int)c.Id, code = (string)c.Code, name = (string)c.Name }).ToList()
                });
            } catch (Exception e) {
                Console.WriteLine($"❌ API: Metadata Error: {e.Message}");
                return StatusCode(500, new { error = e.Message });
            }
        }

        [HttpGet("inbox")]
        public async Task<IActionResult> GetInbox()
        {
            Console.WriteLine("📥 API: Fetching inbox items...");
            var items = await _db.InboxItems.OrderByDescending(i => i.DateAdded).ToListAsync();
            return Ok(items.Select(i => new {
                id = i.Id,
                filename = i.Filename,
                data = i.Data,
                mimeType = i.MimeType,
                date = i.DateAdded.ToString("o"),
                hash = i.FileHash,
                extracted_data = i.ExtractedData != null ? JsonConvert.DeserializeObject<dynamic>(i.ExtractedData) : null
            }));
        }

        [HttpGet("fetch-emails")]
        public async Task<IActionResult> FetchEmails()
        {
            Console.WriteLine("📧 API: Manual sync requested (Dummy implementation for now).");
            return await GetInbox();
        }

        [HttpGet("prompts")]
        public async Task<IActionResult> GetPrompts()
        {
            Console.WriteLine("📝 API: Fetching AI prompts...");
            var prompts = await _db.PromptConfigs.ToListAsync();
            return Ok(prompts.Select(p => new { field_key = p.FieldKey, field_label = p.FieldLabel, prompt = p.Prompt }));
        }

        [HttpPost("prompts")]
        public async Task<IActionResult> UpdatePrompt([FromBody] dynamic request)
        {
            try {
                string key = (string)request.field_key;
                string val = (string)request.prompt;
                Console.WriteLine($"📝 API: Updating prompt for {key}...");
                var config = await _db.PromptConfigs.FindAsync(key);
                if (config != null) {
                    config.Prompt = val;
                    config.UpdatedAt = DateTime.UtcNow;
                    await _db.SaveChangesAsync();
                    Console.WriteLine("✅ API: Prompt updated.");
                }
                return Ok(new { status = "success" });
            } catch (Exception e) {
                Console.WriteLine($"❌ API: Prompt update failed: {e.Message}");
                return StatusCode(500, new { error = e.Message });
            }
        }

        [HttpGet("log")]
        public async Task<IActionResult> GetLog()
        {
            Console.WriteLine("📥 API: Fetching processing logs...");
            var logs = await _db.ProcessedInvoices.OrderByDescending(p => p.ProcessedAt).ToListAsync();
            return Ok(logs.Select(p => new {
                filename = p.Filename,
                hash = p.FileHash,
                date = p.ProcessedAt.ToString("o"),
                receipt_id = p.KashflowReceiptId
            }).ToList());
        }

        [HttpPost("analyze")]
        public async Task<IActionResult> Analyze([FromBody] dynamic request)
        {
            try {
                string data = (string)request.data;
                string mimeType = (string)request.mimeType ?? "application/pdf";
                string filename = (string)request.filename ?? "upload.pdf";
                byte[] fileBytes = Convert.FromBase64String(data);
                string fHash = GetFileHash(fileBytes);
                string requestId = (string)request.id;

                Console.WriteLine($"🔍 API: Analyzing file: {filename} ({fHash})");

                // 1. Posted Check
                var posted = await _db.ProcessedInvoices.FirstOrDefaultAsync(p => p.FileHash == fHash);
                if (posted != null)
                {
                    Console.WriteLine("♻️ API: Found in Posted History (KashFlow)");
                    var cached = JsonConvert.DeserializeObject<dynamic>(posted.ExtractedData ?? "{}");
                    return Ok(new {
                        is_duplicate = true,
                        location = "KashFlow",
                        supplier_name = (string)cached?.supplier_name ?? "KashFlow Record",
                        _stats = cached?._stats
                    });
                }

                // 2. Queue Duplicate Check
                var existingItem = await _db.InboxItems.FirstOrDefaultAsync(i => i.FileHash == fHash);
                if (existingItem != null && requestId != null && requestId.StartsWith("upload-") && existingItem.Id != requestId)
                {
                    Console.WriteLine("♻️ API: Duplicate upload detected: Already in Inbox Queue");
                    var cached = !string.IsNullOrEmpty(existingItem.ExtractedData) ? JsonConvert.DeserializeObject<dynamic>(existingItem.ExtractedData) : null;
                    return Ok(new {
                        is_duplicate = true,
                        location = "Inbox Queue",
                        supplier_name = (string)cached?.supplier_name ?? "Pending Item",
                        _stats = cached?._stats
                    });
                }

                // 3. Create or Fetch
                if (existingItem == null)
                {
                    Console.WriteLine("🆕 API: New item created in Inbox persistence.");
                    existingItem = new InboxItem {
                        Id = requestId ?? $"manual-{fHash.Substring(0, 12)}",
                        Filename = filename,
                        Data = data,
                        MimeType = mimeType,
                        FileHash = fHash,
                        DateAdded = DateTime.UtcNow
                    };
                    _db.InboxItems.Add(existingItem);
                    await _db.SaveChangesAsync();
                }

                // 4. Extraction
                if (string.IsNullOrEmpty(existingItem.ExtractedData))
                {
                    Console.WriteLine("🤖 API: Starting Fresh AI Extraction...");
                    var promptInstructions = await GetPromptInstructions();
                    var result = await _ai.ExtractDataAsync(fileBytes, filename, mimeType, promptInstructions);
                    
                    string extName = (string)result.supplier_name;
                    if (!string.IsNullOrEmpty(extName))
                    {
                        var match = await FuzzyMatchSupplier(extName);
                        if (match != null)
                        {
                            result.supplier_id = (int)match.id;
                            int sIdMatch = (int)match.id;
                            var learned = await _db.SupplierDefaults.FirstOrDefaultAsync(sd => sd.SupplierId == sIdMatch);
                            if (learned != null)
                            {
                                result.nominal_code_id = learned.DefaultNominalId;
                                result.learned_description = learned.DefaultDescription;
                                if ((string)result.description == "Total Amount" || string.IsNullOrEmpty((string)result.description))
                                {
                                    result.description = learned.DefaultDescription;
                                }
                            }
                        }
                    }

                    existingItem.ExtractedData = JsonConvert.SerializeObject(NormalizeExtraction(result, fHash, filename, existingItem.Id));
                    await _db.SaveChangesAsync();
                    Console.WriteLine("✅ API: Extraction complete and saved to Inbox.");
                }
                else 
                {
                    Console.WriteLine("💾 API: Returning cached extraction from Inbox.");
                }

                return Ok(JsonConvert.DeserializeObject<dynamic>(existingItem.ExtractedData));
            } catch (Exception e) {
                Console.WriteLine($"❌ API: Analysis failed: {e.Message}");
                return Ok(new { error = e.Message });
            }
        }

        private dynamic NormalizeExtraction(dynamic rawData, string fileHash = null, string filename = null, string inboxId = null)
        {
            var jobj = rawData as JObject;
            if (jobj == null) return rawData;

            if (fileHash != null) jobj["file_hash"] = fileHash;
            if (filename != null) jobj["filename"] = filename;
            if (inboxId != null) jobj["id"] = inboxId;

            // Ensure line_items exists and is populated
            var lines = jobj["line_items"] as JArray;
            if (lines == null || lines.Count == 0)
            {
                var net = jobj["net_total"] ?? jobj["total"] ?? 0;
                var desc = jobj["description"] ?? "Total Amount";
                var nominal = jobj["nominal_code_id"] ?? 5000;
                
                jobj["line_items"] = new JArray(new JObject {
                    ["description"] = desc,
                    ["unit_net"] = net,
                    ["vat_rate_id"] = 1,
                    ["nominal_code_id"] = nominal
                });
            }
            else
            {
                // Ensure all lines have unit_net. If missing, try to lift from top level for the first line
                var firstLine = lines[0] as JObject;
                if (firstLine != null && (firstLine["unit_net"] == null || (decimal)firstLine["unit_net"] == 0))
                {
                    firstLine["unit_net"] = jobj["net_total"] ?? jobj["total"] ?? 0;
                }
            }

            // Ensure top level net_total is set for legacy frontend parts
            if (jobj["net_total"] == null || (decimal)jobj["net_total"] == 0)
            {
                if (jobj["line_items"] != null && ((JArray)jobj["line_items"]).Count > 0) {
                    jobj["net_total"] = jobj["line_items"][0]["unit_net"];
                }
            }

            return jobj;
        }

        private string GetFileHash(byte[] bytes)
        {
            using var sha = System.Security.Cryptography.SHA256.Create();
            return BitConverter.ToString(sha.ComputeHash(bytes)).Replace("-", "").ToLower();
        }

        private async Task<string> GetPromptInstructions()
        {
            var prompts = await _db.PromptConfigs.ToListAsync();
            var sb = new System.Text.StringBuilder("Analyze this invoice and extract details into JSON:\n");
            foreach (var p in prompts) sb.AppendLine($"- {p.FieldKey}: {p.Prompt}");
            sb.AppendLine("\nReturn ONLY valid JSON with 'line_items' array.");
            return sb.ToString();
        }

        private async Task<dynamic> FuzzyMatchSupplier(string extractedName)
        {
            var name = extractedName.ToLower().Trim();
            var alias = await _db.SupplierAliases.FirstOrDefaultAsync(a => a.AliasName.ToLower() == name);
            var suppliers = await _kf.GetSuppliersAsync();

            if (alias != null)
            {
                var matchedSupplier = suppliers.FirstOrDefault(s => (int)s.SupplierID == alias.SupplierId);
                if (matchedSupplier != null) return new { id = (int)matchedSupplier.SupplierID, name = (string)matchedSupplier.Name };
            }

            var match = suppliers.FirstOrDefault(s => ((string)s.Name).ToLower().Trim() == name);
            if (match != null) return new { id = (int)match.SupplierID, name = (string)match.Name };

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
            Console.WriteLine($"🗑️ API: Deleting inbox item {id}...");
            var item = await _db.InboxItems.FindAsync(id);
            if (item != null)
            {
                _db.InboxItems.Remove(item);
                await _db.SaveChangesAsync();
                Console.WriteLine("✅ API: Item deleted.");
            }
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
                        int vId = (int)(line["vat_rate_id"] ?? 1);
                        var rateObj = vatRates.FirstOrDefault(r => (int)r.ID == vId);
                        line["vat_rate_percentage"] = rateObj?.Rate ?? 0;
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
                    string sName = (string)invoice.supplier_name;
                    string extJson = JsonConvert.SerializeObject(invoice);
                    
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
                        existingRecord.ProcessedAt = DateTime.UtcNow;
                    }
                    else
                    {
                        _db.ProcessedInvoices.Add(new ProcessedInvoice {
                            FileHash = fHash,
                            Filename = filename,
                            KashflowReceiptId = res,
                            ExtractedData = extJson,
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

                    if (!string.IsNullOrEmpty(inboxId)) {
                        Console.WriteLine($"🗑️ API: Removing {inboxId} from inbox queue...");
                        var item = await _db.InboxItems.FindAsync(inboxId);
                        if (item != null) _db.InboxItems.Remove(item);
                    }

                    await _db.SaveChangesAsync();
                    Console.WriteLine("✅ API: All persistence tasks successful.");
                    return Ok(new { status = "success", receipt_id = res });
                }

                Console.WriteLine($"❌ API: KashFlow rejected receipt. Result code: {res}");
                return BadRequest("Failed to post to KashFlow");
            } catch (Exception e) {
                Console.WriteLine($"❌ API: Confirmation failed: {e.Message}\n{e.StackTrace}");
                return StatusCode(500, new { error = e.Message });
            }
        }
    }
}
