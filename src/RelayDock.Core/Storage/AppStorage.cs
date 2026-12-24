using System.Text.Json;
using System.Text.Json.Serialization;
using RelayDock.Core.Adb;
using RelayDock.Core.Download;
using RelayDock.Core.Util;

namespace RelayDock.Core.Storage;

public sealed class AppSettings
{
    public int Connections { get; set; } = 16;
    public string DefaultDestination { get; set; } = RemotePaths.DefaultFolder;
    public string AdbPath { get; set; } = "";
    public bool ScanMedia { get; set; } = true;

    public void Normalize()
    {
        Connections = Math.Clamp(Connections, DownloadService.MinConnections, DownloadService.MaxConnections);
        try
        {
            DefaultDestination = RemotePaths.NormalizeDirectory(DefaultDestination);
        }
        catch
        {
            DefaultDestination = RemotePaths.DefaultFolder;
        }
        AdbPath = (AdbPath ?? "").Trim().Trim('"');
    }
}

public sealed class SettingsService
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true
    };

    public AppSettings Load()
    {
        try
        {
            if (!File.Exists(AppPaths.SettingsFile)) return new AppSettings();
            string json = File.ReadAllText(AppPaths.SettingsFile);
            AppSettings settings = JsonSerializer.Deserialize<AppSettings>(json, JsonOptions) ?? new AppSettings();
            settings.Normalize();
            return settings;
        }
        catch (Exception ex)
        {
            AppLog.Warn("Settings file could not be read; defaults were restored.", ex);
            try
            {
                if (File.Exists(AppPaths.SettingsFile))
                    File.Copy(AppPaths.SettingsFile, AppPaths.SettingsFile + ".bad", overwrite: true);
            }
            catch
            {
                // Ignore backup failures.
            }
            return new AppSettings();
        }
    }

    public void Save(AppSettings settings)
    {
        settings.Normalize();
        try
        {
            Directory.CreateDirectory(AppPaths.DataDir);
            string json = JsonSerializer.Serialize(settings, JsonOptions);
            string temp = AppPaths.SettingsFile + ".tmp";
            File.WriteAllText(temp, json);
            File.Move(temp, AppPaths.SettingsFile, overwrite: true);
        }
        catch (Exception ex)
        {
            AppLog.Warn("Settings could not be saved.", ex);
        }
    }
}

public sealed class HistoryEntry
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string FileName { get; set; } = "";
    public string Url { get; set; } = "";
    public string Host { get; set; } = "";
    public string DeviceSerial { get; set; } = "";
    public string DeviceName { get; set; } = "";
    public string RemotePath { get; set; } = "";
    public string Folder { get; set; } = "";
    public long SizeBytes { get; set; }
    public string Status { get; set; } = "Delivered";
    public string? Error { get; set; }
    public DateTimeOffset Timestamp { get; set; } = DateTimeOffset.Now;
    public double DurationSeconds { get; set; }
    public int Connections { get; set; }
}

public sealed class HistoryService
{
    private const int MaxEntries = 250;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    public List<HistoryEntry> Load()
    {
        try
        {
            if (!File.Exists(AppPaths.HistoryFile)) return [];
            string json = File.ReadAllText(AppPaths.HistoryFile);
            List<HistoryEntry> entries = JsonSerializer.Deserialize<List<HistoryEntry>>(json, JsonOptions) ?? [];
            return entries.Where(e => e is not null && !string.IsNullOrWhiteSpace(e.FileName)).OrderByDescending(e => e.Timestamp).Take(MaxEntries).ToList();
        }
        catch (Exception ex)
        {
            AppLog.Warn("History file could not be read.", ex);
            return [];
        }
    }

    public void Save(IEnumerable<HistoryEntry> entries)
    {
        try
        {
            Directory.CreateDirectory(AppPaths.DataDir);
            List<HistoryEntry> trimmed = entries.OrderByDescending(e => e.Timestamp).Take(MaxEntries).ToList();
            string json = JsonSerializer.Serialize(trimmed, JsonOptions);
            string temp = AppPaths.HistoryFile + ".tmp";
            File.WriteAllText(temp, json);
            File.Move(temp, AppPaths.HistoryFile, overwrite: true);
        }
        catch (Exception ex)
        {
            AppLog.Warn("History could not be saved.", ex);
        }
    }
}
