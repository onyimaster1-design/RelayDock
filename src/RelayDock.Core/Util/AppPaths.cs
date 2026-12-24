namespace RelayDock.Core.Util;

/// <summary>Per-user locations for settings, history, logs and the transient staging buffer.</summary>
public static class AppPaths
{
    public static string DataDir { get; private set; } = DefaultDataDir();
    public static string TempDir => Path.Combine(DataDir, "temp");
    public static string LogDir => Path.Combine(DataDir, "logs");
    public static string SettingsFile => Path.Combine(DataDir, "settings.json");
    public static string HistoryFile => Path.Combine(DataDir, "history.json");
    public static string LogFile => Path.Combine(LogDir, "relaydock.log");

    /// <summary>Override the data directory (used by tests).</summary>
    public static void UseDataDirectory(string directory)
    {
        DataDir = directory;
    }

    public static void ResetToDefault() => DataDir = DefaultDataDir();

    private static string DefaultDataDir()
    {
        string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (string.IsNullOrWhiteSpace(local))
            local = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".relaydock");
        return Path.Combine(local, "RelayDock");
    }

    public static void EnsureDirectories()
    {
        Directory.CreateDirectory(DataDir);
        Directory.CreateDirectory(TempDir);
        Directory.CreateDirectory(LogDir);
    }

    /// <summary>Remove all leftover staging files from previous sessions.</summary>
    public static int CleanupTemp()
    {
        int removed = 0;
        try
        {
            if (!Directory.Exists(TempDir)) return 0;
            foreach (string file in Directory.EnumerateFiles(TempDir, "*.part"))
            {
                try
                {
                    File.Delete(file);
                    removed++;
                }
                catch
                {
                    // A file may still be locked by another instance; it will be retried next launch.
                }
            }
        }
        catch
        {
            // Housekeeping must never prevent the app from starting.
        }
        return removed;
    }
}
