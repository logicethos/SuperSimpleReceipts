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
