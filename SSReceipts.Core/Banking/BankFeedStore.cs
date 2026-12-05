using Microsoft.EntityFrameworkCore;
using SSReceipts.Core.Data;
using SSReceipts.Core.Receipts;

namespace SSReceipts.Core.Banking;

public sealed record MatchSuggestion(string TransactionId, string ReceiptId, string Payee, decimal Amount, string Reason);

public sealed class BankFeedStore
{
    private readonly SsReceiptsDatabase _database;

    public BankFeedStore(SsReceiptsDatabase database) => _database = database;

    public async Task EnsureSamplesAsync(CancellationToken cancellationToken = default)
    {
        await using var db = _database.CreateContext();
        if (await db.BankFeeds.AnyAsync(cancellationToken).ConfigureAwait(false)) return;

        var synced = DateTimeOffset.UtcNow;
        db.BankFeeds.AddRange(
            new BankFeedRow { Id = "sample-starling", DisplayName = "Starling", Provider = "sample", Currency = "GBP", Balance = 1842.40m, LastSyncedAt = synced },
            new BankFeedRow { Id = "sample-revolut", DisplayName = "Revolut Business", Provider = "sample", Currency = "GBP", Balance = 640.15m, LastSyncedAt = synced });
        db.BankTransactions.AddRange(
            Tx("stx-cafe", "sample-starling", new DateOnly(2026, 11, 20), "Harbour Cafe", "Card purchase", -28.80m, "GBP", "unmatched", null),
            Tx("stx-stationery", "sample-starling", new DateOnly(2026, 11, 18), "Example Stationery Ltd", "Invoice INV-1042", -118.30m, "GBP", "matched", "sample-stationery"),
            Tx("stx-parking", "sample-starling", new DateOnly(2026, 11, 12), "City Parking", "Car park", -6.50m, "GBP", "unmatched", null),
            Tx("rtx-software", "sample-revolut", new DateOnly(2026, 11, 22), "Example Software", "Subscription SUB-19", -16.50m, "GBP", "unmatched", null),
            Tx("rtx-unknown", "sample-revolut", new DateOnly(2026, 11, 15), "Northwind Supplies", "Card payment", -40.00m, "GBP", "unmatched", null));
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<BankFeedInfo>> ListFeedsAsync(CancellationToken cancellationToken = default)
    {
        await EnsureSamplesAsync(cancellationToken).ConfigureAwait(false);
        await using var db = _database.CreateContext();
        var rows = await db.BankFeeds.AsNoTracking().OrderBy(row => row.DisplayName).ToListAsync(cancellationToken).ConfigureAwait(false);
        return rows.Select(Map).ToList();
    }

    public async Task<IReadOnlyList<BankTransactionRecord>> ListTransactionsAsync(string feedId, CancellationToken cancellationToken = default)
    {
        await using var db = _database.CreateContext();
        var rows = await db.BankTransactions.AsNoTracking().Where(row => row.FeedId == feedId).OrderByDescending(row => row.Date).ToListAsync(cancellationToken).ConfigureAwait(false);
        return rows.Select(Map).ToList();
    }

    public async Task<IReadOnlyList<BankTransactionRecord>> ListAllTransactionsAsync(CancellationToken cancellationToken = default)
    {
        await using var db = _database.CreateContext();
        var rows = await db.BankTransactions.AsNoTracking().OrderByDescending(row => row.Date).ToListAsync(cancellationToken).ConfigureAwait(false);
        return rows.Select(Map).ToList();
    }

    public IBankFeed Open(BankFeedInfo info)
    {
        return new SampleBankFeed(info, Array.Empty<BankTransactionRecord>());
    }

    public async Task<BankFeedInfo> SyncAsync(string feedId, CancellationToken cancellationToken = default)
    {
        await using var db = _database.CreateContext();
        var feed = await db.BankFeeds.FindAsync(new object[] { feedId }, cancellationToken).ConfigureAwait(false)
            ?? throw new InvalidOperationException("That bank feed is not connected.");
        feed.LastSyncedAt = DateTimeOffset.UtcNow;
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        return Map(feed);
    }

    public async Task<BankFeedInfo> AddSampleFeedAsync(string displayName, string currency, CancellationToken cancellationToken = default)
    {
        var name = displayName.Trim();
        if (name.Length is < 2 or > 60) throw new ArgumentException("Enter a feed name.");
        var id = "feed-" + Guid.NewGuid().ToString("n")[..8];
        await using var db = _database.CreateContext();
        var feed = new BankFeedRow
        {
            Id = id,
            DisplayName = name,
            Provider = "sample",
            Currency = string.IsNullOrWhiteSpace(currency) ? "GBP" : currency.Trim().ToUpperInvariant(),
            Balance = -12.00m,
            LastSyncedAt = DateTimeOffset.UtcNow
        };
        db.BankFeeds.Add(feed);
        db.BankTransactions.Add(Tx(id + "-1", id, DateOnly.FromDateTime(DateTime.UtcNow), "Sample counterparty", "Sample line for " + name, -12.00m, feed.Currency, "unmatched", null));
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        return Map(feed);
    }

    /// <summary>
    /// Records the approved link in SQLite. Does not call KashFlow.
    /// </summary>
    public async Task<BankTransactionRecord> ApproveMatchAsync(string transactionId, string receiptId, CancellationToken cancellationToken = default)
    {
        await using var db = _database.CreateContext();
        var row = await db.BankTransactions.FindAsync(new object[] { transactionId }, cancellationToken).ConfigureAwait(false)
            ?? throw new InvalidOperationException("That bank transaction was not found.");
        row.Status = "matched";
        row.LinkedReceiptId = receiptId;
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        return Map(row);
    }

    public static IReadOnlyList<MatchSuggestion> Suggest(IReadOnlyList<BankTransactionRecord> transactions, IReadOnlyList<ReceiptDocument> receipts)
    {
        var suggestions = new List<MatchSuggestion>();
        foreach (var transaction in transactions)
        {
            if (transaction.StoredStatus == BankMatchStatus.Matched || transaction.LinkedReceiptId is not null) continue;
            var amount = Math.Abs(transaction.Amount);
            var hit = receipts.FirstOrDefault(receipt =>
                string.Equals(receipt.CurrencyCode, transaction.Currency, StringComparison.OrdinalIgnoreCase)
                && Math.Abs(receipt.Total - amount) <= 0.02m
                && NamesRelate(transaction.Payee, receipt.SupplierName));
            if (hit is null) continue;
            suggestions.Add(new MatchSuggestion(transaction.Id, hit.Id, transaction.Payee, transaction.Amount, "Amount and supplier agree. Not posted until you approve."));
        }
        return suggestions;
    }

    private static bool NamesRelate(string payee, string? supplier)
    {
        if (string.IsNullOrWhiteSpace(supplier)) return false;
        var left = SupplierNameNormalizer.Normalize(payee);
        var right = SupplierNameNormalizer.Normalize(supplier);
        return left.Contains(right, StringComparison.Ordinal) || right.Contains(left, StringComparison.Ordinal);
    }

    private static BankTransactionRow Tx(string id, string feedId, DateOnly date, string payee, string description, decimal amount, string currency, string status, string? receipt)
        => new()
        {
            Id = id,
            FeedId = feedId,
            Date = date,
            Payee = payee,
            Description = description,
            Amount = amount,
            Currency = currency,
            Status = status,
            LinkedReceiptId = receipt
        };

    private static BankFeedInfo Map(BankFeedRow row)
        => new(row.Id, row.DisplayName, row.Provider, row.Currency, row.Balance, row.LastSyncedAt);

    private static BankTransactionRecord Map(BankTransactionRow row)
        => new(row.Id, row.FeedId, row.Date, row.Payee, row.Description, row.Amount, row.Currency, ParseStatus(row.Status), row.LinkedReceiptId);

    private static BankMatchStatus ParseStatus(string status) => status switch
    {
        "matched" => BankMatchStatus.Matched,
        "suggested" => BankMatchStatus.Suggested,
        _ => BankMatchStatus.Unmatched
    };
}
