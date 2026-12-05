namespace SSReceipts.Core.Reconciliation;

/// <summary>
/// Items the spec lists as unresolved. Modules must not pick a side.
/// </summary>
public static class OpenConflicts
{
    public static IReadOnlyList<string> Items { get; } =
    [
        "FX booking changed three times in two days. Current behaviour is bank-rate full payment, never Settle. Stale playbook rows that still mention Settle are not treated as rules.",
        "Purchase date window has no exact day count. window_days stays unset. Do not invent a number of days.",
        "No formal cap on marketplace coupon or FX shortfalls. Do not invent a maximum.",
        "TODO: Cursor supplier code is unresolved (XAIC01 versus a dedicated Cursor code). Do not choose one here.",
        "TODO: Booking.com partner supplier code is unresolved (a new seller code versus BOOKING). Do not choose one here.",
        "TODO: Holiday Extras supplier code is unresolved (TRAV02 versus HOLIDAYEXTRA). Do not choose one here.",
        "TODO: Bitwarden VAT wording without a jurisdiction VAT number stays 'do not guess'. The 27 Nov correction is customer history, not a generic rate.",
        "TODO: xAI nominal 5001 versus historical 5005. Do not guess when a new line is unclear.",
        "TODO: Google Cloud VAT is recorded as 0% but is not explicitly reverse charge. Do not relabel it.",
        "Payment dates from before the statement-settled-date rule are not precedents.",
        "Marketplace matching is by checkout, not by subset-sum across checkouts. The older subset-sum wording is not implemented.",
        "TODO: Intake FX (invoice rate, ECB fallback) applies only after that app is redeployed. Do not assume intake already books the bank rate.",
        "A receipt net read back from the books is the home-currency ledger total, not a foreign amount."
    ];
}
