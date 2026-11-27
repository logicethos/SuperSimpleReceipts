using System.Net;
using System.Text;
using System.Xml.Linq;
using Microsoft.EntityFrameworkCore;
using Newtonsoft.Json.Linq;
using SuperSimpleReceipts.Api.Models;
using SuperSimpleReceipts.Api.Services;
using Xunit;

namespace SuperSimpleReceipts.Api.Tests;

public class ExchangeRateTests
{
    private static readonly XNamespace Soap = "http://schemas.xmlsoap.org/soap/envelope/";
    private static readonly XNamespace Service = "KashFlow";

    [Fact]
    public async Task Gbp_receipt_sends_rate_1_and_does_not_look_up_or_convert()
    {
        var rates = new ScriptedRates();
        var handler = new RecordingHandler(Success);
        using var client = Client(rates, handler);

        var id = await client.InsertReceiptAsync(Receipt("GBP", 118.30m, exchangeRate: 1.3123m));

        Assert.Equal(4195, id);
        Assert.Empty(rates.Calls);
        var document = SoapDocument(handler);
        Assert.Equal("GBP", Text(document, "CurrencyCode"));
        Assert.Equal(1m, Money(document, "ExchangeRate"));
        Assert.Equal(118.30m, Money(document, "Rate"));
        Assert.Equal(118.30m, Money(document, "NetAmount"));
    }

    [Fact]
    public async Task Usd_document_rate_stays_on_the_header_and_the_line_is_converted_to_gbp()
    {
        var rates = new ScriptedRates { Error = new InvalidOperationException("historical rate must not be used") };
        var handler = new RecordingHandler(Success);
        using var client = Client(rates, handler);

        var id = await client.InsertReceiptAsync(Receipt("USD", 192m, exchangeRate: 1.3123m, date: "2026-08-14"));

        Assert.Equal(4195, id);
        Assert.Empty(rates.Calls);
        var document = SoapDocument(handler);
        Assert.Equal("USD", Text(document, "CurrencyCode"));
        Assert.Equal(1.3123m, Money(document, "ExchangeRate"));
        Assert.Equal(192m, Money(document, "NetAmount"));
        Assert.Equal(146.31m, Money(document, "Rate"));
        Assert.DoesNotContain("securedwebapp.com", handler.Body);
    }

    [Fact]
    public async Task Reciprocal_printed_on_the_invoice_is_inverted_to_foreign_per_pound()
    {
        var rates = new ScriptedRates();
        var handler = new RecordingHandler(Success);
        using var client = Client(rates, handler);

        await client.InsertReceiptAsync(Receipt("USD", 192m, exchangeRate: 0.7620m));

        Assert.Empty(rates.Calls);
        var document = SoapDocument(handler);
        Assert.Equal(decimal.Round(1m / 0.7620m, 6, MidpointRounding.AwayFromZero), Money(document, "ExchangeRate"));
        Assert.Equal(146.30m, Money(document, "Rate"));
        Assert.Equal(192m, Money(document, "NetAmount"));
    }

    [Fact]
    public async Task Hetzner_eur_uses_the_printed_rate_and_books_18_pounds()
    {
        var handler = new RecordingHandler(Success);
        using var client = Client(new ScriptedRates(), handler);

        await client.InsertReceiptAsync(Receipt("eur", 21.49m, exchangeRate: 1.1941m));

        var document = SoapDocument(handler);
        Assert.Equal("EUR", Text(document, "CurrencyCode"));
        Assert.Equal(1.1941m, Money(document, "ExchangeRate"));
        Assert.Equal(21.49m, Money(document, "NetAmount"));
        Assert.Equal(18.00m, Money(document, "Rate"));
    }

    [Fact]
    public async Task Stronger_currency_keeps_a_rate_below_one()
    {
        var rates = new ScriptedRates();
        var handler = new RecordingHandler(Success);
        using var client = Client(rates, handler);

        await client.InsertReceiptAsync(Receipt("KWD", 10m, exchangeRate: 0.40m));

        Assert.Empty(rates.Calls);
        var document = SoapDocument(handler);
        Assert.Equal(0.40m, Money(document, "ExchangeRate"));
        Assert.Equal(25.00m, Money(document, "Rate"));
    }

    [Fact]
    public async Task Missing_rate_uses_the_ecb_quote_for_the_invoice_date()
    {
        var rates = new ScriptedRates { Rate = 1.3537m };
        var handler = new RecordingHandler(Success);
        using var client = Client(rates, handler);

        await client.InsertReceiptAsync(Receipt("USD", 100m, date: "2026-08-14"));

        Assert.Equal([("USD", new DateOnly(2026, 8, 14))], rates.Calls);
        var document = SoapDocument(handler);
        Assert.Equal(1.3537m, Money(document, "ExchangeRate"));
        Assert.Equal(100m, Money(document, "NetAmount"));
        Assert.Equal(73.87m, Money(document, "Rate"));
    }

    [Fact]
    public async Task Placeholder_rate_of_one_is_not_treated_as_a_printed_rate()
    {
        var rates = new ScriptedRates { Rate = 1.1941m };
        var handler = new RecordingHandler(Success);
        using var client = Client(rates, handler);

        await client.InsertReceiptAsync(Receipt("EUR", 21.49m, exchangeRate: 1.0m, date: "2026-11-20"));

        Assert.Equal([("EUR", new DateOnly(2026, 11, 20))], rates.Calls);
        Assert.Equal(1.1941m, Money(SoapDocument(handler), "ExchangeRate"));
        Assert.Equal(18.00m, Money(SoapDocument(handler), "Rate"));
    }

    [Fact]
    public async Task Foreign_receipt_without_a_date_or_a_rate_is_rejected_before_kashflow()
    {
        var rates = new ScriptedRates();
        var handler = new RecordingHandler(_ => throw new InvalidOperationException("KashFlow must not be called"));
        using var client = Client(rates, handler);

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            client.InsertReceiptAsync(Receipt("USD", 192m, date: null)));

        Assert.Contains("no invoice date", error.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("not posted", error.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(rates.Calls);
        Assert.Equal("", handler.Body);
    }

    [Fact]
    public async Task Failed_historical_lookup_is_rejected_before_kashflow()
    {
        var rates = new ScriptedRates
        {
            Error = new InvalidOperationException("ECB exchange rate lookup for USD on 2026-08-14 returned HTTP 404. The receipt was not posted.")
        };
        var handler = new RecordingHandler(_ => throw new InvalidOperationException("KashFlow must not be called"));
        using var client = Client(rates, handler);

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            client.InsertReceiptAsync(Receipt("USD", 192m, date: "2026-08-14")));

        Assert.Contains("HTTP 404", error.Message);
        Assert.Contains("not posted", error.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal("", handler.Body);
    }

    [Fact]
    public async Task Frankfurter_requests_the_ecb_gbp_rate_and_keeps_its_decimals()
    {
        string? url = null;
        var handler = new RecordingHandler(request =>
        {
            url = request.RequestUri!.ToString();
            return Json("""{"date":"2026-08-14","base":"GBP","quote":"USD","rate":1.3537}""");
        });
        using var http = new HttpClient(handler);
        var source = new FrankfurterExchangeRateSource(http, "https://rates.example", "ECB");

        var quote = await source.GetForeignPerGbpAsync("usd", new DateOnly(2026, 8, 14), CancellationToken.None);

        Assert.Equal("https://rates.example/v2/rate/GBP/USD?date=2026-08-14&providers=ECB", url);
        Assert.Equal(1.3537m, quote.ForeignPerGbp);
        Assert.Equal(new DateOnly(2026, 8, 14), quote.RateDate);
        Assert.Equal("ECB", quote.Provider);
    }

    [Fact]
    public async Task Frankfurter_accepts_the_previous_business_day_within_a_week()
    {
        var handler = new RecordingHandler(_ => Json("""{"date":"2026-08-14","base":"GBP","quote":"USD","rate":1.3537}"""));
        using var http = new HttpClient(handler);
        var source = new FrankfurterExchangeRateSource(http, FrankfurterExchangeRateSource.DefaultBaseUrl, FrankfurterExchangeRateSource.DefaultProvider);

        var quote = await source.GetForeignPerGbpAsync("USD", new DateOnly(2026, 8, 16), CancellationToken.None);

        Assert.Equal(new DateOnly(2026, 8, 14), quote.RateDate);
        Assert.Equal(1.3537m, quote.ForeignPerGbp);
    }

    [Theory]
    [InlineData("""{"date":"2026-08-01","base":"GBP","quote":"USD","rate":1.35}""", "2026-08-01")]
    [InlineData("""{"date":"2026-08-20","base":"GBP","quote":"USD","rate":1.35}""", "2026-08-20")]
    public async Task Frankfurter_rejects_a_rate_outside_the_invoice_window(string body, string mentioned)
    {
        var handler = new RecordingHandler(_ => Json(body));
        using var http = new HttpClient(handler);
        var source = new FrankfurterExchangeRateSource(http, "https://rates.example", "ECB");

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            source.GetForeignPerGbpAsync("USD", new DateOnly(2026, 8, 14), CancellationToken.None));

        Assert.Contains(mentioned, error.Message);
        Assert.Contains("not posted", error.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Frankfurter_rejects_an_error_payload_instead_of_guessing()
    {
        var handler = new RecordingHandler(_ => new HttpResponseMessage(HttpStatusCode.UnprocessableEntity)
        {
            Content = new StringContent("""{"status":422,"message":"invalid currency: XYZ"}""", Encoding.UTF8, "application/json")
        });
        using var http = new HttpClient(handler);
        var source = new FrankfurterExchangeRateSource(http, "https://rates.example", "ECB");

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            source.GetForeignPerGbpAsync("XYZ", new DateOnly(2026, 8, 14), CancellationToken.None));

        Assert.Contains("422", error.Message);
        Assert.Contains("invalid currency: XYZ", error.Message);
        Assert.Contains("not posted", error.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Frankfurter_rejects_a_blank_configuration()
    {
        var handler = new RecordingHandler(_ => throw new InvalidOperationException("must not call"));
        using var http = new HttpClient(handler);
        var source = new FrankfurterExchangeRateSource(http, "  ", "ECB");

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            source.GetForeignPerGbpAsync("USD", new DateOnly(2026, 8, 14), CancellationToken.None));

        Assert.Contains("ExchangeRates:BaseUrl", error.Message);
        Assert.Equal("", handler.Body);
    }

    [Fact]
    public void Printed_rate_rules_match_the_library_convention()
    {
        Assert.False(ReceiptRateResolver.TryDocumentRate("USD", 1m, out _, out _));
        Assert.False(ReceiptRateResolver.TryDocumentRate("USD", null, out _, out _));

        Assert.True(ReceiptRateResolver.TryDocumentRate("USD", 1.3123m, out var usd, out var usdDetail));
        Assert.Equal(1.3123m, usd);
        Assert.Contains("foreign per", usdDetail, StringComparison.Ordinal);

        Assert.True(ReceiptRateResolver.TryDocumentRate("KWD", 0.40m, out var kwd, out _));
        Assert.Equal(0.40m, kwd);

        Assert.Equal(new DateOnly(2026, 8, 14), ReceiptRateResolver.ReadInvoiceDate("2026-08-14"));
        Assert.Equal(new DateOnly(2026, 8, 14), ReceiptRateResolver.ReadInvoiceDate("2026-08-14T15:04:00Z"));
        Assert.Null(ReceiptRateResolver.ReadInvoiceDate("not-a-date"));
    }

    [Fact]
    public async Task Old_default_exchange_rate_prompt_is_replaced_and_a_custom_prompt_is_kept()
    {
        var path = Path.Combine(Path.GetTempPath(), $"ssreceipts-rate-{Guid.NewGuid():N}.db");
        var options = new DbContextOptionsBuilder<AppDbContext>().UseSqlite($"Data Source={path}").Options;
        await using var db = new AppDbContext(options);
        await db.Database.EnsureCreatedAsync();
        db.PromptConfigs.Add(new PromptConfig
        {
            FieldKey = ExchangeRatePrompt.FieldKey,
            Prompt = ExchangeRatePrompt.PreviousDefault
        });
        await db.SaveChangesAsync();

        await ExchangeRatePrompt.EnsureAsync(db);
        Assert.Equal(ExchangeRatePrompt.Current, (await db.PromptConfigs.FindAsync(ExchangeRatePrompt.FieldKey))!.Prompt);

        var custom = db.PromptConfigs.Find(ExchangeRatePrompt.FieldKey)!;
        custom.Prompt = "Use the rate in the supplier memo.";
        await db.SaveChangesAsync();
        await ExchangeRatePrompt.EnsureAsync(db);
        Assert.Equal("Use the rate in the supplier memo.", (await db.PromptConfigs.FindAsync(ExchangeRatePrompt.FieldKey))!.Prompt);

        await db.DisposeAsync();
        File.Delete(path);
    }

    private static KashFlowClient Client(IReceiptExchangeRateSource rates, RecordingHandler handler)
        => new("user", "secret-password", rates, new HttpClient(handler));

    private static JObject Receipt(string currency, decimal net, decimal? exchangeRate = null, string? date = "2026-08-14", decimal vat = 0m)
    {
        var receipt = new JObject
        {
            ["supplier_id"] = 7,
            ["reference"] = "INV-1",
            ["currency_code"] = currency,
            ["date"] = date,
            ["lines"] = new JArray(new JObject
            {
                ["description"] = "Subscription",
                ["unit_net"] = net,
                ["vat_total"] = vat,
                ["nominal_code_id"] = 5000,
                ["vat_rate_percentage"] = 0
            })
        };
        if (exchangeRate is decimal rate)
            receipt["exchange_rate"] = rate;
        return receipt;
    }

    private static XDocument SoapDocument(RecordingHandler handler)
    {
        var document = XDocument.Parse(handler.Body);
        Assert.NotNull(document.Root?.Element(Soap + "Body"));
        return document;
    }

    private static string Text(XDocument document, string name)
        => document.Descendants(Service + name).Single().Value;

    private static decimal Money(XDocument document, string name)
        => decimal.Parse(Text(document, name), System.Globalization.CultureInfo.InvariantCulture);

    private static HttpResponseMessage Success(HttpRequestMessage request)
    {
        var xml = """
            <?xml version="1.0" encoding="utf-8"?>
            <soap:Envelope xmlns:soap="http://schemas.xmlsoap.org/soap/envelope/">
              <soap:Body>
                <InsertReceipt2Response xmlns="KashFlow">
                  <InsertReceipt2Result>4195</InsertReceipt2Result>
                  <Status>OK</Status>
                </InsertReceipt2Response>
              </soap:Body>
            </soap:Envelope>
            """;
        return new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(xml, Encoding.UTF8, "text/xml")
        };
    }

    private static HttpResponseMessage Json(string body)
        => new(HttpStatusCode.OK)
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json")
        };

    private sealed class ScriptedRates : IReceiptExchangeRateSource
    {
        public decimal Rate { get; set; } = 1.3123m;
        public Exception? Error { get; set; }
        public List<(string Code, DateOnly Date)> Calls { get; } = new();

        public Task<ExchangeRateQuote> GetForeignPerGbpAsync(string currencyCode, DateOnly invoiceDate, CancellationToken cancellationToken)
        {
            Calls.Add((currencyCode, invoiceDate));
            if (Error != null) throw Error;
            return Task.FromResult(new ExchangeRateQuote(Rate, invoiceDate, "ECB"));
        }
    }

    private sealed class RecordingHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        public string Body { get; private set; } = "";

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Body = request.Content is null ? "" : await request.Content.ReadAsStringAsync(cancellationToken);
            return respond(request);
        }
    }
}
