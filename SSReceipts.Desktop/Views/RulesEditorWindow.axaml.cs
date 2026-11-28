using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using SSReceipts.Desktop.Services;
using SSReceipts.Desktop.ViewModels;

namespace SSReceipts.Desktop.Views;

public partial class RulesEditorWindow : Window
{
    private bool _allowClose;

    public RulesEditorWindow()
    {
        InitializeComponent();
    }

    public RulesEditorWindow(AppServices services) : this()
    {
        ModeBox.ItemsSource = new[] { "default", "extend", "data", "override" };
        var model = new RulesEditorViewModel(services);
        DataContext = model;
        Opened += async (_, _) => await model.LoadAsync();
    }

    protected override async void OnClosing(WindowClosingEventArgs e)
    {
        if (_allowClose || DataContext is not RulesEditorViewModel model || !model.IsDirty) return;
        e.Cancel = true;
        var choice = await Confirm(this, "This rule book has unsaved changes.", "Save", "Discard");
        if (choice == "discard")
        {
            _allowClose = true;
            Close();
        }
        else if (choice == "save" && await model.SaveAsync())
        {
            _allowClose = true;
            Close();
        }
    }

    private void Add(object? sender, RoutedEventArgs e) => (DataContext as RulesEditorViewModel)?.Add();
    private void Duplicate(object? sender, RoutedEventArgs e) => (DataContext as RulesEditorViewModel)?.Duplicate();
    private void Toggle(object? sender, RoutedEventArgs e) => (DataContext as RulesEditorViewModel)?.ToggleEnabled();

    private async void Delete(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not RulesEditorViewModel model || model.Selected is null) return;
        var choice = await Confirm(this, $"Delete {model.Selected.RuleKey}? This is saved as a new customer version when you click Save. Shipped defaults are not removed.", "Delete", "Cancel");
        if (choice == "save") model.DeleteSelected();
    }

    private async void Save(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not RulesEditorViewModel model) return;
        if (await model.SaveAsync())
        {
            _allowClose = true;
            Close();
        }
    }

    private void Cancel(object? sender, RoutedEventArgs e) => Close();

    private void Revert(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: RuleHistoryRow row }) return;
        (DataContext as RulesEditorViewModel)?.Revert(row.Info);
    }

    private async void Import(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not RulesEditorViewModel model) return;
        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "Import rules JSON",
            AllowMultiple = false,
            FileTypeFilter = new[] { new FilePickerFileType("JSON") { Patterns = new[] { "*.json" } } }
        });
        if (files.Count == 0) return;
        await using var stream = await files[0].OpenReadAsync();
        using var reader = new StreamReader(stream);
        model.StageImport(await reader.ReadToEndAsync());
    }

    private async void ExportMerged(object? sender, RoutedEventArgs e) => await ExportAsync(false);
    private async void ExportOverlay(object? sender, RoutedEventArgs e) => await ExportAsync(true);

    private async Task ExportAsync(bool overlay)
    {
        if (DataContext is not RulesEditorViewModel model) return;
        var file = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = overlay ? "Export customer overlay" : "Export merged rules",
            SuggestedFileName = overlay ? "ssreceipts-rules-overlay-export.json" : "ssreceipts-rules-merged.json",
            DefaultExtension = "json",
            FileTypeChoices = new[] { new FilePickerFileType("JSON") { Patterns = new[] { "*.json" } } }
        });
        if (file is null) return;
        await using var stream = await file.OpenWriteAsync();
        await using var writer = new StreamWriter(stream);
        await writer.WriteAsync(overlay ? model.ExportOverlay() : model.ExportMerged());
    }

    private static async Task<string> Confirm(Window owner, string text, string yes, string no)
    {
        var window = new Window
        {
            Title = "Reconciliation rules",
            Width = 420,
            Height = 160,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Content = new StackPanel { Margin = new Avalonia.Thickness(16), Spacing = 12 }
        };
        var panel = (StackPanel)window.Content;
        panel.Children.Add(new TextBlock { Text = text, TextWrapping = Avalonia.Media.TextWrapping.Wrap, FontSize = 12.5 });
        var buttons = new StackPanel { Orientation = Avalonia.Layout.Orientation.Horizontal, Spacing = 8, HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Right };
        var yesButton = new Button { Content = yes, Classes = { "compact" } };
        var noButton = new Button { Content = no, Classes = { "quiet" } };
        string choice = "cancel";
        yesButton.Click += (_, _) => { choice = "save"; window.Close(); };
        noButton.Click += (_, _) => { choice = "discard"; window.Close(); };
        buttons.Children.Add(yesButton);
        buttons.Children.Add(noButton);
        panel.Children.Add(buttons);
        await window.ShowDialog(owner);
        return choice;
    }
}
