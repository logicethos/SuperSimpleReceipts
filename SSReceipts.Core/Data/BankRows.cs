namespace SSReceipts.Core.Data;

public sealed class BankFeedRow
{
    public string Id { get; set; } = "";
    public string DisplayName { get; set; } = "";
    public string Provider { get; set; } = "sample";
    public string Currency { get; set; } = "GBP";
    public decimal Balance { get; set; }
    public DateTimeOffset? LastSyncedAt { get; set; }
}

public sealed class BankTransactionRow
{
    public string Id { get; set; } = "";
    public string FeedId { get; set; } = "";
    public DateOnly Date { get; set; }
    public string Payee { get; set; } = "";
    public string Description { get; set; } = "";
    public decimal Amount { get; set; }
    public string Currency { get; set; } = "GBP";
    public string Status { get; set; } = "unmatched";
    public string? LinkedReceiptId { get; set; }
}
