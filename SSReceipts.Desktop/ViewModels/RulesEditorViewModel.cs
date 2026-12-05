using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using SSReceipts.Core.Rules;
using SSReceipts.Desktop.Services;

namespace SSReceipts.Desktop.ViewModels;

public partial class RuleEditRow : ObservableObject
{
    public bool Loading { get; set; }
    public bool HasDefault { get; init; }
    public string? BaseDefinition { get; init; }
    public string OriginalDescription { get; set; } = "";
    [ObservableProperty] private string _ruleKey = "";
    [ObservableProperty] private string _category = "";
    [ObservableProperty] private string _module = "";
    [ObservableProperty] private string _description = "";
    [ObservableProperty] private string _matchPattern = "";
    [ObservableProperty] private string _kashFlowCode = "";
    [ObservableProperty] private string _supplier = "";
    [ObservableProperty] private string _vatRate = "";
    [ObservableProperty] private string _mode = "extend";
    [ObservableProperty] private bool _enabled = true;
    [ObservableProperty] private bool _changed;
    public string Name => string.IsNullOrWhiteSpace(Description) ? RuleKey : Description.Split('\n')[0];
    public string EnabledText => Enabled ? "Yes" : "No";
    public string KashFlowAndSupplier => string.Join(" / ", new[] { KashFlowCode, Supplier }.Where(part => part.Length > 0));

    partial void OnRuleKeyChanged(string value) => Mark(true);
    partial void OnCategoryChanged(string value) => Mark(true);
    partial void OnModuleChanged(string value) => Mark(true);
    partial void OnDescriptionChanged(string value) => Mark(true);
    partial void OnMatchPatternChanged(string value) => Mark(true);
    partial void OnKashFlowCodeChanged(string value) => Mark(true);
    partial void OnSupplierChanged(string value) => Mark(true);
    partial void OnVatRateChanged(string value) => Mark(true);
    partial void OnEnabledChanged(bool value)
    {
        OnPropertyChanged(nameof(EnabledText));
        Mark(false);
    }

    partial void OnModeChanged(string value) => Mark(false);

    private void Mark(bool promote)
    {
        if (Loading) return;
        if (promote && Mode == "default") Mode = "extend";
        Changed = true;
        OnPropertyChanged(nameof(Name));
        OnPropertyChanged(nameof(KashFlowAndSupplier));
    }
}

public partial class RuleHistoryRow
{
    public required int Version { get; init; }
    public required string Summary { get; init; }
    public required RuleVersionInfo Info { get; init; }
}

public partial class RulesEditorViewModel : ObservableObject
{
    private readonly AppServices _services;
    private readonly List<CustomerRuleDraft> _deletes = new();

    public RulesEditorViewModel(AppServices services) => _services = services;

    public ObservableCollection<RuleEditRow> Rows { get; } = new();
    public ObservableCollection<RuleEditRow> Filtered { get; } = new();
    public ObservableCollection<RuleHistoryRow> History { get; } = new();
    public ObservableCollection<string> Modules { get; } = new();
    [ObservableProperty] private RuleEditRow? _selected;
    [ObservableProperty] private string _search = "";
    [ObservableProperty] private string _moduleFilter = "All";
    [ObservableProperty] private string _message = "";
    [ObservableProperty] private bool _isDirty;
    public string CustomerId => _services.Settings.CustomerId;

    partial void OnSearchChanged(string value) => ApplyFilter();
    partial void OnModuleFilterChanged(string value) => ApplyFilter();
    partial void OnSelectedChanged(RuleEditRow? value) => _ = LoadHistoryAsync(value);

    public async Task LoadAsync()
    {
        var rules = await _services.Rules.GetEffectiveAsync(CustomerId, includeDisabled: true).ConfigureAwait(true);
        Rows.Clear();
        foreach (var rule in rules.OrderBy(rule => rule.RuleKey, StringComparer.Ordinal))
        {
            var read = RuleProjection.Read(rule.DefinitionJson, rule.Layer == "default" ? "default" : "extend");
            var row = new RuleEditRow
            {
                Loading = true,
                HasDefault = rule.DefaultVersion is not null,
                BaseDefinition = rule.DefinitionJson,
                RuleKey = rule.RuleKey,
                Category = rule.Category,
                Module = read.Module,
                Description = read.Description,
                OriginalDescription = read.Description,
                MatchPattern = read.MatchPattern,
                KashFlowCode = read.KashFlowCode,
                Supplier = read.Supplier,
                VatRate = read.VatRate,
                Mode = rule.Layer == "default" ? "default" : read.Mode,
                Enabled = rule.Enabled
            };
            row.Loading = false;
            row.Changed = false;
            row.PropertyChanged += (_, _) => IsDirty = Rows.Any(item => item.Changed) || _deletes.Count > 0;
            Rows.Add(row);
        }
        Modules.Clear();
        Modules.Add("All");
        foreach (var module in Rows.Select(row => row.Module).Where(module => module.Length > 0).Distinct(StringComparer.Ordinal).OrderBy(module => module, StringComparer.Ordinal))
            Modules.Add(module);
        ModuleFilter = "All";
        ApplyFilter();
        Selected = Filtered.FirstOrDefault();
        Message = $"{Rows.Count} rules for {CustomerId}. Save writes a new customer version and leaves shipped defaults alone.";
    }

    public void Add()
    {
        var row = new RuleEditRow
        {
            RuleKey = "custom.rule" + Random.Shared.Next(100, 999),
            Category = "custom",
            Module = "TransactionMatcher",
            Mode = "extend",
            Enabled = true,
            Changed = true,
            HasDefault = false
        };
        row.PropertyChanged += (_, _) => IsDirty = true;
        Rows.Add(row);
        ApplyFilter();
        Selected = row;
        IsDirty = true;
    }

    public void Duplicate()
    {
        if (Selected is null) return;
        var row = new RuleEditRow
        {
            RuleKey = TrimKey(Selected.RuleKey + ".copy"),
            Category = Selected.Category,
            Module = Selected.Module,
            Description = Selected.Description,
            MatchPattern = Selected.MatchPattern,
            KashFlowCode = Selected.KashFlowCode,
            Supplier = Selected.Supplier,
            VatRate = Selected.VatRate,
            Mode = Selected.Mode == "default" ? "extend" : Selected.Mode,
            Enabled = Selected.Enabled,
            Changed = true,
            HasDefault = false,
            BaseDefinition = Selected.BaseDefinition
        };
        row.PropertyChanged += (_, _) => IsDirty = true;
        Rows.Add(row);
        ApplyFilter();
        Selected = row;
        IsDirty = true;
    }

    public void DeleteSelected()
    {
        if (Selected is null) return;
        var row = Selected;
        _deletes.Add(new CustomerRuleDraft(CustomerId, row.RuleKey, row.Category, null, false, "user", "Deleted in the rules editor.", Deleted: true));
        Rows.Remove(row);
        ApplyFilter();
        Selected = Filtered.FirstOrDefault();
        IsDirty = true;
    }

    public void ToggleEnabled()
    {
        if (Selected is null) return;
        Selected.Enabled = !Selected.Enabled;
    }

    public void Revert(RuleVersionInfo version)
    {
        if (Selected is null) return;
        var read = RuleProjection.Read(version.DefinitionJson, version.OverlayMode ?? "extend");
        Selected.Loading = true;
        Selected.Module = read.Module;
        Selected.Description = read.Description;
        Selected.MatchPattern = read.MatchPattern;
        Selected.KashFlowCode = read.KashFlowCode;
        Selected.Supplier = read.Supplier;
        Selected.VatRate = read.VatRate;
        Selected.Mode = version.Deleted ? "extend" : version.OverlayMode ?? "extend";
        Selected.Enabled = !version.Disabled && !version.Deleted;
        Selected.Loading = false;
        Selected.Changed = true;
        Message = $"Version {version.Version} is in the form. Save writes it as a new version.";
        IsDirty = true;
    }

    public void StageImport(string json)
    {
        foreach (var (key, category, mode, definition) in RuleBookFiles.Read(json))
        {
            var read = RuleProjection.Read(definition, mode);
            var existing = Rows.FirstOrDefault(row => row.RuleKey == key);
            if (existing is null)
            {
                var row = new RuleEditRow
                {
                    RuleKey = key,
                    Category = category,
                    Module = read.Module,
                    Description = read.Description,
                    MatchPattern = read.MatchPattern,
                    KashFlowCode = read.KashFlowCode,
                    Supplier = read.Supplier,
                    VatRate = read.VatRate,
                    Mode = mode,
                    Enabled = true,
                    Changed = true,
                    BaseDefinition = definition
                };
                row.PropertyChanged += (_, _) => IsDirty = true;
                Rows.Add(row);
            }
            else
            {
                existing.Loading = true;
                existing.Category = category;
                existing.Module = read.Module;
                existing.Description = read.Description;
                existing.MatchPattern = read.MatchPattern;
                existing.KashFlowCode = read.KashFlowCode;
                existing.Supplier = read.Supplier;
                existing.VatRate = read.VatRate;
                existing.Mode = mode;
                existing.Loading = false;
                existing.Changed = true;
            }
        }
        ApplyFilter();
        IsDirty = true;
        Message = "Import is staged. Save writes a new customer version for each imported rule.";
    }

    public string ExportMerged()
        => RuleBookFiles.Export(Rows.Select(ExportOf), "merged");

    public string ExportOverlay()
        => RuleBookFiles.Export(Rows.Where(row => row.Changed || row.Mode != "default").Select(ExportOf), "customer_overlay");

    public async Task<bool> SaveAsync()
    {
        var errors = new List<string>();
        foreach (var row in Rows.Where(row => row.Changed))
            errors.AddRange(RuleEditorValidator.ValidateFields(row.RuleKey, row.Category, row.Module, row.MatchPattern, row.VatRate, row.Mode, row.HasDefault, false, !row.Enabled && row.Mode == "default").Select(error => $"{row.RuleKey}: {error}"));
        if (errors.Count > 0)
        {
            Message = string.Join(" ", errors);
            return false;
        }
        foreach (var delete in _deletes)
            await _services.Rules.SaveCustomerRuleAsync(delete).ConfigureAwait(true);
        foreach (var row in Rows.Where(row => row.Changed))
        {
            var useDefault = row.Mode == "default";
            var description = row.Description == row.OriginalDescription ? null : row.Description;
            var definition = useDefault
                ? null
                : RuleProjection.WriteDefinition(row.HasDefault ? null : row.BaseDefinition, row.Module, description, row.MatchPattern, row.KashFlowCode, row.Supplier, row.VatRate, row.Mode);
            await _services.Rules.SaveCustomerRuleAsync(new CustomerRuleDraft(
                CustomerId,
                row.RuleKey.Trim(),
                row.Category.Trim(),
                definition,
                !row.Enabled,
                "user",
                useDefault ? "Use shipped default." : "Saved from the rules editor.",
                row.Mode)).ConfigureAwait(true);
        }
        _deletes.Clear();
        IsDirty = false;
        await LoadAsync().ConfigureAwait(true);
        Message = "Saved. Each change is a new customer version. Shipped defaults were not modified.";
        return true;
    }

    private async Task LoadHistoryAsync(RuleEditRow? row)
    {
        History.Clear();
        if (row is null || row.RuleKey.Length < 3) return;
        try
        {
            var history = await _services.Rules.GetHistoryAsync(CustomerId, row.RuleKey).ConfigureAwait(true);
            if (!ReferenceEquals(Selected, row)) return;
            foreach (var item in history)
            {
                var state = item.Deleted ? "deleted" : item.Disabled ? "disabled" : item.OverlayMode ?? "extend";
                History.Add(new RuleHistoryRow
                {
                    Version = item.Version,
                    Info = item,
                    Summary = $"v{item.Version}  {item.Source}  {state}  {item.CreatedAt.ToLocalTime():dd MMM yyyy HH:mm}  {item.Note}"
                });
            }
        }
        catch (ArgumentException)
        {
            History.Clear();
        }
    }

    private void ApplyFilter()
    {
        var query = Search.Trim();
        Filtered.Clear();
        foreach (var row in Rows)
        {
            if (ModuleFilter != "All" && !row.Module.Equals(ModuleFilter, StringComparison.Ordinal)) continue;
            if (query.Length > 0
                && !row.RuleKey.Contains(query, StringComparison.OrdinalIgnoreCase)
                && !row.Module.Contains(query, StringComparison.OrdinalIgnoreCase)
                && !row.MatchPattern.Contains(query, StringComparison.OrdinalIgnoreCase)
                && !row.Supplier.Contains(query, StringComparison.OrdinalIgnoreCase)
                && !row.KashFlowCode.Contains(query, StringComparison.OrdinalIgnoreCase)
                && !row.Description.Contains(query, StringComparison.OrdinalIgnoreCase))
                continue;
            Filtered.Add(row);
        }
    }

    private static (string RuleKey, string Category, string? DefinitionJson, string Mode, bool Enabled) ExportOf(RuleEditRow row)
    {
        var definition = row.Mode == "default"
            ? row.BaseDefinition
            : RuleProjection.WriteDefinition(row.BaseDefinition, row.Module, row.Description, row.MatchPattern, row.KashFlowCode, row.Supplier, row.VatRate, row.Mode);
        return (row.RuleKey, row.Category, definition, row.Mode, row.Enabled);
    }

    private static string TrimKey(string key)
    {
        var value = key.ToLowerInvariant();
        return value.Length <= 80 ? value : value[..80];
    }
}
