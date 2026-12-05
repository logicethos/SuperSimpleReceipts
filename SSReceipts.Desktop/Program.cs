using Avalonia;
using SSReceipts.Core.Data;
using SSReceipts.Core.Rules;

namespace SSReceipts.Desktop;

public static class Program
{
    [STAThread]
    public static async Task<int> Main(string[] args)
    {
        if (args.Contains("--check-data"))
        {
            var database = new SsReceiptsDatabase();
            await database.MigrateAndSeedAsync().ConfigureAwait(false);
            Console.WriteLine(database.FilePath);
            var outside = !database.FilePath.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.Ordinal)
                && !database.FilePath.EndsWith(AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar), StringComparison.Ordinal);
            Console.WriteLine(outside ? "database-outside-executable" : "database-location-unexpected");
            return 0;
        }

        var overlay = Argument(args, "--import-overlay");
        if (overlay is not null)
        {
            var customer = Argument(args, "--customer") ?? "local";
            var database = new SsReceiptsDatabase();
            await database.MigrateAndSeedAsync().ConfigureAwait(false);
            var imported = await OverlayImporter.ImportFileAsync(new RuleStore(database), customer, overlay).ConfigureAwait(false);
            Console.WriteLine($"imported {imported} overlay rules for {customer}");
            return 0;
        }

        return BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
    }

    public static AppBuilder BuildAvaloniaApp()
        => AppBuilder.Configure<App>()
            .UsePlatformDetect()
            .WithInterFont()
            .LogToTrace();

    private static string? Argument(string[] args, string name)
    {
        var index = Array.IndexOf(args, name);
        return index >= 0 && index + 1 < args.Length ? args[index + 1] : null;
    }
}
