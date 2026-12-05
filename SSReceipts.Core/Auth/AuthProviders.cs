using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace SSReceipts.Core.Auth;

public sealed record AuthStatus(bool SignedIn, string Label, string Kind);

public interface IAuthProvider
{
    string Kind { get; }
    Task<AuthStatus> GetStatusAsync(CancellationToken cancellationToken = default);
    Task SignOutAsync(CancellationToken cancellationToken = default);
    Task<string?> GetAccessTokenAsync(CancellationToken cancellationToken = default);
}

public sealed class ApiKeyAuthProvider : IAuthProvider
{
    public const string Account = "cursor-api-key";
    private readonly ISecretStore _secrets;

    public ApiKeyAuthProvider(ISecretStore secrets) => _secrets = secrets;

    public string Kind => "apikey";

    public async Task<AuthStatus> GetStatusAsync(CancellationToken cancellationToken = default)
    {
        var saved = await _secrets.GetAsync(Account, cancellationToken).ConfigureAwait(false);
        if (!string.IsNullOrWhiteSpace(saved))
            return new AuthStatus(true, "API key saved in the credential store", Kind);
        if (!string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("CURSOR_API_KEY")))
            return new AuthStatus(true, "API key from CURSOR_API_KEY", Kind);
        return new AuthStatus(false, "Not signed in", Kind);
    }

    public async Task SaveAsync(string apiKey, CancellationToken cancellationToken = default)
    {
        var trimmed = apiKey.Trim();
        if (trimmed.Length < 8) throw new ArgumentException("Enter the API key from the Cursor dashboard.");
        await _secrets.SetAsync(Account, trimmed, cancellationToken).ConfigureAwait(false);
    }

    public async Task<string?> GetAccessTokenAsync(CancellationToken cancellationToken = default)
    {
        var saved = await _secrets.GetAsync(Account, cancellationToken).ConfigureAwait(false);
        if (!string.IsNullOrWhiteSpace(saved)) return saved.Trim();
        var env = Environment.GetEnvironmentVariable("CURSOR_API_KEY");
        return string.IsNullOrWhiteSpace(env) ? null : env.Trim();
    }

    public Task SignOutAsync(CancellationToken cancellationToken = default)
        => _secrets.DeleteAsync(Account, cancellationToken);
}

/// <summary>
/// Cursor publishes an OAuth 2.0 authorization-code flow with PKCE for registered
/// applications: https://cursor.com/docs/security/oauth-applications
/// Authorize: https://cursor.com/oauth/authorize
/// Token: https://api2.cursor.sh/oauth/applications/token
///
/// TODO: There is no public client id for SSReceipts. OAuth applications are partner-only,
/// and the token endpoint requires HTTP Basic client_id:client_secret. This provider
/// refuses to run until the user supplies both. Do not invent a client id.
/// TODO: Cursor.auth.login() in the TypeScript SDK mints a user API key through a browser
/// login. That login URL is not a documented HTTP API, so this provider does not call it.
/// TODO: The published scope example is agent:*. "Sign in to the Cursor CLI and SDK" is
/// not an OAuth scope. The SDK bridge still requires a user or service-account API key
/// on options.api_key. An OAuth access token is stored here, and is not sent to the
/// bridge unless that is documented later.
/// TODO: Redirect URIs must match a registered URI exactly (at most 10). HTTP is allowed
/// for localhost during development. A random 127.0.0.1 port only works when that exact
/// URI is registered. Set SSRECEIPTS_CURSOR_OAUTH_REDIRECT_URI to pin it.
/// </summary>
public sealed class CursorOAuthAuthProvider : IAuthProvider
{
    public const string AuthorizeEndpoint = "https://cursor.com/oauth/authorize";
    public const string TokenEndpoint = "https://api2.cursor.sh/oauth/applications/token";
    public const string RevokeEndpoint = "https://api2.cursor.sh/oauth/revoke";
    public const string SecretAccount = "cursor-oauth-client-secret";
    public const string GrantAccount = "cursor-oauth-grant";

    private readonly ISecretStore _secrets;
    private readonly HttpClient _http;
    private readonly Func<OAuthClientSettings> _settings;
    private readonly Func<string, Task> _openBrowser;

    public CursorOAuthAuthProvider(ISecretStore secrets, HttpClient http, Func<OAuthClientSettings> settings, Func<string, Task>? openBrowser = null)
    {
        _secrets = secrets;
        _http = http;
        _settings = settings;
        _openBrowser = openBrowser ?? DefaultBrowser;
    }

    public string Kind => "oauth";

    public async Task<AuthStatus> GetStatusAsync(CancellationToken cancellationToken = default)
    {
        var grant = await ReadGrantAsync(cancellationToken).ConfigureAwait(false);
        if (grant is null) return new AuthStatus(false, "OAuth not connected", Kind);
        var who = string.IsNullOrWhiteSpace(grant.Email) ? "Cursor account" : grant.Email;
        return new AuthStatus(true, $"OAuth token stored for {who}", Kind);
    }

    public async Task SignInAsync(CancellationToken cancellationToken = default)
    {
        var settings = _settings();
        if (string.IsNullOrWhiteSpace(settings.ClientId))
            throw new InvalidOperationException("Cursor has not published a client id for this app. Register an OAuth application (partner access) and set the client id. No client id is built in.");
        var secret = settings.ClientSecret;
        if (string.IsNullOrWhiteSpace(secret))
            secret = await _secrets.GetAsync(SecretAccount, cancellationToken).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(secret))
            throw new InvalidOperationException("The token endpoint requires the OAuth client secret. Save it in the credential store. It is not built in.");
        if (!string.IsNullOrWhiteSpace(settings.ClientSecret))
            await _secrets.SetAsync(SecretAccount, settings.ClientSecret.Trim(), cancellationToken).ConfigureAwait(false);

        var (verifier, challenge) = Pkce.Create();
        var state = Pkce.Base64Url(RandomNumberGenerator.GetBytes(32));
        var redirect = await WaitForCodeAsync(settings.RedirectUri, state, settings.ClientId, settings.Scope, challenge, cancellationToken).ConfigureAwait(false);
        var grant = await ExchangeAsync(settings.ClientId.Trim(), secret.Trim(), verifier, redirect.Code, redirect.RedirectUri, cancellationToken).ConfigureAwait(false);
        await _secrets.SetAsync(GrantAccount, JsonSerializer.Serialize(grant), cancellationToken).ConfigureAwait(false);
    }

    public async Task<string?> GetAccessTokenAsync(CancellationToken cancellationToken = default)
    {
        var grant = await ReadGrantAsync(cancellationToken).ConfigureAwait(false);
        if (grant is null) return null;
        if (grant.ExpiresAt > DateTimeOffset.UtcNow.AddMinutes(1)) return grant.AccessToken;
        var settings = _settings();
        var secret = await _secrets.GetAsync(SecretAccount, cancellationToken).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(settings.ClientId) || string.IsNullOrWhiteSpace(secret) || string.IsNullOrWhiteSpace(grant.RefreshToken))
            return null;
        try
        {
            var refreshed = await RefreshAsync(settings.ClientId.Trim(), secret.Trim(), grant.RefreshToken, cancellationToken).ConfigureAwait(false);
            refreshed = refreshed with { Email = refreshed.Email ?? grant.Email };
            await _secrets.SetAsync(GrantAccount, JsonSerializer.Serialize(refreshed), cancellationToken).ConfigureAwait(false);
            return refreshed.AccessToken;
        }
        catch (HttpRequestException)
        {
            return null;
        }
    }

    public async Task SignOutAsync(CancellationToken cancellationToken = default)
    {
        var grant = await ReadGrantAsync(cancellationToken).ConfigureAwait(false);
        var settings = _settings();
        var secret = await _secrets.GetAsync(SecretAccount, cancellationToken).ConfigureAwait(false);
        if (grant?.RefreshToken is not null && !string.IsNullOrWhiteSpace(settings.ClientId) && !string.IsNullOrWhiteSpace(secret))
        {
            try { await RevokeAsync(settings.ClientId.Trim(), secret.Trim(), grant.RefreshToken, cancellationToken).ConfigureAwait(false); }
            catch (HttpRequestException) { /* Local sign-out still proceeds. */ }
        }
        await _secrets.DeleteAsync(GrantAccount, cancellationToken).ConfigureAwait(false);
    }

    private async Task<OAuthGrant?> ReadGrantAsync(CancellationToken cancellationToken)
    {
        var json = await _secrets.GetAsync(GrantAccount, cancellationToken).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(json)) return null;
        return JsonSerializer.Deserialize<OAuthGrant>(json);
    }

    private async Task<(string Code, string RedirectUri)> WaitForCodeAsync(string? configuredRedirect, string state, string clientId, string scope, string challenge, CancellationToken cancellationToken)
    {
        var (prefix, redirect) = Bind(configuredRedirect);
        using var listener = new HttpListener();
        listener.Prefixes.Add(prefix);
        listener.Start();
        var url = AuthorizeEndpoint + "?" + string.Join("&", new[]
        {
            "response_type=code",
            "client_id=" + Uri.EscapeDataString(clientId),
            "redirect_uri=" + Uri.EscapeDataString(redirect),
            "scope=" + Uri.EscapeDataString(string.IsNullOrWhiteSpace(scope) ? "agent:*" : scope),
            "state=" + Uri.EscapeDataString(state),
            "code_challenge=" + Uri.EscapeDataString(challenge),
            "code_challenge_method=S256"
        });
        await _openBrowser(url).ConfigureAwait(false);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromMinutes(5));
        var context = await listener.GetContextAsync().WaitAsync(timeout.Token).ConfigureAwait(false);
        var query = context.Request.Url?.Query ?? "";
        var parsed = ParseQuery(query);
        var body = Encoding.UTF8.GetBytes("<html><body><p>You can close this window and return to SSReceipts.</p></body></html>");
        context.Response.ContentType = "text/html";
        context.Response.ContentLength64 = body.Length;
        await context.Response.OutputStream.WriteAsync(body, timeout.Token).ConfigureAwait(false);
        context.Response.Close();
        if (!parsed.TryGetValue("state", out var returned) || !string.Equals(returned, state, StringComparison.Ordinal))
            throw new InvalidOperationException("The OAuth state did not match. Sign-in was discarded.");
        if (parsed.TryGetValue("error", out var error))
            throw new InvalidOperationException(error == "access_denied" ? "Cursor sign-in was declined." : "Cursor returned an OAuth error.");
        if (!parsed.TryGetValue("code", out var code) || string.IsNullOrWhiteSpace(code))
            throw new InvalidOperationException("Cursor did not return an authorization code.");
        return (code, redirect);
    }

    private static (string Prefix, string Redirect) Bind(string? configured)
    {
        if (!string.IsNullOrWhiteSpace(configured))
        {
            var uri = new Uri(configured.Trim());
            if (uri.Scheme != "http" || (uri.Host != "127.0.0.1" && uri.Host != "localhost"))
                throw new InvalidOperationException("The redirect URI for this desktop app must be an http://127.0.0.1 or http://localhost callback.");
            var prefix = $"{uri.Scheme}://{uri.Host}:{uri.Port}/";
            return (prefix, uri.GetLeftPart(UriPartial.Path));
        }

        var port = FreePort();
        var redirect = $"http://127.0.0.1:{port}/callback";
        return ($"http://127.0.0.1:{port}/", redirect);
    }

    private static int FreePort()
    {
        var listener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        listener.Start();
        var port = ((System.Net.IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    private async Task<OAuthGrant> ExchangeAsync(string clientId, string secret, string verifier, string code, string redirect, CancellationToken cancellationToken)
    {
        using var request = TokenRequest(clientId, secret, new Dictionary<string, string>
        {
            ["grant_type"] = "authorization_code",
            ["code"] = code,
            ["code_verifier"] = verifier,
            ["redirect_uri"] = redirect
        });
        return await ReadTokenAsync(request, cancellationToken).ConfigureAwait(false);
    }

    private async Task<OAuthGrant> RefreshAsync(string clientId, string secret, string refresh, CancellationToken cancellationToken)
    {
        using var request = TokenRequest(clientId, secret, new Dictionary<string, string>
        {
            ["grant_type"] = "refresh_token",
            ["refresh_token"] = refresh
        });
        return await ReadTokenAsync(request, cancellationToken).ConfigureAwait(false);
    }

    private async Task RevokeAsync(string clientId, string secret, string token, CancellationToken cancellationToken)
    {
        using var request = TokenRequest(clientId, secret, new Dictionary<string, string> { ["token"] = token });
        request.RequestUri = new Uri(RevokeEndpoint);
        using var response = await _http.SendAsync(request, cancellationToken).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
    }

    private static HttpRequestMessage TokenRequest(string clientId, string secret, Dictionary<string, string> form)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, TokenEndpoint)
        {
            Content = new FormUrlEncodedContent(form)
        };
        var basic = Convert.ToBase64String(Encoding.UTF8.GetBytes(clientId + ":" + secret));
        request.Headers.Authorization = new AuthenticationHeaderValue("Basic", basic);
        return request;
    }

    private async Task<OAuthGrant> ReadTokenAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        using var response = await _http.SendAsync(request, cancellationToken).ConfigureAwait(false);
        var body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
            throw new InvalidOperationException($"Cursor token request failed ({(int)response.StatusCode}).");
        using var document = JsonDocument.Parse(body);
        var root = document.RootElement;
        var access = root.GetProperty("access_token").GetString() ?? "";
        var refresh = root.TryGetProperty("refresh_token", out var refreshValue) ? refreshValue.GetString() : null;
        var expires = root.TryGetProperty("expires_in", out var expiresValue) && expiresValue.TryGetInt32(out var seconds)
            ? DateTimeOffset.UtcNow.AddSeconds(seconds)
            : DateTimeOffset.UtcNow.AddHours(1);
        return new OAuthGrant(access, refresh, expires, null);
    }

    private static Dictionary<string, string> ParseQuery(string query)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        var trimmed = query.TrimStart('?');
        if (trimmed.Length == 0) return result;
        foreach (var pair in trimmed.Split('&'))
        {
            var parts = pair.Split('=', 2);
            var key = Uri.UnescapeDataString(parts[0]);
            var value = parts.Length == 2 ? Uri.UnescapeDataString(parts[1]) : "";
            result[key] = value;
        }
        return result;
    }

    private static Task DefaultBrowser(string url)
    {
        System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(url) { UseShellExecute = true });
        return Task.CompletedTask;
    }
}

public sealed record OAuthClientSettings(string? ClientId, string? ClientSecret, string? RedirectUri, string Scope);

public sealed record OAuthGrant(string AccessToken, string? RefreshToken, DateTimeOffset ExpiresAt, string? Email);

public static class Pkce
{
    public static (string Verifier, string Challenge) Create()
    {
        var verifier = Base64Url(RandomNumberGenerator.GetBytes(32));
        var challenge = Base64Url(SHA256.HashData(Encoding.ASCII.GetBytes(verifier)));
        return (verifier, challenge);
    }

    public static string Base64Url(byte[] data)
        => Convert.ToBase64String(data).TrimEnd('=').Replace('+', '-').Replace('/', '_');
}
