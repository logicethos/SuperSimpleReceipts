using System.Text.Json.Nodes;
using SSReceipts.Core.Data;
using SSReceipts.Core.Reconciliation;
using SSReceipts.Core.Rules;
using Xunit;

namespace SSReceipts.Core.Tests;

public class ReconciliationBehaviorTests
{
    [Fact]
    public void Payment_Date_Is_The_Settled_Local_Date()
    {
        var parameters = new JsonObject { ["timezone"] = "Europe/London" };
        var settled = PaymentDateResolver.Resolve(new BankTimestamps(
            SettlementTime: DateTimeOffset.Parse("2026-09-03T23:08:00Z"),
            DateCompleted: null,
            StatementDate: null,
            TransactionTime: DateTimeOffset.Parse("2026-09-03T23:01:00Z"),
            DateStarted: null,
            InvoiceDate: new DateOnly(2026, 9, 1),
            CustomerTimezone: "Europe/London"), parameters);
        Assert.Equal(new DateOnly(2026, 9, 4), settled.Date);

        var completed = PaymentDateResolver.Resolve(new BankTimestamps(
            null,
            DateTimeOffset.Parse("2026-10-23T12:00:00Z"),
            null,
            null,
            DateTimeOffset.Parse("2026-10-21T12:00:00Z"),
            null,
            "Europe/London"), parameters);
        Assert.Equal(new DateOnly(2026, 10, 23), completed.Date);
        Assert.Contains("differs", completed.Note, StringComparison.OrdinalIgnoreCase);

        var missing = PaymentDateResolver.Resolve(new BankTimestamps(
            null, null, null, DateTimeOffset.Parse("2026-09-03T23:01:00Z"), null, new DateOnly(2026, 9, 1), "Europe/London"), parameters);
        Assert.Null(missing.Date);
    }

    [Fact]
    public void Foreign_Receipt_Uses_The_Bank_Rate_And_Is_Paid_In_Full()
    {
        var booking = KashFlowInvoiceMapper.BookForeignReceipt("USD", 192.00m, 148.11m);
        Assert.Equal(1.2963m, booking.Rate);
        Assert.Equal(148.11m, booking.PayAmount);
        Assert.Equal(192.00m, booking.ForeignTotal);
        Assert.False(booking.UseSettle);
        Assert.True(booking.FullyPaid);
    }

    [Fact]
    public void Only_Jurisdiction_Vat_Is_Reclaimable()
    {
        var parameters = new JsonObject
        {
            ["accepted_vat_number_prefixes"] = new JsonArray("GB", "UK"),
            ["standard_rate"] = 0.2m
        };
        var uk = VatRules.Decide("GB199412277", 120m, true, parameters);
        Assert.True(uk.Reclaimable);
        Assert.Equal(100m, uk.Net);
        Assert.Equal(20m, uk.Vat);

        var foreign = VatRules.Decide("DE123456789", 69m, true, parameters);
        Assert.False(foreign.Reclaimable);
        Assert.Equal(0m, foreign.Vat);
        Assert.Equal(69m, foreign.Net);
        Assert.Equal(69m, foreign.Gross);
        Assert.False(foreign.Guessed);

        var wordingOnly = VatRules.Decide(null, 17.82m, true, parameters);
        Assert.False(wordingOnly.Reclaimable);
        Assert.False(wordingOnly.Guessed);
    }

    [Fact]
    public void Grouped_Shortfall_Lands_On_The_Largest_Receipt()
    {
        var allocations = TransactionMatcher.AllocateGroupedShortfall(
            [new ReceiptSlice("small", 2.40m), new ReceiptSlice("large", 93.35m)],
            91.28m);
        Assert.Equal(91.28m, allocations.Sum(item => item.Amount));
        Assert.Equal(2.40m, allocations.Single(item => item.ReceiptId == "small").Amount);
        var large = allocations.Single(item => item.ReceiptId == "large");
        Assert.Equal(88.88m, large.Amount);
        Assert.True(large.PartPaid);
        Assert.True(TransactionMatcher.IsOneBankLine(1));
        Assert.False(TransactionMatcher.IsOneBankLine(2));
    }

    [Fact]
    public void Credit_Note_Is_A_Negative_Receipt_And_A_Negative_Payment()
    {
        var posted = KashFlowInvoiceMapper.PostCreditNote(9.98m, 2.00m, "5001");
        Assert.Equal(1, posted.Quantity);
        Assert.Equal(-9.98m, posted.Rate);
        Assert.Equal(-2.00m, posted.Vat);
        Assert.Equal(-11.98m, posted.PaymentAmount);
        Assert.False(posted.ModifyOriginal);
        Assert.True(posted.NeedsApproval);

        var guessed = KashFlowInvoiceMapper.PostCreditNote(9.98m, 2.00m, null);
        Assert.False(guessed.NeedsApproval);
        Assert.Contains("Not guessing", guessed.Ask);
        Assert.Null(KashFlowInvoiceMapper.Nominal(null).Code);
    }

    [Fact]
    public void Writes_Are_Add_Only_And_Approval_Gated()
    {
        var blocked = ReconciliationWorkflow.Gate("delete", userNamedEntries: false, undoOwnMistake: false, nominalCode: "5001", requiresNominal: true);
        Assert.False(blocked.Allowed);
        Assert.False(blocked.Executed);

        var unnamedNominal = ReconciliationWorkflow.Gate("insert", false, false, null, true);
        Assert.Contains("Not guessing", unnamedNominal.Ask);

        var insert = ReconciliationWorkflow.Gate("insert", false, false, "5001", true);
        Assert.True(insert.NeedsApproval);
        Assert.False(insert.Executed);

        var dateFix = PaymentDateResolver.CorrectDate(userApproved: false);
        Assert.False(dateFix.Executed);

        var duplicate = DuplicateDetector.Evaluate(existingPaidReceipt: true, existingId: "KF1", intakeResubmit: false, existingBankLine: true);
        Assert.Equal(DuplicateKind.UnpaidCopyOfPaid, duplicate.Kind);
        Assert.False(duplicate.PostsToBooks);
        var resubmit = DuplicateDetector.Evaluate(false, "inbox-1", true, false);
        Assert.Equal(DuplicateKind.IntakeResubmit, resubmit.Kind);
        Assert.False(resubmit.PostsToBooks);
        Assert.Equal("mailbox", EmailInvoiceFinder.Plan().Order[0]);
    }

    [Fact]
    public async Task Synthetic_Overlay_Imports_As_Extend_And_Data()
    {
        var database = await NewDatabase();
        var store = new RuleStore(database);
        var path = Path.Combine(AppContext.BaseDirectory, "Fixtures", "synthetic-customer-overlay.json");
        var count = await OverlayImporter.ImportFileAsync(store, "fixture", path);
        Assert.Equal(3, count);
        var rules = await store.GetEffectiveAsync("fixture", false);
        var dated = rules.Single(rule => rule.RuleKey == "payment.date.use_statement_settled_date");
        Assert.Equal("import", dated.Source);
        Assert.Contains("Europe/London", dated.DefinitionJson);
        Assert.Contains("settlement_time", dated.DefinitionJson);

        var resolver = new SupplierAliasResolver(store);
        var hit = await resolver.ResolveAsync("fixture", "Card payment HARBOUR CAFE 123");
        Assert.Equal("HARB01", hit!.SupplierCode);
        Assert.False(hit.GuessedNominal);
        Assert.Null(await resolver.ResolveAsync("fixture", "Mystery Mart"));

        var dates = new PaymentDateResolver(store);
        var result = await dates.ResolveAsync("fixture", new BankTimestamps(
            DateTimeOffset.Parse("2026-09-03T23:08:00Z"), null, null, DateTimeOffset.Parse("2026-09-03T23:01:00Z"), null, null, null));
        Assert.Equal(new DateOnly(2026, 9, 4), result.Date);
    }

    [Fact]
    public async Task Purchase_Window_Stays_Unlocked()
    {
        var database = await NewDatabase();
        var store = new RuleStore(database);
        var rules = await store.GetEffectiveAsync("local", false);
        var window = rules.Single(rule => rule.RuleKey == "matching.date_window.purchase");
        var parameters = RuleMerger.ParametersOf(window.DefinitionJson);
        Assert.True(parameters.ContainsKey("window_days"));
        Assert.Null(parameters["window_days"]);
        Assert.Equal(13, OpenConflicts.Items.Count);
        Assert.Contains(OpenConflicts.Items, item => item.StartsWith("TODO:", StringComparison.Ordinal));
    }

    [Fact]
    public async Task LogicEthos_Overlay_Merges_When_The_File_Is_Present()
    {
        var candidates = new[]
        {
            Environment.GetEnvironmentVariable("SSRECEIPTS_OVERLAY_PATH"),
            "/home/ubuntu/.cursor/projects/agent-repos-supersimplereceipts/uploads/ssreceipts-rules-overlay-logicethos_a1c8.json"
        };
        var path = candidates.FirstOrDefault(candidate => !string.IsNullOrWhiteSpace(candidate) && File.Exists(candidate!));
        if (path is null) return;

        var database = await NewDatabase();
        var store = new RuleStore(database);
        var count = await OverlayImporter.ImportFileAsync(store, "logicethos", path);
        Assert.Equal(57, count);
        var rules = await store.GetEffectiveAsync("logicethos", false);
        var dated = rules.Single(rule => rule.RuleKey == "payment.date.use_statement_settled_date");
        Assert.Equal("import", dated.Source);
        Assert.Contains("Europe/London", dated.DefinitionJson);
        Assert.Contains("settlement_time", dated.DefinitionJson);
        var map = rules.Single(rule => rule.RuleKey == "supplier.alias.bank_descriptor_map");
        Assert.Contains("descriptors", map.DefinitionJson);
        Assert.DoesNotContain("customer_overlay", RuleMerger.ParametersOf(map.DefinitionJson).ToJsonString());
    }

    private static async Task<SsReceiptsDatabase> NewDatabase()
    {
        var path = Path.Combine(Path.GetTempPath(), "ssreceipts-tests", Guid.NewGuid().ToString("n"), "ssreceipts.db");
        var database = new SsReceiptsDatabase(path);
        await database.MigrateAndSeedAsync();
        return database;
    }
}
