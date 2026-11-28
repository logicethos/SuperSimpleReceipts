using SSReceipts.Core.Receipts;
using SSReceipts.Core.Rules;

namespace SSReceipts.Core.Agent;

public sealed record AgentMutation(
    string Kind,
    string Title,
    string Detail,
    string? ReceiptId = null,
    decimal? Net = null,
    decimal? Vat = null,
    decimal? Total = null,
    CustomerRuleDraft? Rule = null,
    string? Before = null,
    string? After = null);

public interface IAgentToolHost
{
    string CustomerId { get; }
    Task<string> ListReceiptsAsync(CancellationToken cancellationToken = default);
    Task<string> GetReceiptAsync(string id, CancellationToken cancellationToken = default);
    Task<string> ListRulesAsync(CancellationToken cancellationToken = default);
    Task<string> SearchRulesAsync(string query, CancellationToken cancellationToken = default);
    Task<string> GetRuleAsync(string ruleKey, CancellationToken cancellationToken = default);
    Task<AgentMutation> ProposeRuleChangeAsync(RuleChangeRequest request, CancellationToken cancellationToken = default);
    Task<string> ExecuteAsync(AgentMutation mutation, CancellationToken cancellationToken = default);
}

public sealed class AgentToolHost : IAgentToolHost
{
    private readonly IReceiptGateway _receipts;
    private readonly IRuleStore _rules;
    private readonly Func<string> _customerId;

    public AgentToolHost(IReceiptGateway receipts, IRuleStore rules, Func<string> customerId)
    {
        _receipts = receipts;
        _rules = rules;
        _customerId = customerId;
    }

    public string CustomerId => _customerId();

    public async Task<string> ListReceiptsAsync(CancellationToken cancellationToken = default)
    {
        var items = await _receipts.ListAsync(cancellationToken).ConfigureAwait(false);
        if (items.Count == 0) return "The inbox is empty.";
        return string.Join("\n", items.Select(item =>
            $"{item.Id} | {item.SupplierName ?? item.Filename} | {item.InvoiceDate:yyyy-MM-dd} | {item.CurrencySymbol}{item.Total:0.00} | VAT {item.Vat:0.00} | {item.MatchStatus}"));
    }

    public async Task<string> GetReceiptAsync(string id, CancellationToken cancellationToken = default)
    {
        await _receipts.ListAsync(cancellationToken).ConfigureAwait(false);
        var item = _receipts.Find(id) ?? throw new InvalidOperationException($"Receipt '{id}' is not in the inbox.");
        return $"{item.Filename}\nSupplier: {item.SupplierName ?? "(none)"} ({item.MatchStatus})\nDate: {item.InvoiceDate:yyyy-MM-dd}\nNet {item.Net:0.00} VAT {item.Vat:0.00} Total {item.Total:0.00} {item.CurrencyCode}\n{item.Instructions}";
    }

    public async Task<string> ListRulesAsync(CancellationToken cancellationToken = default)
    {
        var rules = await _rules.GetEffectiveAsync(CustomerId, includeDisabled: true, cancellationToken).ConfigureAwait(false);
        if (rules.Count == 0) return "No rules.";
        return string.Join("\n", rules.Select(FormatRule));
    }

    public async Task<string> SearchRulesAsync(string query, CancellationToken cancellationToken = default)
    {
        var rules = await _rules.GetEffectiveAsync(CustomerId, includeDisabled: true, cancellationToken).ConfigureAwait(false);
        var needle = query.Trim();
        var hits = rules.Where(rule =>
            rule.RuleKey.Contains(needle, StringComparison.OrdinalIgnoreCase)
            || rule.Category.Contains(needle, StringComparison.OrdinalIgnoreCase)
            || (rule.DefinitionJson?.Contains(needle, StringComparison.OrdinalIgnoreCase) ?? false)).ToList();
        if (hits.Count == 0) return "No rules matched.";
        return string.Join("\n", hits.Select(FormatRule));
    }

    public async Task<string> GetRuleAsync(string ruleKey, CancellationToken cancellationToken = default)
    {
        var key = ruleKey.Trim();
        var rules = await _rules.GetEffectiveAsync(CustomerId, includeDisabled: true, cancellationToken).ConfigureAwait(false);
        var rule = rules.FirstOrDefault(item => item.RuleKey == key);
        var history = await _rules.GetHistoryAsync(CustomerId, key, cancellationToken).ConfigureAwait(false);
        var read = RuleProjection.Read(rule?.DefinitionJson, rule?.Layer == "default" ? "default" : "extend");
        var body = rule is null
            ? $"{key} is not in the current book."
            : RuleProjection.Format(key, read.Module, read.Mode, rule.Enabled, read.MatchPattern, read.KashFlowCode, read.Supplier, read.VatRate);
        var lines = history.Count == 0
            ? "history: none"
            : "history:\n" + string.Join("\n", history.Select(item =>
                $"v{item.Version} {item.Source} {item.OverlayMode ?? "-"} {(item.Deleted ? "deleted" : item.Disabled ? "disabled" : "enabled")} {item.CreatedAt:yyyy-MM-dd HH:mm} {item.Note}"));
        return body + "\n" + lines;
    }

    public Task<AgentMutation> ProposeRuleChangeAsync(RuleChangeRequest request, CancellationToken cancellationToken = default)
        => RuleChangeProposal.BuildAsync(_rules, CustomerId, request, cancellationToken);

    private static string FormatRule(EffectiveRule rule)
        => $"{rule.RuleKey} | {rule.Category} | {(rule.Enabled ? rule.Layer : "disabled")} | v{rule.DefaultVersion?.ToString() ?? "-"} | {rule.Source ?? "default"}";

    public async Task<string> ExecuteAsync(AgentMutation mutation, CancellationToken cancellationToken = default)
    {
        switch (mutation.Kind)
        {
            case "delete_inbox_item":
                return await _receipts.DeleteAsync(RequiredId(mutation), cancellationToken).ConfigureAwait(false);
            case "submit_to_kashflow":
            {
                var receipt = await RequireReceipt(mutation, cancellationToken).ConfigureAwait(false);
                return await _receipts.SubmitAsync(receipt, cancellationToken).ConfigureAwait(false);
            }
            case "accept_match":
            {
                var receipt = await RequireReceipt(mutation, cancellationToken).ConfigureAwait(false);
                return await _receipts.AcceptMatchAsync(receipt, cancellationToken).ConfigureAwait(false);
            }
            case "reject_match":
                return await _receipts.RejectMatchAsync(RequiredId(mutation), cancellationToken).ConfigureAwait(false);
            case "edit_totals":
                return await _receipts.EditTotalsAsync(
                    RequiredId(mutation),
                    mutation.Net ?? throw new InvalidOperationException("Net is required."),
                    mutation.Vat ?? throw new InvalidOperationException("VAT is required."),
                    mutation.Total ?? throw new InvalidOperationException("Total is required."),
                    cancellationToken).ConfigureAwait(false);
            case "save_customer_rule":
                await _rules.SaveCustomerRuleAsync(mutation.Rule ?? throw new InvalidOperationException("Rule draft is required."), cancellationToken).ConfigureAwait(false);
                return $"Saved customer rule {mutation.Rule.RuleKey}.";
            case "reset_customer_rule":
            {
                var key = mutation.Rule?.RuleKey ?? mutation.Detail;
                await _rules.ResetToDefaultAsync(CustomerId, key, mutation.Rule?.Source ?? "user", cancellationToken).ConfigureAwait(false);
                return $"Reset {key} to the shipped default.";
            }
            default:
                throw new InvalidOperationException($"Unknown action {mutation.Kind}.");
        }
    }

    private async Task<ReceiptDocument> RequireReceipt(AgentMutation mutation, CancellationToken cancellationToken)
    {
        await _receipts.ListAsync(cancellationToken).ConfigureAwait(false);
        return _receipts.Find(RequiredId(mutation)) ?? throw new InvalidOperationException("That receipt is no longer in the inbox.");
    }

    private static string RequiredId(AgentMutation mutation)
        => string.IsNullOrWhiteSpace(mutation.ReceiptId)
            ? throw new InvalidOperationException("A receipt id is required.")
            : mutation.ReceiptId;
}

public sealed class PendingApproval
{
    public required string CallId { get; init; }
    public required AgentMutation Mutation { get; init; }
    public bool ExecuteLocally { get; init; } = true;
}

public sealed class ApprovalBroker
{
    private readonly object _gate = new();
    private readonly Dictionary<string, TaskCompletionSource<bool>> _pending = new();

    public event Action<PendingApproval>? Raised;

    public async Task<bool> RequestAsync(PendingApproval approval, TimeSpan? timeout = null, CancellationToken cancellationToken = default)
    {
        var source = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_gate) _pending[approval.CallId] = source;
        Raised?.Invoke(approval);
        var wait = timeout ?? TimeSpan.FromMinutes(10);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        linked.CancelAfter(wait);
        await using var registration = linked.Token.Register(() => source.TrySetResult(false));
        var approved = await source.Task.ConfigureAwait(false);
        lock (_gate) _pending.Remove(approval.CallId);
        return approved;
    }

    public bool TryResolve(string callId, bool approved)
    {
        TaskCompletionSource<bool>? source;
        lock (_gate)
        {
            if (!_pending.TryGetValue(callId, out source)) return false;
        }
        return source.TrySetResult(approved);
    }
}
