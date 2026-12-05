using Avalonia.Media.Imaging;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PDFtoImage;
using SkiaSharp;
using SSReceipts.Core.Agent;
using SSReceipts.Core.Banking;
using SSReceipts.Core.Receipts;
using SSReceipts.Core.Reconciliation;
using SSReceipts.Desktop.Services;

namespace SSReceipts.Desktop.ViewModels;

public partial class ChatLine : ObservableObject
{
    public string Role { get; init; } = "";
    [ObservableProperty] private string _text = "";
    public bool IsApproval { get; init; }
    public string CallId { get; init; } = "";
    public string Before { get; init; } = "";
    public string After { get; init; } = "";
    public bool IsDiff => Before.Length > 0 || After.Length > 0;
    public string DenyLabel { get; init; } = "Deny";
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowActions))]
    private string _state = "";
    public IRelayCommand? ApproveCommand { get; set; }
    public IRelayCommand? DenyCommand { get; set; }
    public bool ShowActions => IsApproval && State == "Pending";
}

public partial class AssistantViewModel : ObservableObject
{
    private readonly AppServices _services;
    private ChatLine? _streaming;

    public AssistantViewModel(AppServices services)
    {
        _services = services;
        services.Approvals.Raised += OnApproval;
        Lines.Add(new ChatLine
        {
            Role = "Assistant",
            Text = "Ask about receipts, totals, VAT, matches, or rules. Changes wait until you click Approve. " + services.ClientModeHint() + "."
        });
    }

    public Avalonia.Collections.AvaloniaList<ChatLine> Lines { get; } = new();
    [ObservableProperty] private string _draft = "";
    [ObservableProperty] private bool _busy;
    [ObservableProperty] private string _authLabel = "Not signed in";

    public async Task RefreshAuthAsync()
    {
        var status = await _services.ApiKeys.GetStatusAsync().ConfigureAwait(false);
        AuthLabel = status.SignedIn ? status.Label : "Not signed in";
    }

    [RelayCommand]
    private async Task SendAsync()
    {
        var text = Draft.Trim();
        if (text.Length == 0 || Busy) return;
        Draft = "";
        Busy = true;
        Lines.Add(new ChatLine { Role = "You", Text = text });
        _streaming = new ChatLine { Role = "Assistant", Text = "" };
        Lines.Add(_streaming);
        try
        {
            var client = await _services.ClientAsync().ConfigureAwait(true);
            await foreach (var evt in client.SendAsync(text).ConfigureAwait(true))
            {
                if (evt.Kind == AgentEventKind.Text)
                    _streaming.Text += evt.Text;
                else if (evt.Kind == AgentEventKind.Status)
                    Lines.Insert(Lines.Count - 1, new ChatLine { Role = "Tool", Text = evt.Text });
                else if (evt.Kind == AgentEventKind.Error)
                    _streaming.Text += ( _streaming.Text.Length == 0 ? "" : "\n") + evt.Text;
            }
            if (_streaming.Text.Length == 0) _streaming.Text = "Done.";
        }
        catch (Exception ex)
        {
            _streaming.Text = ex.Message;
        }
        finally
        {
            _streaming = null;
            Busy = false;
        }
    }

    private void OnApproval(PendingApproval approval)
    {
        Avalonia.Threading.Dispatcher.UIThread.Post(() =>
        {
            if (Lines.Any(line => line.CallId == approval.CallId)) return;
            var line = new ChatLine
            {
                Role = "Approval",
                IsApproval = true,
                CallId = approval.CallId,
                State = "Pending",
                Before = approval.Mutation.Before ?? "",
                After = approval.Mutation.After ?? "",
                DenyLabel = string.IsNullOrEmpty(approval.Mutation.Before) && string.IsNullOrEmpty(approval.Mutation.After) ? "Deny" : "Reject",
                Text = approval.Mutation.Title + "\n" + approval.Mutation.Detail
            };
            line.ApproveCommand = new RelayCommand(() => Resolve(line, true));
            line.DenyCommand = new RelayCommand(() => Resolve(line, false));
            var index = _streaming is null ? Lines.Count : Lines.Count - 1;
            Lines.Insert(Math.Max(0, index), line);
        });
    }

    private void Resolve(ChatLine line, bool approved)
    {
        if (line.State != "Pending") return;
        if (!_services.Approvals.TryResolve(line.CallId, approved)) return;
        line.State = approved ? "Approved" : "Denied";
        line.ApproveCommand?.NotifyCanExecuteChanged();
        line.DenyCommand?.NotifyCanExecuteChanged();
    }
}

public partial class ReceiptRow : ObservableObject
{
    public required ReceiptDocument Document { get; set; }
    public string Title => Document.SupplierName ?? Document.Filename;
    public string Subtitle => Document.MatchStatus + "  " + (Document.InvoiceDate?.ToString("dd MMM") ?? Document.AddedAt.ToString("dd MMM"));
    public string Amount => Document.CurrencySymbol + Document.Total.ToString("0.00");
    public bool Selected { get; set; }
}

public partial class ReceiptsViewModel : ObservableObject
{
    private readonly AppServices _services;

    public ReceiptsViewModel(AppServices services) => _services = services;

    public Avalonia.Collections.AvaloniaList<ReceiptRow> Rows { get; } = new();
    [ObservableProperty] private ReceiptRow? _selected;
    [ObservableProperty] private string _status = "";
    [ObservableProperty] private string _supplier = "";
    [ObservableProperty] private string _date = "";
    [ObservableProperty] private string _reference = "";
    [ObservableProperty] private string _description = "";
    [ObservableProperty] private string _net = "";
    [ObservableProperty] private string _vat = "";
    [ObservableProperty] private string _total = "";
    [ObservableProperty] private string _match = "";
    [ObservableProperty] private string _instructions = "";
    [ObservableProperty] private string _findings = "";
    [ObservableProperty] private Bitmap? _preview;

    partial void OnSelectedChanged(ReceiptRow? value) => Show(value?.Document);

    [RelayCommand]
    private async Task RefreshAsync()
    {
        var items = await _services.Receipts.ListAsync().ConfigureAwait(true);
        var selectedId = Selected?.Document.Id;
        Rows.Clear();
        foreach (var item in items) Rows.Add(new ReceiptRow { Document = item });
        Status = _services.Receipts.StatusText;
        Selected = Rows.FirstOrDefault(row => row.Document.Id == selectedId) ?? Rows.FirstOrDefault();
    }

    private void Show(ReceiptDocument? document)
    {
        Preview?.Dispose();
        Preview = null;
        if (document is null)
        {
            Supplier = Date = Reference = Description = Net = Vat = Total = Match = Instructions = Findings = "";
            return;
        }
        Supplier = document.SupplierName ?? "";
        Date = document.InvoiceDate?.ToString("yyyy-MM-dd") ?? "";
        Reference = document.Reference ?? "";
        Description = document.Description ?? "";
        Net = document.Net.ToString("0.00");
        Vat = document.Vat.ToString("0.00");
        Total = document.Total.ToString("0.00");
        Match = document.MatchStatus;
        Instructions = document.Instructions ?? "";
        Preview = Render(document.PdfBytes);
        _ = LoadFindingsAsync(document);
    }

    private async Task LoadFindingsAsync(ReceiptDocument document)
    {
        var findings = await _services.Reconciliation.EvaluateAsync(_services.Settings.CustomerId, new ReconciliationInput(
            document.SupplierName, document.SupplierId, document.MatchRejected, document.Net, document.Vat, document.Total, document.CurrencyCode)).ConfigureAwait(true);
        if (Selected?.Document.Id != document.Id) return;
        Findings = findings.Count == 0 ? "No rule findings." : string.Join("\n", findings.Select(item => item.Message));
    }

    [RelayCommand] private Task DeleteAsync() => Propose("delete_inbox_item", "Delete receipt", Selected?.Document.Id);
    [RelayCommand] private Task SubmitAsync() => Propose("submit_to_kashflow", "Submit to KashFlow", Selected?.Document.Id);
    [RelayCommand] private Task AcceptAsync() => Propose("accept_match", "Accept match", Selected?.Document.Id);
    [RelayCommand] private Task RejectAsync() => Propose("reject_match", "Reject match", Selected?.Document.Id);

    [RelayCommand]
    private Task SaveTotalsAsync()
    {
        if (Selected is null) return Task.CompletedTask;
        if (!decimal.TryParse(Net, out var net) || !decimal.TryParse(Vat, out var vat) || !decimal.TryParse(Total, out var total))
            return Task.CompletedTask;
        return Propose("edit_totals", "Edit totals", Selected.Document.Id, net, vat, total);
    }

    private async Task Propose(string kind, string title, string? id, decimal? net = null, decimal? vat = null, decimal? total = null)
    {
        if (string.IsNullOrWhiteSpace(id)) return;
        var detail = $"{title} for {id}";
        if (net is not null) detail += $" net {net:0.00} vat {vat:0.00} total {total:0.00}";
        var approved = await _services.Approvals.RequestAsync(new PendingApproval
        {
            CallId = Guid.NewGuid().ToString("n"),
            Mutation = new AgentMutation(kind, title, detail, id, net, vat, total)
        }).ConfigureAwait(true);
        if (!approved) return;
        await _services.Tools.ExecuteAsync(new AgentMutation(kind, title, detail, id, net, vat, total)).ConfigureAwait(true);
        await RefreshAsync().ConfigureAwait(true);
    }

    private static Bitmap? Render(byte[]? pdf)
    {
        if (pdf is null || pdf.Length == 0) return null;
        try
        {
            using var image = Conversion.ToImage(pdf, page: 0);
            using var encoded = image.Encode(SKEncodedImageFormat.Png, 90);
            var memory = new MemoryStream(encoded.ToArray());
            return new Bitmap(memory);
        }
        catch
        {
            return null;
        }
    }
}

public partial class WorkspaceTab : ObservableObject
{
    public required string Id { get; init; }
    public required string Title { get; init; }
    public bool IsFeed { get; init; }
    [ObservableProperty] private bool _isSelected;
    public IRelayCommand? SelectCommand { get; set; }
}

public partial class BankLine
{
    public required string Id { get; init; }
    public DateOnly Date { get; init; }
    public string DateText => Date.ToString("yyyy-MM-dd");
    public required string Payee { get; init; }
    public required string Description { get; init; }
    public decimal Amount { get; init; }
    public string AmountText => Amount.ToString("0.00");
    public required string Currency { get; init; }
    public required string Status { get; init; }
    public required string LinkedReceipt { get; init; }
}

public partial class BankFeedViewModel : ObservableObject
{
    private readonly AppServices _services;
    private readonly List<BankLine> _all = new();

    public BankFeedViewModel(AppServices services, string feedId)
    {
        _services = services;
        FeedId = feedId;
    }

    public string FeedId { get; }
    public Avalonia.Collections.AvaloniaList<BankLine> Rows { get; } = new();
    [ObservableProperty] private string _title = "";
    [ObservableProperty] private string _search = "";
    [ObservableProperty] private string _statusFilter = "All";
    [ObservableProperty] private string _lastSync = "Not synced";
    [ObservableProperty] private string _unmatchedText = "0 unmatched";
    [ObservableProperty] private string _balanceText = "";
    [ObservableProperty] private bool _showDate = true;
    [ObservableProperty] private bool _showPayee = true;
    [ObservableProperty] private bool _showDescription = true;
    [ObservableProperty] private bool _showAmount = true;
    [ObservableProperty] private bool _showCurrency = true;
    [ObservableProperty] private bool _showStatus = true;
    [ObservableProperty] private bool _showReceipt = true;
    public IReadOnlyList<string> StatusFilters { get; } = ["All", "Unmatched", "Suggested", "Matched"];

    partial void OnSearchChanged(string value) => ApplyFilter();
    partial void OnStatusFilterChanged(string value) => ApplyFilter();

    public async Task LoadAsync()
    {
        var feeds = await _services.Banks.ListFeedsAsync().ConfigureAwait(true);
        var feed = feeds.First(item => item.Id == FeedId);
        Title = feed.DisplayName;
        var synced = await _services.Banks.SyncAsync(FeedId).ConfigureAwait(true);
        LastSync = "Last sync " + (synced.LastSyncedAt?.ToLocalTime().ToString("dd MMM yyyy HH:mm") ?? "never");
        BalanceText = "Balance " + synced.Balance.ToString("0.00") + " " + synced.Currency;
        var transactions = await _services.Banks.ListTransactionsAsync(FeedId).ConfigureAwait(true);
        var receipts = await _services.Receipts.ListAsync().ConfigureAwait(true);
        var suggestions = BankFeedStore.Suggest(transactions, receipts.ToList());
        _all.Clear();
        foreach (var transaction in transactions)
        {
            var suggestion = suggestions.FirstOrDefault(item => item.TransactionId == transaction.Id);
            var status = transaction.StoredStatus == BankMatchStatus.Matched
                ? "Matched"
                : suggestion is null ? "Unmatched" : "Suggested";
            var link = transaction.LinkedReceiptId ?? suggestion?.ReceiptId ?? "";
            _all.Add(new BankLine
            {
                Id = transaction.Id,
                Date = transaction.Date,
                Payee = transaction.Payee,
                Description = transaction.Description,
                Amount = transaction.Amount,
                Currency = transaction.Currency,
                Status = status,
                LinkedReceipt = link
            });
        }
        UnmatchedText = _all.Count(line => line.Status != "Matched") + " unmatched";
        ApplyFilter();
    }

    private void ApplyFilter()
    {
        var query = Search.Trim();
        Rows.Clear();
        foreach (var line in _all.OrderByDescending(line => line.Date))
        {
            if (StatusFilter != "All" && !line.Status.Equals(StatusFilter, StringComparison.OrdinalIgnoreCase)) continue;
            if (query.Length > 0 && !line.Payee.Contains(query, StringComparison.OrdinalIgnoreCase) && !line.Description.Contains(query, StringComparison.OrdinalIgnoreCase) && !line.LinkedReceipt.Contains(query, StringComparison.OrdinalIgnoreCase))
                continue;
            Rows.Add(line);
        }
    }
}

public partial class SuggestionLine
{
    public required string TransactionId { get; init; }
    public required string ReceiptId { get; init; }
    public required string Summary { get; init; }
    public IRelayCommand? ApproveCommand { get; set; }
    public IRelayCommand? RejectCommand { get; set; }
}

public partial class ReconcileViewModel : ObservableObject
{
    private readonly AppServices _services;
    private readonly HashSet<string> _rejected = new();

    public ReconcileViewModel(AppServices services) => _services = services;

    public Avalonia.Collections.AvaloniaList<BankLine> UnmatchedTransactions { get; } = new();
    public Avalonia.Collections.AvaloniaList<string> UnpaidInvoices { get; } = new();
    public Avalonia.Collections.AvaloniaList<SuggestionLine> Suggestions { get; } = new();
    [ObservableProperty] private string _note = "Suggestions are not written until you click Approve. Approve stores the link locally and does not call KashFlow.";

    public async Task LoadAsync()
    {
        await _services.Banks.EnsureSamplesAsync().ConfigureAwait(true);
        var transactions = await _services.Banks.ListAllTransactionsAsync().ConfigureAwait(true);
        var receipts = (await _services.Receipts.ListAsync().ConfigureAwait(true)).ToList();
        var linked = transactions.Where(item => item.LinkedReceiptId is not null).Select(item => item.LinkedReceiptId!).ToHashSet();
        var suggestions = BankFeedStore.Suggest(transactions, receipts)
            .Where(item => !_rejected.Contains(item.TransactionId))
            .ToList();
        UnmatchedTransactions.Clear();
        foreach (var transaction in transactions.Where(item => item.StoredStatus != BankMatchStatus.Matched))
        {
            var suggestion = suggestions.FirstOrDefault(item => item.TransactionId == transaction.Id);
            UnmatchedTransactions.Add(new BankLine
            {
                Id = transaction.Id,
                Date = transaction.Date,
                Payee = transaction.Payee,
                Description = transaction.Description,
                Amount = transaction.Amount,
                Currency = transaction.Currency,
                Status = suggestion is null ? "Unmatched" : "Suggested",
                LinkedReceipt = suggestion?.ReceiptId ?? ""
            });
        }
        UnpaidInvoices.Clear();
        foreach (var receipt in receipts.Where(item => !linked.Contains(item.Id)))
            UnpaidInvoices.Add($"{receipt.Id}  {receipt.SupplierName ?? receipt.Filename}  {receipt.CurrencySymbol}{receipt.Total:0.00}");
        Suggestions.Clear();
        foreach (var suggestion in suggestions)
        {
            var line = new SuggestionLine
            {
                TransactionId = suggestion.TransactionId,
                ReceiptId = suggestion.ReceiptId,
                Summary = $"{suggestion.Payee} {suggestion.Amount:0.00} → {suggestion.ReceiptId}. {suggestion.Reason}"
            };
            line.ApproveCommand = new RelayCommand(async () => await ApproveAsync(line));
            line.RejectCommand = new RelayCommand(() => Reject(line));
            Suggestions.Add(line);
        }
    }

    private async Task ApproveAsync(SuggestionLine line)
    {
        await _services.Banks.ApproveMatchAsync(line.TransactionId, line.ReceiptId).ConfigureAwait(true);
        await LoadAsync().ConfigureAwait(true);
    }

    private void Reject(SuggestionLine line)
    {
        _rejected.Add(line.TransactionId);
        Suggestions.Remove(line);
        var row = UnmatchedTransactions.FirstOrDefault(item => item.Id == line.TransactionId);
        if (row is null) return;
        var index = UnmatchedTransactions.IndexOf(row);
        UnmatchedTransactions[index] = new BankLine
        {
            Id = row.Id,
            Date = row.Date,
            Payee = row.Payee,
            Description = row.Description,
            Amount = row.Amount,
            Currency = row.Currency,
            Status = "Unmatched",
            LinkedReceipt = ""
        };
    }
}

public partial class MainWindowViewModel : ObservableObject
{
    private readonly Dictionary<string, BankFeedViewModel> _feeds = new();

    public MainWindowViewModel(AppServices services)
    {
        Services = services;
        Assistant = new AssistantViewModel(services);
        Receipts = new ReceiptsViewModel(services);
        Reconcile = new ReconcileViewModel(services);
        Tabs.Add(MakeTab("assistant", "Assistant", false));
        Tabs.Add(MakeTab("receipts", "Receipts", false));
        Tabs.Add(MakeTab("reconcile", "To Reconcile", false));
        Tabs.Add(MakeTab("settings", "Settings", false));
        Tabs.Add(MakeTab("add-feed", "+ Add feed", false));
        SelectedTabId = "assistant";
    }

    public AppServices Services { get; }
    public AssistantViewModel Assistant { get; }
    public ReceiptsViewModel Receipts { get; }
    public ReconcileViewModel Reconcile { get; }
    public Avalonia.Collections.AvaloniaList<WorkspaceTab> Tabs { get; } = new();
    [ObservableProperty] private string _selectedTabId = "assistant";
    [ObservableProperty] private BankFeedViewModel? _selectedFeed;
    public bool ShowAssistant => SelectedTabId == "assistant";
    public bool ShowReceipts => SelectedTabId == "receipts";
    public bool ShowReconcile => SelectedTabId == "reconcile";
    public bool ShowSettings => SelectedTabId == "settings";
    public bool ShowFeed => SelectedFeed is not null && SelectedTabId == SelectedFeed.FeedId;

    partial void OnSelectedTabIdChanged(string value)
    {
        foreach (var tab in Tabs) tab.IsSelected = tab.Id == value;
        OnPropertyChanged(nameof(ShowAssistant));
        OnPropertyChanged(nameof(ShowReceipts));
        OnPropertyChanged(nameof(ShowReconcile));
        OnPropertyChanged(nameof(ShowSettings));
        OnPropertyChanged(nameof(ShowFeed));
    }

    public async Task LoadFeedsAsync()
    {
        var feeds = await Services.Banks.ListFeedsAsync().ConfigureAwait(true);
        var add = Tabs.First(tab => tab.Id == "add-feed");
        foreach (var feed in feeds)
        {
            if (Tabs.Any(tab => tab.Id == feed.Id)) continue;
            var index = Tabs.IndexOf(add);
            Tabs.Insert(index, MakeTab(feed.Id, feed.DisplayName, true));
            _feeds[feed.Id] = new BankFeedViewModel(Services, feed.Id);
        }
    }

    [RelayCommand]
    private async Task SelectTab(string id)
    {
        if (id == "add-feed")
        {
            AddingFeed = true;
            return;
        }
        AddingFeed = false;
        SelectedTabId = id;
        if (id == "receipts" && Receipts.Rows.Count == 0) await Receipts.RefreshCommand.ExecuteAsync(null);
        if (id == "reconcile") await Reconcile.LoadAsync();
        if (_feeds.TryGetValue(id, out var feed))
        {
            SelectedFeed = feed;
            await feed.LoadAsync();
            OnPropertyChanged(nameof(ShowFeed));
        }
        else
        {
            SelectedFeed = null;
        }
    }

    [ObservableProperty] private bool _addingFeed;
    [ObservableProperty] private bool _columnChooserOpen;
    [ObservableProperty] private string _newFeedName = "";
    [ObservableProperty] private string _newFeedCurrency = "GBP";

    [RelayCommand]
    private async Task ConfirmAddFeedAsync()
    {
        var created = await Services.Banks.AddSampleFeedAsync(NewFeedName, NewFeedCurrency).ConfigureAwait(true);
        NewFeedName = "";
        AddingFeed = false;
        await LoadFeedsAsync().ConfigureAwait(true);
        await SelectTab(created.Id);
    }

    [RelayCommand]
    private void CancelAddFeed() => AddingFeed = false;

    private WorkspaceTab MakeTab(string id, string title, bool isFeed)
    {
        var tab = new WorkspaceTab { Id = id, Title = title, IsFeed = isFeed, IsSelected = id == SelectedTabId };
        tab.SelectCommand = new RelayCommand(async () => await SelectTab(id));
        return tab;
    }
}
