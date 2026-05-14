using System;
using System.Collections.Generic;
using System.Net.Http;
using System.Text;
using System.Threading.Tasks;
using Newtonsoft.Json;
using System.Linq;
using Microsoft.Extensions.Configuration;

namespace SuperSimpleReceipts.Api.Services
{
    public class AiProcessor
    {
        private readonly string _apiKey;
        private readonly HttpClient _httpClient;
        private const string GeminiUrl = "https://generativelanguage.googleapis.com/v1beta/models/gemini-2.5-flash:generateContent";

        public AiProcessor(IConfiguration configuration)
        {
            _apiKey = configuration["GEMINI_API_KEY"] ?? throw new ArgumentNullException("GEMINI_API_KEY is missing");
            _httpClient = new HttpClient();
        }

        public async Task<dynamic> ExtractDataAsync(byte[] fileBytes, string filename, string mimeType, string promptInstructions)
        {
            var startTime = DateTime.UtcNow;
            Console.WriteLine($"🤖 AI: Starting extraction for {filename} ({fileBytes.Length} bytes)...");
            
            var requestBody = new
            {
                contents = new[]
                {
                    new
                    {
                        parts = new dynamic[]
                        {
                            new { text = promptInstructions },
                            new { inline_data = new { mime_type = mimeType, data = Convert.ToBase64String(fileBytes) } }
                        }
                    }
                }
            };

            var jsonRequest = JsonConvert.SerializeObject(requestBody);
            var content = new StringContent(jsonRequest, Encoding.UTF8, "application/json");

            var response = await _httpClient.PostAsync($"{GeminiUrl}?key={_apiKey}", content);
            var responseString = await response.Content.ReadAsStringAsync();

            if (!response.IsSuccessStatusCode)
            {
                Console.WriteLine($"❌ AI: Gemini API Error: {response.StatusCode}");
                throw new Exception($"Gemini AI Error: {response.StatusCode}\n{responseString}");
            }

            var geminiResponse = JsonConvert.DeserializeObject<dynamic>(responseString);
            string jsonText = geminiResponse?.candidates[0]?.content?.parts[0]?.text;
            
            Console.WriteLine("🤖 AI: Received response from Gemini.");
            
            // Clean markdown if present
            jsonText = jsonText?.Replace("```json", "").Replace("```", "").Trim();
            
            var data = JsonConvert.DeserializeObject<dynamic>(jsonText);
            
            // Stats - Use Dictionary instead of Anonymous Type to prevent serialization errors
            var duration = Math.Round((DateTime.UtcNow - startTime).TotalSeconds, 2);
            var usage = geminiResponse?.usageMetadata;

            var stats = new Dictionary<string, object>
            {
                { "processing_time", duration },
                { "input_tokens", (long)(usage?.promptTokenCount ?? 0) },
                { "output_tokens", (long)(usage?.candidatesTokenCount ?? 0) }
            };

            Console.WriteLine($"🤖 AI: Extraction complete in {duration}s. Tokens: {stats["input_tokens"]}/{stats["output_tokens"]}");

            if (data is Newtonsoft.Json.Linq.JObject jobj)
            {
                jobj["_stats"] = Newtonsoft.Json.Linq.JToken.FromObject(stats);
            }

            return data;
        }

        public async Task<dynamic> ExtractDataCustomAsync(byte[] fileBytes, string customPrompt, string mimeType)
        {
            return await ExtractDataAsync(fileBytes, "custom_scan.pdf", mimeType, customPrompt);
        }
    }
}
