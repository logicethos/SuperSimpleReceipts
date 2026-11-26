using System.Globalization;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using Newtonsoft.Json.Linq;
using SuperSimpleReceipts.Api.Models;

namespace SuperSimpleReceipts.Api.Services;

/// <summary>
/// Builds the JSON body posted to the outgoing webhook. Unknown values are JSON null.
/// </summary>
public static class PurchaseInvoiceWebhookPayload
{
    public const string AcceptedEvent = "purchase_invoice.accepted";
    public const string RemovedEvent = "purchase_invoice.removed";
    public const string TestEvent = "webhook.test";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.Never,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    public static byte[] Accepted(
        string? inboxId,
        string? filename,
        int? kashflowReceiptNumber,
        int? kashflowReceiptId,
        string? supplierCode,
        string? supplierName,
        string? invoiceDate,
        string? invoiceReference,
        decimal? net,
        decimal? vat,
        decimal? gross,
        string? currency,
        string? instructions,
        DateTime acceptedAtUtc)
    {
        return Serialize(new WebhookEventDocument
        {
            Event = AcceptedEvent,
            InboxId = Blank(inboxId),
            Filename = Blank(filename),
            KashflowReceiptNumber = kashflowReceiptNumber,
            KashflowReceiptId = kashflowReceiptId,
            SupplierCode = Blank(supplierCode),
            SupplierName = Blank(supplierName),
            InvoiceDate = Blank(invoiceDate),
            InvoiceReference = Blank(invoiceReference),
            Net = net,
            Vat = vat,
            Gross = gross,
            Currency = Blank(currency),
            Instructions = Blank(instructions),
            AcceptedAt = FormatUtc(acceptedAtUtc)
        });
    }

    public static byte[] Removed(InboxItem item, DateTime removedAtUtc)
    {
        var document = new WebhookEventDocument
        {
            Event = RemovedEvent,
            InboxId = Blank(item.Id),
            Filename = Blank(item.Filename),
            Instructions = Blank(item.Instructions),
            RemovedAt = FormatUtc(removedAtUtc)
        };
        ApplyExtracted(document, item.ExtractedData);
        return Serialize(document);
    }

    public static byte[] Test(DateTime sentAtUtc)
    {
        return Serialize(new WebhookTestDocument
        {
            Event = TestEvent,
            SentAt = FormatUtc(sentAtUtc)
        });
    }

    public static string FormatUtc(DateTime value)
    {
        var utc = value.Kind switch
        {
            DateTimeKind.Utc => value,
            DateTimeKind.Local => value.ToUniversalTime(),
            _ => DateTime.SpecifyKind(value, DateTimeKind.Utc)
        };
        return utc.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture);
    }

    /// <summary>
    /// Calendar date for the invoice. A parsed value wins. Otherwise the raw text is kept.
    /// </summary>
    public static string? FormatInvoiceDate(DateTime? parsed, string? raw)
    {
        if (parsed.HasValue)
            return parsed.Value.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        return NormalizeDate(raw);
    }

    private static byte[] Serialize<T>(T document)
        => JsonSerializer.SerializeToUtf8Bytes(document, JsonOptions);

    private static string? Blank(string? value)
        => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static void ApplyExtracted(WebhookEventDocument document, string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return;

        JObject token;
        try
        {
            token = JObject.Parse(json);
        }
        catch (Newtonsoft.Json.JsonException)
        {
            return;
        }

        document.SupplierName ??= Text(token["supplier_name"]);
        document.InvoiceReference ??= Text(token["reference"]);
        document.Currency ??= Text(token["currency_code"]);
        document.InvoiceDate ??= NormalizeDate(token.Value<string>("date"));
        document.Net ??= ReadMoney(token["net_total"]);
        document.Vat ??= ReadMoney(token["vat_total"]);
        document.Gross ??= ReadMoney(token["total"]);
    }

    private static string? Text(JToken? token)
    {
        if (token == null || token.Type == JTokenType.Null) return null;
        return Blank(token.Type == JTokenType.String ? token.Value<string>() : token.ToString());
    }

    private static string? NormalizeDate(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        if (DateTime.TryParse(raw, CultureInfo.InvariantCulture, DateTimeStyles.AllowWhiteSpaces, out var parsed)
            || DateTime.TryParse(raw, CultureInfo.CurrentCulture, DateTimeStyles.AllowWhiteSpaces, out parsed))
            return parsed.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        return raw.Trim();
    }

    private static decimal? ReadMoney(JToken? token)
    {
        if (token == null || token.Type == JTokenType.Null) return null;
        try
        {
            return token.Type switch
            {
                JTokenType.Integer or JTokenType.Float => token.Value<decimal>(),
                JTokenType.String => decimal.TryParse(
                    token.Value<string>(),
                    NumberStyles.Number,
                    CultureInfo.InvariantCulture,
                    out var parsed) ? parsed : null,
                _ => null
            };
        }
        catch (FormatException)
        {
            return null;
        }
        catch (OverflowException)
        {
            return null;
        }
    }

    private sealed class WebhookEventDocument
    {
        [JsonPropertyName("event")]
        public string Event { get; set; } = "";

        [JsonPropertyName("inbox_id")]
        public string? InboxId { get; set; }

        [JsonPropertyName("filename")]
        public string? Filename { get; set; }

        [JsonPropertyName("kashflow_receipt_number")]
        public int? KashflowReceiptNumber { get; set; }

        [JsonPropertyName("kashflow_receipt_id")]
        public int? KashflowReceiptId { get; set; }

        [JsonPropertyName("supplier_code")]
        public string? SupplierCode { get; set; }

        [JsonPropertyName("supplier_name")]
        public string? SupplierName { get; set; }

        [JsonPropertyName("invoice_date")]
        public string? InvoiceDate { get; set; }

        [JsonPropertyName("invoice_reference")]
        public string? InvoiceReference { get; set; }

        [JsonPropertyName("net")]
        public decimal? Net { get; set; }

        [JsonPropertyName("vat")]
        public decimal? Vat { get; set; }

        [JsonPropertyName("gross")]
        public decimal? Gross { get; set; }

        [JsonPropertyName("currency")]
        public string? Currency { get; set; }

        [JsonPropertyName("instructions")]
        public string? Instructions { get; set; }

        [JsonPropertyName("accepted_at")]
        public string? AcceptedAt { get; set; }

        [JsonPropertyName("removed_at")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? RemovedAt { get; set; }
    }

    private sealed class WebhookTestDocument
    {
        [JsonPropertyName("event")]
        public string Event { get; set; } = TestEvent;

        [JsonPropertyName("sent_at")]
        public string SentAt { get; set; } = "";
    }
}
