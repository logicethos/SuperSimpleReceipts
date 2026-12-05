namespace SSReceipts.Core.Banking;

public enum BankMatchStatus
{
    Unmatched,
    Suggested,
    Matched
}

public sealed record BankFeedInfo(
    string Id,
    string DisplayName,
    string Provider,
    string Currency,
    decimal Balance,
    DateTimeOffset? LastSyncedAt);

public sealed record BankTransactionRecord(
    string Id,
    string FeedId,
    DateOnly Date,
    string Payee,
    string Description,
    decimal Amount,
    string Currency,
    BankMatchStatus StoredStatus,
    string? LinkedReceiptId);

public sealed record BankFeedSnapshot(
    DateTimeOffset SyncedAt,
    decimal Balance,
    IReadOnlyList<BankTransactionRecord> Transactions);

/// <summary>
/// A connected bank feed. Sample feeds stand in when no live provider is configured.
/// </summary>
public interface IBankFeed
{
    string Id { get; }
    string DisplayName { get; }
    string Provider { get; }
    Task<BankFeedSnapshot> PullAsync(CancellationToken cancellationToken = default);
}

public sealed class SampleBankFeed : IBankFeed
{
    private readonly BankFeedInfo _info;
    private readonly IReadOnlyList<BankTransactionRecord> _transactions;

    public SampleBankFeed(BankFeedInfo info, IReadOnlyList<BankTransactionRecord> transactions)
    {
        _info = info;
        _transactions = transactions;
    }

    public string Id => _info.Id;
    public string DisplayName => _info.DisplayName;
    public string Provider => _info.Provider;

    public Task<BankFeedSnapshot> PullAsync(CancellationToken cancellationToken = default)
        => Task.FromResult(new BankFeedSnapshot(DateTimeOffset.UtcNow, _info.Balance, _transactions));
}
