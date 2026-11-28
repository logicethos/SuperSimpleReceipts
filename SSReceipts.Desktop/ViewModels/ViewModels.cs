using Avalonia.Media.Imaging;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PDFtoImage;
using SkiaSharp;
using SSReceipts.Core.Agent;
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

public partial class MainWindowViewModel : ObservableObject
{
    public MainWindowViewModel(AppServices services)
    {
        Services = services;
        Assistant = new AssistantViewModel(services);
        Receipts = new ReceiptsViewModel(services);
    }

    public AppServices Services { get; }
    public AssistantViewModel Assistant { get; }
    public ReceiptsViewModel Receipts { get; }
    [ObservableProperty] private bool _showAssistant = true;
    [ObservableProperty] private bool _showReceipts;

    [RelayCommand]
    private void ShowAssistantTab()
    {
        ShowAssistant = true;
        ShowReceipts = false;
    }

    [RelayCommand]
    private async Task ShowReceiptsTab()
    {
        ShowAssistant = false;
        ShowReceipts = true;
        if (Receipts.Rows.Count == 0) await Receipts.RefreshCommand.ExecuteAsync(null);
    }
}
