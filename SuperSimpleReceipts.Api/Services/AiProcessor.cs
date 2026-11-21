using System;
using System.Collections.Generic;
using System.Net.Http;
using System.Text;
using System.Threading.Tasks;
using Newtonsoft.Json;
using System.Linq;
using Microsoft.Extensions.Configuration;
using SuperSimpleReceipts.Api.Models;
using Microsoft.EntityFrameworkCore;

namespace SuperSimpleReceipts.Api.Services
{
    public class AiProcessor
    {
        private readonly HttpClient _httpClient;
        private readonly AppDbContext _db;

        public AiProcessor(AppDbContext db)
        {
            _db = db;
            _httpClient = new HttpClient();
        }

        private async Task<AiModelConfig> GetModelAsync(int? modelId)
        {
            AiModelConfig? model = null;
            if (modelId.HasValue && modelId > 0)
            {
                model = await _db.AiModels.FindAsync(modelId.Value);
            }

            model ??= await _db.AiModels.FirstOrDefaultAsync(m => m.IsDefault);
            if (model == null)
            {
                // Fallback to a Google default if DB is empty
                model = new AiModelConfig
                {
                    ProviderName = "Google",
                    ModelName = "gemini-1.5-flash",
                    HostUrl = "https://generativelanguage.googleapis.com",
                    ApiKey = ""
                };
            }

            // Cloud: seed JSON redacts keys; overlay from Apps secrets / env.
            if (string.IsNullOrWhiteSpace(model.ApiKey))
            {
                model.ApiKey = ResolveEnvApiKey(model.ProviderName) ?? "";
            }
            return model;
        }

        private static string? ResolveEnvApiKey(string? providerName)
        {
            var provider = providerName ?? "";
            if (provider.Equals("Google", StringComparison.OrdinalIgnoreCase)
                || provider.Contains("Gemini", StringComparison.OrdinalIgnoreCase))
            {
                return FirstNonEmpty(
                    Environment.GetEnvironmentVariable("GEMINI_API_KEY"),
                    Environment.GetEnvironmentVariable("GOOGLE_API_KEY"));
            }
            if (provider.Contains("X.AI", StringComparison.OrdinalIgnoreCase)
                || provider.Contains("XAI", StringComparison.OrdinalIgnoreCase)
                || provider.Contains("Grok", StringComparison.OrdinalIgnoreCase))
            {
                return FirstNonEmpty(
                    Environment.GetEnvironmentVariable("XAI_API_KEY"),
                    Environment.GetEnvironmentVariable("GROK_API_KEY"));
            }
            return FirstNonEmpty(
                Environment.GetEnvironmentVariable("GEMINI_API_KEY"),
                Environment.GetEnvironmentVariable("XAI_API_KEY"));
        }

        private static string? FirstNonEmpty(params string?[] values)
            => values.FirstOrDefault(v => !string.IsNullOrWhiteSpace(v));

        public async Task<dynamic> ExtractDataAsync(byte[] fileBytes, string filename, string mimeType, string promptInstructions, int? modelId = null)
        {
            var startTime = DateTime.UtcNow;
            var config = await GetModelAsync(modelId);
            
            Console.WriteLine($"🤖 AI: Using {config.ProviderName} ({config.ModelName}) for {filename}...");

            if (config.ProviderName.Equals("Google", StringComparison.OrdinalIgnoreCase))
            {
                return await CallGoogleAsync(fileBytes, mimeType, promptInstructions, config, startTime);
            }
            else
            {
                // OpenAI / Grok / Anthropic style chat completions
                return await CallChatCompletionAsync(fileBytes, mimeType, promptInstructions, config, startTime);
            }
        }

        private async Task<dynamic> CallGoogleAsync(byte[] fileBytes, string mimeType, string promptInstructions, AiModelConfig config, DateTime startTime)
        {
            // Smart URL construction: check if HostUrl already contains the model name or version
            var url = config.HostUrl.TrimEnd('/');
            if (!url.Contains("/models/") && !url.Contains(config.ModelName))
            {
                url = $"{url}/v1beta/models/{config.ModelName}:generateContent";
            }
            else if (!url.EndsWith(":generateContent"))
            {
                url = $"{url}:generateContent";
            }
            
            url = $"{url}?key={config.ApiKey}";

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

            var content = new StringContent(JsonConvert.SerializeObject(requestBody), Encoding.UTF8, "application/json");
            var response = await _httpClient.PostAsync(url, content);
            var responseString = await response.Content.ReadAsStringAsync();

            if (!response.IsSuccessStatusCode)
                throw new Exception($"AI Error ({config.ProviderName}): {response.StatusCode}\n{responseString}");

            var res = JsonConvert.DeserializeObject<dynamic>(responseString);
            string jsonText = res?.candidates[0]?.content?.parts[0]?.text;
            
            return ProcessResponse(jsonText, res?.usageMetadata, startTime, config);
        }

        private async Task<dynamic> CallChatCompletionAsync(byte[] fileBytes, string mimeType, string promptInstructions, AiModelConfig config, DateTime startTime)
        {
            if (mimeType.Contains("pdf", StringComparison.OrdinalIgnoreCase))
            {
                throw new Exception($"{config.ProviderName} ({config.ModelName}) does not support PDF files. Only Google Gemini models support direct PDF extraction. Please use a Gemini model or upload an image (JPG/PNG).");
            }

            var url = config.HostUrl.TrimEnd('/');
            if (!url.EndsWith("/chat/completions"))
            {
                url = $"{url}/chat/completions";
            }

            _httpClient.DefaultRequestHeaders.Clear();
            _httpClient.DefaultRequestHeaders.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", config.ApiKey);

            var messages = new List<object>();
            
            messages.Add(new { role = "user", content = new dynamic[] {
                new { type = "text", text = promptInstructions },
                new { type = "image_url", image_url = new { url = $"data:{mimeType};base64,{Convert.ToBase64String(fileBytes)}" } }
            }});

            var requestBody = new Dictionary<string, object>
            {
                { "model", config.ModelName },
                { "messages", messages }
            };

            if (!config.UseReasoning)
            {
                requestBody["response_format"] = new { type = "json_object" };
            }

            var content = new StringContent(JsonConvert.SerializeObject(requestBody), Encoding.UTF8, "application/json");
            var response = await _httpClient.PostAsync(url, content);
            var responseString = await response.Content.ReadAsStringAsync();

            if (!response.IsSuccessStatusCode)
                throw new Exception($"AI Error ({config.ProviderName}): {response.StatusCode}\n{responseString}");

            var res = JsonConvert.DeserializeObject<dynamic>(responseString);
            string jsonText = res?.choices[0]?.message?.content;
            
            return ProcessResponse(jsonText, res?.usage, startTime, config);
        }

        private dynamic ProcessResponse(string jsonText, dynamic usage, DateTime startTime, AiModelConfig config)
        {
            jsonText = jsonText?.Replace("```json", "").Replace("```", "").Trim();
            var data = JsonConvert.DeserializeObject<dynamic>(jsonText);
            
            var duration = Math.Round((DateTime.UtcNow - startTime).TotalSeconds, 2);
            var stats = new Dictionary<string, object>
            {
                { "processing_time", duration },
                { "input_tokens", (long)(usage?.prompt_tokens ?? usage?.promptTokenCount ?? 0) },
                { "output_tokens", (long)(usage?.completion_tokens ?? usage?.candidatesTokenCount ?? 0) },
                { "provider", config.ProviderName },
                { "model", config.ModelName }
            };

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
