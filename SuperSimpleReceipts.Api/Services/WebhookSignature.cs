using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;

namespace SuperSimpleReceipts.Api.Services;

/// <summary>
/// GitHub-style HMAC of the exact request body. The secret is an input and is never logged here.
/// </summary>
public static class WebhookSignature
{
    public const string HeaderName = "X-Hub-Signature-256";

    public static string Sign(ReadOnlySpan<byte> body, string? secret)
    {
        var key = Encoding.UTF8.GetBytes(secret ?? "");
        var hash = HMACSHA256.HashData(key, body);
        return "sha256=" + Convert.ToHexString(hash).ToLowerInvariant();
    }
}

public static class WebhookRequest
{
    public static HttpRequestMessage Create(string url, byte[] body, string? secret)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, url);
        var content = new ByteArrayContent(body);
        content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        request.Content = content;
        request.Headers.TryAddWithoutValidation("Authorization", "Bearer " + (secret ?? ""));
        request.Headers.TryAddWithoutValidation(WebhookSignature.HeaderName, WebhookSignature.Sign(body, secret));
        return request;
    }
}
