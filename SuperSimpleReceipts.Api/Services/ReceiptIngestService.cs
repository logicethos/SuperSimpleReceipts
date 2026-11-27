using System;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using SuperSimpleReceipts.Api.Models;

namespace SuperSimpleReceipts.Api.Services
{
    public class ReceiptIngestResult
    {
        public bool Duplicate { get; set; }
        public string? Location { get; set; }
        public int? ReceiptId { get; set; }
        public string? Id { get; set; }
        public string? Error { get; set; }
        public object? Data { get; set; }
        public string? ModelUsed { get; set; }
    }

    public class ReceiptIngestService
    {
        private readonly AppDbContext _db;
        private readonly AiProcessor _ai;

        public ReceiptIngestService(AppDbContext db, AiProcessor ai)
        {
            _db = db;
            _ai = ai;
        }

        public async Task<ReceiptIngestResult> IngestAsync(byte[] fileBytes, string filename, string? mimeType, string? id = null, int? modelId = null, bool force = false, string? instructions = null)
        {
            if (fileBytes == null || fileBytes.Length == 0)
            {
                return new ReceiptIngestResult { Error = "No file data provided." };
            }

            if (string.IsNullOrWhiteSpace(filename)) filename = "printed-receipt.pdf";
            if (string.IsNullOrWhiteSpace(mimeType)) mimeType = GuessMime(fileBytes, filename);

            string fHash = GetFileHash(fileBytes);
            string base64Data = Convert.ToBase64String(fileBytes);

            var historyMatch = await _db.ProcessedInvoices.FindAsync(fHash);
            if (historyMatch != null)
            {
                Console.WriteLine("♻️ API: File already processed. Returning historical record.");
                return new ReceiptIngestResult
                {
                    Duplicate = true,
                    Location = "History",
                    ReceiptId = historyMatch.KashflowReceiptId,
                    Data = JsonConvert.DeserializeObject<dynamic>(historyMatch.ExtractedData ?? "{}"),
                    ModelUsed = historyMatch.ExtractedModel
                };
            }

            bool instructionsProvided = instructions != null;
            string? normalizedInstructions = NormalizeInstructions(instructions);

            var existingItem = await _db.InboxItems.FirstOrDefaultAsync(i => i.FileHash == fHash);
            if (existingItem == null)
            {
                Console.WriteLine($"🔍 API: New file detected ({filename}). Adding to Inbox...");
                existingItem = new InboxItem
                {
                    Id = string.IsNullOrWhiteSpace(id) ? Guid.NewGuid().ToString() : id,
                    Filename = filename,
                    Data = base64Data,
                    MimeType = mimeType,
                    FileHash = fHash,
                    Instructions = normalizedInstructions,
                    DateAdded = DateTime.UtcNow
                };
                _db.InboxItems.Add(existingItem);
                await _db.SaveChangesAsync();
            }
            else if (instructionsProvided)
            {
                existingItem.Instructions = normalizedInstructions;
            }

            if (string.IsNullOrEmpty(existingItem.ExtractedData) || force)
            {
                try
                {
                    string mode = force ? "RE-PROCESS" : "Fresh";
                    Console.WriteLine($"🤖 API: Starting {mode} AI Extraction (Model ID: {modelId ?? 0})...");
                    var promptInstructions = await GetPromptInstructions();
                    var result = await _ai.ExtractDataAsync(fileBytes, filename, mimeType, promptInstructions, modelId);

                    string modelUsed = (string?)result?._stats?.model ?? "Unknown";
                    existingItem.ExtractedModel = modelUsed;
                    existingItem.ExtractedData = JsonConvert.SerializeObject(NormalizeExtraction(result, fHash, filename, existingItem.Id));
                    await _db.SaveChangesAsync();
                    Console.WriteLine($"✅ API: Raw extraction complete (Model: {modelUsed}).");
                }
                catch (Exception extractEx)
                {
                    Console.WriteLine($"⚠️ API: Extraction failed for {filename}: {extractEx.Message}");
                    existingItem.ExtractedData = JsonConvert.SerializeObject(new JObject
                    {
                        ["error"] = extractEx.Message,
                        ["filename"] = filename,
                        ["file_hash"] = fHash,
                        ["id"] = existingItem.Id,
                        ["line_items"] = new JArray(new JObject
                        {
                            ["description"] = "Printed receipt",
                            ["unit_net"] = 0,
                            ["vat_rate_id"] = 1,
                            ["nominal_code_id"] = 5000
                        })
                    });
                    await _db.SaveChangesAsync();
                    return new ReceiptIngestResult
                    {
                        Id = existingItem.Id,
                        Data = JsonConvert.DeserializeObject<dynamic>(existingItem.ExtractedData),
                        ModelUsed = existingItem.ExtractedModel,
                        Error = extractEx.Message
                    };
                }
            }
            else if (instructionsProvided)
            {
                await _db.SaveChangesAsync();
            }

            return new ReceiptIngestResult
            {
                Id = existingItem.Id,
                Data = JsonConvert.DeserializeObject<dynamic>(existingItem.ExtractedData ?? "{}"),
                ModelUsed = existingItem.ExtractedModel
            };
        }

        private async Task<string> GetPromptInstructions()
        {
            await ExchangeRatePrompt.EnsureAsync(_db);
            var prompts = await _db.PromptConfigs.ToListAsync();
            var sb = new System.Text.StringBuilder("Analyze this invoice and extract details into JSON:\n");
            foreach (var p in prompts) sb.AppendLine($"- {p.FieldKey}: {p.Prompt}");
            sb.AppendLine("\nReturn ONLY valid JSON with 'line_items' array.");
            return sb.ToString();
        }

        private static string? NormalizeInstructions(string? instructions)
        {
            if (string.IsNullOrWhiteSpace(instructions)) return null;
            return instructions.Trim();
        }

        private static string GetFileHash(byte[] bytes)
        {
            using var sha = System.Security.Cryptography.SHA256.Create();
            return BitConverter.ToString(sha.ComputeHash(bytes)).Replace("-", "").ToLower();
        }

        private static string GuessMime(byte[] bytes, string filename)
        {
            if (bytes.Length >= 5 && bytes[0] == (byte)'%' && bytes[1] == (byte)'P' && bytes[2] == (byte)'D' && bytes[3] == (byte)'F')
                return "application/pdf";
            var ext = System.IO.Path.GetExtension(filename)?.ToLowerInvariant();
            return ext switch
            {
                ".pdf" => "application/pdf",
                ".png" => "image/png",
                ".jpg" or ".jpeg" => "image/jpeg",
                _ => "application/pdf"
            };
        }

        private static dynamic NormalizeExtraction(dynamic rawData, string fileHash, string filename, string inboxId)
        {
            var jobj = rawData as JObject;
            if (jobj == null) return rawData;

            jobj["file_hash"] = fileHash;
            jobj["filename"] = filename;
            jobj["id"] = inboxId;

            var lines = jobj["line_items"] as JArray;
            if (lines == null || lines.Count == 0)
            {
                var net = jobj["net_total"] ?? jobj["total"] ?? 0;
                var desc = jobj["description"] ?? "Total Amount";
                var nominal = jobj["nominal_code_id"] ?? 5000;

                jobj["line_items"] = new JArray(new JObject
                {
                    ["description"] = desc,
                    ["unit_net"] = net,
                    ["vat_rate_id"] = 1,
                    ["nominal_code_id"] = nominal
                });
            }
            else
            {
                var firstLine = lines[0] as JObject;
                if (firstLine != null && TokenDecimal(firstLine["unit_net"]) == 0)
                {
                    firstLine["unit_net"] = TokenDecimal(jobj["net_total"]) != 0 ? jobj["net_total"] : (jobj["total"] ?? 0);
                }
            }

            if (TokenDecimal(jobj["net_total"]) == 0)
            {
                if (jobj["line_items"] is JArray arr && arr.Count > 0)
                {
                    jobj["net_total"] = arr[0]["unit_net"] ?? 0;
                }
            }

            return jobj;
        }

        private static decimal TokenDecimal(JToken? token)
        {
            if (token == null || token.Type == JTokenType.Null) return 0;
            try { return token.Value<decimal>(); }
            catch { return 0; }
        }
    }
}
