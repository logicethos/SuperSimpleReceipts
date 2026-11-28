using System.Text.Json;

namespace SSReceipts.Core.Rules;

public static class OverlayImporter
{
    public static async Task<int> ImportFileAsync(IRuleStore store, string customerId, string path, CancellationToken cancellationToken = default)
    {
        var json = await File.ReadAllTextAsync(path, cancellationToken).ConfigureAwait(false);
        return await ImportJsonAsync(store, customerId, json, cancellationToken).ConfigureAwait(false);
    }

    public static async Task<int> ImportJsonAsync(IRuleStore store, string customerId, string json, CancellationToken cancellationToken = default)
    {
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        var rules = root.ValueKind == JsonValueKind.Array ? root : root.GetProperty("rules");
        var count = 0;
        foreach (var rule in rules.EnumerateArray())
        {
            var key = rule.GetProperty("rule_key").GetString() ?? "";
            var category = rule.TryGetProperty("category", out var categoryValue) ? categoryValue.GetString() ?? "overlay" : "overlay";
            var mode = rule.TryGetProperty("overlay_mode", out var modeValue) ? modeValue.GetString() : "extend";
            if (mode is not ("extend" or "data" or "override"))
                throw new InvalidOperationException($"Overlay mode '{mode}' on {key} is not extend, data, or override.");
            var definition = BuildDefinition(rule, mode!);
            await store.SaveCustomerRuleAsync(new CustomerRuleDraft(
                customerId,
                key,
                category,
                definition,
                false,
                "import",
                null,
                mode), cancellationToken).ConfigureAwait(false);
            count++;
        }
        return count;
    }

    private static string BuildDefinition(JsonElement rule, string mode)
    {
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream))
        {
            writer.WriteStartObject();
            writer.WriteString("overlay_mode", mode);
            foreach (var name in new[] { "description", "parameters", "examples", "sources", "module" })
            {
                if (!rule.TryGetProperty(name, out var value)) continue;
                writer.WritePropertyName(name);
                value.WriteTo(writer);
            }
            writer.WriteEndObject();
        }
        return System.Text.Encoding.UTF8.GetString(stream.ToArray());
    }
}
