using Avalonia;
using SSReceipts.Core.Data;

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

        return BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
    }

    public static AppBuilder BuildAvaloniaApp()
        => AppBuilder.Configure<App>()
            .UsePlatformDetect()
            .WithInterFont()
            .LogToTrace();
}
