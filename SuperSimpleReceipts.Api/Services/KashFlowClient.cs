using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using KashFlow;
using Lib = KashFlow;
using Newtonsoft.Json.Linq;

namespace SuperSimpleReceipts.Api.Services
{
    /// <summary>
    /// Thin adapter over the shared KashFlow library. Keeps the receipt/supplier
    /// shapes this app already uses while the library owns the SOAP transport.
    /// </summary>
    public sealed class KashFlowClient : IDisposable
    {
        private readonly Lib.KashFlowClient _client;
        private readonly IReceiptExchangeRateSource _exchangeRates;

        public KashFlowClient(string username, string password, IReceiptExchangeRateSource exchangeRates, HttpClient? kashFlowHttpClient = null)
        {
            if (username is null) throw new ArgumentNullException(nameof(username));
            if (password is null) throw new ArgumentNullException(nameof(password));
            _exchangeRates = exchangeRates ?? throw new ArgumentNullException(nameof(exchangeRates));
            _client = new Lib.KashFlowClient(new KashFlowClientOptions(username, password), kashFlowHttpClient);
        }

        public async Task<List<dynamic>> GetSuppliersAsync(CancellationToken cancellationToken = default)
        {
            var suppliers = await _client.GetSuppliersAsync(cancellationToken).ConfigureAwait(false);
            return suppliers
                .Select(s => (dynamic)new
                {
                    s.SupplierID,
                    s.Name,
                    s.Code,
                    // Preferred nominal lives in local SupplierDefaults, not on the SOAP Supplier type.
                    DefaultNominalCode = 0,
                })
                .ToList();
        }

        public async Task<List<dynamic>> GetNominalCodesAsync(CancellationToken cancellationToken = default)
        {
            var nominals = await _client.GetNominalCodesAsync(cancellationToken).ConfigureAwait(false);
            return nominals
                .Select(n => (dynamic)new
                {
                    ID = n.Id,
                    Code = n.Code.ToString(CultureInfo.InvariantCulture),
                    n.Name,
                })
                .ToList();
        }

        public async Task<List<dynamic>> GetVATRatesAsync(CancellationToken cancellationToken = default)
        {
            var rates = await _client.GetVATRatesAsync(cancellationToken).ConfigureAwait(false);
            return rates
                .Select(v => (dynamic)new
                {
                    v.ID,
                    v.Name,
                    Rate = v.Value,
                })
                .ToList();
        }

        public async Task<List<dynamic>> GetCurrenciesAsync(CancellationToken cancellationToken = default)
        {
            var currencies = await _client.GetCurrenciesAsync(cancellationToken).ConfigureAwait(false);
            return currencies
                .Select(c => (dynamic)new
                {
                    ID = c.CurrencyId,
                    Code = c.CurrencyCode,
                    Name = c.CurrencyCode,
                })
                .ToList();
        }

        public async Task<int> InsertSupplierAsync(
            string name,
            string code = "",
            string vat = "",
            string email = "",
            string address = "",
            string website = "",
            string telephone = "",
            string postcode = "",
            int currencyId = 0,
            int nominalId = 0,
            CancellationToken cancellationToken = default)
        {
            var supplier = new Supplier
            {
                SupplierID = 0,
                Code = code ?? "",
                Name = name ?? "",
                Contact = "",
                Mobile = "",
                Fax = "",
                Address1 = address ?? "",
                Address2 = "",
                Address3 = "",
                Address4 = "",
                PostCode = postcode ?? "",
                Telephone = telephone ?? "",
                Website = website ?? "",
                Email = email ?? "",
                EC = 0,
                VATNumber = vat ?? "",
                Notes = "",
                CurrencyID = currencyId,
                PaymentTerms = 30,
            };

            var id = await _client.InsertSupplierAsync(supplier, cancellationToken).ConfigureAwait(false);
            if (id <= 0)
                throw new Exception($"KashFlow InsertSupplier failed (Result={id}).");

            _ = nominalId; // reserved for callers that also persist local SupplierDefaults
            return id;
        }

        public async Task<int> InsertReceiptAsync(dynamic receipt, CancellationToken cancellationToken = default)
        {
            if (receipt == null) return -1;

            var lines = new KashFlowAnyList<ReceiptLine2>();
            decimal netTotal = 0;
            decimal vatTotal = 0;

            var rawLines = receipt["lines"] ?? receipt["Lines"];
            if (rawLines != null)
            {
                foreach (var line in rawLines)
                {
                    decimal lineNet = ToDecimal(line["unit_net"] ?? line["UnitNet"]);
                    decimal lineVat = ToDecimal(line["vat_total"] ?? line["VatAmount"]);
                    netTotal += lineNet;
                    vatTotal += lineVat;

                    lines.Add(new ReceiptLine2
                    {
                        Quantity = 1,
                        Description = ToString(line["description"] ?? line["Description"]),
                        Rate = lineNet,
                        ChargeType = ToInt(line["nominal_code_id"] ?? line["ChargeType"], 5000),
                        VatRate = ToDecimal(line["vat_rate_percentage"]),
                        VatAmount = lineVat,
                    });
                }
            }

            if (netTotal == 0) netTotal = ToDecimal(receipt["net_total"] ?? receipt["NetAmount"]);
            if (vatTotal == 0) vatTotal = ToDecimal(receipt["vat_total"] ?? receipt["VATAmount"]);

            DateTime? receiptDate = null;
            string rawDate = ToString(receipt["date"] ?? receipt["Date"]);
            var invoiceDate = ReceiptRateResolver.ReadInvoiceDate(rawDate);
            if (invoiceDate is DateOnly day)
                receiptDate = day.ToDateTime(TimeOnly.MinValue);

            var currencyCode = ReceiptCurrency.NormalizeCode(ToString(receipt["currency_code"] ?? receipt["CurrencyCode"], "GBP"));
            // Line Rate and VatAmount stay in the document currency. The library divides them by
            // ExchangeRate (foreign units per £1) before the SOAP call.
            var resolved = await ReceiptRateResolver.ResolveAsync(
                currencyCode,
                First(receipt, "exchange_rate", "ExchangeRate", "exchangeRate"),
                invoiceDate,
                _exchangeRates,
                cancellationToken).ConfigureAwait(false);

            var payload = new Receipt2
            {
                ReceiptDBId = 0,
                ReceiptNumber = 0,
                ReceiptDate = receiptDate,
                SupplierId = ToInt(receipt["supplier_id"] ?? receipt["SupplierId"] ?? receipt["SupplierID"]),
                SupplierReference = ToString(receipt["reference"] ?? receipt["Reference"]),
                CurrencyCode = currencyCode,
                ExchangeRate = resolved.ForeignPerGbp ?? 1m,
                NetAmount = netTotal,
                VATAmount = vatTotal,
                Lines = lines,
            };

            var rateText = resolved.ForeignPerGbp?.ToString(CultureInfo.InvariantCulture) ?? "1";
            Console.WriteLine($"📡 KashFlow: Sending InsertReceipt2 (Net: {netTotal}, VAT: {vatTotal}, Currency: {payload.CurrencyCode}, ExchangeRate: {rateText} {resolved.Detail})");

            try
            {
                return await _client.InsertReceipt2Async(payload, cancellationToken).ConfigureAwait(false);
            }
            catch (KashFlowException ex)
            {
                // Preserve the previous int-error convention used by Confirm().
                if (TryParseErrorCode(ex.StatusDetail ?? ex.Message, out var code))
                    return code;
                Console.WriteLine($"❌ KashFlow InsertReceipt2: {ex.Message}");
                return -1;
            }
        }

        public void Dispose() => _client.Dispose();

        private static object? First(dynamic receipt, params string[] keys)
        {
            foreach (var key in keys)
            {
                object? value = receipt[key];
                if (value is JValue token && token.Type is JTokenType.Null or JTokenType.Undefined)
                    continue;
                if (value != null) return value;
            }
            return null;
        }

        private static string ToString(object? value, string fallback = "")
            => value?.ToString() ?? fallback;

        private static int ToInt(object? value, int fallback = 0)
        {
            if (value == null) return fallback;
            if (value is int i) return i;
            if (value is long l) return (int)l;
            if (value is decimal d) return (int)d;
            return int.TryParse(value.ToString(), NumberStyles.Any, CultureInfo.InvariantCulture, out var parsed)
                ? parsed
                : fallback;
        }

        private static decimal ToDecimal(object? value)
        {
            if (value == null) return 0m;
            if (value is decimal d) return d;
            if (value is double db) return (decimal)db;
            if (value is float f) return (decimal)f;
            if (value is int i) return i;
            if (value is long l) return l;
            return decimal.TryParse(value.ToString(), NumberStyles.Any, CultureInfo.InvariantCulture, out var parsed)
                ? parsed
                : 0m;
        }

        private static bool TryParseErrorCode(string text, out int code)
        {
            code = -1;
            if (string.IsNullOrWhiteSpace(text)) return false;
            // Messages sometimes embed codes like "-101" or "error -101".
            foreach (var token in text.Split(' ', StringSplitOptions.RemoveEmptyEntries))
            {
                if (int.TryParse(token.Trim().Trim(',', '.', ';'), out var n) && n < 0)
                {
                    code = n;
                    return true;
                }
            }
            return false;
        }
    }
}
