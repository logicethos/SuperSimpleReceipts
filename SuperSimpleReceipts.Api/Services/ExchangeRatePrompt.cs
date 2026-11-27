using System;
using System.Threading.Tasks;
using SuperSimpleReceipts.Api.Models;

namespace SuperSimpleReceipts.Api.Services
{
    /// <summary>
    /// The extraction prompt for <c>exchange_rate</c>. The previous default told the model to return
    /// 1.0 when the invoice did not state a rate. That placeholder is not a foreign-per-£1 rate.
    /// A prompt a reviewer has edited is left as they saved it.
    /// </summary>
    public static class ExchangeRatePrompt
    {
        public const string FieldKey = "exchange_rate";

        public const string PreviousDefault =
            "If the receipt is not in GBP, find the exchange rate if mentioned, otherwise return 1.0.";

        public const string Current =
            "If the receipt is not in GBP and it prints an exchange rate, return that number as printed. Prefer foreign currency units per £1 (USD 1.3123 means £1 = $1.3123). If it only prints sterling per 1 foreign unit (for example 0.762), return 0.762 and do not invert it. If no rate is printed, return null. Do not return 1.";

        public static async Task EnsureAsync(AppDbContext db)
        {
            var row = await db.PromptConfigs.FindAsync(FieldKey).ConfigureAwait(false);
            if (row == null || row.Prompt != PreviousDefault) return;
            row.Prompt = Current;
            row.UpdatedAt = DateTime.UtcNow;
            await db.SaveChangesAsync().ConfigureAwait(false);
        }
    }
}
