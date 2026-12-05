using Microsoft.EntityFrameworkCore;
using SSReceipts.Core.Agent;
using SSReceipts.Core.Data;
using SSReceipts.Core.Receipts;
using SSReceipts.Core.Rules;
using Xunit;

namespace SSReceipts.Core.Tests;

public class RuleEditorTests
{
    [Fact]
    public async Task Save_Appends_A_Version_And_Leaves_Defaults_Untouched()
    {
        var database = await NewDatabase();
        var store = new RuleStore(database);
        string shipped;
        int defaultCount;
        await using (var before = database.CreateContext())
        {
            defaultCount = await before.DefaultRules.CountAsync();
            shipped = (await before.DefaultRules.AsNoTracking().SingleAsync(row => row.RuleKey == "payment.date.use_statement_settled_date")).DefinitionJson;
        }

        const string first = """{"overlay_mode":"extend","module":"PaymentDateResolver","parameters":{"timezone":"Europe/London"}}""";
        const string second = """{"overlay_mode":"extend","module":"PaymentDateResolver","parameters":{"timezone":"Europe/Paris"}}""";
        await store.SaveCustomerRuleAsync(new CustomerRuleDraft("local", "payment.date.use_statement_settled_date", "dates", first, false, "user", "first", "extend"));
        await store.SaveCustomerRuleAsync(new CustomerRuleDraft("local", "payment.date.use_statement_settled_date", "dates", second, false, "user", "second", "extend"));

        await using var db = database.CreateContext();
        var versions = await db.CustomerRuleVersions.AsNoTracking()
            .Where(row => row.CustomerId == "local" && row.RuleKey == "payment.date.use_statement_settled_date")
            .OrderBy(row => row.Version)
            .ToListAsync();
        Assert.Equal(2, versions.Count);
        Assert.Equal(1, versions[0].Version);
        Assert.Contains("Europe/London", versions[0].DefinitionJson);
        Assert.Equal(2, versions[1].Version);
        Assert.Contains("Europe/Paris", versions[1].DefinitionJson);
        Assert.Equal(defaultCount, await db.DefaultRules.CountAsync());
        Assert.Equal(shipped, (await db.DefaultRules.AsNoTracking().SingleAsync(row => row.RuleKey == "payment.date.use_statement_settled_date")).DefinitionJson);

        var effective = await store.GetEffectiveAsync("local", false);
        Assert.Contains("Europe/Paris", Assert.Single(effective, rule => rule.RuleKey == "payment.date.use_statement_settled_date").DefinitionJson);
        Assert.DoesNotContain(effective, rule => rule.Layer == "default" && rule.RuleKey == "payment.date.use_statement_settled_date");
    }

    [Fact]
    public async Task Validation_Rejects_A_Bad_Vat_Rate_A_Bad_Pattern_And_A_Missing_Module()
    {
        var database = await NewDatabase();
        var store = new RuleStore(database);
        await Assert.ThrowsAsync<ArgumentException>(() => store.SaveCustomerRuleAsync(Draft("vat.only_jurisdiction_vat_is_reclaimable", "vat", """{"overlay_mode":"extend","parameters":{"vat_rate":20}}""")));
        await Assert.ThrowsAsync<ArgumentException>(() => store.SaveCustomerRuleAsync(Draft("matching.criteria.amount_date_supplier", "matching", """{"overlay_mode":"extend","parameters":{"match_pattern":"[unterminated"}}""")));
        await Assert.ThrowsAsync<ArgumentException>(() => store.SaveCustomerRuleAsync(Draft("custom.brand_new", "custom", """{"overlay_mode":"extend","parameters":{}}""")));
        await store.SaveCustomerRuleAsync(Draft("vat.only_jurisdiction_vat_is_reclaimable", "vat", """{"overlay_mode":"extend","parameters":{"vat_rate":"20%"}}"""));
        await using var db = database.CreateContext();
        Assert.Equal(1, await db.CustomerRuleVersions.CountAsync());
        Assert.Equal(57, await db.DefaultRules.CountAsync());
    }

    [Fact]
    public async Task Proposal_Approve_Writes_An_Assistant_Version_And_Reject_Writes_Nothing()
    {
        var database = await NewDatabase();
        var store = new RuleStore(database);
        var host = new AgentToolHost(new SampleReceiptGateway(), store, () => "local");
        var broker = new ApprovalBroker();
        string shipped;
        await using (var before = database.CreateContext())
            shipped = (await before.DefaultRules.AsNoTracking().SingleAsync(row => row.RuleKey == "vat.only_jurisdiction_vat_is_reclaimable")).DefinitionJson;

        var proposal = await host.ProposeRuleChangeAsync(new RuleChangeRequest("edit", "vat.only_jurisdiction_vat_is_reclaimable", VatRate: "0.2"));
        Assert.Equal("agent", proposal.Rule!.Source);
        Assert.Contains("0.2", proposal.After);
        Assert.DoesNotContain("0.2", proposal.Before);
        await using (var mid = database.CreateContext())
            Assert.Equal(0, await mid.CustomerRuleVersions.CountAsync());

        var rejected = broker.RequestAsync(new PendingApproval { CallId = "reject", Mutation = proposal });
        Assert.True(broker.TryResolve("reject", false));
        Assert.False(await rejected);
        await using (var afterReject = database.CreateContext())
            Assert.Equal(0, await afterReject.CustomerRuleVersions.CountAsync());

        var approved = broker.RequestAsync(new PendingApproval { CallId = "approve", Mutation = proposal });
        Assert.True(broker.TryResolve("approve", true));
        Assert.True(await approved);
        var saved = await host.ExecuteAsync(proposal);
        Assert.Contains("vat.only_jurisdiction_vat_is_reclaimable", saved);

        await using var db = database.CreateContext();
        var version = await db.CustomerRuleVersions.SingleAsync();
        Assert.Equal(1, version.Version);
        Assert.Equal("agent", version.Source);
        Assert.Equal("local", version.CustomerId);
        Assert.Contains("0.2", version.DefinitionJson);
        Assert.Equal(shipped, (await db.DefaultRules.AsNoTracking().SingleAsync(row => row.RuleKey == "vat.only_jurisdiction_vat_is_reclaimable")).DefinitionJson);

        var history = await store.GetHistoryAsync("local", "vat.only_jurisdiction_vat_is_reclaimable");
        Assert.Equal("agent", Assert.Single(history).Source);
    }

    private static CustomerRuleDraft Draft(string key, string category, string json)
        => new("local", key, category, json, false, "user", null, "extend");

    private static async Task<SsReceiptsDatabase> NewDatabase()
    {
        var path = Path.Combine(Path.GetTempPath(), "ssreceipts-tests", Guid.NewGuid().ToString("n"), "ssreceipts.db");
        var database = new SsReceiptsDatabase(path);
        await database.MigrateAndSeedAsync();
        return database;
    }
}
