using System.Text.Json;
using Microsoft.EntityFrameworkCore;

namespace SSReceipts.Core.Data;

public static class DefaultRuleSeeder
{
    public sealed record SeedRule(string RuleKey, string Category, int Version, string DefinitionJson);

    public static async Task ApplyEmbeddedAsync(SsReceiptsDbContext db, CancellationToken cancellationToken = default)
    {
        await using var stream = typeof(DefaultRuleSeeder).Assembly
            .GetManifestResourceStream("SSReceipts.Core.default-rules.json")
            ?? throw new InvalidOperationException("Embedded default rules are missing.");
        using var reader = new StreamReader(stream);
        var json = await reader.ReadToEndAsync(cancellationToken).ConfigureAwait(false);
        await ApplyJsonAsync(db, json, cancellationToken).ConfigureAwait(false);
    }

    public static async Task ApplyJsonAsync(SsReceiptsDbContext db, string json, CancellationToken cancellationToken = default)
    {
        var seeds = Parse(json);
        var existing = await db.DefaultRules.ToDictionaryAsync(row => row.RuleKey, cancellationToken).ConfigureAwait(false);
        var now = DateTimeOffset.UtcNow;
        foreach (var seed in seeds)
        {
            if (!existing.TryGetValue(seed.RuleKey, out var row))
            {
                db.DefaultRules.Add(new DefaultRuleRow
                {
                    RuleKey = seed.RuleKey,
                    Category = seed.Category,
                    DefinitionJson = seed.DefinitionJson,
                    Version = seed.Version,
                    SeededAt = now
                });
                continue;
            }

            if (seed.Version > row.Version)
            {
                row.Category = seed.Category;
                row.DefinitionJson = seed.DefinitionJson;
                row.Version = seed.Version;
                row.SeededAt = now;
            }
        }

        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
    }

    public static IReadOnlyList<SeedRule> Parse(string json)
    {
        using var document = JsonDocument.Parse(json);
        var rules = new List<SeedRule>();
        foreach (var item in document.RootElement.EnumerateArray())
        {
            var key = item.GetProperty("ruleKey").GetString() ?? "";
            var category = item.GetProperty("category").GetString() ?? "";
            var version = item.GetProperty("version").GetInt32();
            var definition = item.GetProperty("definition").GetRawText();
            if (string.IsNullOrWhiteSpace(key) || string.IsNullOrWhiteSpace(category) || version < 1)
                throw new InvalidOperationException("A default rule is missing ruleKey, category, or version.");
            rules.Add(new SeedRule(key, category, version, definition));
        }

        return rules;
    }
}
