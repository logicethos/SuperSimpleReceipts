using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using SSReceipts.Core.Agent;

namespace SSReceipts.Core.Rules;

public sealed record RuleChangeRequest(
    string Action,
    string RuleKey,
    string? Category = null,
    string? Module = null,
    string? MatchPattern = null,
    string? KashFlowCode = null,
    string? Supplier = null,
    string? VatRate = null,
    string? Mode = null,
    string? Description = null,
    string? Note = null);

public static class RuleEditorValidator
{
    public static IReadOnlyList<string> ValidateDraft(CustomerRuleDraft draft, bool hasShippedDefault)
    {
        var errors = new List<string>();
        if (draft.Deleted || (draft.Disabled && string.IsNullOrWhiteSpace(draft.DefinitionJson)))
            return errors;
        if (string.Equals(draft.OverlayMode, "default", StringComparison.OrdinalIgnoreCase) && string.IsNullOrWhiteSpace(draft.DefinitionJson))
        {
            if (!hasShippedDefault) errors.Add("Mode default only applies to a shipped rule.");
            return errors;
        }

        string? module = null;
        if (!string.IsNullOrWhiteSpace(draft.DefinitionJson))
        {
            try
            {
                var root = JsonNode.Parse(draft.DefinitionJson) as JsonObject;
                if (root is null)
                {
                    errors.Add("The rule definition must be a JSON object.");
                    return errors;
                }
                module = root["module"]?.GetValue<string>();
                var mode = draft.OverlayMode ?? root["overlay_mode"]?.GetValue<string>();
                if (mode is not null && mode is not ("default" or "extend" or "data" or "override"))
                    errors.Add("Mode must be default, extend, data, or override.");
                if (root["parameters"] is JsonObject parameters)
                {
                    foreach (var pair in parameters)
                    {
                        if (IsVatField(pair.Key))
                            errors.AddRange(ValidateVat(pair.Key, JsonText(pair.Value)));
                        if (IsPatternField(pair.Key))
                            errors.AddRange(ValidatePattern(pair.Key, JsonText(pair.Value)));
                    }
                }
            }
            catch (JsonException)
            {
                errors.Add("The rule definition is not valid JSON.");
                return errors;
            }
        }

        if (!hasShippedDefault && string.IsNullOrWhiteSpace(module))
            errors.Add("A module is required.");
        return errors;
    }

    public static IReadOnlyList<string> ValidateFields(string? ruleKey, string? category, string? module, string? matchPattern, string? vatRate, string? mode, bool hasShippedDefault, bool deleting, bool disablingOnly)
    {
        var errors = new List<string>();
        try { RuleStore.RequireKey(ruleKey); }
        catch (ArgumentException ex) { errors.Add(ex.Message); }
        if (string.IsNullOrWhiteSpace(category)) errors.Add("A category is required.");
        if (deleting || disablingOnly) return errors;
        if (mode is not ("default" or "extend" or "data" or "override"))
            errors.Add("Mode must be default, extend, data, or override.");
        if (!hasShippedDefault && string.IsNullOrWhiteSpace(module))
            errors.Add("A module is required.");
        if (mode == "default" && !hasShippedDefault)
            errors.Add("Mode default only applies to a shipped rule.");
        errors.AddRange(ValidatePattern("match pattern", matchPattern));
        errors.AddRange(ValidateVat("VAT", vatRate));
        return errors;
    }

    private static IEnumerable<string> ValidateVat(string name, string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) yield break;
        var text = value.Trim();
        var percent = text.EndsWith('%');
        var number = percent ? text[..^1].Trim() : text;
        if (!decimal.TryParse(number, System.Globalization.NumberStyles.Number, System.Globalization.CultureInfo.InvariantCulture, out var rate))
        {
            if (text.All(ch => char.IsAsciiLetterOrDigit(ch) || ch is '_' or '.' or ':')) yield break;
            yield return $"{name} must be a VAT fraction from 0 to 1, a percent such as 20%, or a settings token.";
            yield break;
        }
        if (percent)
        {
            if (rate < 0 || rate > 100) yield return $"{name} percent must be from 0 to 100.";
            yield break;
        }
        if (rate < 0 || rate > 1) yield return $"{name} must be from 0 to 1, or written as a percent such as 20%.";
    }

    private static IEnumerable<string> ValidatePattern(string name, string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) yield break;
        string? error = null;
        try
        {
            _ = new Regex(value, RegexOptions.None, TimeSpan.FromMilliseconds(250));
        }
        catch (ArgumentException)
        {
            error = $"{name} is not a valid regular expression.";
        }
        if (error is not null) yield return error;
    }

    private static bool IsVatField(string key)
        => key.Contains("vat", StringComparison.OrdinalIgnoreCase) && key.Contains("rate", StringComparison.OrdinalIgnoreCase)
           || key is "standard_rate";

    private static bool IsPatternField(string key)
        => key is "match_pattern" or "pattern";

    private static string? JsonText(JsonNode? node)
    {
        if (node is null) return null;
        if (node is JsonValue value)
        {
            if (value.TryGetValue<string>(out var text)) return text;
            return value.ToJsonString();
        }
        return null;
    }
}

public static class RuleProjection
{
    public static string WriteDefinition(string? existingJson, string? module, string? description, string? matchPattern, string? kashFlowCode, string? supplier, string? vatRate, string mode)
    {
        var root = string.IsNullOrWhiteSpace(existingJson) ? new JsonObject() : JsonNode.Parse(existingJson)?.AsObject() ?? new JsonObject();
        if (!string.IsNullOrWhiteSpace(module)) root["module"] = module.Trim();
        if (!string.IsNullOrWhiteSpace(description)) root["description"] = description.Trim();
        root["overlay_mode"] = mode;
        var parameters = root["parameters"] as JsonObject ?? new JsonObject();
        root["parameters"] = parameters;
        Set(parameters, "match_pattern", matchPattern);
        Set(parameters, "kashflow_code", kashFlowCode);
        Set(parameters, "supplier_code", supplier);
        Set(parameters, "vat_rate", vatRate);
        return root.ToJsonString();
    }

    public static (string Module, string Description, string MatchPattern, string KashFlowCode, string Supplier, string VatRate, string Mode) Read(string? definitionJson, string fallbackMode)
    {
        if (string.IsNullOrWhiteSpace(definitionJson))
            return ("", "", "", "", "", "", fallbackMode);
        var root = JsonNode.Parse(definitionJson) as JsonObject;
        if (root is null) return ("", "", "", "", "", "", fallbackMode);
        var parameters = root["parameters"] as JsonObject;
        var mode = root["overlay_mode"]?.GetValue<string>();
        if (string.IsNullOrWhiteSpace(mode)) mode = fallbackMode;
        return (
            root["module"]?.GetValue<string>() ?? "",
            root["description"]?.GetValue<string>() ?? "",
            First(parameters, "match_pattern", "pattern"),
            First(parameters, "kashflow_code", "nominal_code", "nominal"),
            First(parameters, "supplier_code", "supplier"),
            First(parameters, "vat_rate", "standard_rate"),
            mode!);
    }

    public static string Format(string ruleKey, string module, string mode, bool enabled, string matchPattern, string kashFlowCode, string supplier, string vatRate)
        => string.Join("\n", new[]
        {
            ruleKey,
            "module: " + (string.IsNullOrWhiteSpace(module) ? "(shipped)" : module),
            "mode: " + mode,
            "enabled: " + (enabled ? "yes" : "no"),
            "match: " + matchPattern,
            "kashflow: " + kashFlowCode,
            "supplier: " + supplier,
            "vat: " + vatRate
        });

    private static void Set(JsonObject parameters, string key, string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return;
        parameters[key] = value.Trim();
    }

    private static string First(JsonObject? parameters, params string[] keys)
    {
        if (parameters is null) return "";
        foreach (var key in keys)
        {
            var text = parameters[key] switch
            {
                JsonValue value when value.TryGetValue<string>(out var s) => s,
                JsonValue value => value.ToJsonString(),
                _ => null
            };
            if (!string.IsNullOrWhiteSpace(text)) return text;
        }
        return "";
    }
}

public static class RuleBookFiles
{
    public static string Export(IEnumerable<(string RuleKey, string Category, string? DefinitionJson, string Mode, bool Enabled)> rules, string layer)
    {
        var array = new JsonArray();
        foreach (var rule in rules)
        {
            var node = string.IsNullOrWhiteSpace(rule.DefinitionJson)
                ? new JsonObject()
                : JsonNode.Parse(rule.DefinitionJson)?.AsObject() ?? new JsonObject();
            node["rule_key"] = rule.RuleKey;
            node["category"] = rule.Category;
            node["overlay_mode"] = rule.Mode;
            node["enabled"] = rule.Enabled;
            array.Add(node);
        }
        var root = new JsonObject
        {
            ["version"] = "1.0",
            ["layer"] = layer,
            ["rules"] = array
        };
        return root.ToJsonString(new JsonSerializerOptions { WriteIndented = true });
    }

    public static IReadOnlyList<(string RuleKey, string Category, string Mode, string DefinitionJson)> Read(string json)
    {
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        var rules = root.ValueKind == JsonValueKind.Array ? root : root.GetProperty("rules");
        var list = new List<(string, string, string, string)>();
        foreach (var rule in rules.EnumerateArray())
        {
            var key = rule.GetProperty("rule_key").GetString() ?? "";
            var category = rule.TryGetProperty("category", out var categoryValue) ? categoryValue.GetString() ?? "overlay" : "overlay";
            var mode = rule.TryGetProperty("overlay_mode", out var modeValue) ? modeValue.GetString() ?? "extend" : "extend";
            if (mode is not ("extend" or "data" or "override" or "default"))
                throw new InvalidOperationException($"Overlay mode '{mode}' on {key} is not default, extend, data, or override.");
            list.Add((key, category, mode, rule.GetRawText()));
        }
        return list;
    }
}

public static class RuleChangeProposal
{
    public static async Task<AgentMutation> BuildAsync(IRuleStore store, string customerId, RuleChangeRequest request, CancellationToken cancellationToken = default)
    {
        var action = request.Action.Trim().ToLowerInvariant();
        if (action is not ("add" or "edit" or "disable" or "delete"))
            throw new ArgumentException("Action must be add, edit, disable, or delete.");
        var key = RuleStore.RequireKey(request.RuleKey);
        var book = await store.GetEffectiveAsync(customerId, includeDisabled: true, cancellationToken).ConfigureAwait(false);
        var current = book.FirstOrDefault(rule => rule.RuleKey == key);
        var hasDefault = await store.HasShippedDefaultAsync(key, cancellationToken).ConfigureAwait(false);
        if (action == "add" && current is not null)
            throw new ArgumentException($"{key} is already in the rule book. Edit it instead.");
        if (action != "add" && current is null && !hasDefault)
            throw new ArgumentException($"{key} is not in the rule book.");

        var read = RuleProjection.Read(current?.DefinitionJson, current?.Layer == "default" ? "default" : "extend");
        var before = current is null
            ? "(none)"
            : RuleProjection.Format(key, read.Module, read.Mode, current.Enabled, read.MatchPattern, read.KashFlowCode, read.Supplier, read.VatRate);

        CustomerRuleDraft draft;
        string after;
        string title;
        if (action == "disable")
        {
            draft = new CustomerRuleDraft(customerId, key, request.Category ?? current?.Category ?? key.Split('.')[0], null, true, "agent", request.Note ?? "Disabled by the assistant.");
            after = RuleProjection.Format(key, read.Module, read.Mode, false, read.MatchPattern, read.KashFlowCode, read.Supplier, read.VatRate);
            title = "Disable rule";
        }
        else if (action == "delete")
        {
            draft = new CustomerRuleDraft(customerId, key, request.Category ?? current?.Category ?? key.Split('.')[0], null, false, "agent", request.Note ?? "Deleted by the assistant.", Deleted: true);
            after = key + "\n(deleted from this customer's book. The shipped default row is kept.)";
            title = "Delete rule";
        }
        else
        {
            var mode = request.Mode ?? (action == "add" || read.Mode == "default" ? "extend" : read.Mode);
            var module = request.Module ?? read.Module;
            var pattern = request.MatchPattern ?? read.MatchPattern;
            var code = request.KashFlowCode ?? read.KashFlowCode;
            var supplier = request.Supplier ?? read.Supplier;
            var vat = request.VatRate ?? read.VatRate;
            var description = request.Description ?? read.Description;
            var definition = RuleProjection.WriteDefinition(current?.DefinitionJson, module, description, pattern, code, supplier, vat, mode);
            draft = new CustomerRuleDraft(customerId, key, request.Category ?? current?.Category ?? key.Split('.')[0], definition, false, "agent", request.Note ?? "Proposed by the assistant.", mode);
            after = RuleProjection.Format(key, module, mode, true, pattern, code, supplier, vat);
            title = action == "add" ? "Add rule" : "Edit rule";
        }

        var problems = RuleEditorValidator.ValidateDraft(draft, hasDefault);
        if (problems.Count > 0) throw new ArgumentException(string.Join(" ", problems));
        return new AgentMutation("save_customer_rule", title, key, Rule: draft, Before: before, After: after);
    }
}
