using System.Collections.Concurrent;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Net.Sockets;
using System.Text;
using RelayDock.Core.Download;
using RelayDock.Core.Util;

namespace RelayDock.Core.Adb;

/// <summary>Discovers ADB, lists devices, and pushes staged files to Android over the ADB sync protocol.</summary>
public sealed class AdbService
{
    private readonly ConcurrentDictionary<string, string> _nameCache = new();
    private readonly object _pathGate = new();
    private string? _adbPath;
    private AdbVersionInfo? _version;
    private readonly AdbSyncClient _sync = new();

    public string? AdbPath
    {
        get { lock (_pathGate) return _adbPath; }
    }

    public AdbVersionInfo? Version
    {
        get { lock (_pathGate) return _version; }
    }

    public bool IsAvailable => AdbPath is not null && Version is not null;

    /// <summary>Finds adb.exe from an explicit path, the app folder, Android SDK variables, common locations or PATH.</summary>
    public static string? LocateAdb(string? configured = null)
    {
        if (!string.IsNullOrWhiteSpace(configured))
        {
            string value = configured.Trim().Trim('"');
            if (Directory.Exists(value))
            {
                string inside = Path.Combine(value, "adb.exe");
                return File.Exists(inside) ? Path.GetFullPath(inside) : null;
            }
            if (Path.IsPathRooted(value) || value.Contains('\\') || value.Contains('/'))
                return File.Exists(value) ? Path.GetFullPath(value) : null;
            return FindOnPath(value) ?? FindOnPath(value.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? value : value + ".exe");
        }

        var candidates = new List<string>
        {
            Path.Combine(AppContext.BaseDirectory, "platform-tools", "adb.exe"),
            Path.Combine(AppContext.BaseDirectory, "adb.exe")
        };

        AddEnvDir(candidates, "RELAYDOCK_ADB", isFile: true);
        AddEnvDir(candidates, "ANDROID_HOME", isFile: false);
        AddEnvDir(candidates, "ANDROID_SDK_ROOT", isFile: false);
        string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (!string.IsNullOrEmpty(local))
            candidates.Add(Path.Combine(local, "Android", "Sdk", "platform-tools", "adb.exe"));
        candidates.Add(@"C:\platform-tools\adb.exe");

        foreach (string candidate in candidates)
        {
            if (!string.IsNullOrWhiteSpace(candidate) && File.Exists(candidate)) return Path.GetFullPath(candidate);
        }

        return FindOnPath("adb.exe");
    }

    private static void AddEnvDir(List<string> candidates, string variable, bool isFile)
    {
        string? value = Environment.GetEnvironmentVariable(variable);
        if (string.IsNullOrWhiteSpace(value)) return;
        candidates.Add(isFile ? value : Path.Combine(value, "platform-tools", "adb.exe"));
    }

    private static string? FindOnPath(string fileName)
    {
        string? path = Environment.GetEnvironmentVariable("PATH");
        if (string.IsNullOrEmpty(path)) return null;
        foreach (string dir in path.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            try
            {
                string candidate = Path.Combine(dir.Trim().Trim('"'), fileName);
                if (File.Exists(candidate)) return Path.GetFullPath(candidate);
            }
            catch
            {
                // Ignore malformed PATH entries.
            }
        }
        return null;
    }

    /// <summary>Resolves and validates ADB. Returns null when no working adb.exe could be started.</summary>
    public async Task<AdbVersionInfo?> InitializeAsync(string? configuredPath, CancellationToken ct = default)
    {
        string? located = LocateAdb(configuredPath);
        lock (_pathGate)
        {
            _adbPath = located;
            _version = null;
        }
        _nameCache.Clear();
        if (located is null) return null;

        try
        {
            ProcessResult result = await ProcessRunner.RunAsync(located, ["version"], TimeSpan.FromSeconds(8), ct).ConfigureAwait(false);
            if (result.ExitCode != 0) return await FailInitAsync().ConfigureAwait(false);
            string all = result.StdOut + "\n" + result.StdErr;
            if (!all.Contains("Android Debug Bridge", StringComparison.OrdinalIgnoreCase)) return await FailInitAsync().ConfigureAwait(false);
            string versionLine = (result.StdOut + "\n" + result.StdErr)
                .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .FirstOrDefault(line => line.Contains("Android Debug Bridge", StringComparison.OrdinalIgnoreCase)) ?? "ADB";
            string version = versionLine.Replace("Android Debug Bridge version", "", StringComparison.OrdinalIgnoreCase).Trim();
            if (version.Length == 0) version = versionLine;
            var info = new AdbVersionInfo(version, located);
            lock (_pathGate) _version = info;
            AppLog.Info($"ADB initialized: {located} ({version})");
            return info;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            AppLog.Warn($"ADB initialization failed for '{located}'.", ex);
            return await FailInitAsync().ConfigureAwait(false);
        }
    }

    private Task<AdbVersionInfo?> FailInitAsync()
    {
        lock (_pathGate)
        {
            _adbPath = null;
            _version = null;
        }
        return Task.FromResult<AdbVersionInfo?>(null);
    }

    public async Task<IReadOnlyList<AdbDevice>> ListDevicesAsync(CancellationToken ct = default)
    {
        ProcessResult result = await RunAdbAsync(["devices", "-l"], TimeSpan.FromSeconds(12), ct).ConfigureAwait(false);
        if (result.ExitCode != 0)
            throw new AdbException(DescribeAdbFailure("ADB couldn't list connected devices.", result.StdErr + "\n" + result.StdOut));

        var devices = new List<AdbDevice>();
        foreach (string rawLine in result.StdOut.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            string line = rawLine.Trim();
            if (line.Length == 0 || line.StartsWith('*') || line.StartsWith("List of devices", StringComparison.OrdinalIgnoreCase)) continue;

            string[] parts = line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length < 2) continue;
            string serial = parts[0];
            string state = parts[1];
            if (line.Contains("no permissions", StringComparison.OrdinalIgnoreCase)) state = "no permissions";

            string? model = null, product = null;
            int transportId = 0;
            for (int i = 2; i < parts.Length; i++)
            {
                int colon = parts[i].IndexOf(':');
                if (colon <= 0) continue;
                string key = parts[i][..colon];
                string value = parts[i][(colon + 1)..];
                switch (key)
                {
                    case "model": model = value.Replace('_', ' '); break;
                    case "product": product = value; break;
                    case "transport_id": int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out transportId); break;
                }
            }

            string? friendly = null;
            if (state == "device")
                friendly = await GetFriendlyNameAsync(serial, model, ct).ConfigureAwait(false);

            devices.Add(new AdbDevice(serial, state, model, product, friendly, transportId));
        }
        return devices;
    }

    private async Task<string?> GetFriendlyNameAsync(string serial, string? model, CancellationToken ct)
    {
        string key = serial + "|" + (model ?? "");
        if (_nameCache.TryGetValue(key, out string? cached))
            return string.IsNullOrWhiteSpace(cached) ? null : cached;

        string? name = null;
        try
        {
            ProcessResult result = await RunAdbAsync(["-s", serial, "shell", "settings", "get", "global", "device_name"], TimeSpan.FromSeconds(5), ct).ConfigureAwait(false);
            string value = result.StdOut.Trim();
            if (result.ExitCode == 0 && value.Length > 0 && value.Length < 80 && !value.Equals("null", StringComparison.OrdinalIgnoreCase) && !value.Contains('\n'))
                name = value;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            // The model name is a fine fallback when the device nickname is unavailable.
        }

        _nameCache[key] = name ?? "";
        return name;
    }

    public async Task<StorageInfo?> GetStorageInfoAsync(string serial, CancellationToken ct = default)
    {
        try
        {
            ProcessResult result = await RunAdbAsync(["-s", serial, "shell", "df", "-k", "/sdcard"], TimeSpan.FromSeconds(8), ct).ConfigureAwait(false);
            if (result.ExitCode != 0) return null;
            foreach (string rawLine in result.StdOut.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries).Reverse())
            {
                string[] parts = rawLine.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
                int percentIndex = Array.FindIndex(parts, p => p.EndsWith('%'));
                if (percentIndex < 3) continue;
                if (!long.TryParse(parts[percentIndex - 3], NumberStyles.Integer, CultureInfo.InvariantCulture, out long totalKb)) continue;
                if (!long.TryParse(parts[percentIndex - 2], NumberStyles.Integer, CultureInfo.InvariantCulture, out long usedKb)) continue;
                if (!long.TryParse(parts[percentIndex - 1], NumberStyles.Integer, CultureInfo.InvariantCulture, out long availKb)) continue;
                if (totalKb <= 0) continue;

                double percent = usedKb * 100.0 / totalKb;
                string pct = parts[percentIndex].TrimEnd('%');
                if (double.TryParse(pct, NumberStyles.Float, CultureInfo.InvariantCulture, out double parsed)) percent = parsed;
                return new StorageInfo(totalKb * 1024, usedKb * 1024, availKb * 1024, Math.Clamp(percent, 0, 100));
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            // Storage details are optional.
        }
        return null;
    }

    /// <summary>Pushes a staged file to the device, choosing a collision-free name and reporting byte-level progress.</summary>
    public async Task<PushResult> PushFileAsync(
        string serial,
        string localPath,
        string remoteFolder,
        string desiredFileName,
        IProgress<PushProgress>? progress = null,
        CancellationToken ct = default)
    {
        EnsureReady();
        if (string.IsNullOrWhiteSpace(serial)) throw new AdbException("No Android device is selected.");
        if (!File.Exists(localPath)) throw new AdbException("The staged file is missing. Please try the transfer again.");

        long size = new FileInfo(localPath).Length;
        string folder = RemotePaths.NormalizeDirectory(remoteFolder);
        string safeName = FilenameResolver.Sanitize(desiredFileName) ?? "download";

        await CreateDirectoryAsync(serial, folder, ct).ConfigureAwait(false);
        string fileName = await FindAvailableNameAsync(serial, folder, safeName, ct).ConfigureAwait(false);
        string remotePath = RemotePaths.Combine(folder, fileName);

        AppLog.Info($"ADB push start: '{fileName}' ({size} bytes) -> {serial}:{remotePath}");
        var clock = Stopwatch.StartNew();
        try
        {
            await _sync.PushAsync(GetServerPort(), serial, localPath, remotePath, progress, ct).ConfigureAwait(false);
            clock.Stop();
            double average = size / Math.Max(clock.Elapsed.TotalSeconds, 0.001);
            AppLog.Info($"ADB push complete: '{remotePath}' ({size} bytes in {clock.Elapsed.TotalSeconds:0.00}s, {Format.Speed(average)})");
            return new PushResult(remotePath, fileName, size, clock.Elapsed, average);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            await CleanupRemoteAsync(serial, remotePath).ConfigureAwait(false);
            throw;
        }
        catch (AdbException ex)
        {
            AppLog.Warn($"ADB push failed: {ex.Message}");
            await CleanupRemoteAsync(serial, remotePath).ConfigureAwait(false);
            throw;
        }
        catch (Exception ex) when (ex is IOException or SocketException or EndOfStreamException)
        {
            AppLog.Warn("ADB push failed with a connection error.", ex);
            await CleanupRemoteAsync(serial, remotePath).ConfigureAwait(false);
            throw new AdbException("The connection to the Android device was interrupted during the push.", ex);
        }
    }

    private async Task CreateDirectoryAsync(string serial, string folder, CancellationToken ct)
    {
        if (folder == "/") return;
        ProcessResult result = await RunAdbAsync(["-s", serial, "shell", $"mkdir -p {RemotePaths.ShellQuote(folder)}"], TimeSpan.FromSeconds(10), ct).ConfigureAwait(false);
        if (result.ExitCode != 0)
            throw new AdbException(DescribeShellFailure("Couldn't create the destination folder on the device.", result));
    }

    private async Task<string> FindAvailableNameAsync(string serial, string folder, string desiredName, CancellationToken ct)
    {
        for (int index = 0; index < 1000; index++)
        {
            string candidate = FilenameResolver.WithSuffix(desiredName, index);
            string remotePath = RemotePaths.Combine(folder, candidate);
            if (!await FileExistsAsync(serial, remotePath, ct).ConfigureAwait(false)) return candidate;
        }
        throw new AdbException("There are already too many files with that name on the device.");
    }

    private async Task<bool> FileExistsAsync(string serial, string remotePath, CancellationToken ct)
    {
        string command = $"[ -e {RemotePaths.ShellQuote(remotePath)} ] && echo __relay_yes__ || echo __relay_no__";
        ProcessResult result = await RunAdbAsync(["-s", serial, "shell", command], TimeSpan.FromSeconds(8), ct).ConfigureAwait(false);
        if (result.ExitCode != 0 && result.StdOut.Length == 0)
            throw new AdbException(DescribeShellFailure("Couldn't inspect the destination folder on the device.", result));
        return result.StdOut.Contains("__relay_yes__", StringComparison.Ordinal);
    }

    public async Task DeleteRemoteFileAsync(string serial, string remotePath, CancellationToken ct = default)
    {
        ProcessResult result = await RunAdbAsync(["-s", serial, "shell", $"rm -f {RemotePaths.ShellQuote(remotePath)}"], TimeSpan.FromSeconds(8), ct).ConfigureAwait(false);
        if (result.ExitCode != 0)
            throw new AdbException(DescribeShellFailure("Couldn't remove the partial file from the device.", result));
    }

    private async Task CleanupRemoteAsync(string serial, string remotePath)
    {
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            await DeleteRemoteFileAsync(serial, remotePath, cts.Token).ConfigureAwait(false);
        }
        catch
        {
            // Best effort: a disconnected device may not allow cleanup; the next push uses a fresh name check.
        }
    }

    /// <summary>Asks Android's media scanner to index a freshly pushed file. Safe to ignore.</summary>
    public async Task ScanMediaAsync(string serial, string remotePath, CancellationToken ct = default)
    {
        string uri = RemotePaths.ShellQuote(RemotePaths.ToFileUri(remotePath));
        string command = $"am broadcast -a android.intent.action.MEDIA_SCANNER_SCAN_FILE -d {uri}";
        try
        {
            await RunAdbAsync(["-s", serial, "shell", command], TimeSpan.FromSeconds(8), ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            AppLog.Warn("Media scan request failed (ignored).", ex);
        }
    }

    private async Task<ProcessResult> RunAdbAsync(IEnumerable<string> arguments, TimeSpan timeout, CancellationToken ct)
    {
        string? path;
        lock (_pathGate) path = _adbPath;
        if (path is null) throw new AdbException("ADB wasn't found. Set the path to adb.exe in Settings.");
        return await ProcessRunner.RunAsync(path, arguments, timeout, ct).ConfigureAwait(false);
    }

    private void EnsureReady()
    {
        if (!IsAvailable) throw new AdbException("ADB isn't ready. Connect a device and check the ADB path in Settings.");
    }

    public static int GetServerPort()
    {
        string? raw = Environment.GetEnvironmentVariable("ANDROID_ADB_SERVER_PORT");
        return int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out int port) && port is > 0 and < 65536 ? port : 5037;
    }

    private static string DescribeShellFailure(string prefix, ProcessResult result)
    {
        string detail = FirstUsefulLine(result.StdErr + "\n" + result.StdOut);
        if (IsDisconnected(detail)) return "The Android device is no longer connected. Reconnect it and try again.";
        return detail.Length > 0 ? $"{prefix} {detail}" : prefix;
    }

    private static string DescribeAdbFailure(string prefix, string output)
    {
        string detail = FirstUsefulLine(output);
        if (IsDisconnected(detail)) return "The Android device is no longer connected. Reconnect it and try again.";
        return detail.Length > 0 ? $"{prefix} {detail}" : prefix;
    }

    private static bool IsDisconnected(string detail)
    {
        return detail.Contains("device not found", StringComparison.OrdinalIgnoreCase)
            || detail.Contains("not found", StringComparison.OrdinalIgnoreCase) && detail.Contains("device", StringComparison.OrdinalIgnoreCase)
            || detail.Contains("device offline", StringComparison.OrdinalIgnoreCase)
            || detail.Contains("no devices/emulators found", StringComparison.OrdinalIgnoreCase)
            || detail.Contains("no devices found", StringComparison.OrdinalIgnoreCase);
    }

    private static string FirstUsefulLine(string text)
    {
        foreach (string raw in text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            string line = raw.Trim();
            if (line.Length == 0) continue;
            if (line.StartsWith("adb:", StringComparison.OrdinalIgnoreCase))
            {
                string withoutPrefix = line[4..].TrimStart();
                if (withoutPrefix.StartsWith("error:", StringComparison.OrdinalIgnoreCase)) withoutPrefix = withoutPrefix[6..].TrimStart();
                if (withoutPrefix.Length > 0) return "ADB reported: " + withoutPrefix;
            }
            if (line.StartsWith("Android Debug Bridge", StringComparison.OrdinalIgnoreCase)) continue;
            return line;
        }
        return "";
    }
}

internal sealed record ProcessResult(int ExitCode, string StdOut, string StdErr);

internal static class ProcessRunner
{
    public static async Task<ProcessResult> RunAsync(string fileName, IEnumerable<string> arguments, TimeSpan timeout, CancellationToken ct)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = fileName,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };
        foreach (string argument in arguments) startInfo.ArgumentList.Add(argument);

        using var process = new Process { StartInfo = startInfo };
        try
        {
            if (!process.Start()) throw new AdbException("ADB couldn't be started. Check the ADB path in Settings.");
        }
        catch (Win32Exception ex)
        {
            throw new AdbException("ADB couldn't be started. Check the ADB path in Settings.", ex);
        }

        Task<string> stdoutTask = process.StandardOutput.ReadToEndAsync();
        Task<string> stderrTask = process.StandardError.ReadToEndAsync();

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct);
        linked.CancelAfter(timeout);
        try
        {
            await process.WaitForExitAsync(linked.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            try { process.Kill(entireProcessTree: true); } catch { /* already gone */ }
            try { await process.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false); } catch { /* ignore */ }
            if (ct.IsCancellationRequested) throw new OperationCanceledException(ct);
            throw new AdbException("ADB took too long to respond. Reconnect the device and try again.");
        }

        string stdout = await stdoutTask.ConfigureAwait(false);
        string stderr = await stderrTask.ConfigureAwait(false);
        return new ProcessResult(process.ExitCode, stdout, stderr);
    }
}
