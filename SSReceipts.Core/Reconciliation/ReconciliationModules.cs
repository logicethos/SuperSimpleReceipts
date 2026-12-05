using System.Globalization;
using System.Text.Json.Nodes;
using SSReceipts.Core.Rules;

namespace SSReceipts.Core.Reconciliation;

public sealed record BankTimestamps(
    DateTimeOffset? SettlementTime,
    DateTimeOffset? DateCompleted,
    DateOnly? StatementDate,
    DateTimeOffset? TransactionTime,
    DateTimeOffset? DateStarted,
    DateOnly? InvoiceDate,
    string? CustomerTimezone);

public sealed record PaymentDateResult(DateOnly? Date, string? Note, string RuleKey);

public sealed class PaymentDateResolver
{
    public const string RuleKey = "payment.date.use_statement_settled_date";
    private readonly IRuleProvider _rules;

    public PaymentDateResolver(IRuleProvider rules) => _rules = rules;

    public async Task<PaymentDateResult> ResolveAsync(string customerId, BankTimestamps input, CancellationToken cancellationToken = default)
    {
        var parameters = await ParametersAsync(customerId, RuleKey, cancellationToken).ConfigureAwait(false);
        return Resolve(input, parameters);
    }

    public static PaymentDateResult Resolve(BankTimestamps input, JsonObject parameters)
    {
        var zone = Zone(parameters["timezone"]?.GetValue<string>() ?? input.CustomerTimezone);
        var started = input.DateStarted ?? input.TransactionTime;
        if (input.SettlementTime is { } settled)
            return new PaymentDateResult(LocalDate(settled, zone), StartedNote(started, input.SettlementTime, zone), RuleKey);
        if (input.DateCompleted is { } completed)
            return new PaymentDateResult(LocalDate(completed, zone), StartedNote(input.DateStarted, completed, zone), RuleKey);
        if (input.StatementDate is { } statement)
            return new PaymentDateResult(statement, null, RuleKey);
        return new PaymentDateResult(null, "No statement settled date. Transaction time and the invoice date are not the payment date.", RuleKey);
    }

    /// <summary>
    /// Correcting a payment date is delete-then-insert. It is a write, so it stays unexecuted until approval.
    /// </summary>
    public static WriteDecision CorrectDate(bool userApproved)
        => userApproved
            ? WriteDecision.PendingApproval("delete_then_insert", "payment.date.change_requires_delete_and_reinsert")
            : WriteDecision.Blocked("Deleting and re-inserting a payment date needs approval.", "payment.date.change_requires_delete_and_reinsert");

    private async Task<JsonObject> ParametersAsync(string customerId, string key, CancellationToken cancellationToken)
    {
        var rules = await _rules.GetEffectiveAsync(customerId, false, cancellationToken).ConfigureAwait(false);
        var rule = rules.FirstOrDefault(item => item.RuleKey == key && item.Enabled);
        return RuleMerger.ParametersOf(rule?.DefinitionJson);
    }

    private static DateOnly LocalDate(DateTimeOffset instant, TimeZoneInfo zone)
        => DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(instant, zone).DateTime);

    private static string? StartedNote(DateTimeOffset? started, DateTimeOffset? settled, TimeZoneInfo zone)
    {
        if (started is null || settled is null) return null;
        var startedDate = LocalDate(started.Value, zone);
        var settledDate = LocalDate(settled.Value, zone);
        return startedDate == settledDate ? null : $"Date started {startedDate:yyyy-MM-dd} differs from the settled date {settledDate:yyyy-MM-dd}. The payment date is the settled date.";
    }

    private static TimeZoneInfo Zone(string? id)
    {
        if (string.IsNullOrWhiteSpace(id) || id == "customer_settings.timezone") return TimeZoneInfo.Utc;
        try { return TimeZoneInfo.FindSystemTimeZoneById(id); }
        catch (TimeZoneNotFoundException)
        {
            if (id.Equals("Europe/London", StringComparison.OrdinalIgnoreCase))
                return TimeZoneInfo.FindSystemTimeZoneById(OperatingSystem.IsWindows() ? "GMT Standard Time" : "Europe/London");
            return TimeZoneInfo.Utc;
        }
    }
}

public sealed record VatDecision(bool Reclaimable, decimal Rate, decimal Net, decimal Vat, decimal Gross, bool Guessed, string? Ask, string RuleKey);

public sealed class VatRules
{
    public const string JurisdictionRule = "vat.only_jurisdiction_vat_is_reclaimable";
    private readonly IRuleProvider _rules;

    public VatRules(IRuleProvider rules) => _rules = rules;

    public async Task<VatDecision> DecideAsync(string customerId, string? vatNumber, decimal gross, bool inclusive, CancellationToken cancellationToken = default)
    {
        var rules = await _rules.GetEffectiveAsync(customerId, false, cancellationToken).ConfigureAwait(false);
        if (rules.All(rule => rule.RuleKey != JurisdictionRule))
            return new VatDecision(false, 0, gross, 0, gross, false, "Jurisdiction VAT rule is disabled.", JurisdictionRule);
        var parameters = RuleMerger.ParametersOf(rules.First(rule => rule.RuleKey == JurisdictionRule).DefinitionJson);
        return Decide(vatNumber, gross, inclusive, parameters);
    }

    public static VatDecision Decide(string? vatNumber, decimal gross, bool inclusive, JsonObject parameters)
    {
        var prefixes = Prefixes(parameters);
        var normalized = new string((vatNumber ?? "").Where(char.IsLetterOrDigit).ToArray()).ToUpperInvariant();
        var matches = prefixes.Count > 0 && prefixes.Any(prefix => normalized.StartsWith(prefix, StringComparison.Ordinal));
        if (!matches)
        {
            // Other countries' VAT, or wording without a jurisdiction number, is 0% on the gross. This is not a guessed rate.
            return new VatDecision(false, 0, gross, 0, gross, false, normalized.Length == 0 ? "No jurisdiction VAT number, so VAT is not reclaimed." : null, JurisdictionRule);
        }

        var rate = parameters["standard_rate"]?.GetValue<decimal?>() ?? 0m;
        if (rate <= 0)
            return new VatDecision(false, 0, gross, 0, gross, false, "Jurisdiction VAT number matched, but no standard rate is configured. Not guessing.", "vat.never_guess");
        if (!inclusive)
            return new VatDecision(true, rate, gross, Math.Round(gross * rate, 2, MidpointRounding.AwayFromZero), Math.Round(gross * (1 + rate), 2, MidpointRounding.AwayFromZero), false, null, "vat.standard_rate_inclusive_split");
        var net = Math.Round(gross / (1 + rate), 2, MidpointRounding.AwayFromZero);
        return new VatDecision(true, rate, net, gross - net, gross, false, null, "vat.standard_rate_inclusive_split");
    }

    private static List<string> Prefixes(JsonObject parameters)
    {
        var list = new List<string>();
        if (parameters["accepted_vat_number_prefixes"] is JsonArray array)
        {
            foreach (var item in array)
            {
                var text = item?.GetValue<string>();
                if (!string.IsNullOrWhiteSpace(text)) list.Add(text.ToUpperInvariant());
            }
        }
        return list;
    }
}

public sealed record FxBooking(string DocumentCurrency, decimal ForeignTotal, decimal HomeBankAmount, decimal Rate, decimal PayAmount, bool UseSettle, bool FullyPaid, string RuleKey);

public sealed record CreditNotePosting(int Quantity, decimal Rate, decimal Vat, decimal PaymentAmount, bool ModifyOriginal, bool NeedsApproval, string? Ask, string RuleKey);

public sealed record NominalDecision(string? Code, bool Guessed, string? Ask);

public sealed class KashFlowInvoiceMapper
{
    private readonly IRuleProvider _rules;

    public KashFlowInvoiceMapper(IRuleProvider rules) => _rules = rules;

    public async Task<FxBooking> BookForeignReceiptAsync(string customerId, string documentCurrency, decimal foreignTotal, decimal homeBankAmount, CancellationToken cancellationToken = default)
    {
        var rules = await _rules.GetEffectiveAsync(customerId, false, cancellationToken).ConfigureAwait(false);
        var parameters = RuleMerger.ParametersOf(rules.FirstOrDefault(rule => rule.RuleKey == "fx.receipt.book_at_bank_rate_and_pay_in_full")?.DefinitionJson);
        var places = parameters["rate_decimal_places"]?.GetValue<int?>() ?? 4;
        return BookForeignReceipt(documentCurrency, foreignTotal, homeBankAmount, places);
    }

    public static FxBooking BookForeignReceipt(string documentCurrency, decimal foreignTotal, decimal homeBankAmount, int decimalPlaces = 4)
    {
        if (homeBankAmount == 0) throw new InvalidOperationException("The bank amount is zero, so the rate cannot be calculated.");
        var rate = Math.Round(foreignTotal / homeBankAmount, decimalPlaces, MidpointRounding.AwayFromZero);
        return new FxBooking(documentCurrency, foreignTotal, homeBankAmount, rate, homeBankAmount, UseSettle: false, FullyPaid: true, "fx.receipt.book_at_bank_rate_and_pay_in_full");
    }

    public static CreditNotePosting PostCreditNote(decimal net, decimal vat, string? nominalCode)
    {
        if (string.IsNullOrWhiteSpace(nominalCode))
            return new CreditNotePosting(1, 0, 0, 0, false, false, "No nominal precedent. Not guessing a nominal code.", "invoice.nominal.copy_precedent_or_ask");
        var payment = -(Math.Abs(net) + Math.Abs(vat));
        return new CreditNotePosting(1, -Math.Abs(net), -Math.Abs(vat), payment, ModifyOriginal: false, NeedsApproval: true, null, "credit_note.post_as_negative_rate_receipt");
    }

    public static NominalDecision Nominal(string? precedentCode)
        => string.IsNullOrWhiteSpace(precedentCode)
            ? new NominalDecision(null, false, "No nominal precedent. Not guessing.")
            : new NominalDecision(precedentCode.Trim(), false, null);
}

public sealed record ReceiptSlice(string Id, decimal Total);

public sealed record Allocation(string ReceiptId, decimal Amount, bool PartPaid);

public sealed class TransactionMatcher
{
    public static IReadOnlyList<Allocation> AllocateGroupedShortfall(IReadOnlyList<ReceiptSlice> receipts, decimal bankAmount)
    {
        if (receipts.Count == 0) return Array.Empty<Allocation>();
        var ordered = receipts.OrderByDescending(item => item.Total).ThenBy(item => item.Id, StringComparer.Ordinal).ToList();
        var largest = ordered[0];
        var others = ordered.Skip(1).Sum(item => item.Total);
        var largestPay = bankAmount - others;
        var results = new List<Allocation> { new(largest.Id, largestPay, largestPay < largest.Total) };
        results.AddRange(ordered.Skip(1).Select(item => new Allocation(item.Id, item.Total, false)));
        return results;
    }

    public static bool IsOneBankLine(int bankLineCount) => bankLineCount == 1;
}

public sealed record AliasHit(string SupplierCode, string Name, bool GuessedNominal);

public sealed class SupplierAliasResolver
{
    private readonly IRuleProvider _rules;

    public SupplierAliasResolver(IRuleProvider rules) => _rules = rules;

    public async Task<AliasHit?> ResolveAsync(string customerId, string descriptor, CancellationToken cancellationToken = default)
    {
        var rules = await _rules.GetEffectiveAsync(customerId, false, cancellationToken).ConfigureAwait(false);
        var parameters = RuleMerger.ParametersOf(rules.FirstOrDefault(rule => rule.RuleKey == "supplier.alias.bank_descriptor_map")?.DefinitionJson);
        return Resolve(descriptor, parameters);
    }

    public static AliasHit? Resolve(string descriptor, JsonObject parameters)
    {
        var table = parameters["descriptor_table"] as JsonObject ?? parameters;
        if (table["descriptors"] is not JsonArray descriptors) return null;
        foreach (var item in descriptors)
        {
            if (item is not JsonObject row) continue;
            var pattern = row["pattern"]?.GetValue<string>();
            if (string.IsNullOrWhiteSpace(pattern)) continue;
            if (descriptor.Contains(pattern, StringComparison.OrdinalIgnoreCase))
            {
                var code = (row["supplier_codes"] as JsonArray)?[0]?.GetValue<string>();
                var name = row["name"]?.GetValue<string>() ?? code ?? "";
                if (string.IsNullOrWhiteSpace(code)) return null;
                return new AliasHit(code, name, GuessedNominal: false);
            }
        }
        return null;
    }
}

public enum DuplicateKind { Allow, UnpaidCopyOfPaid, IntakeResubmit }

public sealed record DuplicateDecision(DuplicateKind Kind, string? OriginalId, bool PostsToBooks);

public sealed class DuplicateDetector
{
    public static DuplicateDecision Evaluate(bool existingPaidReceipt, string? existingId, bool intakeResubmit, bool existingBankLine)
    {
        if (intakeResubmit)
            return new DuplicateDecision(DuplicateKind.IntakeResubmit, existingId, PostsToBooks: false);
        if (existingPaidReceipt || existingBankLine)
            return new DuplicateDecision(DuplicateKind.UnpaidCopyOfPaid, existingId, PostsToBooks: false);
        return new DuplicateDecision(DuplicateKind.Allow, null, PostsToBooks: false);
    }
}

public sealed record InvoiceSearchPlan(IReadOnlyList<string> Order, bool MergeToSingleFile);

public sealed class EmailInvoiceFinder
{
    public static InvoiceSearchPlan Plan()
        => new(["mailbox", "supplier_site"], MergeToSingleFile: true);
}

public sealed record WriteDecision(bool Allowed, bool NeedsApproval, bool Executed, string? Ask, string RuleKey)
{
    public static WriteDecision PendingApproval(string action, string ruleKey) => new(true, true, false, action, ruleKey);
    public static WriteDecision Blocked(string reason, string ruleKey) => new(false, false, false, reason, ruleKey);
    public static WriteDecision AskUser(string reason, string ruleKey) => new(false, false, false, reason, ruleKey);
}

public sealed class ReconciliationWorkflow
{
    public const string AddOnlyRule = "workflow.add_only_unless_user_names_entries";

    public static WriteDecision Gate(string action, bool userNamedEntries, bool undoOwnMistake, string? nominalCode, bool requiresNominal)
    {
        var mutating = action is "delete" or "edit" or "reverse" or "update";
        if (mutating && !userNamedEntries && !undoOwnMistake)
            return WriteDecision.Blocked("Add-only. Delete, reverse, or edit only when the user names the entries, or to undo this agent's own mistake.", AddOnlyRule);
        if (requiresNominal && string.IsNullOrWhiteSpace(nominalCode))
            return WriteDecision.AskUser("No nominal precedent. Not guessing a nominal or VAT code.", "invoice.nominal.copy_precedent_or_ask");
        return WriteDecision.PendingApproval(action, mutating ? AddOnlyRule : "workflow.pay_only_after_receipt_exists");
    }
}
