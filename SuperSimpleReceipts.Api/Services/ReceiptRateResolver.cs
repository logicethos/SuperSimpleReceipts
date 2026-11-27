using System;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;
using KashFlow;
using Newtonsoft.Json.Linq;

namespace SuperSimpleReceipts.Api.Services
{
    /// <summary>
    /// Chooses the foreign-per-£1 rate for a purchase receipt.
    /// A rate printed on the invoice is used when it is a positive number other than the
    /// extraction placeholder 1. A figure the KashFlow library rejects as the sterling-per-foreign
    /// reciprocal (below 1 for USD, EUR, and the other currencies in that set) is inverted.
    /// Anything else is looked up for the invoice date. GBP has no rate.
    /// </summary>
    public static class ReceiptRateResolver
    {
        public readonly record struct ResolvedReceiptRate(decimal? ForeignPerGbp, string Detail);

        public static async Task<ResolvedReceiptRate> ResolveAsync(
            string? currencyCode,
            object? statedRate,
            DateOnly? invoiceDate,
            IReceiptExchangeRateSource rates,
            CancellationToken cancellationToken)
        {
            if (rates is null) throw new ArgumentNullException(nameof(rates));

            var code = ReceiptCurrency.NormalizeCode(currencyCode);
            if (ReceiptCurrency.IsHome(code))
                return new ResolvedReceiptRate(null, "GBP");

            if (TryDocumentRate(code, statedRate, out var document, out var detail))
                return new ResolvedReceiptRate(document, detail);

            if (invoiceDate is null)
            {
                throw new InvalidOperationException(
                    $"{code} receipt has no exchange rate on the invoice and no invoice date, so the {FrankfurterExchangeRateSource.DefaultProvider} rate cannot be looked up. " +
                    "Enter the rate as foreign currency units per £1 (USD 1.3123 means £1 = $1.3123). The receipt was not posted.");
            }

            var quote = await rates.GetForeignPerGbpAsync(code, invoiceDate.Value, cancellationToken).ConfigureAwait(false);
            decimal validated;
            try
            {
                validated = ReceiptCurrency.ValidateRate(code, quote.ForeignPerGbp);
            }
            catch (ArgumentException ex)
            {
                throw new InvalidOperationException(
                    $"{quote.Provider} rate {quote.ForeignPerGbp} for {code} on {quote.RateDate:yyyy-MM-dd} is not a foreign-per-£1 rate. The receipt was not posted. {ex.Message}",
                    ex);
            }

            var dated = quote.RateDate == invoiceDate.Value
                ? quote.RateDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)
                : $"{quote.RateDate:yyyy-MM-dd} (invoice {invoiceDate.Value:yyyy-MM-dd})";
            return new ResolvedReceiptRate(validated, $"{quote.Provider} {dated}");
        }

        /// <summary>
        /// Reads a printed rate. Returns false when the field is missing, not a number, not positive,
        /// or exactly 1 (the old extraction prompt's "not stated" placeholder).
        /// </summary>
        public static bool TryDocumentRate(string currencyCode, object? statedRate, out decimal foreignPerGbp, out string detail)
        {
            foreignPerGbp = 0m;
            detail = "";
            if (!TryReadDecimal(statedRate, out var stated) || stated <= 0m || stated == 1m)
                return false;

            stated = decimal.Round(stated, 6, MidpointRounding.AwayFromZero);
            try
            {
                foreignPerGbp = ReceiptCurrency.ValidateRate(currencyCode, stated);
                detail = $"invoice {foreignPerGbp.ToString(CultureInfo.InvariantCulture)} foreign per £1";
                return true;
            }
            catch (ArgumentException) when (stated < 1m)
            {
                var inverted = decimal.Round(1m / stated, 6, MidpointRounding.AwayFromZero);
                try
                {
                    foreignPerGbp = ReceiptCurrency.ValidateRate(currencyCode, inverted);
                }
                catch (ArgumentException ex)
                {
                    throw new InvalidOperationException(
                        $"Exchange rate {stated.ToString(CultureInfo.InvariantCulture)} on this {ReceiptCurrency.NormalizeCode(currencyCode)} receipt is below 1, which is the £-per-foreign figure, and inverting it did not produce a usable foreign-per-£1 rate. The receipt was not posted. {ex.Message}",
                        ex);
                }

                detail = $"invoice printed {stated.ToString(CultureInfo.InvariantCulture)} (£ per foreign unit), using {foreignPerGbp.ToString(CultureInfo.InvariantCulture)} foreign per £1";
                return true;
            }
        }

        public static DateOnly? ReadInvoiceDate(object? value)
        {
            var text = value?.ToString();
            if (string.IsNullOrWhiteSpace(text)) return null;
            if (DateOnly.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.None, out var date))
                return date;
            if (DateTime.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var instant))
                return DateOnly.FromDateTime(instant);
            if (DateTime.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeLocal, out var local))
                return DateOnly.FromDateTime(local);
            return null;
        }

        private static bool TryReadDecimal(object? value, out decimal parsed)
        {
            parsed = 0m;
            if (value is null) return false;
            if (value is JValue token)
            {
                if (token.Type is JTokenType.Null or JTokenType.Undefined) return false;
                if (token.Type is JTokenType.Integer or JTokenType.Float)
                {
                    parsed = token.Value<decimal>();
                    return true;
                }
            }

            if (value is decimal d) { parsed = d; return true; }
            if (value is double db) { parsed = (decimal)db; return true; }
            if (value is float f) { parsed = (decimal)f; return true; }
            if (value is int i) { parsed = i; return true; }
            if (value is long l) { parsed = l; return true; }
            return decimal.TryParse(value.ToString(), NumberStyles.Number, CultureInfo.InvariantCulture, out parsed);
        }
    }
}
