using System.Text.Json;
using System.Text.Json.Nodes;

namespace SSReceipts.Core.Rules;

/// <summary>
/// Merges a default rule with a customer overlay.
/// extend deep-merges parameters and the overlay wins.
/// data replaces a default parameter whose value is "customer_overlay" with the overlay table.
/// override replaces named parameters without deep-merging them.
/// </summary>
public static class RuleMerger
{
    public const string Placeholder = "customer_overlay";

    public static string Merge(string defaultDefinitionJson, string? overlayDefinitionJson, string? overlayMode)
    {
        var defaults = JsonNode.Parse(defaultDefinitionJson)?.AsObject()
            ?? throw new InvalidOperationException("A default rule definition is not a JSON object.");
        if (string.IsNullOrWhiteSpace(overlayDefinitionJson)) return defaults.ToJsonString();

        var overlay = JsonNode.Parse(overlayDefinitionJson)?.AsObject()
            ?? throw new InvalidOperationException("An overlay definition is not a JSON object.");
        var mode = (overlayMode ?? overlay["overlay_mode"]?.GetValue<string>() ?? "extend").Trim().ToLowerInvariant();
        var merged = defaults.DeepClone().AsObject();
        var overlayParameters = overlay["parameters"] as JsonObject;

        if (mode == "data")
        {
            var table = overlayParameters?.DeepClone() ?? new JsonObject();
            if (merged["parameters"] is JsonNode parameters)
                ReplacePlaceholders(parameters, table);
        }
        else if (mode == "override")
        {
            // TODO: the spec names override as "replace a default parameter". No shipped overlay uses it.
            var parameters = merged["parameters"] as JsonObject ?? new JsonObject();
            merged["parameters"] = parameters;
            if (overlayParameters is not null)
            {
                foreach (var pair in overlayParameters)
                    parameters[pair.Key] = pair.Value?.DeepClone();
            }
        }
        else
        {
            var parameters = merged["parameters"] as JsonObject ?? new JsonObject();
            merged["parameters"] = parameters;
            if (overlayParameters is not null)
                DeepMerge(parameters, overlayParameters);
        }

        var overlayDescription = overlay["description"]?.GetValue<string>();
        var defaultDescription = merged["description"]?.GetValue<string>();
        if (!string.IsNullOrWhiteSpace(overlayDescription))
        {
            merged["description"] = string.IsNullOrWhiteSpace(defaultDescription)
                ? overlayDescription
                : defaultDescription + "\n\n" + overlayDescription;
        }

        if (overlay["examples"] is JsonNode examples) merged["examples"] = examples.DeepClone();
        merged["overlay_mode"] = mode;
        return merged.ToJsonString();
    }

    public static JsonObject ParametersOf(string? definitionJson)
    {
        if (string.IsNullOrWhiteSpace(definitionJson)) return new JsonObject();
        var root = JsonNode.Parse(definitionJson) as JsonObject;
        return root?["parameters"] as JsonObject ?? new JsonObject();
    }

    private static void DeepMerge(JsonObject target, JsonObject overlay)
    {
        foreach (var pair in overlay)
        {
            if (pair.Value is JsonObject overlayObject && target[pair.Key] is JsonObject existing)
            {
                var copy = existing.DeepClone().AsObject();
                DeepMerge(copy, overlayObject);
                target[pair.Key] = copy;
            }
            else
            {
                target[pair.Key] = pair.Value?.DeepClone();
            }
        }
    }

    private static void ReplacePlaceholders(JsonNode node, JsonNode table)
    {
        if (node is JsonObject obj)
        {
            foreach (var key in obj.Select(pair => pair.Key).ToList())
            {
                if (IsPlaceholder(obj[key])) obj[key] = table.DeepClone();
                else if (obj[key] is JsonObject or JsonArray) ReplacePlaceholders(obj[key]!, table);
            }
        }
        else if (node is JsonArray array)
        {
            for (var i = 0; i < array.Count; i++)
            {
                if (IsPlaceholder(array[i])) array[i] = table.DeepClone();
                else if (array[i] is JsonObject or JsonArray) ReplacePlaceholders(array[i]!, table);
            }
        }
    }

    private static bool IsPlaceholder(JsonNode? node)
        => node is JsonValue value && value.TryGetValue<string>(out var text) && text == Placeholder;
}
