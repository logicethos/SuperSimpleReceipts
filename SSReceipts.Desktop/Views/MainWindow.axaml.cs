using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using SSReceipts.Desktop.ViewModels;

namespace SSReceipts.Desktop.Views;

public partial class MainWindow : Window
{
    public MainWindow()
    {
        InitializeComponent();
        DataContextChanged += (_, _) =>
        {
            if (DataContext is MainWindowViewModel model)
                model.PropertyChanged += (_, args) =>
                {
                    if (args.PropertyName is nameof(MainWindowViewModel.SelectedFeed) or nameof(MainWindowViewModel.ColumnChooserOpen))
                        ApplyColumns();
                };
        };
    }

    private void ApplyColumns()
    {
        if (DataContext is not MainWindowViewModel model || model.SelectedFeed is null) return;
        var grid = this.FindControl<DataGrid>("FeedGrid");
        if (grid is null) return;
        var feed = model.SelectedFeed;
        feed.PropertyChanged -= FeedChanged;
        feed.PropertyChanged += FeedChanged;
        SetColumn(grid, "Date", feed.ShowDate);
        SetColumn(grid, "Payee / counterparty", feed.ShowPayee);
        SetColumn(grid, "Description", feed.ShowDescription);
        SetColumn(grid, "Amount", feed.ShowAmount);
        SetColumn(grid, "Currency", feed.ShowCurrency);
        SetColumn(grid, "Status", feed.ShowStatus);
        SetColumn(grid, "Linked receipt", feed.ShowReceipt);
    }

    private void FeedChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e) => ApplyColumns();

    private static void SetColumn(DataGrid grid, string header, bool visible)
    {
        foreach (var column in grid.Columns)
        {
            if (column.Header?.ToString() == header) column.IsVisible = visible;
        }
    }

    private async void OpenRules(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not MainWindowViewModel model) return;
        var dialog = new RulesEditorWindow(model.Services);
        await dialog.ShowDialog(this);
    }

    private async void OpenSignIn(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not MainWindowViewModel model) return;
        var dialog = new SignInWindow(model.Services);
        await dialog.ShowDialog(this);
        await model.Services.ResetClientAsync();
        await model.Assistant.RefreshAuthAsync();
    }

    private async void InputKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter || DataContext is not MainWindowViewModel model) return;
        e.Handled = true;
        await model.Assistant.SendCommand.ExecuteAsync(null);
        if (this.FindControl<ScrollViewer>("ChatScroll") is { } scroll)
            scroll.ScrollToEnd();
    }
}
