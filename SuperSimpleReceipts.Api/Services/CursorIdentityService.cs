using System.Collections.Concurrent;
using System.IdentityModel.Tokens.Jwt;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.IdentityModel.Tokens;

namespace SuperSimpleReceipts.Api.Services;

public sealed class CursorIdentityResult
{
    public bool Verified { get; init; }
    public string? Reason { get; init; }
    public string? Sub { get; init; }
    public string? Kind { get; init; }
    public bool Simulated { get; init; }
}

/// <summary>
/// Verifies Cursor Apps identity JWTs (x-cursor-identity-v2 / x-cursor-identity),
/// matching the published JS helper semantics for private/team apps and API keys.
/// </summary>
public sealed class CursorIdentityService
{
    public const string IdentityHeaderV2 = "x-cursor-identity-v2";
    public const string IdentityHeaderV1 = "x-cursor-identity";
    private const string DefaultIssuer = "https://api.cursor.com/apps/identity";
    private const int ClockSkewSeconds = 60;
    private const int JwksCooldownMs = 60_000;

    private readonly IHttpClientFactory _httpClientFactory;
    private readonly ConcurrentDictionary<string, CachedJwks> _jwks = new();
    private readonly ConcurrentDictionary<string, long> _failedAt = new();

    public CursorIdentityService(IHttpClientFactory httpClientFactory)
    {
        _httpClientFactory = httpClientFactory;
    }

    public static bool IsPublishedHost()
    {
        var appId = Environment.GetEnvironmentVariable("CURSOR_APP_ID");
        var vercel = Environment.GetEnvironmentVariable("VERCEL");
        return !string.IsNullOrWhiteSpace(appId) || !string.IsNullOrWhiteSpace(vercel);
    }

    public async Task<CursorIdentityResult> GetIdentityAsync(HttpRequest request, CancellationToken ct = default)
    {
        if (request.Headers.TryGetValue(IdentityHeaderV2, out var v2) && !string.IsNullOrWhiteSpace(v2))
            return await VerifyTokenAsync(v2.ToString(), personOnly: false, ct).ConfigureAwait(false);

        if (request.Headers.TryGetValue(IdentityHeaderV1, out var v1) && !string.IsNullOrWhiteSpace(v1))
            return await VerifyTokenAsync(v1.ToString(), personOnly: true, ct).ConfigureAwait(false);

        if (!IsPublishedHost())
        {
            // Local / preview VM: simulated viewer (never used when CURSOR_APP_ID is set).
            return new CursorIdentityResult
            {
                Verified = true,
                Simulated = true,
                Sub = "user:0",
                Kind = "person",
            };
        }

        return new CursorIdentityResult { Verified = false, Reason = "missing_header" };
    }

    private async Task<CursorIdentityResult> VerifyTokenAsync(string token, bool personOnly, CancellationToken ct)
    {
        var appId = Environment.GetEnvironmentVariable("CURSOR_APP_ID")?.Trim() ?? "";
        if (appId.Length == 0)
            return new CursorIdentityResult { Verified = false, Reason = "app_id_unset" };

        var issuer = (Environment.GetEnvironmentVariable("CURSOR_APP_IDENTITY_ISSUER")?.Trim().TrimEnd('/')
                      ?? DefaultIssuer);

        JwtSecurityToken jwt;
        try
        {
            jwt = new JwtSecurityTokenHandler().ReadJwtToken(token);
        }
        catch
        {
            return new CursorIdentityResult { Verified = false, Reason = "malformed_token" };
        }

        if (!string.Equals(jwt.Header.Alg, "RS256", StringComparison.Ordinal))
            return new CursorIdentityResult { Verified = false, Reason = "malformed_token" };

        var kid = jwt.Header.Kid;
        RSA? rsa;
        try
        {
            rsa = await ResolveKeyAsync(issuer, kid, ct).ConfigureAwait(false);
        }
        catch
        {
            return new CursorIdentityResult { Verified = false, Reason = "issuer_unreachable" };
        }

        if (rsa == null)
            return new CursorIdentityResult { Verified = false, Reason = "unknown_key" };

        var parts = token.Split('.');
        if (parts.Length != 3)
            return new CursorIdentityResult { Verified = false, Reason = "malformed_token" };

        byte[] signature;
        try
        {
            signature = Base64UrlEncoder.DecodeBytes(parts[2]);
        }
        catch
        {
            return new CursorIdentityResult { Verified = false, Reason = "malformed_token" };
        }

        var signed = Encoding.ASCII.GetBytes(parts[0] + "." + parts[1]);
        if (!rsa.VerifyData(signed, signature, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1))
            return new CursorIdentityResult { Verified = false, Reason = "bad_signature" };

        if (!string.Equals(jwt.Issuer, issuer, StringComparison.Ordinal))
            return new CursorIdentityResult { Verified = false, Reason = "wrong_issuer" };

        var audiences = jwt.Audiences?.ToList() ?? new List<string>();
        if (audiences.Count == 0 || !audiences.Contains(appId))
            return new CursorIdentityResult { Verified = false, Reason = "wrong_audience" };

        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var exp = jwt.Payload.Expiration ?? 0;
        var nbf = jwt.Payload.NotBefore;
        if (exp + ClockSkewSeconds < now)
            return new CursorIdentityResult { Verified = false, Reason = "expired" };
        if (nbf.HasValue && nbf.Value - ClockSkewSeconds > now)
            return new CursorIdentityResult { Verified = false, Reason = "invalid_claims" };

        var sub = jwt.Subject ?? "";
        if (string.IsNullOrEmpty(sub))
            return new CursorIdentityResult { Verified = false, Reason = "invalid_claims" };

        string? kind = null;
        if (jwt.Payload.TryGetValue("kind", out var kindObj))
            kind = kindObj?.ToString();

        if (personOnly)
        {
            if (kind != null && kind != "person")
                return new CursorIdentityResult { Verified = false, Reason = "invalid_claims" };
            kind = "person";
        }
        else
        {
            if (jwt.Payload.TryGetValue("ver", out var verObj))
            {
                var verOk = verObj switch
                {
                    int i => i == 2,
                    long l => l == 2,
                    JsonElement je when je.ValueKind == JsonValueKind.Number => je.TryGetInt32(out var v) && v == 2,
                    string s => s == "2",
                    _ => false,
                };
                if (!verOk)
                    return new CursorIdentityResult { Verified = false, Reason = "invalid_claims" };
            }
            else
            {
                return new CursorIdentityResult { Verified = false, Reason = "invalid_claims" };
            }

            if (kind is not ("person" or "key"))
                return new CursorIdentityResult { Verified = false, Reason = "invalid_claims" };
        }

        return new CursorIdentityResult
        {
            Verified = true,
            Sub = sub,
            Kind = kind,
            Simulated = false,
        };
    }

    private async Task<RSA?> ResolveKeyAsync(string issuer, string? kid, CancellationToken ct)
    {
        var set = await LoadJwksAsync(issuer, ct).ConfigureAwait(false);
        if (TryPick(set, kid, out var rsa))
            return rsa;

        if (Environment.TickCount64 - set.FetchedAtMs > JwksCooldownMs)
        {
            _jwks.TryRemove(issuer, out _);
            set = await LoadJwksAsync(issuer, ct).ConfigureAwait(false);
            if (TryPick(set, kid, out rsa))
                return rsa;
        }

        return null;
    }

    private static bool TryPick(CachedJwks set, string? kid, out RSA? rsa)
    {
        if (!string.IsNullOrEmpty(kid) && set.Keys.TryGetValue(kid, out rsa))
            return true;
        if (string.IsNullOrEmpty(kid) && set.Keys.Count == 1)
        {
            rsa = set.Keys.Values.First();
            return true;
        }
        rsa = null;
        return false;
    }

    private async Task<CachedJwks> LoadJwksAsync(string issuer, CancellationToken ct)
    {
        if (_jwks.TryGetValue(issuer, out var existing))
            return existing;

        if (_failedAt.TryGetValue(issuer, out var failed) && Environment.TickCount64 - failed < JwksCooldownMs)
            throw new InvalidOperationException("identity issuer fetch failed recently");

        try
        {
            var client = _httpClientFactory.CreateClient("cursor-identity");
            using var response = await client.GetAsync($"{issuer}/keys", ct).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            await using var stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
            using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: ct).ConfigureAwait(false);
            var keys = new Dictionary<string, RSA>(StringComparer.Ordinal);
            if (doc.RootElement.TryGetProperty("keys", out var arr) && arr.ValueKind == JsonValueKind.Array)
            {
                foreach (var jwk in arr.EnumerateArray())
                {
                    if (jwk.GetPropertyOrDefault("kty") != "RSA") continue;
                    var keyKid = jwk.GetPropertyOrDefault("kid");
                    var n = jwk.GetPropertyOrDefault("n");
                    var e = jwk.GetPropertyOrDefault("e");
                    if (string.IsNullOrEmpty(keyKid) || string.IsNullOrEmpty(n) || string.IsNullOrEmpty(e))
                        continue;
                    var alg = jwk.GetPropertyOrDefault("alg");
                    if (!string.IsNullOrEmpty(alg) && alg != "RS256") continue;
                    var use = jwk.GetPropertyOrDefault("use");
                    if (!string.IsNullOrEmpty(use) && use != "sig") continue;

                    var rsa = RSA.Create();
                    rsa.ImportParameters(new RSAParameters
                    {
                        Modulus = Base64UrlEncoder.DecodeBytes(n),
                        Exponent = Base64UrlEncoder.DecodeBytes(e),
                    });
                    keys[keyKid] = rsa;
                }
            }

            var cached = new CachedJwks(keys, Environment.TickCount64);
            _jwks[issuer] = cached;
            return cached;
        }
        catch
        {
            _failedAt[issuer] = Environment.TickCount64;
            throw;
        }
    }

    private sealed record CachedJwks(Dictionary<string, RSA> Keys, long FetchedAtMs);
}

internal static class JsonElementExtensions
{
    public static string? GetPropertyOrDefault(this JsonElement element, string name)
    {
        if (!element.TryGetProperty(name, out var prop)) return null;
        return prop.ValueKind == JsonValueKind.String ? prop.GetString() : prop.ToString();
    }
}
