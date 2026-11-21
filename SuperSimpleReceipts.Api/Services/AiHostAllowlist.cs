using System;
using System.Collections.Generic;

namespace SuperSimpleReceipts.Api.Services;

/// <summary>
/// Restricts outbound AI HTTP hosts to known providers (SSRF defense).
/// </summary>
public static class AiHostAllowlist
{
    private static readonly HashSet<string> AllowedHosts = new(StringComparer.OrdinalIgnoreCase)
    {
        "generativelanguage.googleapis.com",
        "api.x.ai",
        "api.openai.com",
        "api.anthropic.com",
    };

    private static readonly Dictionary<string, string> DefaultHostsByProvider =
        new(StringComparer.OrdinalIgnoreCase)
        {
            ["Google"] = "https://generativelanguage.googleapis.com",
            ["Gemini"] = "https://generativelanguage.googleapis.com",
            ["X.AI"] = "https://api.x.ai",
            ["XAI"] = "https://api.x.ai",
            ["Grok"] = "https://api.x.ai",
            ["OpenAI"] = "https://api.openai.com",
            ["Anthropic"] = "https://api.anthropic.com",
        };

    public static bool IsAllowed(string? hostUrl)
    {
        if (string.IsNullOrWhiteSpace(hostUrl)) return false;
        if (!Uri.TryCreate(hostUrl.Trim(), UriKind.Absolute, out var uri)) return false;
        if (uri.Scheme != Uri.UriSchemeHttps) return false;
        if (!string.IsNullOrEmpty(uri.UserInfo)) return false;
        if (uri.IsLoopback) return false;
        return AllowedHosts.Contains(uri.Host);
    }

    /// <summary>
    /// Normalize a client-supplied host to an allowlisted HTTPS origin, or fall back by provider.
    /// Returns null when neither the URL nor the provider maps to a safe host.
    /// </summary>
    public static string? ResolveSafeHost(string? hostUrl, string? providerName)
    {
        if (IsAllowed(hostUrl))
        {
            var uri = new Uri(hostUrl!.Trim());
            return $"{uri.Scheme}://{uri.Host}";
        }

        if (!string.IsNullOrWhiteSpace(providerName))
        {
            foreach (var kv in DefaultHostsByProvider)
            {
                if (providerName.Contains(kv.Key, StringComparison.OrdinalIgnoreCase))
                    return kv.Value;
            }
        }

        return null;
    }
}
