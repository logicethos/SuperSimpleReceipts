using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using SSReceipts.Core.Data;

namespace SSReceipts.Core.Rules;

public sealed record EffectiveRule(
    string RuleKey,
    string Category,
    string? DefinitionJson,
    int? DefaultVersion,
    string Layer,
    bool Enabled,
    string? Source,
    string? Note,
    DateTimeOffset? UpdatedAt);

public sealed record CustomerRuleDraft(
    string CustomerId,
    string RuleKey,
    string Category,
    string? DefinitionJson,
    bool Disabled,
    string Source,
    string? Note,
    string? OverlayMode = null,
    bool Deleted = false);

public sealed record RuleVersionInfo(
    int Version,
    string? OverlayMode,
    bool Disabled,
    bool Deleted,
    string Source,
    string? Note,
    DateTimeOffset CreatedAt,
    string? DefinitionJson);

public interface IRuleProvider
{
    Task<IReadOnlyList<EffectiveRule>> GetEffectiveAsync(string customerId, bool includeDisabled, CancellationToken cancellationToken = default);
}

public interface IRuleStore : IRuleProvider
{
    Task SaveCustomerRuleAsync(CustomerRuleDraft draft, CancellationToken cancellationToken = default);
    Task ResetToDefaultAsync(string customerId, string ruleKey, CancellationToken cancellationToken = default);
    Task ResetToDefaultAsync(string customerId, string ruleKey, string source, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<RuleVersionInfo>> GetHistoryAsync(string customerId, string ruleKey, CancellationToken cancellationToken = default);
    Task<bool> HasShippedDefaultAsync(string ruleKey, CancellationToken cancellationToken = default);
}

/// <summary>
/// Defaults merged with the customer overlay. Overlay wins. A disabled overlay hides that default.
/// Writes never touch <c>default_rules</c>.
/// </summary>
public sealed class RuleStore : IRuleStore
{
    private readonly SsReceiptsDatabase _database;

    public RuleStore(SsReceiptsDatabase database)
    {
        _database = database;
    }

    public async Task<IReadOnlyList<EffectiveRule>> GetEffectiveAsync(string customerId, bool includeDisabled, CancellationToken cancellationToken = default)
    {
        customerId = RequireCustomer(customerId);
        await using var db = _database.CreateContext();
        var defaults = await db.DefaultRules.AsNoTracking().ToListAsync(cancellationToken).ConfigureAwait(false);
        var versions = await db.CustomerRuleVersions.AsNoTracking()
            .Where(row => row.CustomerId == customerId)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);
        var overlayByKey = versions
            .GroupBy(row => row.RuleKey, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.OrderByDescending(row => row.Version).First(), StringComparer.Ordinal);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var results = new List<EffectiveRule>();

        foreach (var rule in defaults.OrderBy(row => row.RuleKey, StringComparer.Ordinal))
        {
            seen.Add(rule.RuleKey);
            overlayByKey.TryGetValue(rule.RuleKey, out var overlay);
            if (overlay is { Deleted: true }) continue;
            results.Add(Merge(rule, overlay));
        }

        foreach (var overlay in overlayByKey.Values.OrderBy(row => row.RuleKey, StringComparer.Ordinal))
        {
            if (seen.Contains(overlay.RuleKey)) continue;
            if (overlay.Deleted || IsUseDefault(overlay)) continue;
            if (overlay.Disabled && !includeDisabled) continue;
            if (!overlay.Disabled && string.IsNullOrWhiteSpace(overlay.DefinitionJson)) continue;
            results.Add(new EffectiveRule(
                overlay.RuleKey,
                overlay.Category,
                overlay.DefinitionJson,
                null,
                "customer",
                !overlay.Disabled,
                overlay.Source,
                overlay.Note,
                overlay.CreatedAt));
        }

        return includeDisabled ? results : results.Where(rule => rule.Enabled).ToList();
    }

    public async Task SaveCustomerRuleAsync(CustomerRuleDraft draft, CancellationToken cancellationToken = default)
    {
        var customerId = RequireCustomer(draft.CustomerId);
        var ruleKey = RequireKey(draft.RuleKey);
        if (string.IsNullOrWhiteSpace(draft.Category))
            throw new ArgumentException("A category is required.", nameof(draft));
        if (draft.Source is not ("agent" or "user" or "import"))
            throw new ArgumentException("Source must be agent, user, or import.", nameof(draft));
        var cleared = draft.Deleted || string.Equals(draft.OverlayMode, "default", StringComparison.OrdinalIgnoreCase);
        if (!draft.Disabled && !cleared && string.IsNullOrWhiteSpace(draft.DefinitionJson))
            throw new ArgumentException("A customer rule needs a JSON definition, unless it only disables a default.", nameof(draft));
        if (draft.DefinitionJson is { Length: > 2_000_000 })
            throw new ArgumentException("The rule definition is too long.", nameof(draft));
        if (draft.DefinitionJson is not null)
        {
            using var parsed = JsonDocument.Parse(draft.DefinitionJson);
            if (parsed.RootElement.ValueKind != JsonValueKind.Object)
                throw new ArgumentException("The rule definition must be a JSON object.", nameof(draft));
        }

        var note = string.IsNullOrWhiteSpace(draft.Note) ? null : draft.Note.Trim();
        if (note is { Length: > 500 }) throw new ArgumentException("The note is too long.", nameof(draft));

        await using var db = _database.CreateContext();
        var hasDefault = await db.DefaultRules.AsNoTracking().AnyAsync(row => row.RuleKey == ruleKey, cancellationToken).ConfigureAwait(false);
        var problems = RuleEditorValidator.ValidateDraft(draft, hasDefault);
        if (problems.Count > 0)
            throw new ArgumentException(string.Join(" ", problems), nameof(draft));

        var now = DateTimeOffset.UtcNow;
        var max = await db.CustomerRuleVersions
            .Where(row => row.CustomerId == customerId && row.RuleKey == ruleKey)
            .MaxAsync(row => (int?)row.Version, cancellationToken)
            .ConfigureAwait(false) ?? 0;
        db.CustomerRuleVersions.Add(new CustomerRuleVersionRow
        {
            CustomerId = customerId,
            RuleKey = ruleKey,
            Version = max + 1,
            Category = draft.Category.Trim(),
            DefinitionJson = draft.DefinitionJson,
            Disabled = draft.Disabled,
            Deleted = draft.Deleted,
            Source = draft.Source,
            OverlayMode = draft.OverlayMode,
            Note = note,
            CreatedAt = now
        });
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
    }

    public Task ResetToDefaultAsync(string customerId, string ruleKey, CancellationToken cancellationToken = default)
        => ResetToDefaultAsync(customerId, ruleKey, "user", cancellationToken);

    public async Task ResetToDefaultAsync(string customerId, string ruleKey, string source, CancellationToken cancellationToken = default)
    {
        customerId = RequireCustomer(customerId);
        ruleKey = RequireKey(ruleKey);
        string category;
        await using (var db = _database.CreateContext())
        {
            var shipped = await db.DefaultRules.AsNoTracking().FirstOrDefaultAsync(row => row.RuleKey == ruleKey, cancellationToken).ConfigureAwait(false);
            if (shipped is null) return;
            category = shipped.Category;
        }
        await SaveCustomerRuleAsync(new CustomerRuleDraft(customerId, ruleKey, category, null, false, source, "Use shipped default.", "default"), cancellationToken).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<RuleVersionInfo>> GetHistoryAsync(string customerId, string ruleKey, CancellationToken cancellationToken = default)
    {
        customerId = RequireCustomer(customerId);
        ruleKey = RequireKey(ruleKey);
        await using var db = _database.CreateContext();
        var rows = await db.CustomerRuleVersions.AsNoTracking()
            .Where(row => row.CustomerId == customerId && row.RuleKey == ruleKey)
            .OrderByDescending(row => row.Version)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);
        return rows.Select(row => new RuleVersionInfo(row.Version, row.OverlayMode, row.Disabled, row.Deleted, row.Source, row.Note, row.CreatedAt, row.DefinitionJson)).ToList();
    }

    public async Task<bool> HasShippedDefaultAsync(string ruleKey, CancellationToken cancellationToken = default)
    {
        ruleKey = RequireKey(ruleKey);
        await using var db = _database.CreateContext();
        return await db.DefaultRules.AsNoTracking().AnyAsync(row => row.RuleKey == ruleKey, cancellationToken).ConfigureAwait(false);
    }

    private static bool IsUseDefault(CustomerRuleVersionRow overlay)
        => !overlay.Disabled && !overlay.Deleted
           && string.Equals(overlay.OverlayMode, "default", StringComparison.OrdinalIgnoreCase)
           && string.IsNullOrWhiteSpace(overlay.DefinitionJson);

    private static EffectiveRule Merge(DefaultRuleRow rule, CustomerRuleVersionRow? overlay)
    {
        if (overlay is null || IsUseDefault(overlay))
        {
            return new EffectiveRule(rule.RuleKey, rule.Category, rule.DefinitionJson, rule.Version, "default", true, null, null, rule.SeededAt);
        }

        if (overlay.Deleted)
        {
            return new EffectiveRule(rule.RuleKey, rule.Category, rule.DefinitionJson, rule.Version, "customer", false, overlay.Source, overlay.Note, overlay.CreatedAt);
        }

        if (overlay.Disabled)
        {
            return new EffectiveRule(rule.RuleKey, rule.Category, rule.DefinitionJson, rule.Version, "customer", false, overlay.Source, overlay.Note, overlay.CreatedAt);
        }

        return new EffectiveRule(
            rule.RuleKey,
            string.IsNullOrWhiteSpace(overlay.Category) ? rule.Category : overlay.Category,
            RuleMerger.Merge(rule.DefinitionJson, overlay.DefinitionJson, overlay.OverlayMode),
            rule.Version,
            "customer",
            true,
            overlay.Source,
            overlay.Note,
            overlay.CreatedAt);
    }

    public static string RequireCustomer(string? customerId)
    {
        var value = (customerId ?? "").Trim();
        if (value.Length is < 1 or > 64 || value.Any(ch => !(char.IsAsciiLetterOrDigit(ch) || ch is '.' or '_' or '-')))
            throw new ArgumentException("Customer id must be 1-64 letters, digits, dots, underscores, or hyphens.");
        return value;
    }

    public static string RequireKey(string? ruleKey)
    {
        var value = (ruleKey ?? "").Trim();
        if (value.Length is < 3 or > 80 || !value.Contains('.') || value.Any(ch => char.IsUpper(ch) || !(char.IsAsciiLetterOrDigit(ch) || ch is '.' or '_' or '-')))
            throw new ArgumentException("Rule key must look like category.name and use only lowercase letters, digits, dots, underscores, or hyphens.");
        return value;
    }
}
