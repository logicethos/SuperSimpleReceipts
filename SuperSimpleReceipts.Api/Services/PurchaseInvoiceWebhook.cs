using System.Text.Json;
using System.Threading.Channels;
using Microsoft.Extensions.Logging;

namespace SuperSimpleReceipts.Api.Services;

public interface IWebhookTransport
{
    Task<int> PostAsync(string url, byte[] body, string? secret, CancellationToken cancellationToken);
}

public interface IPurchaseInvoiceWebhook
{
    /// <summary>
    /// Queue a JSON body. Returns immediately. Delivery never throws to the caller.
    /// </summary>
    void Publish(byte[] body);

    /// <summary>
    /// POST a <c>webhook.test</c> event and return the HTTP status. One attempt, no retry.
    /// </summary>
    Task<int> SendTestAsync(CancellationToken cancellationToken);
}

public sealed class WebhookHttpTransport : IWebhookTransport
{
    public const string HttpClientName = "purchase-invoice-webhook";

    private readonly IHttpClientFactory _httpClientFactory;

    public WebhookHttpTransport(IHttpClientFactory httpClientFactory)
    {
        _httpClientFactory = httpClientFactory;
    }

    public async Task<int> PostAsync(string url, byte[] body, string? secret, CancellationToken cancellationToken)
    {
        var client = _httpClientFactory.CreateClient(HttpClientName);
        using var request = WebhookRequest.Create(url, body, secret);
        using var response = await client.SendAsync(request, cancellationToken).ConfigureAwait(false);
        return (int)response.StatusCode;
    }
}

/// <summary>
/// Posts one body up to three times. Logs the host, event, and status. Does not log the secret or the body.
/// </summary>
public sealed class WebhookDelivery
{
    public static readonly TimeSpan[] DefaultBackoff =
    [
        TimeSpan.FromMilliseconds(250),
        TimeSpan.FromSeconds(1)
    ];

    private readonly IWebhookTransport _transport;
    private readonly ILogger _logger;
    private readonly TimeSpan[] _backoff;

    public WebhookDelivery(IWebhookTransport transport, ILogger logger, TimeSpan[]? backoff = null)
    {
        _transport = transport;
        _logger = logger;
        _backoff = backoff ?? DefaultBackoff;
    }

    public int MaxAttempts => _backoff.Length + 1;

    public async Task DeliverAsync(
        byte[] body,
        Func<CancellationToken, Task<WebhookSettings>> settings,
        CancellationToken cancellationToken)
    {
        var eventName = ReadEventName(body);
        for (var attempt = 1; attempt <= MaxAttempts; attempt++)
        {
            if (attempt > 1)
            {
                var delay = _backoff[attempt - 2];
                if (delay > TimeSpan.Zero)
                    await Task.Delay(delay, cancellationToken).ConfigureAwait(false);
            }

            WebhookSettings current;
            try
            {
                current = await settings(cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(
                    ex,
                    "Webhook settings could not be read on attempt {Attempt} of {MaxAttempts}.",
                    attempt,
                    MaxAttempts);
                continue;
            }

            if (!current.Enabled)
            {
                _logger.LogInformation("Webhook URL is empty; {Event} was not sent.", eventName);
                return;
            }

            var host = HostOf(current.Url);
            try
            {
                var status = await _transport.PostAsync(current.Url!, body, current.Secret, cancellationToken)
                    .ConfigureAwait(false);
                if (status is >= 200 and <= 299)
                {
                    _logger.LogInformation(
                        "Webhook {Event} delivered to {Host} with HTTP {Status} on attempt {Attempt}.",
                        eventName,
                        host,
                        status,
                        attempt);
                    return;
                }

                _logger.LogWarning(
                    "Webhook {Event} to {Host} returned HTTP {Status} on attempt {Attempt} of {MaxAttempts}.",
                    eventName,
                    host,
                    status,
                    attempt,
                    MaxAttempts);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(
                    ex,
                    "Webhook {Event} to {Host} failed on attempt {Attempt} of {MaxAttempts}.",
                    eventName,
                    host,
                    attempt,
                    MaxAttempts);
            }
        }

        _logger.LogError(
            "Webhook {Event} was not delivered after {MaxAttempts} attempts.",
            eventName,
            MaxAttempts);
    }

    private static string ReadEventName(byte[] body)
    {
        try
        {
            using var document = JsonDocument.Parse(body);
            if (document.RootElement.TryGetProperty("event", out var name)
                && name.ValueKind == JsonValueKind.String
                && name.GetString() is { Length: > 0 } text)
                return text;
        }
        catch (JsonException)
        {
        }

        return "webhook";
    }

    private static string HostOf(string? url)
        => Uri.TryCreate(url, UriKind.Absolute, out var uri) ? uri.Host : "webhook";
}

/// <summary>
/// Queues webhook bodies and delivers them off the request path.
/// </summary>
public sealed class PurchaseInvoiceWebhook : BackgroundService, IPurchaseInvoiceWebhook
{
    private readonly Channel<byte[]> _queue = Channel.CreateUnbounded<byte[]>(new UnboundedChannelOptions
    {
        SingleReader = true,
        SingleWriter = false
    });

    private readonly WebhookDelivery _delivery;
    private readonly WebhookSettingsStore _settings;
    private readonly IWebhookTransport _transport;
    private readonly ILogger<PurchaseInvoiceWebhook> _logger;

    public PurchaseInvoiceWebhook(
        WebhookSettingsStore settings,
        IWebhookTransport transport,
        ILogger<PurchaseInvoiceWebhook> logger)
    {
        _settings = settings;
        _transport = transport;
        _logger = logger;
        _delivery = new WebhookDelivery(transport, logger);
    }

    public void Publish(byte[] body)
    {
        if (body == null || body.Length == 0) return;
        try
        {
            if (!_queue.Writer.TryWrite(body))
                _logger.LogWarning("Webhook queue did not accept an event.");
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Webhook event was not queued.");
        }
    }

    public async Task<int> SendTestAsync(CancellationToken cancellationToken)
    {
        var settings = await _settings.GetEffectiveAsync(cancellationToken).ConfigureAwait(false);
        if (!settings.Enabled || string.IsNullOrWhiteSpace(settings.Url))
            throw new InvalidOperationException("Webhook URL is not configured.");

        var body = PurchaseInvoiceWebhookPayload.Test(DateTime.UtcNow);
        var host = Uri.TryCreate(settings.Url, UriKind.Absolute, out var uri) ? uri.Host : "webhook";
        try
        {
            var status = await _transport.PostAsync(settings.Url, body, settings.Secret, cancellationToken)
                .ConfigureAwait(false);
            _logger.LogInformation("Webhook test to {Host} returned HTTP {Status}.", host, status);
            return status;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Webhook test to {Host} failed.", host);
            throw;
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await foreach (var body in _queue.Reader.ReadAllAsync(stoppingToken))
        {
            try
            {
                await _delivery.DeliverAsync(body, _settings.GetEffectiveAsync, stoppingToken)
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Webhook delivery failed for one event.");
            }
        }
    }
}
