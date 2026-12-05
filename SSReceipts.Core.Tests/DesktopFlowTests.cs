using SSReceipts.Core.Agent;
using SSReceipts.Core.Auth;
using SSReceipts.Core.Data;
using SSReceipts.Core.Receipts;
using SSReceipts.Core.Reconciliation;
using SSReceipts.Core.Rules;
using SSReceipts.Desktop.Bridge;
using Xunit;

namespace SSReceipts.Core.Tests;

public class RuleStoreTests
{
    [Fact]
    public async Task Overlay_Wins_Disable_Hides_And_Reset_Restores()
    {
        var database = await NewDatabase();
        var store = new RuleStore(database);
        var effective = await store.GetEffectiveAsync("local", includeDisabled: false);
        Assert.Contains(effective, rule => rule.RuleKey == "payment.date.use_statement_settled_date" && rule.Layer == "default");
        Assert.Equal(57, effective.Count);

        await store.SaveCustomerRuleAsync(new CustomerRuleDraft(
            "local",
            "payment.date.use_statement_settled_date",
            "dates",
            """{"overlay_mode":"extend","parameters":{"timezone":"Europe/London"}}""",
            false,
            "user",
            null,
            "extend"));
        effective = await store.GetEffectiveAsync("local", includeDisabled: false);
        var dated = Assert.Single(effective, rule => rule.RuleKey == "payment.date.use_statement_settled_date");
        Assert.Equal("customer", dated.Layer);
        Assert.Contains("Europe/London", dated.DefinitionJson);
        Assert.Contains("settlement_time", dated.DefinitionJson);

        await store.SaveCustomerRuleAsync(new CustomerRuleDraft("local", "vat.only_jurisdiction_vat_is_reclaimable", "vat", null, true, "agent", "Turn off"));
        effective = await store.GetEffectiveAsync("local", includeDisabled: false);
        Assert.DoesNotContain(effective, rule => rule.RuleKey == "vat.only_jurisdiction_vat_is_reclaimable");
        var catalog = await store.GetEffectiveAsync("local", includeDisabled: true);
        Assert.Contains(catalog, rule => rule.RuleKey == "vat.only_jurisdiction_vat_is_reclaimable" && !rule.Enabled);

        await store.ResetToDefaultAsync("local", "vat.only_jurisdiction_vat_is_reclaimable");
        effective = await store.GetEffectiveAsync("local", includeDisabled: false);
        Assert.Contains(effective, rule => rule.RuleKey == "vat.only_jurisdiction_vat_is_reclaimable" && rule.Layer == "default");
    }

    [Fact]
    public async Task Seeder_Upgrades_Defaults_And_Keeps_Customer_Rows()
    {
        var database = await NewDatabase();
        await using var db = database.CreateContext();
        await DefaultRuleSeeder.ApplyJsonAsync(db, """
            [{"ruleKey":"payment.date.use_statement_settled_date","category":"dates","version":2,"definition":{"module":"PaymentDateResolver","description":"upgraded","parameters":{"timezone_source":"customer_settings.timezone"}}}]
            """);
        var store = new RuleStore(database);
        await store.SaveCustomerRuleAsync(new CustomerRuleDraft("acme", "vat.only_jurisdiction_vat_is_reclaimable", "vat", """{"overlay_mode":"extend","parameters":{"standard_rate":0.2}}""", false, "user", null, "extend"));
        await database.MigrateAndSeedAsync();
        var defaults = await store.GetEffectiveAsync("acme", includeDisabled: false);
        var upgraded = defaults.Single(rule => rule.RuleKey == "payment.date.use_statement_settled_date");
        Assert.Equal(2, upgraded.DefaultVersion);
        Assert.Contains(defaults, rule => rule.RuleKey == "vat.only_jurisdiction_vat_is_reclaimable" && rule.Layer == "customer");
        Assert.Equal(57, defaults.Count);
    }

    [Fact]
    public async Task Database_File_Is_The_Path_We_Pass()
    {
        var path = Path.Combine(Path.GetTempPath(), "ssreceipts-tests", Guid.NewGuid().ToString("n"), "ssreceipts.db");
        var database = new SsReceiptsDatabase(path);
        await database.MigrateAndSeedAsync();
        Assert.True(File.Exists(path));
        Assert.DoesNotContain("SSReceipts.dll", path, StringComparison.OrdinalIgnoreCase);
    }

    private static async Task<SsReceiptsDatabase> NewDatabase()
    {
        var path = Path.Combine(Path.GetTempPath(), "ssreceipts-tests", Guid.NewGuid().ToString("n"), "ssreceipts.db");
        var database = new SsReceiptsDatabase(path);
        await database.MigrateAndSeedAsync();
        return database;
    }
}

public class ReceiptAndStubTests
{
    [Fact]
    public void Normalizer_Strips_The_Same_Suffixes_As_The_Api()
    {
        Assert.Equal("acme", SupplierNameNormalizer.Normalize("Acme Ltd"));
        Assert.Equal("north wind", SupplierNameNormalizer.Normalize("North Wind Limited"));
    }

    [Fact]
    public void Totals_Agree_Within_A_Penny()
    {
        Assert.True(ReceiptTotals.TotalsAgree(98.58m, 19.72m, 118.30m));
        Assert.False(ReceiptTotals.TotalsAgree(20m, 0m, 22m));
    }

    [Fact]
    public async Task Stub_Does_Not_Delete_Until_Approved()
    {
        var gateway = new SampleReceiptGateway();
        var database = await NewDatabase();
        var store = new RuleStore(database);
        var host = new AgentToolHost(gateway, store, () => "local");
        var broker = new ApprovalBroker();
        var client = new StubAgentClient(host, broker, TimeSpan.Zero);
        string? callId = null;
        broker.Raised += approval => callId = approval.CallId;
        var sending = Task.Run(async () =>
        {
            var events = new List<AgentEvent>();
            await foreach (var evt in client.SendAsync("delete sample-stationery"))
                events.Add(evt);
            return events;
        });
        var until = DateTime.UtcNow.AddSeconds(5);
        while (callId is null && DateTime.UtcNow < until) await Task.Delay(20);
        Assert.NotNull(callId);
        Assert.NotNull(gateway.Find("sample-stationery"));
        Assert.True(broker.TryResolve(callId, false));
        var events = await sending;
        Assert.Contains(events, evt => evt.Text.Contains("Denied", StringComparison.Ordinal));
        Assert.NotNull(gateway.Find("sample-stationery"));
    }

    [Fact]
    public async Task Disabled_Total_Rule_Is_Not_Evaluated()
    {
        var database = await NewDatabase();
        var store = new RuleStore(database);
        await store.SaveCustomerRuleAsync(new CustomerRuleDraft("local", "vat.only_jurisdiction_vat_is_reclaimable", "vat", null, true, "user", null));
        var vat = new VatRules(store);
        var decision = await vat.DecideAsync("local", "GB123", 120m, true);
        Assert.False(decision.Reclaimable);
        Assert.Equal(0, decision.Vat);
    }

    private static async Task<SsReceiptsDatabase> NewDatabase()
    {
        var path = Path.Combine(Path.GetTempPath(), "ssreceipts-tests", Guid.NewGuid().ToString("n"), "ssreceipts.db");
        var database = new SsReceiptsDatabase(path);
        await database.MigrateAndSeedAsync();
        return database;
    }
}

public class AuthAndBridgeTests
{
    [Fact]
    public void Auto_Is_Chosen_Before_Other_Models()
    {
        Assert.Equal(new[] { "default", "auto" }, BridgeAgentClient.PreferredModels);
        var catalog = new[]
        {
            new CatalogModel("composer-2.5", "Composer 2.5"),
            new CatalogModel("default", "Auto"),
            new CatalogModel("grok-4.7", "Grok 4.7")
        };
        Assert.Equal("default", BridgeAgentClient.PickModel(catalog, null));
        Assert.Equal("auto", BridgeAgentClient.PickModel([new CatalogModel("composer-2.5", null), new CatalogModel("auto", "Auto")], null));
        Assert.Equal("cursor-auto", BridgeAgentClient.PickModel([new CatalogModel("composer-2.5", "Composer"), new CatalogModel("cursor-auto", "Auto")], null));
        Assert.Equal("composer-2.5", BridgeAgentClient.PickModel([new CatalogModel("composer-2.5", "Composer 2.5")], null));
        Assert.Equal("grok-4.7", BridgeAgentClient.PickModel(catalog, " grok-4.7 "));
    }

    [Fact]
    public void Pkce_Challenge_Is_Sha256()
    {
        var (verifier, challenge) = Pkce.Create();
        Assert.InRange(verifier.Length, 43, 128);
        Assert.DoesNotContain('=', challenge);
        Assert.DoesNotContain('+', challenge);
    }

    [Fact]
    public void Authorize_Url_Uses_The_Published_Endpoint()
    {
        Assert.Equal("https://cursor.com/oauth/authorize", CursorOAuthAuthProvider.AuthorizeEndpoint);
        Assert.Equal("https://api2.cursor.sh/oauth/applications/token", CursorOAuthAuthProvider.TokenEndpoint);
        Assert.DoesNotContain("oauth_client_", CursorOAuthAuthProvider.AuthorizeEndpoint, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ApiKey_RoundTrip_Does_Not_Echo_The_Secret_In_The_Status()
    {
        var store = new InMemorySecretStore();
        var auth = new ApiKeyAuthProvider(store);
        await auth.SaveAsync("cursor_test_key_value");
        var status = await auth.GetStatusAsync();
        Assert.DoesNotContain("cursor_test_key_value", status.Label, StringComparison.Ordinal);
        Assert.Equal("cursor_test_key_value", await auth.GetAccessTokenAsync());
    }

    [Fact]
    public void Error_Detail_Decodes_Rate_Limit()
    {
        var payload = new byte[] { 0x10, 18, 0x1A, 4, (byte)'s', (byte)'l', (byte)'o', (byte)'w' };
        var (code, _, message, _) = SdkErrorDetailsDecoder.Decode(payload);
        Assert.Equal("RATE_LIMIT_EXCEEDED", code);
        Assert.Equal("slow", message);
        var text = SdkErrorDetailsDecoder.UserMessage(code, message!, "req-1");
        Assert.Contains("rate-limited", text, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("req-1", text, StringComparison.Ordinal);
    }
}
