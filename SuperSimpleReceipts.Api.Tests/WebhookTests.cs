using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using SuperSimpleReceipts.Api.Models;
using SuperSimpleReceipts.Api.Services;
using Xunit;

namespace SuperSimpleReceipts.Api.Tests;

public class WebhookTests
{
    private static readonly DateTime Stamp = new(2026, 11, 26, 1, 3, 0, DateTimeKind.Utc);

    [Fact]
    public void AcceptedPayload_IncludesKnownFields_AndNullsTheRest()
    {
        var body = PurchaseInvoiceWebhookPayload.Accepted(
            "  3f1c0c2e-6b4a-4f0e-9c1a-8a0e5d2b7c41  ",
            "cursor-pro-credit.pdf",
            4821,
            null,
            "CURSOR",
            "Cursor",
            "2026-11-24",
            "INV-1042",
            98.58m,
            19.72m,
            118.30m,
            "GBP",
            "  Enter as -£118.30 in GBP, same supplier and nominal as the original Cursor Pro receipt.  ",
            Stamp);

        using var doc = JsonDocument.Parse(body);
        var root = doc.RootElement;
        Assert.Equal("purchase_invoice.accepted", root.GetProperty("event").GetString());
        Assert.Equal("3f1c0c2e-6b4a-4f0e-9c1a-8a0e5d2b7c41", root.GetProperty("inbox_id").GetString());
        Assert.Equal("cursor-pro-credit.pdf", root.GetProperty("filename").GetString());
        Assert.Equal(4821, root.GetProperty("kashflow_receipt_number").GetInt32());
        Assert.Equal(JsonValueKind.Null, root.GetProperty("kashflow_receipt_id").ValueKind);
        Assert.Equal("CURSOR", root.GetProperty("supplier_code").GetString());
        Assert.Equal("Cursor", root.GetProperty("supplier_name").GetString());
        Assert.Equal("2026-11-24", root.GetProperty("invoice_date").GetString());
        Assert.Equal("INV-1042", root.GetProperty("invoice_reference").GetString());
        Assert.Equal(98.58m, root.GetProperty("net").GetDecimal());
        Assert.Equal(19.72m, root.GetProperty("vat").GetDecimal());
        Assert.Equal(118.30m, root.GetProperty("gross").GetDecimal());
        Assert.Equal("GBP", root.GetProperty("currency").GetString());
        Assert.Equal(
            "Enter as -£118.30 in GBP, same supplier and nominal as the original Cursor Pro receipt.",
            root.GetProperty("instructions").GetString());
        Assert.Equal("2026-11-26T01:03:00.000Z", root.GetProperty("accepted_at").GetString());
        Assert.False(root.TryGetProperty("removed_at", out _));
        Assert.Contains("£", Encoding.UTF8.GetString(body));
    }

    [Fact]
    public void AcceptedPayload_LeavesUnknownFieldsNull()
    {
        var body = PurchaseInvoiceWebhookPayload.Accepted(
            " ",
            null,
            null,
            null,
            null,
            null,
            null,
            " ",
            null,
            null,
            null,
            null,
            null,
            Stamp);
        using var doc = JsonDocument.Parse(body);
        var root = doc.RootElement;
        Assert.Equal("purchase_invoice.accepted", root.GetProperty("event").GetString());
        foreach (var name in new[]
        {
            "inbox_id", "filename", "kashflow_receipt_number", "kashflow_receipt_id",
            "supplier_code", "supplier_name", "invoice_date", "invoice_reference",
            "net", "vat", "gross", "currency", "instructions"
        })
        {
            Assert.Equal(JsonValueKind.Null, root.GetProperty(name).ValueKind);
        }
        Assert.Equal("2026-11-26T01:03:00.000Z", root.GetProperty("accepted_at").GetString());
    }

    [Fact]
    public void RemovedPayload_UsesInboxRow_AndExtractionWhenPresent()
    {
        var removedAt = Stamp.AddMinutes(4);
        var body = PurchaseInvoiceWebhookPayload.Removed(new InboxItem
        {
            Id = "inbox-9",
            Filename = "acme.pdf",
            Instructions = "Hold until the supplier exists.",
            ExtractedData = """
                {"supplier_name":"Acme Ltd","reference":"R-9","currency_code":"GBP","date":"2026-11-01","net_total":10,"vat_total":2,"total":12}
                """,
            DateAdded = Stamp
        }, removedAt);

        using var doc = JsonDocument.Parse(body);
        var root = doc.RootElement;
        Assert.Equal("purchase_invoice.removed", root.GetProperty("event").GetString());
        Assert.Equal("inbox-9", root.GetProperty("inbox_id").GetString());
        Assert.Equal("acme.pdf", root.GetProperty("filename").GetString());
        Assert.Equal("Hold until the supplier exists.", root.GetProperty("instructions").GetString());
        Assert.Equal("Acme Ltd", root.GetProperty("supplier_name").GetString());
        Assert.Equal("R-9", root.GetProperty("invoice_reference").GetString());
        Assert.Equal("GBP", root.GetProperty("currency").GetString());
        Assert.Equal("2026-11-01", root.GetProperty("invoice_date").GetString());
        Assert.Equal(10m, root.GetProperty("net").GetDecimal());
        Assert.Equal(2m, root.GetProperty("vat").GetDecimal());
        Assert.Equal(12m, root.GetProperty("gross").GetDecimal());
        Assert.Equal(JsonValueKind.Null, root.GetProperty("kashflow_receipt_number").ValueKind);
        Assert.Equal(JsonValueKind.Null, root.GetProperty("supplier_code").ValueKind);
        Assert.Equal(JsonValueKind.Null, root.GetProperty("accepted_at").ValueKind);
        Assert.Equal("2026-11-26T01:07:00.000Z", root.GetProperty("removed_at").GetString());
    }

    [Fact]
    public void Signature_IsHmacSha256OfTheRawBody()
    {
        var body = Encoding.UTF8.GetBytes("{\"event\":\"purchase_invoice.accepted\",\"instructions\":\"£\"}");
        const string secret = "topsecret";

        using var hmac = new HMACSHA256(Encoding.UTF8.GetBytes(secret));
        var expected = "sha256=" + Convert.ToHexString(hmac.ComputeHash(body)).ToLowerInvariant();

        Assert.Equal(expected, WebhookSignature.Sign(body, secret));
        Assert.StartsWith("sha256=", WebhookSignature.Sign(body, secret));
        Assert.NotEqual(WebhookSignature.Sign(body, secret), WebhookSignature.Sign(body, "other"));
        var tweaked = body.ToArray();
        tweaked[^1] ^= 0x01;
        Assert.NotEqual(WebhookSignature.Sign(body, secret), WebhookSignature.Sign(tweaked, secret));
    }

    [Fact]
    public async Task Request_SetsJsonBearerAndSignatureOverTheSameBytes()
    {
        var body = PurchaseInvoiceWebhookPayload.Test(Stamp);
        using var request = WebhookRequest.Create("https://bot.example/hook", body, "s3cret");
        var sent = await request.Content!.ReadAsByteArrayAsync();

        Assert.Equal(body, sent);
        Assert.Equal("application/json", request.Content.Headers.ContentType!.MediaType);
        Assert.Null(request.Content.Headers.ContentType!.CharSet);
        Assert.Equal("Bearer s3cret", request.Headers.GetValues("Authorization").Single());
        Assert.Equal(WebhookSignature.Sign(body, "s3cret"), request.Headers.GetValues("X-Hub-Signature-256").Single());
    }

    [Fact]
    public async Task Transport_PostsTheSignedBody()
    {
        var handler = new CaptureHandler();
        var transport = new WebhookHttpTransport(new SingleClientFactory(handler));
        var body = PurchaseInvoiceWebhookPayload.Test(Stamp);

        var status = await transport.PostAsync("https://bot.example/hook", body, "s3cret", CancellationToken.None);

        Assert.Equal(204, status);
        Assert.Equal(HttpMethod.Post, handler.Request!.Method);
        Assert.Equal("https://bot.example/hook", handler.Request.RequestUri!.ToString());
        Assert.Equal(body, handler.Body);
        Assert.Equal("application/json", handler.Request.Content!.Headers.ContentType!.MediaType);
        Assert.Equal("Bearer s3cret", handler.Request.Headers.GetValues("Authorization").Single());
        Assert.Equal(
            WebhookSignature.Sign(handler.Body!, "s3cret"),
            handler.Request.Headers.GetValues("X-Hub-Signature-256").Single());
    }

    [Fact]
    public async Task Delivery_RetriesThenSucceeds_WithoutLoggingTheSecret()
    {
        const string secret = "do-not-log-this-secret";
        var transport = new ScriptedTransport { FailuresRemaining = 2, StatusCode = 204 };
        var logger = new CollectingLogger();
        var delivery = new WebhookDelivery(transport, logger, [TimeSpan.Zero, TimeSpan.Zero]);
        var body = PurchaseInvoiceWebhookPayload.Accepted(
            "inbox-1", "a.pdf", 15, null, "ACME", "Acme", "2026-11-01", "R1",
            10m, 2m, 12m, "GBP", "note", Stamp);
        var settings = new WebhookSettings
        {
            Url = "https://bot.example/hook",
            Secret = secret,
            Source = WebhookSettings.StoredSource
        };

        await delivery.DeliverAsync(body, _ => Task.FromResult(settings), CancellationToken.None);

        Assert.Equal(3, transport.Calls.Count);
        Assert.All(transport.Calls, call =>
        {
            Assert.Equal(settings.Url, call.Url);
            Assert.Equal(secret, call.Secret);
            Assert.Equal(body, call.Body);
        });
        var logged = string.Join("\n", logger.Lines);
        Assert.DoesNotContain(secret, logged);
        Assert.DoesNotContain("Authorization", logged);
        Assert.Contains("purchase_invoice.accepted", logged);
        Assert.Contains("HTTP 204", logged);
        Assert.DoesNotContain(secret, settings.ToString());
    }

    [Fact]
    public async Task Delivery_SkipsWhenUrlIsEmpty_AndDoesNotThrowAfterFailures()
    {
        var transport = new ScriptedTransport();
        var logger = new CollectingLogger();
        var delivery = new WebhookDelivery(transport, logger, [TimeSpan.Zero, TimeSpan.Zero]);
        var body = PurchaseInvoiceWebhookPayload.Test(Stamp);

        await delivery.DeliverAsync(
            body,
            _ => Task.FromResult(new WebhookSettings { Source = WebhookSettings.NoneSource }),
            CancellationToken.None);
        Assert.Empty(transport.Calls);

        transport.StatusCode = 503;
        await delivery.DeliverAsync(
            body,
            _ => Task.FromResult(new WebhookSettings
            {
                Url = "https://bot.example/hook",
                Secret = "another-secret",
                Source = WebhookSettings.AppSettingsSource
            }),
            CancellationToken.None);

        Assert.Equal(3, transport.Calls.Count);
        Assert.Contains("not delivered", string.Join("\n", logger.Lines));
        Assert.DoesNotContain("another-secret", string.Join("\n", logger.Lines));
    }

    [Fact]
    public async Task StoredUrl_OverridesAppSettings_UntilCleared()
    {
        var path = NewDbPath();
        try
        {
            var configuration = new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["Webhook:Url"] = "https://settings.example/hook",
                    ["Webhook:Secret"] = "settings-secret"
                })
                .Build();
            var services = new ServiceCollection();
            services.AddDbContext<AppDbContext>(options => options.UseSqlite($"Data Source={path}"));
            await using var provider = services.BuildServiceProvider();
            await using (var scope = provider.CreateAsyncScope())
            {
                await scope.ServiceProvider.GetRequiredService<AppDbContext>().Database.EnsureCreatedAsync();
            }

            var store = new WebhookSettingsStore(provider.GetRequiredService<IServiceScopeFactory>(), configuration);
            var fromSettings = await store.GetEffectiveAsync();
            Assert.Equal("https://settings.example/hook", fromSettings.Url);
            Assert.True(fromSettings.SecretSet);
            Assert.Equal("settings-secret", fromSettings.Secret);
            Assert.Equal(WebhookSettings.AppSettingsSource, fromSettings.Source);

            await store.SetAsync("  https://stored.example/hook  ", "");
            var stored = await store.GetEffectiveAsync();
            Assert.Equal("https://stored.example/hook", stored.Url);
            Assert.False(stored.SecretSet);
            Assert.Null(stored.Secret);
            Assert.Equal(WebhookSettings.StoredSource, stored.Source);

            var restarted = new WebhookSettingsStore(provider.GetRequiredService<IServiceScopeFactory>(), configuration);
            var stillStored = await restarted.GetEffectiveAsync();
            Assert.Equal("https://stored.example/hook", stillStored.Url);
            Assert.False(stillStored.SecretSet);

            await store.ClearAsync();
            var restored = await store.GetEffectiveAsync();
            Assert.Equal("https://settings.example/hook", restored.Url);
            Assert.Equal("settings-secret", restored.Secret);
            Assert.Equal(WebhookSettings.AppSettingsSource, restored.Source);

            await Assert.ThrowsAsync<ArgumentException>(() => store.SetAsync("notaurl", "x"));
            Assert.Equal("https://settings.example/hook", (await store.GetEffectiveAsync()).Url);
        }
        finally
        {
            DeleteDb(path);
        }
    }

    [Fact]
    public async Task Mcp_ConfiguresWebhook_WithoutReturningTheSecret_AndRemoveNotifies()
    {
        const string storedSecret = "mcp-secret-should-not-leak";
        const string settingsSecret = "settings-secret-should-not-leak";
        await using var session = await WebhookSession.StartAsync(
            "https://settings.example/hook",
            settingsSecret);

        var initial = await session.CallTextAsync("get_webhook");
        Assert.DoesNotContain(settingsSecret, initial);
        using (var initialDoc = JsonDocument.Parse(initial))
        {
            Assert.Equal("https://settings.example/hook", initialDoc.RootElement.GetProperty("url").GetString());
            Assert.True(initialDoc.RootElement.GetProperty("secret_set").GetBoolean());
            Assert.Equal("appsettings", initialDoc.RootElement.GetProperty("source").GetString());
            Assert.False(initialDoc.RootElement.TryGetProperty("secret", out _));
        }

        var saved = await session.CallTextAsync("set_webhook", new Dictionary<string, object?>
        {
            ["url"] = "https://bot.example/hooks/receipts",
            ["secret"] = storedSecret
        });
        Assert.DoesNotContain(storedSecret, saved);
        Assert.DoesNotContain(settingsSecret, saved);
        using (var savedDoc = JsonDocument.Parse(saved))
        {
            Assert.Equal("https://bot.example/hooks/receipts", savedDoc.RootElement.GetProperty("url").GetString());
            Assert.True(savedDoc.RootElement.GetProperty("secret_set").GetBoolean());
            Assert.Equal("stored", savedDoc.RootElement.GetProperty("source").GetString());
        }

        var tested = await session.CallTextAsync("test_webhook");
        Assert.DoesNotContain(storedSecret, tested);
        using (var testedDoc = JsonDocument.Parse(tested))
        {
            Assert.Equal("webhook.test", testedDoc.RootElement.GetProperty("event").GetString());
            Assert.Equal(202, testedDoc.RootElement.GetProperty("http_status").GetInt32());
        }
        var testCall = session.Transport.Snapshot().Single();
        Assert.Equal("https://bot.example/hooks/receipts", testCall.Url);
        Assert.Equal(storedSecret, testCall.Secret);
        AssertSigned(testCall, "webhook.test");

        await using (var db = session.Factory.CreateDb())
        {
            db.InboxItems.Add(new InboxItem
            {
                Id = "inbox-9",
                Filename = "acme.pdf",
                Instructions = "Hold until the supplier exists.",
                DateAdded = DateTime.UtcNow
            });
            await db.SaveChangesAsync();
        }

        var removed = await session.CallTextAsync("remove_inbox_item", new Dictionary<string, object?>
        {
            ["id"] = "inbox-9"
        });
        Assert.DoesNotContain(storedSecret, removed);
        var removedCall = await session.Transport.WaitForCountAsync(2, TimeSpan.FromSeconds(5));
        Assert.Equal(storedSecret, removedCall.Secret);
        AssertSigned(removedCall, "purchase_invoice.removed");
        using (var removedDoc = JsonDocument.Parse(removedCall.Body))
        {
            Assert.Equal("inbox-9", removedDoc.RootElement.GetProperty("inbox_id").GetString());
            Assert.Equal("acme.pdf", removedDoc.RootElement.GetProperty("filename").GetString());
            Assert.Equal("Hold until the supplier exists.", removedDoc.RootElement.GetProperty("instructions").GetString());
        }

        var cleared = await session.CallTextAsync("clear_webhook");
        Assert.DoesNotContain(storedSecret, cleared);
        Assert.DoesNotContain(settingsSecret, cleared);
        using (var clearedDoc = JsonDocument.Parse(cleared))
        {
            Assert.Equal("https://settings.example/hook", clearedDoc.RootElement.GetProperty("url").GetString());
            Assert.True(clearedDoc.RootElement.GetProperty("secret_set").GetBoolean());
            Assert.Equal("appsettings", clearedDoc.RootElement.GetProperty("source").GetString());
        }

        await session.CallTextAsync("test_webhook");
        var afterClear = session.Transport.Snapshot().Last();
        Assert.Equal("https://settings.example/hook", afterClear.Url);
        Assert.Equal(settingsSecret, afterClear.Secret);
        AssertSigned(afterClear, "webhook.test");

        var bad = await session.Client.CallToolAsync("set_webhook", new Dictionary<string, object?>
        {
            ["url"] = "file:///tmp/hook",
            ["secret"] = storedSecret
        });
        Assert.True(bad.IsError);
        var badText = Text(bad);
        Assert.Contains("absolute http or https URL", badText);
        Assert.DoesNotContain(storedSecret, badText);
        Assert.DoesNotContain("file://", badText);
        var stillSettings = await session.CallTextAsync("get_webhook");
        using var stillDoc = JsonDocument.Parse(stillSettings);
        Assert.Equal("https://settings.example/hook", stillDoc.RootElement.GetProperty("url").GetString());
    }

    [Fact]
    public async Task Mcp_SavedWebhook_SurvivesARestart()
    {
        var path = NewDbPath();
        var factory = new WebhookApiFactory(path) { DeleteDatabase = false };
        try
        {
            await using (var first = await WebhookSession.StartAsync(factory))
            {
                await first.CallTextAsync("set_webhook", new Dictionary<string, object?>
                {
                    ["url"] = "https://restart.example/hook",
                    ["secret"] = "restart-secret"
                });
            }

            await using var second = await WebhookSession.StartAsync(new WebhookApiFactory(path));
            var text = await second.CallTextAsync("get_webhook");
            Assert.DoesNotContain("restart-secret", text);
            using var doc = JsonDocument.Parse(text);
            Assert.Equal("https://restart.example/hook", doc.RootElement.GetProperty("url").GetString());
            Assert.True(doc.RootElement.GetProperty("secret_set").GetBoolean());
            Assert.Equal("stored", doc.RootElement.GetProperty("source").GetString());
        }
        finally
        {
            DeleteDb(path);
        }
    }

    [Fact]
    public async Task Startup_CreatesAppConfig_WhenTheTableIsMissing()
    {
        var path = NewDbPath();
        var options = new DbContextOptionsBuilder<AppDbContext>().UseSqlite($"Data Source={path}").Options;
        await using (var db = new AppDbContext(options))
        {
            await db.Database.EnsureCreatedAsync();
            await db.Database.ExecuteSqlRawAsync("DROP TABLE app_config;");
        }

        try
        {
            await using var factory = new WebhookApiFactory(path);
            using var _ = factory.CreateClient();
            var store = factory.Services.GetRequiredService<WebhookSettingsStore>();
            await store.SetAsync("https://migrated.example/hook", "migrated-secret");
            var effective = await store.GetEffectiveAsync();
            Assert.Equal("https://migrated.example/hook", effective.Url);
            Assert.Equal("migrated-secret", effective.Secret);
            Assert.DoesNotContain("migrated-secret", effective.ToString());
        }
        finally
        {
            DeleteDb(path);
        }
    }

    [Fact]
    public async Task TestWebhook_ErrorsWhenUrlIsEmpty()
    {
        await using var session = await WebhookSession.StartAsync();
        var listed = await session.CallTextAsync("get_webhook");
        using (var doc = JsonDocument.Parse(listed))
        {
            Assert.Equal(JsonValueKind.Null, doc.RootElement.GetProperty("url").ValueKind);
            Assert.False(doc.RootElement.GetProperty("secret_set").GetBoolean());
            Assert.Equal("none", doc.RootElement.GetProperty("source").GetString());
        }

        var missing = await session.Client.CallToolAsync("test_webhook", new Dictionary<string, object?>());
        Assert.True(missing.IsError);
        Assert.Contains("Webhook URL is not configured.", Text(missing));
        Assert.Empty(session.Transport.Snapshot());
    }

    private static void AssertSigned(CapturedCall call, string eventName)
    {
        using var request = WebhookRequest.Create(call.Url, call.Body, call.Secret);
        Assert.Equal("Bearer " + call.Secret, request.Headers.GetValues("Authorization").Single());
        Assert.Equal(WebhookSignature.Sign(call.Body, call.Secret), request.Headers.GetValues("X-Hub-Signature-256").Single());
        using var doc = JsonDocument.Parse(call.Body);
        Assert.Equal(eventName, doc.RootElement.GetProperty("event").GetString());
        Assert.Equal("application/json", request.Content!.Headers.ContentType!.MediaType);
    }

    private static string Text(CallToolResult result)
        => string.Join("\n", result.Content.OfType<TextContentBlock>().Select(block => block.Text));

    private static string NewDbPath()
        => Path.Combine(Path.GetTempPath(), $"ssreceipts-webhook-{Guid.NewGuid():N}.db");

    private static void DeleteDb(string path)
    {
        foreach (var suffix in new[] { "", "-wal", "-shm" })
        {
            var candidate = path + suffix;
            if (File.Exists(candidate))
            {
                try { File.Delete(candidate); } catch { }
            }
        }
    }

    private sealed class WebhookSession : IAsyncDisposable
    {
        public required WebhookApiFactory Factory { get; init; }
        public required HttpClient Http { get; init; }
        public required McpClient Client { get; init; }
        public RecordingWebhookTransport Transport => Factory.Transport;

        public static async Task<WebhookSession> StartAsync(string? url = null, string? secret = null)
        {
            var factory = new WebhookApiFactory(NewDbPath())
            {
                WebhookUrl = url,
                WebhookSecret = secret
            };
            return await StartAsync(factory);
        }

        public static async Task<WebhookSession> StartAsync(WebhookApiFactory factory)
        {
            var http = factory.CreateClient();
            var transport = new HttpClientTransport(new HttpClientTransportOptions
            {
                Endpoint = new Uri(http.BaseAddress!, "mcp"),
                TransportMode = HttpTransportMode.StreamableHttp,
                EnableStandaloneGetStream = false
            }, http, ownsHttpClient: false);
            var client = await McpClient.CreateAsync(transport);
            return new WebhookSession { Factory = factory, Http = http, Client = client };
        }

        public async Task<string> CallTextAsync(string name, Dictionary<string, object?>? args = null)
        {
            var result = await Client.CallToolAsync(name, args ?? new Dictionary<string, object?>());
            var text = Text(result);
            Assert.True(result.IsError is not true, text);
            return text;
        }

        public async ValueTask DisposeAsync()
        {
            await Client.DisposeAsync();
            Http.Dispose();
            await Factory.DisposeAsync();
        }
    }

    private sealed class WebhookApiFactory : WebApplicationFactory<Program>
    {
        public WebhookApiFactory(string dbPath)
        {
            DbPath = dbPath;
            Transport = new RecordingWebhookTransport();
        }

        public string DbPath { get; }
        public RecordingWebhookTransport Transport { get; }
        public string? WebhookUrl { get; init; }
        public string? WebhookSecret { get; init; }
        public bool DeleteDatabase { get; set; } = true;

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
            if (WebhookUrl != null) builder.UseSetting("Webhook:Url", WebhookUrl);
            if (WebhookSecret != null) builder.UseSetting("Webhook:Secret", WebhookSecret);
            builder.ConfigureTestServices(services =>
            {
                foreach (var descriptor in services.Where(d => d.ImplementationType == typeof(PrintSpoolWatcher)).ToList())
                    services.Remove(descriptor);

                services.RemoveAll<IWebhookTransport>();
                services.AddSingleton(Transport);
                services.AddSingleton<IWebhookTransport>(sp => sp.GetRequiredService<RecordingWebhookTransport>());
            });
        }

        protected override void Dispose(bool disposing)
        {
            base.Dispose(disposing);
            if (DeleteDatabase) DeleteDb(DbPath);
        }
    }

    private sealed class RecordingWebhookTransport : IWebhookTransport
    {
        private readonly object _gate = new();
        private readonly List<CapturedCall> _calls = new();
        private readonly List<TaskCompletionSource<int>> _counts = new();

        public int StatusCode { get; set; } = 202;

        public List<CapturedCall> Snapshot()
        {
            lock (_gate) return _calls.ToList();
        }

        public async Task<CapturedCall> WaitForCountAsync(int count, TimeSpan timeout)
        {
            Task wait;
            lock (_gate)
            {
                if (_calls.Count >= count) return _calls[count - 1];
                var source = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
                _counts.Add(source);
                wait = source.Task;
            }

            var completed = await Task.WhenAny(wait, Task.Delay(timeout));
            if (completed != wait) throw new TimeoutException($"Webhook call {count} did not arrive.");
            lock (_gate) return _calls[count - 1];
        }

        public Task<int> PostAsync(string url, byte[] body, string? secret, CancellationToken cancellationToken)
        {
            var call = new CapturedCall(url, body.ToArray(), secret);
            lock (_gate)
            {
                _calls.Add(call);
                if (_counts.Count > 0)
                {
                    foreach (var source in _counts) source.TrySetResult(_calls.Count);
                    _counts.Clear();
                }
            }
            return Task.FromResult(StatusCode);
        }
    }

    private sealed record CapturedCall(string Url, byte[] Body, string? Secret);

    private sealed class ScriptedTransport : IWebhookTransport
    {
        public int FailuresRemaining { get; set; }
        public int StatusCode { get; set; } = 204;
        public List<(string Url, byte[] Body, string? Secret)> Calls { get; } = new();

        public Task<int> PostAsync(string url, byte[] body, string? secret, CancellationToken cancellationToken)
        {
            Calls.Add((url, body.ToArray(), secret));
            if (FailuresRemaining > 0)
            {
                FailuresRemaining--;
                throw new HttpRequestException("connection refused");
            }
            return Task.FromResult(StatusCode);
        }
    }

    private sealed class CollectingLogger : ILogger
    {
        public List<string> Lines { get; } = new();

        public IDisposable BeginScope<TState>(TState state) where TState : notnull => NullScope.Instance;
        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            Lines.Add(formatter(state, exception));
            if (exception != null) Lines.Add(exception.ToString());
        }

        private sealed class NullScope : IDisposable
        {
            public static readonly NullScope Instance = new();
            public void Dispose() { }
        }
    }

    private sealed class SingleClientFactory : IHttpClientFactory
    {
        private readonly HttpClient _client;
        public SingleClientFactory(HttpMessageHandler handler) => _client = new HttpClient(handler);
        public HttpClient CreateClient(string name) => _client;
    }

    private sealed class CaptureHandler : HttpMessageHandler
    {
        public HttpRequestMessage? Request { get; private set; }
        public byte[]? Body { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Request = request;
            Body = request.Content == null
                ? null
                : await request.Content.ReadAsByteArrayAsync(cancellationToken);
            return new HttpResponseMessage(HttpStatusCode.NoContent);
        }
    }
}
