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
        var root = document.RootElement;
        var documentVersion = 1;
        JsonElement items;
        if (root.ValueKind == JsonValueKind.Array)
        {
            items = root;
        }
        else
        {
            items = root.GetProperty("rules");
            documentVersion = ReadVersion(root);
        }

        var rules = new List<SeedRule>();
        foreach (var item in items.EnumerateArray())
        {
            var key = Text(item, "rule_key") ?? Text(item, "ruleKey") ?? "";
            var category = Text(item, "category") ?? "";
            var version = item.TryGetProperty("version", out var versionValue) && versionValue.TryGetInt32(out var itemVersion)
                ? itemVersion
                : documentVersion;
            var definition = item.TryGetProperty("definition", out var definitionValue)
                ? definitionValue.GetRawText()
                : DefinitionFromRule(item);
            if (string.IsNullOrWhiteSpace(key) || string.IsNullOrWhiteSpace(category) || version < 1)
                throw new InvalidOperationException("A default rule is missing rule_key, category, or version.");
            rules.Add(new SeedRule(key, category, version, definition));
        }

        return rules;
    }

    private static int ReadVersion(JsonElement root)
    {
        if (!root.TryGetProperty("version", out var version)) return 1;
        if (version.ValueKind == JsonValueKind.Number && version.TryGetInt32(out var number)) return number;
        var text = version.GetString();
        if (text is not null && Version.TryParse(text, out var parsed)) return Math.Max(1, parsed.Major);
        return 1;
    }

    private static string? Text(JsonElement item, string name)
        => item.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static string DefinitionFromRule(JsonElement item)
    {
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream))
        {
            writer.WriteStartObject();
            if (item.TryGetProperty("module", out var module))
            {
                writer.WritePropertyName("module");
                module.WriteTo(writer);
            }
            if (item.TryGetProperty("description", out var description))
            {
                writer.WritePropertyName("description");
                description.WriteTo(writer);
            }
            if (item.TryGetProperty("parameters", out var parameters))
            {
                writer.WritePropertyName("parameters");
                parameters.WriteTo(writer);
            }
            if (item.TryGetProperty("edge_cases", out var edges))
            {
                writer.WritePropertyName("edge_cases");
                edges.WriteTo(writer);
            }
            writer.WriteEndObject();
        }
        return System.Text.Encoding.UTF8.GetString(stream.ToArray());
    }
}
