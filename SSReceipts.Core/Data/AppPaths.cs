namespace SSReceipts.Core.Data;

/// <summary>
/// Per-user locations. The database file is created here on first run.
/// It is never embedded in the executable, which would be read-only after publish.
/// </summary>
public static class AppPaths
{
    public static string DataDirectory
    {
        get
        {
            if (OperatingSystem.IsWindows())
            {
                return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "SSReceipts");
            }

            if (OperatingSystem.IsMacOS())
            {
                return Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                    "Library",
                    "Application Support",
                    "SSReceipts");
            }

            var xdg = Environment.GetEnvironmentVariable("XDG_DATA_HOME");
            if (string.IsNullOrWhiteSpace(xdg))
            {
                xdg = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".local", "share");
            }

            return Path.Combine(xdg, "SSReceipts");
        }
    }

    public static string DatabaseFile => Path.Combine(DataDirectory, "ssreceipts.db");

    public static string SettingsFile => Path.Combine(DataDirectory, "settings.json");

    public static string AgentWorkspace => Path.Combine(DataDirectory, "agent-workspace");

    public static string LocalToolsFile => Path.Combine(DataDirectory, "local-tools.json");
}
