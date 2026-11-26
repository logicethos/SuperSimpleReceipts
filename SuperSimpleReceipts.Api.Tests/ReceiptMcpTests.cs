using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Data.Sqlite;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using Newtonsoft.Json.Linq;
using SuperSimpleReceipts.Api.Models;
using SuperSimpleReceipts.Api.Services;
using Xunit;

namespace SuperSimpleReceipts.Api.Tests;

public class ReceiptMcpTests
{
    [Fact]
    public async Task ListInbox_Empty_ReturnsCountAndItems()
    {
        await using var session = await McpSession.StartAsync();
        var tools = await session.Client.ListToolsAsync();
        Assert.Equal(
            new[]
            {
                "clear_webhook",
                "get_webhook",
                "list_inbox",
                "remove_inbox",
                "remove_inbox_item",
                "set_webhook",
                "submit_purchase_invoice",
                "test_webhook"
            },
            tools.Select(t => t.Name).OrderBy(n => n).ToArray());

        var submit = tools.Single(t => t.Name == "submit_purchase_invoice");
        var input = submit.JsonSchema.GetRawText();
        Assert.Contains("\"filename\"", input);
        Assert.Contains("\"pdf_base64\"", input);
        Assert.Contains("\"force_reprocess\"", input);
        Assert.Contains("\"instructions\"", input);
        using (var schema = JsonDocument.Parse(input))
        {
            var required = schema.RootElement.GetProperty("required").EnumerateArray()
                .Select(item => item.GetString())
                .ToArray();
            Assert.Contains("filename", required);
            Assert.Contains("pdf_base64", required);
            Assert.DoesNotContain("instructions", required);
            Assert.DoesNotContain("force_reprocess", required);
        }
        Assert.Contains("instructions", submit.Description, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("KashFlow", submit.Description);

        var remove = tools.Single(t => t.Name == "remove_inbox_item");
        Assert.Contains("\"id\"", remove.JsonSchema.GetRawText());

        var listed = await session.CallAsync("list_inbox");
        Assert.Equal(0, listed.GetProperty("count").GetInt32());
        Assert.Equal(JsonValueKind.Array, listed.GetProperty("items").ValueKind);
        Assert.Equal(0, listed.GetProperty("items").GetArrayLength());
    }

    [Fact]
    public async Task Submit_List_Remove_ShareTheInboxWithHttp()
    {
        await using var session = await McpSession.StartAsync();
        var pdf = Pdf("first");
        var submitted = await session.CallAsync("submit_purchase_invoice", new Dictionary<string, object?>
        {
            ["filename"] = "acme.pdf",
            ["pdf_base64"] = Convert.ToBase64String(pdf)
        });

        Assert.Equal("queued", submitted.GetProperty("status").GetString());
        Assert.Equal("acme.pdf", submitted.GetProperty("filename").GetString());
        Assert.True(submitted.GetProperty("extracted").GetBoolean());
        Assert.Equal("Queued in the inbox for review.", submitted.GetProperty("message").GetString());
        var inboxId = submitted.GetProperty("inbox_id").GetString();
        Assert.False(string.IsNullOrEmpty(inboxId));
        Assert.Equal(1, session.Factory.Ai.Calls);

        var again = await session.CallAsync("submit_purchase_invoice", new Dictionary<string, object?>
        {
            ["filename"] = "acme-renamed.pdf",
            ["pdf_base64"] = Convert.ToBase64String(pdf),
            ["force_reprocess"] = false
        });
        Assert.Equal("queued", again.GetProperty("status").GetString());
        Assert.Equal(inboxId, again.GetProperty("inbox_id").GetString());
        Assert.Equal(1, session.Factory.Ai.Calls);

        var forced = await session.CallAsync("submit_purchase_invoice", new Dictionary<string, object?>
        {
            ["filename"] = "acme.pdf",
            ["pdf_base64"] = Convert.ToBase64String(pdf),
            ["force_reprocess"] = true
        });
        Assert.Equal("queued", forced.GetProperty("status").GetString());
        Assert.Equal("Re-processed and queued in the inbox for review.", forced.GetProperty("message").GetString());
        Assert.Equal(2, session.Factory.Ai.Calls);

        var listed = await session.CallAsync("list_inbox");
        Assert.Equal(1, listed.GetProperty("count").GetInt32());
        var item = listed.GetProperty("items")[0];
        Assert.Equal(inboxId, item.GetProperty("id").GetString());
        Assert.Equal("acme.pdf", item.GetProperty("filename").GetString());
        Assert.Equal("stub-model", item.GetProperty("model_used").GetString());
        Assert.True(item.GetProperty("has_extraction").GetBoolean());
        Assert.True(item.GetProperty("date_added").GetString() is { Length: > 0 });
        Assert.Equal(JsonValueKind.Null, item.GetProperty("instructions").ValueKind);
        Assert.False(item.TryGetProperty("data", out _));

        var httpInboxResponse = await session.Http.GetAsync("/api/receipts/inbox");
        var httpInboxText = await httpInboxResponse.Content.ReadAsStringAsync();
        Assert.True(httpInboxResponse.IsSuccessStatusCode, httpInboxText);
        using var httpInboxDoc = JsonDocument.Parse(httpInboxText);
        var httpInbox = httpInboxDoc.RootElement;
        var httpItem = httpInbox[0];
        Assert.Equal(inboxId, httpItem.GetProperty("id").GetString());
        Assert.Equal("acme.pdf", httpItem.GetProperty("filename").GetString());
        Assert.Equal("application/pdf", httpItem.GetProperty("mimeType").GetString());
        Assert.True(httpItem.TryGetProperty("data", out var data) && data.GetString()!.Length > 0);
        Assert.True(httpItem.TryGetProperty("date", out _));
        Assert.True(httpItem.TryGetProperty("file_hash", out _));
        Assert.True(httpItem.TryGetProperty("extracted_data", out _));
        Assert.Equal("stub-model", httpItem.GetProperty("model_used").GetString());
        Assert.Equal(JsonValueKind.Null, httpItem.GetProperty("instructions").ValueKind);
        Assert.False(httpItem.TryGetProperty("date_added", out _));

        var before = await session.TableCountsAsync();
        var removed = await session.CallAsync("remove_inbox_item", new Dictionary<string, object?>
        {
            ["id"] = inboxId
        });
        Assert.Equal("removed", removed.GetProperty("status").GetString());
        Assert.Equal(inboxId, removed.GetProperty("id").GetString());
        Assert.Equal("acme.pdf", removed.GetProperty("filename").GetString());

        var after = await session.TableCountsAsync();
        Assert.Equal(before, after);
        var empty = await session.CallAsync("list_inbox");
        Assert.Equal(0, empty.GetProperty("count").GetInt32());

        var missing = await session.Client.CallToolAsync("remove_inbox_item", new Dictionary<string, object?>
        {
            ["id"] = inboxId
        });
        Assert.True(missing.IsError);
        Assert.Contains($"Inbox item '{inboxId}' was not found.", Text(missing));

        var httpMissing = await session.Http.DeleteAsync("/api/receipts/inbox/does-not-exist");
        Assert.Equal(System.Net.HttpStatusCode.OK, httpMissing.StatusCode);
        var httpMissingBody = await httpMissing.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("success", httpMissingBody.GetProperty("status").GetString());
    }

    [Fact]
    public async Task AnalyzeEndpoint_KeepsItsResponseShape()
    {
        await using var session = await McpSession.StartAsync();
        var response = await session.Http.PostAsJsonAsync("/api/receipts/analyze", new
        {
            filename = "from-http.pdf",
            data = Convert.ToBase64String(Pdf("http")),
            mimeType = "application/pdf"
        });
        var responseText = await response.Content.ReadAsStringAsync();
        Assert.True(response.IsSuccessStatusCode, responseText);
        using var responseDoc = JsonDocument.Parse(responseText);
        var body = responseDoc.RootElement;
        Assert.False(string.IsNullOrEmpty(body.GetProperty("id").GetString()));
        Assert.True(body.TryGetProperty("data", out _));
        Assert.Equal("stub-model", body.GetProperty("model_used").GetString());
        Assert.False(body.TryGetProperty("status", out _));
        Assert.False(body.TryGetProperty("inbox_id", out _));

        var id = body.GetProperty("id").GetString()!;
        var deleted = await session.Http.DeleteAsync($"/api/receipts/inbox/{id}");
        Assert.Equal(System.Net.HttpStatusCode.OK, deleted.StatusCode);
        var deletedBody = await deleted.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("success", deletedBody.GetProperty("status").GetString());

        var listed = await session.CallAsync("list_inbox");
        Assert.Equal(0, listed.GetProperty("count").GetInt32());
    }

    [Fact]
    public async Task Submit_RejectsBadInput_AndReportsHistoryDuplicates()
    {
        await using var session = await McpSession.StartAsync();

        var bad = await session.Client.CallToolAsync("submit_purchase_invoice", new Dictionary<string, object?>
        {
            ["filename"] = "bad.pdf",
            ["pdf_base64"] = "not base64!!!"
        });
        Assert.True(bad.IsError);
        Assert.Contains("pdf_base64 is not valid base64.", Text(bad));

        var empty = await session.Client.CallToolAsync("submit_purchase_invoice", new Dictionary<string, object?>
        {
            ["filename"] = "empty.pdf",
            ["pdf_base64"] = ""
        });
        Assert.True(empty.IsError);
        Assert.Contains("No file data provided.", Text(empty));

        session.Factory.Ai.FailWith = new InvalidOperationException("stub extraction failed");
        var failed = await session.CallAsync("submit_purchase_invoice", new Dictionary<string, object?>
        {
            ["filename"] = "blurry.pdf",
            ["pdf_base64"] = Convert.ToBase64String(Pdf("blurry"))
        });
        session.Factory.Ai.FailWith = null;
        Assert.Equal("queued", failed.GetProperty("status").GetString());
        Assert.False(failed.GetProperty("extracted").GetBoolean());
        Assert.Contains("stub extraction failed", failed.GetProperty("message").GetString());
        var failedId = failed.GetProperty("inbox_id").GetString();
        var failedRow = (await session.CallAsync("list_inbox")).GetProperty("items").EnumerateArray()
            .Single(i => i.GetProperty("id").GetString() == failedId);
        Assert.True(failedRow.GetProperty("has_extraction").GetBoolean());

        var postedBytes = Pdf("posted");
        await session.SeedProcessedAsync(postedBytes, 4242);
        var duplicate = await session.CallAsync("submit_purchase_invoice", new Dictionary<string, object?>
        {
            ["filename"] = "posted.pdf",
            ["pdf_base64"] = Convert.ToBase64String(postedBytes),
            ["force_reprocess"] = true
        });
        Assert.Equal("already_processed", duplicate.GetProperty("status").GetString());
        Assert.Equal(JsonValueKind.Null, duplicate.GetProperty("inbox_id").ValueKind);
        Assert.Equal("posted.pdf", duplicate.GetProperty("filename").GetString());
        Assert.True(duplicate.GetProperty("extracted").GetBoolean());
        Assert.Contains("KashFlow receipt 4242", duplicate.GetProperty("message").GetString());
        Assert.Contains("Not added to the inbox.", duplicate.GetProperty("message").GetString());

        var ids = (await session.CallAsync("list_inbox")).GetProperty("items").EnumerateArray()
            .Select(i => i.GetProperty("filename").GetString())
            .ToArray();
        Assert.DoesNotContain("posted.pdf", ids);

        var beforeRemove = await session.TableCountsAsync();
        Assert.Equal(1, beforeRemove.Processed);
        await session.CallAsync("remove_inbox_item", new Dictionary<string, object?> { ["id"] = failedId });
        Assert.Equal(beforeRemove, await session.TableCountsAsync());
        await using (var db = session.Factory.CreateDb())
        {
            var posted = await db.ProcessedInvoices.SingleAsync();
            Assert.Equal(4242, posted.KashflowReceiptId);
        }
    }

    [Fact]
    public async Task Submit_StoresInstructions_AndLeavesThemOutOfExtraction()
    {
        await using var session = await McpSession.StartAsync();
        const string note = "Enter as -£118.30 in GBP, same supplier and nominal as the original Cursor Pro receipt.";
        var pdf = Pdf("credit");

        var submitted = await session.CallAsync("submit_purchase_invoice", new Dictionary<string, object?>
        {
            ["filename"] = "cursor-pro-credit.pdf",
            ["pdf_base64"] = Convert.ToBase64String(pdf),
            ["instructions"] = "  " + note + "  "
        });
        var inboxId = submitted.GetProperty("inbox_id").GetString();
        Assert.False(string.IsNullOrEmpty(inboxId));

        var listed = await session.CallAsync("list_inbox");
        var item = listed.GetProperty("items").EnumerateArray().Single();
        Assert.Equal(note, item.GetProperty("instructions").GetString());

        var httpInbox = await session.Http.GetFromJsonAsync<JsonElement>("/api/receipts/inbox");
        var httpItem = httpInbox.EnumerateArray().Single();
        Assert.Equal(note, httpItem.GetProperty("instructions").GetString());
        var extracted = httpItem.GetProperty("extracted_data").GetRawText();
        Assert.DoesNotContain("118.30", extracted);
        Assert.DoesNotContain("instructions", extracted);

        await using (var db = session.Factory.CreateDb())
        {
            var row = await db.InboxItems.SingleAsync();
            Assert.Equal(note, row.Instructions);
            Assert.DoesNotContain(note, row.ExtractedData);
        }

        var callsAfterSubmit = session.Factory.Ai.Calls;
        var kept = await session.CallAsync("submit_purchase_invoice", new Dictionary<string, object?>
        {
            ["filename"] = "cursor-pro-credit.pdf",
            ["pdf_base64"] = Convert.ToBase64String(pdf)
        });
        Assert.Equal(inboxId, kept.GetProperty("inbox_id").GetString());
        Assert.Equal(callsAfterSubmit, session.Factory.Ai.Calls);
        var stillThere = (await session.CallAsync("list_inbox")).GetProperty("items")[0];
        Assert.Equal(note, stillThere.GetProperty("instructions").GetString());

        var replaced = await session.CallAsync("submit_purchase_invoice", new Dictionary<string, object?>
        {
            ["filename"] = "cursor-pro-credit.pdf",
            ["pdf_base64"] = Convert.ToBase64String(pdf),
            ["instructions"] = "Use the supplier already on the original receipt."
        });
        Assert.Equal(inboxId, replaced.GetProperty("inbox_id").GetString());
        Assert.Equal(
            "Use the supplier already on the original receipt.",
            (await session.CallAsync("list_inbox")).GetProperty("items")[0].GetProperty("instructions").GetString());

        await session.CallAsync("submit_purchase_invoice", new Dictionary<string, object?>
        {
            ["filename"] = "cursor-pro-credit.pdf",
            ["pdf_base64"] = Convert.ToBase64String(pdf),
            ["instructions"] = "   "
        });
        Assert.Equal(
            JsonValueKind.Null,
            (await session.CallAsync("list_inbox")).GetProperty("items")[0].GetProperty("instructions").ValueKind);

        var analyzed = await session.Http.PostAsJsonAsync("/api/receipts/analyze", new
        {
            filename = "from-http-note.pdf",
            data = Convert.ToBase64String(Pdf("http-note")),
            mimeType = "application/pdf",
            instructions = "Hold this until the supplier exists."
        });
        Assert.True(analyzed.IsSuccessStatusCode, await analyzed.Content.ReadAsStringAsync());
        var analyzedBody = await analyzed.Content.ReadFromJsonAsync<JsonElement>();
        Assert.False(analyzedBody.TryGetProperty("instructions", out _));
        var analyzedId = analyzedBody.GetProperty("id").GetString();
        var analyzedRow = (await session.CallAsync("list_inbox")).GetProperty("items").EnumerateArray()
            .Single(row => row.GetProperty("id").GetString() == analyzedId);
        Assert.Equal("Hold this until the supplier exists.", analyzedRow.GetProperty("instructions").GetString());

        var removed = await session.CallAsync("remove_inbox", new Dictionary<string, object?>
        {
            ["id"] = inboxId
        });
        Assert.Equal("removed", removed.GetProperty("status").GetString());
        Assert.Equal(inboxId, removed.GetProperty("id").GetString());
    }

    [Fact]
    public async Task Startup_AddsInstructionsColumnWithoutDroppingRows()
    {
        var dbPath = Path.Combine(Path.GetTempPath(), $"ssreceipts-migrate-{Guid.NewGuid():N}.db");
        await using (var conn = new SqliteConnection($"Data Source={dbPath}"))
        {
            await conn.OpenAsync();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                CREATE TABLE inbox_items (
                    id TEXT NOT NULL CONSTRAINT PK_inbox_items PRIMARY KEY,
                    filename TEXT,
                    data TEXT,
                    mime_type TEXT,
                    file_hash TEXT,
                    extracted_data TEXT,
                    extracted_model TEXT,
                    date_added TEXT NOT NULL
                );
                INSERT INTO inbox_items (id, filename, date_added) VALUES ('keep-me', 'old.pdf', '2026-01-01 00:00:00');
                CREATE TABLE processed_invoices (
                    file_hash TEXT NOT NULL CONSTRAINT PK_processed_invoices PRIMARY KEY,
                    filename TEXT,
                    kashflow_receipt_id INTEGER NOT NULL,
                    extracted_data TEXT,
                    extracted_model TEXT,
                    google_drive_file_id TEXT,
                    invoice_date TEXT,
                    supplier_name TEXT,
                    processed_at TEXT NOT NULL
                );
                """;
            await cmd.ExecuteNonQueryAsync();
        }

        try
        {
            await using var factory = new ApiFactory(dbPath);
            using var client = factory.CreateClient();
            var response = await client.GetAsync("/api/receipts/inbox");
            var body = await response.Content.ReadAsStringAsync();
            Assert.True(response.IsSuccessStatusCode, body);
            using var doc = JsonDocument.Parse(body);
            var item = doc.RootElement.EnumerateArray().Single();
            Assert.Equal("keep-me", item.GetProperty("id").GetString());
            Assert.Equal("old.pdf", item.GetProperty("filename").GetString());
            Assert.Equal(JsonValueKind.Null, item.GetProperty("instructions").ValueKind);
        }
        finally
        {
            foreach (var suffix in new[] { "", "-wal", "-shm" })
            {
                var path = dbPath + suffix;
                if (File.Exists(path))
                {
                    try { File.Delete(path); } catch { }
                }
            }
        }
    }

    private static string Text(CallToolResult result)
        => string.Join("\n", result.Content.OfType<TextContentBlock>().Select(block => block.Text));

    private static byte[] Pdf(string marker)
        => Encoding.ASCII.GetBytes($"%PDF-1.4\n% {marker}\ntrailer<<>>\n%%EOF\n");

    private sealed class McpSession : IAsyncDisposable
    {
        public required ApiFactory Factory { get; init; }
        public required HttpClient Http { get; init; }
        public required McpClient Client { get; init; }

        public static async Task<McpSession> StartAsync()
        {
            var factory = new ApiFactory();
            var http = factory.CreateClient();
            var transport = new HttpClientTransport(new HttpClientTransportOptions
            {
                Endpoint = new Uri(http.BaseAddress!, "mcp"),
                TransportMode = HttpTransportMode.StreamableHttp,
                EnableStandaloneGetStream = false
            }, http, ownsHttpClient: false);
            var client = await McpClient.CreateAsync(transport);
            return new McpSession { Factory = factory, Http = http, Client = client };
        }

        public async Task<JsonElement> CallAsync(string name, Dictionary<string, object?>? args = null)
        {
            var result = await Client.CallToolAsync(name, args ?? new Dictionary<string, object?>());
            Assert.True(result.IsError is not true, Text(result));
            using var doc = JsonDocument.Parse(Text(result));
            var body = doc.RootElement.Clone();
            if (result.StructuredContent is JsonElement structured && structured.ValueKind == JsonValueKind.Object)
            {
                foreach (var property in body.EnumerateObject())
                {
                    Assert.True(structured.TryGetProperty(property.Name, out _), property.Name);
                }
            }
            return body;
        }

        public async Task<(int Processed, int Aliases, int Defaults)> TableCountsAsync()
        {
            await using var db = Factory.CreateDb();
            return (
                await db.ProcessedInvoices.CountAsync(),
                await db.SupplierAliases.CountAsync(),
                await db.SupplierDefaults.CountAsync());
        }

        public async Task SeedProcessedAsync(byte[] bytes, int receiptId)
        {
            await using var db = Factory.CreateDb();
            db.ProcessedInvoices.Add(new ProcessedInvoice
            {
                FileHash = Hash(bytes),
                Filename = "posted.pdf",
                KashflowReceiptId = receiptId,
                ExtractedData = "{\"supplier_name\":\"Posted Co\"}",
                ExtractedModel = "old-model",
                ProcessedAt = DateTime.UtcNow
            });
            await db.SaveChangesAsync();
        }

        public async ValueTask DisposeAsync()
        {
            await Client.DisposeAsync();
            Http.Dispose();
            await Factory.DisposeAsync();
        }

        private static string Hash(byte[] bytes)
        {
            var hash = SHA256.HashData(bytes);
            return Convert.ToHexString(hash).ToLowerInvariant();
        }
    }

    private sealed class ApiFactory : WebApplicationFactory<Program>
    {
        public StubAiState Ai { get; } = new();
        public ApiFactory()
            : this(Path.Combine(Path.GetTempPath(), $"ssreceipts-mcp-{Guid.NewGuid():N}.db"))
        {
        }

        public ApiFactory(string dbPath)
        {
            DbPath = dbPath;
        }

        public string DbPath { get; }

        public AppDbContext CreateDb()
        {
            var options = new DbContextOptionsBuilder<AppDbContext>()
                .UseSqlite($"Data Source={DbPath}")
                .Options;
            return new AppDbContext(options);
        }

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.UseSetting("Database:Path", DbPath);
            builder.UseSetting("KASHFLOW_USERNAME", "test-user");
            builder.UseSetting("KASHFLOW_PASSWORD", "test-password");
            builder.ConfigureTestServices(services =>
            {
                var watcher = services.Where(d => d.ImplementationType == typeof(PrintSpoolWatcher)).ToList();
                foreach (var descriptor in watcher) services.Remove(descriptor);

                services.RemoveAll<AiProcessor>();
                services.AddSingleton(Ai);
                services.AddScoped<AiProcessor>(sp => new StubAiProcessor(
                    sp.GetRequiredService<AppDbContext>(),
                    sp.GetRequiredService<StubAiState>()));
            });
        }

        protected override void Dispose(bool disposing)
        {
            base.Dispose(disposing);
            foreach (var suffix in new[] { "", "-wal", "-shm" })
            {
                var path = DbPath + suffix;
                if (File.Exists(path))
                {
                    try { File.Delete(path); } catch { }
                }
            }
        }
    }

    private sealed class StubAiState
    {
        public int Calls;
        public Exception? FailWith;
    }

    private sealed class StubAiProcessor : AiProcessor
    {
        private readonly StubAiState _state;

        public StubAiProcessor(AppDbContext db, StubAiState state) : base(db)
        {
            _state = state;
        }

        public override Task<dynamic> ExtractDataAsync(byte[] fileBytes, string filename, string mimeType, string promptInstructions, int? modelId = null)
        {
            Interlocked.Increment(ref _state.Calls);
            if (_state.FailWith != null) throw _state.FailWith;

            return Task.FromResult<dynamic>(new JObject
            {
                ["supplier_name"] = "Stub Supplier",
                ["net_total"] = 12.5m,
                ["description"] = "Test invoice",
                ["_stats"] = new JObject { ["model"] = "stub-model" },
                ["line_items"] = new JArray(new JObject
                {
                    ["description"] = "Test invoice",
                    ["unit_net"] = 12.5m,
                    ["vat_rate_id"] = 1,
                    ["nominal_code_id"] = 5000
                })
            });
        }
    }
}
