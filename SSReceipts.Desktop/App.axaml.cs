using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using SSReceipts.Desktop.Services;
using SSReceipts.Desktop.ViewModels;
using SSReceipts.Desktop.Views;

namespace SSReceipts.Desktop;

public partial class App : Application
{
    public override void Initialize() => AvaloniaXamlLoader.Load(this);

    public override async void OnFrameworkInitializationCompleted()
    {
        var services = new AppServices();
        await services.InitializeAsync().ConfigureAwait(true);
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            var model = new MainWindowViewModel(services);
            await model.Assistant.RefreshAuthAsync().ConfigureAwait(true);
            await model.LoadFeedsAsync().ConfigureAwait(true);
            desktop.MainWindow = new MainWindow { DataContext = model };
            desktop.Exit += async (_, _) => await services.DisposeAsync().ConfigureAwait(false);
        }
        base.OnFrameworkInitializationCompleted();
    }
}
