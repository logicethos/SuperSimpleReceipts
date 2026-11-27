using System;
using System.Threading;
using System.Threading.Tasks;

namespace SuperSimpleReceipts.Api.Services
{
    /// <summary>
    /// A published foreign-per-£1 rate for one calendar day.
    /// <see cref="ForeignPerGbp"/> is units of the foreign currency for £1 (USD 1.3123 means £1 = $1.3123).
    /// </summary>
    public sealed record ExchangeRateQuote(decimal ForeignPerGbp, DateOnly RateDate, string Provider);

    /// <summary>
    /// Historical exchange rates. Implementations must fail when they cannot return the rate for the
    /// requested invoice date. They must not substitute today's rate or a hardcoded figure.
    /// </summary>
    public interface IReceiptExchangeRateSource
    {
        Task<ExchangeRateQuote> GetForeignPerGbpAsync(
            string currencyCode,
            DateOnly invoiceDate,
            CancellationToken cancellationToken);
    }
}
