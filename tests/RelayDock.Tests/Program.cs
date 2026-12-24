using System.Collections.Concurrent;
using System.Diagnostics;
using System.Security.Cryptography;
using RelayDock.Core.Adb;
using RelayDock.Core.Download;
using RelayDock.Core.Storage;
using RelayDock.Core.Util;
using RelayDock.Tests;

string root = Path.Combine(Path.GetTempPath(), "relaydock-tests-" + Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(root);
string dataDir = Path.Combine(root, "data");
AppPaths.UseDataDirectory(dataDir);
string defaultDataDir = AppPaths.DataDir;
var tests = new List<(string Name, Func<Task> Run)>();
int passed = 0, failed = 0;

void Add(string name, Func<Task> run) => tests.Add((name, run));
void AddSync(string name, Action run) => tests.Add((name, () => { run(); return Task.CompletedTask; }));

static void Assert(bool condition, string message)
{
    if (!condition) throw new Exception("Assertion failed: " + message);
}

static void Equal<T>(T expected, T actual, string what)
{
    if (!EqualityComparer<T>.Default.Equals(expected, actual))
        throw new Exception($"Assertion failed ({what}): expected '{expected}', got '{actual}'");
}

static string Sha(byte[] data) => Convert.ToHexString(SHA256.HashData(data));
static async Task<string> ShaFileAsync(string path) => Convert.ToHexString(SHA256.HashData(await File.ReadAllBytesAsync(path)));

// ------------------------------------------------------------------ filename tests
AddSync("filename: content-disposition extended and quoted forms", () =>
{
    Equal("café video.mp4", FilenameResolver.FromContentDisposition("attachment; filename=\"fallback.bin\"; filename*=UTF-8''caf%C3%A9%20video.mp4"), "filename*");
    Equal("✓ report.pdf", FilenameResolver.FromContentDisposition("attachment; filename*=utf-8''%E2%9C%93%20report.pdf"), "unicode filename*");
    Equal("a;b.zip", FilenameResolver.FromContentDisposition("attachment; filename=\"a;b.zip\""), "semicolon in quotes");
    Equal("evil.exe", FilenameResolver.FromContentDisposition("attachment; filename=\"../../evil.exe\""), "path stripped");
    Equal("plain.txt", FilenameResolver.FromContentDisposition("attachment; filename=plain.txt"), "unquoted");
    Equal<string?>(null, FilenameResolver.FromContentDisposition("inline"), "no filename");
});

AddSync("filename: URL fallback, MIME extension and sanitizing", () =>
{
    var final = new Uri("https://cdn.example.com/files/My%20Movie.mp4?token=abc");
    Equal("My Movie.mp4", FilenameResolver.Resolve(final, null, null, "video/mp4"), "url path");
    Equal("download.mp4", FilenameResolver.Resolve(new Uri("https://example.com/"), null, null, "video/mp4"), "mime extension");
    Equal("a_b_c_d_e_f_g_h_i_j", FilenameResolver.Sanitize("a<b>c:d\"e/f\\g|h?i*j")!, "invalid chars");
    Equal("_CON.txt", FilenameResolver.Sanitize("CON.txt")!, "reserved name");
    Equal("name", FilenameResolver.Sanitize("  name. . ")!, "trailing dots");
    string? longName = FilenameResolver.Sanitize(new string('x', 400) + ".zip");
    Assert(longName != null && longName.Length <= 160 && longName.EndsWith(".zip", StringComparison.Ordinal), "long name truncated with extension");
    Equal("movie (1).mp4", FilenameResolver.WithSuffix("movie.mp4", 1), "collision suffix");
    Equal("README (2)", FilenameResolver.WithSuffix("README", 2), "collision suffix no extension");
});

// ------------------------------------------------------------------ remote path tests
AddSync("remote paths: normalize, reject traversal, quote safely", () =>
{
    Equal("/sdcard/Download", RemotePaths.NormalizeDirectory(null), "default");
    Equal("/sdcard/Movies", RemotePaths.NormalizeDirectory("sdcard//Movies/"), "normalize");
    Equal("/sdcard/Download/file.bin", RemotePaths.Combine("/sdcard/Download", "file.bin"), "combine");
    Equal("/file.bin", RemotePaths.Combine("/", "file.bin"), "combine root");
    Equal("'it'\\''s a file.txt'", RemotePaths.ShellQuote("it's a file.txt"), "shell quote");
    Equal("file:///sdcard/Download/My%20File.jpg", RemotePaths.ToFileUri("/sdcard/Download/My File.jpg"), "file uri");
    bool threw = false;
    try { RemotePaths.NormalizeDirectory("/sdcard/../data"); } catch (AdbException) { threw = true; }
    Assert(threw, "traversal must be rejected");
});

// ------------------------------------------------------------------ settings + history tests
AddSync("storage: settings and history round-trip", () =>
{
    AppPaths.EnsureDirectories();
    var settingsService = new SettingsService();
    AppSettings defaults = settingsService.Load();
    Equal(16, defaults.Connections, "default connections");
    Equal("/sdcard/Download", defaults.DefaultDestination, "default destination");
    var settings = new AppSettings { Connections = 99, DefaultDestination = "/sdcard/Movies/", AdbPath = "  C:\\platform-tools\\adb.exe  ", ScanMedia = false };
    settingsService.Save(settings);
    AppSettings loaded = settingsService.Load();
    Equal(32, loaded.Connections, "clamped connections");
    Equal("/sdcard/Movies", loaded.DefaultDestination, "normalized destination");
    Equal("C:\\platform-tools\\adb.exe", loaded.AdbPath, "trimmed adb path");
    Equal(false, loaded.ScanMedia, "scan media");

    var historyService = new HistoryService();
    var entries = new List<HistoryEntry>
    {
        new() { FileName = "older.bin", Url = "https://example.com/older.bin", Status = "Delivered", Timestamp = DateTimeOffset.Now.AddMinutes(-5), SizeBytes = 100 },
        new() { FileName = "newer.bin", Url = "https://example.com/newer.bin", Status = "Failed", Timestamp = DateTimeOffset.Now, SizeBytes = 200, Error = "boom" }
    };
    historyService.Save(entries);
    List<HistoryEntry> loadedHistory = historyService.Load();
    Equal(2, loadedHistory.Count, "history count");
    Equal("newer.bin", loadedHistory[0].FileName, "history sorted newest first");
    Equal("boom", loadedHistory[0].Error, "history error");
});

// ------------------------------------------------------------------ download tests
await using var server = new TestHttpServer();
using var downloader = new DownloadService();
string downloadDir = Path.Combine(root, "downloads");
Directory.CreateDirectory(downloadDir);
string workFile = Path.Combine(downloadDir, "current.part");

async Task<DownloadPlan> Inspect(string path, int connections = 8) => await downloader.InspectAsync(server.BaseUrl + path, connections, CancellationToken.None);

Add("download: segmented parallel fetch matches SHA-256 and reports progress", async () =>
{
    DownloadPlan plan = await Inspect("/file.bin", 8);
    Equal(TestHttpServer.FileSize, plan.TotalBytes, "total bytes");
    Equal("file.bin", plan.FileName, "file name");
    Assert(plan.SupportsRanges, "supports ranges");
    Equal(5, plan.Connections, "segments for 5.6MB / 1MB with 8 requested");
    Assert(plan.IsSegmented, "plan segmented");

    var progress = new ConcurrentQueue<DownloadProgress>();
    var recorder = new SyncProgress<DownloadProgress>(p => progress.Enqueue(p));
    int before = server.SegmentRequests;
    DownloadResult result = await downloader.DownloadAsync(plan, workFile, recorder, CancellationToken.None);
    Assert(result.Segmented, "segmented result");
    Equal(5, result.ConnectionsUsed, "connections used");
    Equal((long)TestHttpServer.FileSize, result.TotalBytes, "downloaded total");
    Equal(Sha(server.Data), await ShaFileAsync(result.FilePath), "sha256");
    Assert(server.SegmentRequests - before >= 5, "expected at least 5 ranged GET requests");
    Assert(!progress.IsEmpty, "progress reported");
    DownloadProgress[] all = progress.ToArray();
    Assert(all.Any(p => p.BytesReceived > 0 && p.IsSegmented), "in-flight segmented progress");
    Assert(all.Any(p => p.TotalBytes == TestHttpServer.FileSize), "progress total");
    Assert(all.Last().BytesReceived == TestHttpServer.FileSize, "final progress reaches total");
});

Add("download: redirect resolves final URL and file name", async () =>
{
    DownloadPlan plan = await Inspect("/redirect", 4);
    Assert(plan.FinalUri.AbsolutePath.EndsWith("/file.bin", StringComparison.Ordinal), "final URL follows redirect");
    Equal("file.bin", plan.FileName, "filename after redirect");
    DownloadResult result = await downloader.DownloadAsync(plan, workFile, null, CancellationToken.None);
    Equal(Sha(server.Data), await ShaFileAsync(result.FilePath), "sha256 after redirect");
});

Add("download: server without range support falls back to single stream", async () =>
{
    DownloadPlan plan = await Inspect("/norange.bin", 8);
    Assert(!plan.SupportsRanges, "no ranges");
    Equal(1, plan.Connections, "one connection");
    Equal("norange.bin", plan.FileName, "name");
    DownloadResult result = await downloader.DownloadAsync(plan, workFile, null, CancellationToken.None);
    Assert(!result.Segmented, "single stream");
    Equal(Sha(server.SmallData), await ShaFileAsync(result.FilePath), "sha256");
});

Add("download: server lying about ranges is detected and downloaded as single stream", async () =>
{
    DownloadPlan plan = await Inspect("/lie.bin", 8);
    Assert(plan.SupportsRanges, "HEAD advertises ranges");
    DownloadResult result = await downloader.DownloadAsync(plan, workFile, null, CancellationToken.None);
    Assert(!result.Segmented, "fallback to single stream");
    Equal(1, result.ConnectionsUsed, "one connection after fallback");
    Equal(Sha(server.SmallData), await ShaFileAsync(result.FilePath), "sha256");
});

Add("download: HTTP HEAD rejected uses GET range probe", async () =>
{
    DownloadPlan plan = await Inspect("/nohead.bin", 6);
    Assert(plan.SupportsRanges, "range probe works");
    Equal(TestHttpServer.SmallSize, plan.TotalBytes, "size from Content-Range");
    Equal(2, plan.Connections, "2 segments");
    DownloadResult result = await downloader.DownloadAsync(plan, workFile, null, CancellationToken.None);
    Assert(result.Segmented, "segmented"); 
    Equal(Sha(server.SmallData), await ShaFileAsync(result.FilePath), "sha256");
});

Add("download: unknown-length response streams to completion", async () =>
{
    DownloadPlan plan = await Inspect("/unknown.bin", 8);
    Equal<long?>(null, plan.TotalBytes, "unknown length");
    Assert(!plan.SupportsRanges, "no ranges");
    Equal("unknown.bin", plan.FileName, "filename from URL");
    DownloadResult result = await downloader.DownloadAsync(plan, workFile, null, CancellationToken.None);
    Equal((long)TestHttpServer.SmallSize, result.TotalBytes, "actual bytes");
    Equal(Sha(server.SmallData), await ShaFileAsync(result.FilePath), "sha256");
});

Add("download: empty file and UTF-8 Content-Disposition", async () =>
{
    DownloadPlan emptyPlan = await Inspect("/empty.bin", 4);
    Equal<long?>(0, emptyPlan.TotalBytes, "empty total");
    DownloadResult emptyResult = await downloader.DownloadAsync(emptyPlan, workFile, null, CancellationToken.None);
    Equal(0L, new FileInfo(emptyResult.FilePath).Length, "empty file on disk");

    DownloadPlan special = await Inspect("/special", 4);
    Equal("café video.mp4", special.FileName, "extended filename");
    DownloadResult result = await downloader.DownloadAsync(special, workFile, null, CancellationToken.None);
    Equal(Sha(server.SmallData), await ShaFileAsync(result.FilePath), "sha256");
});

Add("download: interrupted ranges resume from the last written byte", async () =>
{
    DownloadPlan plan = await Inspect("/flaky.bin", 4);
    Assert(plan.IsSegmented, "segmented plan");
    DownloadResult result = await downloader.DownloadAsync(plan, workFile, null, CancellationToken.None);
    Assert(server.FlakyFailuresInjected >= 2, "test server dropped two range responses");
    Equal(Sha(server.Data), await ShaFileAsync(result.FilePath), "sha256 after retries");
});

Add("download: HTTP errors are reported with helpful text", async () =>
{
    bool threw = false;
    try { await Inspect("/missing.bin"); }
    catch (DownloadException ex) { threw = true; Assert(ex.Message.Contains("404"), "message mentions 404: " + ex.Message); }
    Assert(threw, "404 should throw DownloadException");

    threw = false;
    try { await downloader.InspectAsync("not a link", 8, CancellationToken.None); }
    catch (DownloadException) { threw = true; }
    Assert(threw, "invalid link should throw DownloadException");
});

Add("download: cancellation stops the transfer and leaves no staging file", async () =>
{
    DownloadPlan plan = await Inspect("/slow.bin", 8);
    using var cts = new CancellationTokenSource();
    var progress = new SyncProgress<DownloadProgress>(p => { if (p.BytesReceived > 100_000) cts.Cancel(); });
    bool canceled = false;
    try { await downloader.DownloadAsync(plan, workFile, progress, cts.Token); }
    catch (OperationCanceledException) { canceled = true; }
    Assert(canceled, "OperationCanceledException expected");
    Assert(!File.Exists(workFile), "staging file removed on cancellation");
});

// ------------------------------------------------------------------ live ADB tests
var adbService = new AdbService();
AdbVersionInfo? adbVersion = await adbService.InitializeAsync(null, CancellationToken.None);
Console.WriteLine(adbVersion is null ? "ADB: not found (live tests skipped)" : $"ADB: {adbVersion.Version} at {adbVersion.Path}");
IReadOnlyList<AdbDevice> devices = adbVersion is null ? [] : await adbService.ListDevicesAsync(CancellationToken.None);
AdbDevice? liveDevice = devices.FirstOrDefault(d => d.IsReady);

if (liveDevice is not null)
{
    Add("adb: live device push, collision naming and remote integrity", async () =>
    {
        const string folder = "/sdcard/Download/RelayDockTests";
        byte[] payload = TestHttpServer.MakeData(3 * 1024 * 1024 + 77);
        string local = Path.Combine(downloadDir, "relaydock's probe.bin");
        await File.WriteAllBytesAsync(local, payload);
        string expectedHash = Sha(payload);
        try
        {
            var progress = new ConcurrentQueue<PushProgress>();
            var recorder = new SyncProgress<PushProgress>(p => progress.Enqueue(p));
            PushResult first = await adbService.PushFileAsync(liveDevice.Serial, local, folder, "relaydock's probe.bin", recorder, CancellationToken.None);
            Equal("relaydock's probe.bin", first.FileName, "first push keeps name");
            Equal($"{folder}/relaydock's probe.bin", first.RemotePath, "remote path");
            Equal((long)payload.Length, first.Bytes, "push bytes");
            Assert(!progress.IsEmpty && progress.Last().BytesSent == payload.Length, "byte-level push progress");
            Equal(expectedHash, await RemoteShaAsync(liveDevice.Serial, first.RemotePath), "remote sha256 after first push");

            PushResult second = await adbService.PushFileAsync(liveDevice.Serial, local, folder, "relaydock's probe.bin", null, CancellationToken.None);
            Equal("relaydock's probe (1).bin", second.FileName, "collision-safe second name");
            Equal(expectedHash, await RemoteShaAsync(liveDevice.Serial, second.RemotePath), "remote sha256 after second push");

            StorageInfo? storage = await adbService.GetStorageInfoAsync(liveDevice.Serial, CancellationToken.None);
            Assert(storage is null || storage.TotalBytes > 0, "storage info parses when available");
        }
        finally
        {
            await AdbShellAsync(liveDevice.Serial, $"rm -rf {RemotePaths.ShellQuote(folder)}");
        }
    });
}
else
{
    Console.WriteLine("ADB: no authorized device connected (live push test skipped)");
}

async Task<string> RemoteShaAsync(string serial, string remotePath)
{
    string output = await AdbShellAsync(serial, $"sha256sum {RemotePaths.ShellQuote(remotePath)}");
    return output.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries)[0].ToUpperInvariant();
}

async Task<string> AdbShellAsync(string serial, string command)
{
    var psi = new ProcessStartInfo
    {
        FileName = adbVersion!.Path,
        RedirectStandardOutput = true,
        RedirectStandardError = true,
        UseShellExecute = false,
        CreateNoWindow = true
    };
    psi.ArgumentList.Add("-s");
    psi.ArgumentList.Add(serial);
    psi.ArgumentList.Add("shell");
    psi.ArgumentList.Add(command);
    using Process process = Process.Start(psi)!;
    string stdout = await process.StandardOutput.ReadToEndAsync();
    string stderr = await process.StandardError.ReadToEndAsync();
    await process.WaitForExitAsync();
    if (process.ExitCode != 0) throw new Exception($"adb shell failed ({process.ExitCode}): {stderr} {stdout}");
    return stdout;
}

// ------------------------------------------------------------------ run
foreach (var (name, run) in tests)
{
    try
    {
        await run();
        passed++;
        Console.WriteLine($"  PASS  {name}");
    }
    catch (Exception ex)
    {
        failed++;
        Console.WriteLine($"  FAIL  {name}\n        {ex.Message}");
    }
}

try { Directory.Delete(root, recursive: true); } catch { }
Console.WriteLine($"\n{passed} passed, {failed} failed");
return failed == 0 ? 0 : 1;

sealed class SyncProgress<T> : IProgress<T>
{
    private readonly Action<T> _handler;
    public SyncProgress(Action<T> handler) => _handler = handler;
    public void Report(T value) => _handler(value);
}
