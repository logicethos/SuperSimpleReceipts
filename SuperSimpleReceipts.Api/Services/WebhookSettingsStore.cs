using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using SuperSimpleReceipts.Api.Models;

namespace SuperSimpleReceipts.Api.Services;

/// <summary>
/// Effective webhook target. A URL saved in <c>app_config</c> replaces <c>Webhook:Url</c> and <c>Webhook:Secret</c>.
/// <see cref="ToString"/> leaves the secret out so an accidental log of this object does not record it.
/// </summary>
public sealed class WebhookSettings
{
    public const string StoredSource = "stored";
    public const string AppSettingsSource = "appsettings";
    public const string NoneSource = "none";

    public string? Url { get; init; }
    public string? Secret { get; init; }
    public string Source { get; init; } = NoneSource;

    public bool SecretSet => !string.IsNullOrEmpty(Secret);
    public bool Enabled => !string.IsNullOrWhiteSpace(Url);

    public override string ToString()
        => $"WebhookSettings {{ Url = {Url}, SecretSet = {SecretSet}, Source = {Source} }}";

    public static void ValidateUrl(string? url)
    {
        if (!IsAbsoluteHttp(url))
            throw new ArgumentException("Webhook URL must be an absolute http or https URL.");
    }

    public static bool IsAbsoluteHttp(string? url)
    {
        return !string.IsNullOrWhiteSpace(url)
            && Uri.TryCreate(url.Trim(), UriKind.Absolute, out var uri)
            && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps);
    }
}

/// <summary>
/// Reads and writes webhook URL and secret. Stored rows live in <c>app_config</c> and survive restarts.
/// </summary>
public sealed class WebhookSettingsStore
{
    public const string UrlKey = "webhook.url";
    public const string SecretKey = "webhook.secret";

    private readonly IServiceScopeFactory _scopes;
    private readonly IConfiguration _configuration;

    public WebhookSettingsStore(IServiceScopeFactory scopes, IConfiguration configuration)
    {
        _scopes = scopes;
        _configuration = configuration;
    }

    public async Task<WebhookSettings> GetEffectiveAsync(CancellationToken cancellationToken = default)
    {
        var stored = await ReadStoredAsync(cancellationToken);
        if (stored.HasUrl)
        {
            return new WebhookSettings
            {
                Url = NormalizeUrl(stored.Url),
                Secret = NormalizeSecret(stored.Secret),
                Source = WebhookSettings.StoredSource
            };
        }

        var url = NormalizeUrl(_configuration["Webhook:Url"]);
        var secret = NormalizeSecret(_configuration["Webhook:Secret"]);
        return new WebhookSettings
        {
            Url = url,
            Secret = secret,
            Source = url == null && secret == null
                ? WebhookSettings.NoneSource
                : WebhookSettings.AppSettingsSource
        };
    }

    public async Task SetAsync(string url, string? secret, CancellationToken cancellationToken = default)
    {
        WebhookSettings.ValidateUrl(url);
        var trimmedUrl = url.Trim();
        var storedSecret = secret ?? "";

        await using var scope = _scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        await UpsertAsync(db, UrlKey, trimmedUrl, cancellationToken);
        await UpsertAsync(db, SecretKey, storedSecret, cancellationToken);
        await db.SaveChangesAsync(cancellationToken);
    }

    public async Task ClearAsync(CancellationToken cancellationToken = default)
    {
        await using var scope = _scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var rows = await db.AppConfigs
            .Where(row => row.Key == UrlKey || row.Key == SecretKey)
            .ToListAsync(cancellationToken);
        if (rows.Count == 0) return;
        db.AppConfigs.RemoveRange(rows);
        await db.SaveChangesAsync(cancellationToken);
    }

    private async Task<(bool HasUrl, string? Url, string? Secret)> ReadStoredAsync(CancellationToken cancellationToken)
    {
        await using var scope = _scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var rows = await db.AppConfigs
            .Where(row => row.Key == UrlKey || row.Key == SecretKey)
            .ToListAsync(cancellationToken);
        var urlRow = rows.FirstOrDefault(row => row.Key == UrlKey);
        var secretRow = rows.FirstOrDefault(row => row.Key == SecretKey);
        return (urlRow != null, urlRow?.Value, secretRow?.Value);
    }

    private static async Task UpsertAsync(AppDbContext db, string key, string value, CancellationToken cancellationToken)
    {
        var row = await db.AppConfigs.FindAsync(new object[] { key }, cancellationToken);
        if (row == null)
            db.AppConfigs.Add(new AppConfig { Key = key, Value = value });
        else
            row.Value = value;
    }

    private static string? NormalizeUrl(string? url)
        => string.IsNullOrWhiteSpace(url) ? null : url.Trim();

    private static string? NormalizeSecret(string? secret)
        => string.IsNullOrEmpty(secret) ? null : secret;
}
