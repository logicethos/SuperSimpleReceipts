using SSReceipts.Core.Banking;
using SSReceipts.Core.Data;
using SSReceipts.Core.Receipts;
using Xunit;

namespace SSReceipts.Core.Tests;

public class BankFeedTests
{
    [Fact]
    public async Task Sample_Feeds_Suggest_And_Approve_Does_Not_Invent_A_KashFlow_Post()
    {
        var database = new SsReceiptsDatabase(Path.Combine(Path.GetTempPath(), "ssreceipts-tests", Guid.NewGuid().ToString("n"), "ssreceipts.db"));
        await database.MigrateAndSeedAsync();
        var store = new BankFeedStore(database);
        var feeds = await store.ListFeedsAsync();
        Assert.Contains(feeds, feed => feed.DisplayName == "Starling");
        Assert.Contains(feeds, feed => feed.DisplayName == "Revolut Business");

        var transactions = await store.ListTransactionsAsync("sample-starling");
        var receipts = new List<ReceiptDocument>
        {
            new("sample-cafe", "harbour.pdf", "Harbour Cafe", null, null, DateTimeOffset.UtcNow, null, null, "GBP", 24m, 4.80m, 28.80m, null, null, null, false, false, null, null, null)
        };
        var suggestions = BankFeedStore.Suggest(transactions, receipts);
        var cafe = Assert.Single(suggestions);
        Assert.Equal("stx-cafe", cafe.TransactionId);
        Assert.Equal("sample-cafe", cafe.ReceiptId);

        var saved = await store.ApproveMatchAsync(cafe.TransactionId, cafe.ReceiptId);
        Assert.Equal(BankMatchStatus.Matched, saved.StoredStatus);
        Assert.Equal("sample-cafe", saved.LinkedReceiptId);
        var again = await store.ListTransactionsAsync("sample-starling");
        Assert.DoesNotContain(BankFeedStore.Suggest(again, receipts), item => item.TransactionId == "stx-cafe");
    }

    [Fact]
    public async Task Added_Feed_Becomes_A_Stored_Tab()
    {
        var database = new SsReceiptsDatabase(Path.Combine(Path.GetTempPath(), "ssreceipts-tests", Guid.NewGuid().ToString("n"), "ssreceipts.db"));
        await database.MigrateAndSeedAsync();
        var store = new BankFeedStore(database);
        await store.EnsureSamplesAsync();
        var created = await store.AddSampleFeedAsync("Example Credit Union", "GBP");
        var feeds = await store.ListFeedsAsync();
        Assert.Contains(feeds, feed => feed.Id == created.Id && feed.Provider == "sample");
        var lines = await store.ListTransactionsAsync(created.Id);
        Assert.Single(lines);
        Assert.Equal(BankMatchStatus.Unmatched, lines[0].StoredStatus);
    }
}
