using System.ComponentModel;
using System.Text.Json.Serialization;
using ModelContextProtocol;
using ModelContextProtocol.Server;
using SuperSimpleReceipts.Api.Services;

namespace SuperSimpleReceipts.Api.Mcp;

[McpServerToolType]
public class WebhookMcpTools
{
    [McpServerTool(Name = "set_webhook", UseStructuredContent = true)]
    [Description("Save the outgoing webhook URL and secret. The saved pair overrides Webhook:Url and Webhook:Secret until clear_webhook. The secret is stored in the local database and is not returned or logged.")]
    public static async Task<WebhookStatusResponse> SetWebhook(
        WebhookSettingsStore store,
        [Description("Absolute http or https URL that receives purchase-invoice events.")] string url,
        [Description("Shared secret. Sent as Authorization: Bearer and used as the HMAC key for X-Hub-Signature-256. Never returned by get_webhook.")] string secret,
        CancellationToken cancellationToken = default)
    {
        try
        {
            await store.SetAsync(url, secret, cancellationToken);
        }
        catch (ArgumentException)
        {
            throw new McpException("Webhook URL must be an absolute http or https URL.");
        }

        return await StatusAsync(store, cancellationToken);
    }

    [McpServerTool(Name = "get_webhook", UseStructuredContent = true)]
    [Description("Return the effective webhook URL and whether a secret is configured. Does not return the secret. A URL saved with set_webhook takes precedence over Webhook:Url.")]
    public static Task<WebhookStatusResponse> GetWebhook(
        WebhookSettingsStore store,
        CancellationToken cancellationToken = default)
        => StatusAsync(store, cancellationToken);

    [McpServerTool(Name = "clear_webhook", UseStructuredContent = true)]
    [Description("Delete the saved webhook URL and secret. Webhook:Url and Webhook:Secret from configuration then apply again.")]
    public static async Task<WebhookStatusResponse> ClearWebhook(
        WebhookSettingsStore store,
        CancellationToken cancellationToken = default)
    {
        await store.ClearAsync(cancellationToken);
        return await StatusAsync(store, cancellationToken);
    }

    [McpServerTool(Name = "test_webhook", UseStructuredContent = true)]
    [Description("POST one webhook.test event to the effective URL, signed the same way as purchase-invoice events, and return the HTTP status. Does not retry.")]
    public static async Task<WebhookTestResponse> TestWebhook(
        IPurchaseInvoiceWebhook webhook,
        CancellationToken cancellationToken = default)
    {
        try
        {
            var status = await webhook.SendTestAsync(cancellationToken);
            return new WebhookTestResponse
            {
                Event = PurchaseInvoiceWebhookPayload.TestEvent,
                HttpStatus = status
            };
        }
        catch (InvalidOperationException ex)
        {
            throw new McpException(ex.Message);
        }
        catch (McpException)
        {
            throw;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            throw new McpException("Webhook test failed: " + ex.Message);
        }
    }

    private static async Task<WebhookStatusResponse> StatusAsync(
        WebhookSettingsStore store,
        CancellationToken cancellationToken)
    {
        var settings = await store.GetEffectiveAsync(cancellationToken);
        return new WebhookStatusResponse
        {
            Url = settings.Url,
            SecretSet = settings.SecretSet,
            Source = settings.Source
        };
    }
}

public sealed class WebhookStatusResponse
{
    [JsonPropertyName("url")]
    [JsonIgnore(Condition = JsonIgnoreCondition.Never)]
    public string? Url { get; init; }

    [JsonPropertyName("secret_set")]
    public bool SecretSet { get; init; }

    [JsonPropertyName("source")]
    public string Source { get; init; } = WebhookSettings.NoneSource;
}

public sealed class WebhookTestResponse
{
    [JsonPropertyName("event")]
    public required string Event { get; init; }

    [JsonPropertyName("http_status")]
    public int HttpStatus { get; init; }
}
