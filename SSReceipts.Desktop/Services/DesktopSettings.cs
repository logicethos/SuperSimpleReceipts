using System.Text.Json;
using SSReceipts.Core.Data;

namespace SSReceipts.Desktop.Services;

public sealed class DesktopSettings
{
    public string ReceiptsApiUrl { get; set; } = "http://127.0.0.1:5270";
    public string CustomerId { get; set; } = "local";
    public string Transport { get; set; } = "bridge";
    public string AgentBaseUrl { get; set; } = "";
    public string ModelId { get; set; } = "";
    public string OAuthClientId { get; set; } = "";
    public string OAuthScope { get; set; } = "agent:*";
    public string OAuthRedirectUri { get; set; } = "";

    public static DesktopSettings Load()
    {
        var settings = new DesktopSettings();
        try
        {
            if (File.Exists(AppPaths.SettingsFile))
            {
                var loaded = JsonSerializer.Deserialize<DesktopSettings>(File.ReadAllText(AppPaths.SettingsFile));
                if (loaded is not null) settings = loaded;
            }
        }
        catch (JsonException)
        {
            settings = new DesktopSettings();
        }

        settings.ReceiptsApiUrl = First(Environment.GetEnvironmentVariable("SSRECEIPTS_API_URL"), settings.ReceiptsApiUrl, "http://127.0.0.1:5270");
        settings.CustomerId = First(Environment.GetEnvironmentVariable("SSRECEIPTS_CUSTOMER_ID"), settings.CustomerId, "local");
        settings.AgentBaseUrl = First(Environment.GetEnvironmentVariable("SSRECEIPTS_AGENT_URL"), settings.AgentBaseUrl, "");
        settings.ModelId = First(Environment.GetEnvironmentVariable("SSRECEIPTS_MODEL"), settings.ModelId, "");
        settings.OAuthClientId = First(Environment.GetEnvironmentVariable("SSRECEIPTS_CURSOR_OAUTH_CLIENT_ID"), settings.OAuthClientId, "");
        settings.OAuthScope = First(Environment.GetEnvironmentVariable("SSRECEIPTS_CURSOR_OAUTH_SCOPE"), settings.OAuthScope, "agent:*");
        settings.OAuthRedirectUri = First(Environment.GetEnvironmentVariable("SSRECEIPTS_CURSOR_OAUTH_REDIRECT_URI"), settings.OAuthRedirectUri, "");
        var transport = Environment.GetEnvironmentVariable("SSRECEIPTS_AGENT_TRANSPORT");
        if (!string.IsNullOrWhiteSpace(transport)) settings.Transport = transport.Trim();
        return settings;
    }

    public void Save()
    {
        Directory.CreateDirectory(AppPaths.DataDirectory);
        var json = JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true });
        File.WriteAllText(AppPaths.SettingsFile, json);
    }

    private static string First(string? env, string current, string fallback)
    {
        if (!string.IsNullOrWhiteSpace(env)) return env.Trim();
        return string.IsNullOrWhiteSpace(current) ? fallback : current;
    }
}
