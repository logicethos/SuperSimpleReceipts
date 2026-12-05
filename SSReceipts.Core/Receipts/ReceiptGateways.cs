using System.Net.Http.Json;
using System.Text;
using System.Text.Json;

namespace SSReceipts.Core.Receipts;

public interface IReceiptGateway
{
    bool IsSample { get; }
    string StatusText { get; }
    Task<IReadOnlyList<ReceiptDocument>> ListAsync(CancellationToken cancellationToken = default);
    ReceiptDocument? Find(string id);
    Task<string> DeleteAsync(string id, CancellationToken cancellationToken = default);
    Task<string> SubmitAsync(ReceiptDocument receipt, CancellationToken cancellationToken = default);
    Task<string> AcceptMatchAsync(ReceiptDocument receipt, CancellationToken cancellationToken = default);
    Task<string> RejectMatchAsync(string id, CancellationToken cancellationToken = default);
    Task<string> EditTotalsAsync(string id, decimal net, decimal vat, decimal total, CancellationToken cancellationToken = default);
}

/// <summary>
/// Talks to the existing SSReceipts HTTP API. It does not open the learning database.
/// </summary>
public sealed class HttpReceiptGateway : IReceiptGateway
{
    private readonly HttpClient _http;
    private readonly string _baseUrl;
    private readonly List<ReceiptDocument> _cache = new();

    public HttpReceiptGateway(HttpClient http, string baseUrl)
    {
        _http = http;
        _baseUrl = baseUrl.TrimEnd('/');
    }

    public bool IsSample => false;
    public string StatusText => $"Live inbox at {_baseUrl}";

    public async Task<IReadOnlyList<ReceiptDocument>> ListAsync(CancellationToken cancellationToken = default)
    {
        using var response = await _http.GetAsync($"{_baseUrl}/api/receipts/inbox", cancellationToken).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        using var document = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken).ConfigureAwait(false);
        var items = document.RootElement.EnumerateArray().Select(ReceiptParser.FromInboxItem).ToList();
        lock (_cache)
        {
            _cache.Clear();
            _cache.AddRange(items);
        }
        return items;
    }

    public ReceiptDocument? Find(string id)
    {
        lock (_cache) return _cache.FirstOrDefault(item => item.Id == id);
    }

    public async Task<string> DeleteAsync(string id, CancellationToken cancellationToken = default)
    {
        using var response = await _http.DeleteAsync($"{_baseUrl}/api/receipts/inbox/{Uri.EscapeDataString(id)}", cancellationToken).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        lock (_cache) _cache.RemoveAll(item => item.Id == id);
        return "Removed from the inbox. KashFlow was not changed.";
    }

    public async Task<string> SubmitAsync(ReceiptDocument receipt, CancellationToken cancellationToken = default)
    {
        var payload = new
        {
            invoice = new
            {
                supplier_id = receipt.SupplierId,
                supplier_name = receipt.SupplierName,
                date = receipt.InvoiceDate?.ToString("yyyy-MM-dd"),
                reference = receipt.Reference,
                currency_code = receipt.CurrencyCode,
                vat_total = receipt.Vat,
                total = receipt.Total,
                exchange_rate = receipt.ExchangeRate,
                lines = new[]
                {
                    new
                    {
                        description = receipt.Description ?? "Receipt",
                        unit_net = receipt.Net,
                        quantity = 1,
                        vat_rate_id = 1,
                        nominal_code_id = 5000
                    }
                }
            },
            file_hash = receipt.FileHash,
            filename = receipt.Filename,
            inbox_id = receipt.Id
        };
        using var response = await _http.PostAsJsonAsync($"{_baseUrl}/api/receipts/confirm", payload, cancellationToken).ConfigureAwait(false);
        var body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
            throw new InvalidOperationException($"KashFlow post failed ({(int)response.StatusCode}). {Trim(body)}");
        lock (_cache) _cache.RemoveAll(item => item.Id == receipt.Id);
        return "Posted through the existing confirm API.";
    }

    public async Task<string> AcceptMatchAsync(ReceiptDocument receipt, CancellationToken cancellationToken = default)
    {
        if (receipt.SupplierId is null or 0 || string.IsNullOrWhiteSpace(receipt.SupplierName))
            throw new InvalidOperationException("Accept needs a supplier id and the name printed on the receipt.");
        var payload = new { alias = receipt.SupplierName, supplier_id = receipt.SupplierId, description = receipt.Description };
        using var response = await _http.PostAsJsonAsync($"{_baseUrl}/api/receipts/learn-supplier", payload, cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
            throw new InvalidOperationException("The learn-supplier call failed.");
        return $"Remembered {receipt.SupplierName} as supplier {receipt.SupplierId}.";
    }

    public Task<string> RejectMatchAsync(string id, CancellationToken cancellationToken = default)
    {
        lock (_cache)
        {
            var index = _cache.FindIndex(item => item.Id == id);
            if (index < 0) throw new InvalidOperationException("That receipt is not in the inbox.");
            _cache[index] = _cache[index] with { MatchRejected = true, SupplierId = null };
        }
        return Task.FromResult("Match rejected in this app. The inbox API has no reject route, and KashFlow was not changed.");
    }

    public Task<string> EditTotalsAsync(string id, decimal net, decimal vat, decimal total, CancellationToken cancellationToken = default)
    {
        lock (_cache)
        {
            var index = _cache.FindIndex(item => item.Id == id);
            if (index < 0) throw new InvalidOperationException("That receipt is not in the inbox.");
            _cache[index] = _cache[index] with { Net = net, Vat = vat, Total = total };
        }
        return Task.FromResult("Totals updated in this review session. They are sent to KashFlow only if you submit the receipt.");
    }

    private static string Trim(string body) => body.Length <= 240 ? body : body[..240];
}

public sealed class SampleReceiptGateway : IReceiptGateway
{
    private readonly List<ReceiptDocument> _items;

    public SampleReceiptGateway()
    {
        var now = DateTimeOffset.UtcNow;
        _items = new List<ReceiptDocument>
        {
            new(
                "sample-stationery",
                "stationery.pdf",
                "Example Stationery Ltd",
                401,
                now.AddDays(-2),
                now.AddHours(-5),
                "INV-1042",
                "Office paper",
                "GBP",
                98.58m,
                19.72m,
                118.30m,
                null,
                "Check the VAT before posting.",
                null,
                false,
                false,
                MinimalPdf.Create("Example Stationery Ltd", new[] { "Invoice INV-1042", "Office paper", "Net 98.58", "VAT 19.72", "Total 118.30 GBP" }),
                "application/pdf",
                "sample-hash-stationery"),
            new(
                "sample-cafe",
                "harbour-cafe.pdf",
                "Harbour Cafe",
                null,
                now.AddDays(-1),
                now.AddHours(-2),
                "T-88",
                "Team lunch",
                "GBP",
                24.00m,
                4.80m,
                28.80m,
                null,
                null,
                null,
                false,
                false,
                MinimalPdf.Create("Harbour Cafe", new[] { "Receipt T-88", "Team lunch", "Net 24.00", "VAT 4.80", "Total 28.80 GBP" }),
                "application/pdf",
                "sample-hash-cafe"),
            new(
                "sample-foreign",
                "software-tools.pdf",
                "Example Software",
                88,
                now.AddDays(-6),
                now.AddHours(-1),
                "SUB-19",
                "Subscription",
                "USD",
                20.00m,
                0m,
                22.00m,
                1.27m,
                null,
                null,
                false,
                false,
                MinimalPdf.Create("Example Software", new[] { "Subscription SUB-19", "Net 20.00 USD", "VAT 0.00", "Total 22.00 USD", "Rate 1.27 per 1 home unit" }),
                "application/pdf",
                "sample-hash-foreign")
        };
    }

    public bool IsSample => true;
    public string StatusText => "Sample inbox. The receipts API is not running, so nothing is posted to KashFlow.";

    public Task<IReadOnlyList<ReceiptDocument>> ListAsync(CancellationToken cancellationToken = default)
        => Task.FromResult<IReadOnlyList<ReceiptDocument>>(_items.ToList());

    public ReceiptDocument? Find(string id) => _items.FirstOrDefault(item => item.Id == id);

    public Task<string> DeleteAsync(string id, CancellationToken cancellationToken = default)
    {
        var removed = _items.RemoveAll(item => item.Id == id);
        if (removed == 0) throw new InvalidOperationException("That receipt is not in the sample inbox.");
        return Task.FromResult("Removed from the sample inbox.");
    }

    public Task<string> SubmitAsync(ReceiptDocument receipt, CancellationToken cancellationToken = default)
    {
        _items.RemoveAll(item => item.Id == receipt.Id);
        return Task.FromResult("Recorded as submitted in the sample inbox. KashFlow was not called.");
    }

    public Task<string> AcceptMatchAsync(ReceiptDocument receipt, CancellationToken cancellationToken = default)
    {
        var index = _items.FindIndex(item => item.Id == receipt.Id);
        if (index < 0) throw new InvalidOperationException("That receipt is not in the sample inbox.");
        var supplierId = receipt.SupplierId is > 0 ? receipt.SupplierId : 9000;
        _items[index] = _items[index] with { SupplierId = supplierId, MatchRejected = false };
        return Task.FromResult($"Sample match accepted for {_items[index].SupplierName}.");
    }

    public Task<string> RejectMatchAsync(string id, CancellationToken cancellationToken = default)
    {
        var index = _items.FindIndex(item => item.Id == id);
        if (index < 0) throw new InvalidOperationException("That receipt is not in the sample inbox.");
        _items[index] = _items[index] with { MatchRejected = true, SupplierId = null };
        return Task.FromResult("Sample match rejected.");
    }

    public Task<string> EditTotalsAsync(string id, decimal net, decimal vat, decimal total, CancellationToken cancellationToken = default)
    {
        var index = _items.FindIndex(item => item.Id == id);
        if (index < 0) throw new InvalidOperationException("That receipt is not in the sample inbox.");
        _items[index] = _items[index] with { Net = net, Vat = vat, Total = total };
        return Task.FromResult("Sample totals updated.");
    }
}

/// <summary>
/// Uses the live API when it answers, and the sample inbox when it does not.
/// </summary>
public sealed class SwitchingReceiptGateway : IReceiptGateway
{
    private readonly HttpReceiptGateway _live;
    private readonly SampleReceiptGateway _sample = new();
    private IReceiptGateway _active;

    public SwitchingReceiptGateway(HttpClient http, string baseUrl)
    {
        _live = new HttpReceiptGateway(http, baseUrl);
        _active = _sample;
    }

    public bool IsSample => _active.IsSample;
    public string StatusText => _active.StatusText;

    public async Task<IReadOnlyList<ReceiptDocument>> ListAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(3));
            var items = await _live.ListAsync(timeout.Token).ConfigureAwait(false);
            _active = _live;
            return items;
        }
        catch (Exception) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            _active = _sample;
            return await _sample.ListAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    public ReceiptDocument? Find(string id) => _active.Find(id);
    public Task<string> DeleteAsync(string id, CancellationToken cancellationToken = default) => _active.DeleteAsync(id, cancellationToken);
    public Task<string> SubmitAsync(ReceiptDocument receipt, CancellationToken cancellationToken = default) => _active.SubmitAsync(receipt, cancellationToken);
    public Task<string> AcceptMatchAsync(ReceiptDocument receipt, CancellationToken cancellationToken = default) => _active.AcceptMatchAsync(receipt, cancellationToken);
    public Task<string> RejectMatchAsync(string id, CancellationToken cancellationToken = default) => _active.RejectMatchAsync(id, cancellationToken);
    public Task<string> EditTotalsAsync(string id, decimal net, decimal vat, decimal total, CancellationToken cancellationToken = default) => _active.EditTotalsAsync(id, net, vat, total, cancellationToken);
}
