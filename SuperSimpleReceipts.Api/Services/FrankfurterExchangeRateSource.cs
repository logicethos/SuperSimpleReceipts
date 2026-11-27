using System;
using System.Globalization;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace SuperSimpleReceipts.Api.Services
{
    /// <summary>
    /// European Central Bank reference rates via the Frankfurter v2 API
    /// (<c>GET /v2/rate/GBP/{currency}?date=yyyy-MM-dd&amp;providers=ECB</c>).
    /// The base is GBP, so <c>rate</c> is foreign currency units per £1.
    /// </summary>
    /// <remarks>
    /// ECB does not publish on weekends or TARGET holidays. Frankfurter then returns the previous
    /// business day's rate and puts that date in <c>date</c>. A rate more than
    /// <see cref="MaxRateAgeDays"/> before the invoice date is rejected. There is no other provider
    /// and no fallback number.
    /// Configure <c>ExchangeRates:BaseUrl</c> (default host <c>https://api.frankfurter.dev</c>) and
    /// <c>ExchangeRates:Provider</c> (default <c>ECB</c>), or the environment variables
    /// <c>ExchangeRates__BaseUrl</c> and <c>ExchangeRates__Provider</c>.
    /// </remarks>
    public sealed class FrankfurterExchangeRateSource : IReceiptExchangeRateSource
    {
        public const string HttpClientName = "ExchangeRates";
        public const string DefaultBaseUrl = "https://api.frankfurter.dev";
        public const string DefaultProvider = "ECB";
        public const int MaxRateAgeDays = 7;

        private readonly HttpClient _http;
        private readonly string? _baseUrl;
        private readonly string? _provider;

        public FrankfurterExchangeRateSource(HttpClient http, string? baseUrl, string? provider)
        {
            _http = http ?? throw new ArgumentNullException(nameof(http));
            _baseUrl = baseUrl;
            _provider = provider;
        }

        public async Task<ExchangeRateQuote> GetForeignPerGbpAsync(
            string currencyCode,
            DateOnly invoiceDate,
            CancellationToken cancellationToken)
        {
            var baseUrl = ResolveBaseUrl();
            var provider = ResolveProvider();
            var code = (currencyCode ?? "").Trim().ToUpperInvariant();
            if (code.Length != 3 || code == "GBP")
            {
                throw new InvalidOperationException(
                    $"Exchange rate lookup needs a 3-letter foreign currency code. '{currencyCode}' is not one. The receipt was not posted.");
            }

            var url = $"{baseUrl}/v2/rate/GBP/{code}?date={invoiceDate:yyyy-MM-dd}&providers={Uri.EscapeDataString(provider)}";
            using var request = new HttpRequestMessage(HttpMethod.Get, url);

            HttpResponseMessage response;
            try
            {
                response = await _http.SendAsync(request, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                throw new InvalidOperationException(
                    $"ECB exchange rate lookup for {code} on {invoiceDate:yyyy-MM-dd} timed out ({url}). The receipt was not posted.");
            }
            catch (HttpRequestException ex)
            {
                throw new InvalidOperationException(
                    $"ECB exchange rate lookup for {code} on {invoiceDate:yyyy-MM-dd} failed ({url}). The receipt was not posted. {ex.Message}",
                    ex);
            }

            using (response)
            {
                var body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
                if (!response.IsSuccessStatusCode)
                {
                    throw new InvalidOperationException(
                        $"ECB exchange rate lookup for {code} on {invoiceDate:yyyy-MM-dd} returned HTTP {(int)response.StatusCode} from {provider} ({url}). {Trim(body)} The receipt was not posted.");
                }

                return Parse(code, invoiceDate, provider, body);
            }
        }

        internal static ExchangeRateQuote Parse(string currencyCode, DateOnly invoiceDate, string provider, string body)
        {
            JsonDocument document;
            try
            {
                document = JsonDocument.Parse(body);
            }
            catch (JsonException ex)
            {
                throw new InvalidOperationException(
                    $"ECB exchange rate lookup for {currencyCode} on {invoiceDate:yyyy-MM-dd} returned a body that is not JSON. The receipt was not posted.",
                    ex);
            }

            using (document)
            {
                var root = document.RootElement;
                var baseCurrency = Text(root, "base");
                var quote = Text(root, "quote");
                var dateText = Text(root, "date");
                if (!string.Equals(baseCurrency, "GBP", StringComparison.OrdinalIgnoreCase)
                    || !string.Equals(quote, currencyCode, StringComparison.OrdinalIgnoreCase)
                    || !DateOnly.TryParse(dateText, CultureInfo.InvariantCulture, DateTimeStyles.None, out var rateDate)
                    || !root.TryGetProperty("rate", out var rateElement))
                {
                    throw new InvalidOperationException(
                        $"ECB exchange rate lookup for {currencyCode} on {invoiceDate:yyyy-MM-dd} returned an unexpected payload ({Trim(body)}). The receipt was not posted.");
                }

                if (!decimal.TryParse(rateElement.GetRawText(), NumberStyles.Number, CultureInfo.InvariantCulture, out var rate) || rate <= 0m)
                {
                    throw new InvalidOperationException(
                        $"ECB exchange rate lookup for {currencyCode} on {invoiceDate:yyyy-MM-dd} returned rate '{rateElement.GetRawText()}', which is not a positive number. The receipt was not posted.");
                }

                var age = invoiceDate.DayNumber - rateDate.DayNumber;
                if (age < 0 || age > MaxRateAgeDays)
                {
                    throw new InvalidOperationException(
                        $"{provider} returned a {currencyCode} rate dated {rateDate:yyyy-MM-dd} for invoice date {invoiceDate:yyyy-MM-dd}. " +
                        $"That is outside the {MaxRateAgeDays}-day window (ECB skips weekends and holidays, and a later or much older rate is not used). The receipt was not posted.");
                }

                return new ExchangeRateQuote(rate, rateDate, provider);
            }
        }

        private string ResolveBaseUrl()
        {
            if (string.IsNullOrWhiteSpace(_baseUrl))
            {
                throw new InvalidOperationException(
                    "ExchangeRates:BaseUrl is not set. Foreign receipts use European Central Bank rates from Frankfurter. " +
                    $"Set ExchangeRates:BaseUrl to {DefaultBaseUrl} (or ExchangeRates__BaseUrl). The receipt was not posted.");
            }

            var trimmed = _baseUrl.Trim().TrimEnd('/');
            if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var uri) || (uri.Scheme != "https" && uri.Scheme != "http"))
            {
                throw new InvalidOperationException(
                    $"ExchangeRates:BaseUrl '{_baseUrl}' is not an absolute http(s) URL. The receipt was not posted.");
            }

            return trimmed;
        }

        private string ResolveProvider()
        {
            if (string.IsNullOrWhiteSpace(_provider))
            {
                throw new InvalidOperationException(
                    "ExchangeRates:Provider is not set. Foreign receipts use one named rate source so the figure is not a blend. " +
                    $"Set ExchangeRates:Provider to {DefaultProvider} (or ExchangeRates__Provider). The receipt was not posted.");
            }

            return _provider.Trim();
        }

        private static string? Text(JsonElement root, string name)
            => root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
                ? value.GetString()
                : null;

        private static string Trim(string? body)
        {
            if (string.IsNullOrWhiteSpace(body)) return "";
            var text = body.Trim().Replace('\n', ' ').Replace('\r', ' ');
            return text.Length <= 240 ? text : text[..240];
        }
    }
}
