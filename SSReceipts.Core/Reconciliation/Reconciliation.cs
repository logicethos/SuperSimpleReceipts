using System.Text.Json;
using SSReceipts.Core.Receipts;
using SSReceipts.Core.Rules;

namespace SSReceipts.Core.Reconciliation;

/// <summary>
/// Place for the reconciliation spec. Modules receive the effective rules from
/// <see cref="IRuleProvider"/> and must not open the database themselves.
/// </summary>
public sealed record ReconciliationInput(
    string? SupplierName,
    int? SupplierId,
    bool MatchRejected,
    decimal Net,
    decimal Vat,
    decimal Total,
    string CurrencyCode);

public sealed record ReconciliationFinding(string RuleKey, string Severity, string Message);

public interface IReconciliationModule
{
    string Category { get; }
    IReadOnlyList<ReconciliationFinding> Evaluate(ReconciliationInput input, IReadOnlyList<EffectiveRule> rules);
}

public sealed class ReconciliationRunner
{
    private readonly IRuleProvider _rules;
    private readonly IReadOnlyList<IReconciliationModule> _modules;

    public ReconciliationRunner(IRuleProvider rules, IEnumerable<IReconciliationModule> modules)
    {
        _rules = rules;
        _modules = modules.ToList();
    }

    public async Task<IReadOnlyList<ReconciliationFinding>> EvaluateAsync(string customerId, ReconciliationInput input, CancellationToken cancellationToken = default)
    {
        var rules = await _rules.GetEffectiveAsync(customerId, includeDisabled: false, cancellationToken).ConfigureAwait(false);
        return _modules.SelectMany(module => module.Evaluate(input, rules)).ToList();
    }
}

public sealed class TotalsBalanceModule : IReconciliationModule
{
    public string Category => "totals";

    public IReadOnlyList<ReconciliationFinding> Evaluate(ReconciliationInput input, IReadOnlyList<EffectiveRule> rules)
    {
        var rule = rules.FirstOrDefault(item => item.RuleKey == "totals.gross-equals-net-plus-vat" && item.Enabled);
        if (rule?.DefinitionJson is null) return Array.Empty<ReconciliationFinding>();
        var tolerance = ReadDecimal(rule.DefinitionJson, "tolerance") ?? 0.01m;
        if (ReceiptTotals.TotalsAgree(input.Net, input.Vat, input.Total, tolerance))
            return Array.Empty<ReconciliationFinding>();
        return new[]
        {
            new ReconciliationFinding(rule.RuleKey, "warning", $"Gross {input.Total:0.00} does not equal net {input.Net:0.00} plus VAT {input.Vat:0.00}.")
        };
    }

    internal static decimal? ReadDecimal(string json, string name)
    {
        using var document = JsonDocument.Parse(json);
        if (!document.RootElement.TryGetProperty(name, out var value)) return null;
        return value.ValueKind == JsonValueKind.Number && value.TryGetDecimal(out var number) ? number : null;
    }
}

public sealed class SupplierMatchModule : IReconciliationModule
{
    public string Category => "matching";

    public IReadOnlyList<ReconciliationFinding> Evaluate(ReconciliationInput input, IReadOnlyList<EffectiveRule> rules)
    {
        var rule = rules.FirstOrDefault(item => item.RuleKey == "match.supplier-name-normalised" && item.Enabled);
        if (rule is null || input.MatchRejected) return Array.Empty<ReconciliationFinding>();
        if (input.SupplierId is > 0) return Array.Empty<ReconciliationFinding>();
        var name = SupplierNameNormalizer.Normalize(input.SupplierName);
        if (string.IsNullOrEmpty(name))
            return new[] { new ReconciliationFinding(rule.RuleKey, "warning", "No supplier name was extracted.") };
        return new[] { new ReconciliationFinding(rule.RuleKey, "warning", $"No supplier match for \"{input.SupplierName}\".") };
    }
}
