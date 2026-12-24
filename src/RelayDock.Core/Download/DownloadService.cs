using System.Buffers;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Runtime.ExceptionServices;
using System.Text.RegularExpressions;
using RelayDock.Core.Util;

namespace RelayDock.Core.Download;

/// <summary>
/// Segmented HTTP downloader. Files with byte-range support are split into parallel range requests;
/// everything else falls back to a resumable single stream.
/// </summary>
public sealed partial class DownloadService : IDisposable
{
    public const int MinConnections = 1;
    public const int MaxConnections = 32;
    public const long MinSegmentSize = 1024 * 1024;

    private const int BufferSize = 128 * 1024;
    private const int MaxSegmentRetries = 6;
    private const int MaxSingleRetries = 5;
    private static readonly TimeSpan HeaderTimeout = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan ReadIdleTimeout = TimeSpan.FromSeconds(45);
    private static readonly TimeSpan ProbeTimeout = TimeSpan.FromSeconds(25);
    private const string UserAgent = "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36 RelayDock/1.0";

    private readonly HttpClient _http;

    public DownloadService() : this(CreateHandler()) { }

    public DownloadService(HttpMessageHandler handler)
    {
        _http = new HttpClient(handler, disposeHandler: true)
        {
            Timeout = Timeout.InfiniteTimeSpan,
            DefaultRequestVersion = HttpVersion.Version11,
            DefaultVersionPolicy = HttpVersionPolicy.RequestVersionOrLower
        };
        _http.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", UserAgent);
    }

    private static SocketsHttpHandler CreateHandler() => new()
    {
        AllowAutoRedirect = true,
        MaxAutomaticRedirections = 10,
        AutomaticDecompression = DecompressionMethods.None,
        ConnectTimeout = TimeSpan.FromSeconds(20),
        PooledConnectionLifetime = TimeSpan.FromMinutes(5),
        MaxConnectionsPerServer = 64
    };

    public void Dispose() => _http.Dispose();

    /// <summary>Checks the link, resolves its name/size and decides how many connections to use.</summary>
    public async Task<DownloadPlan> InspectAsync(string url, int connections, CancellationToken ct = default)
    {
        string trimmed = (url ?? "").Trim();
        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out Uri? uri) || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps) || string.IsNullOrWhiteSpace(uri.Host))
            throw new DownloadException("That doesn't look like a valid link. Use a full http:// or https:// URL.");

        connections = Math.Clamp(connections, MinConnections, MaxConnections);

        Metadata? meta = null;
        using (HttpResponseMessage? head = await TryHeadAsync(uri, ct).ConfigureAwait(false))
        {
            if (head is not null && head.IsSuccessStatusCode) meta = ReadMetadata(head, uri);
        }

        bool supportsRanges = false;

        if (meta is not null)
        {
            bool needProbe = meta.TotalBytes is null || (meta.TotalBytes >= MinSegmentSize && !meta.AcceptsRanges);
            if (needProbe)
            {
                Metadata? probed = await TryProbeForRangesAsync(meta, ct).ConfigureAwait(false);
                if (probed is not null)
                {
                    supportsRanges = probed.AcceptsRanges && probed.TotalBytes is > 0;
                    meta = Merge(meta, probed);
                }
            }
            else
            {
                supportsRanges = meta.AcceptsRanges && meta.TotalBytes is > 0;
            }
        }
        else
        {
            using HttpResponseMessage probe = await SendProbeAsync(uri, ct).ConfigureAwait(false);
            if (probe.StatusCode == HttpStatusCode.PartialContent)
            {
                meta = ReadMetadata(probe, uri);
                supportsRanges = meta.TotalBytes is > 0;
            }
            else if (probe.StatusCode == HttpStatusCode.OK)
            {
                meta = ReadMetadata(probe, uri);
                supportsRanges = false;
            }
            else if (probe.StatusCode == HttpStatusCode.RequestedRangeNotSatisfiable)
            {
                var (_, _, total) = ParseContentRange(RawContentRange(probe));
                if (total == 0)
                {
                    meta = new Metadata(probe.RequestMessage?.RequestUri ?? uri, 0, false, null, null, null, null);
                    supportsRanges = false;
                }
                else
                {
                    throw StatusError(probe.StatusCode);
                }
            }
            else
            {
                throw StatusError(probe.StatusCode);
            }
        }

        if (meta is null) throw new DownloadException("The server didn't return a downloadable file.");
        if (meta.TotalBytes is 0) supportsRanges = false;

        int segments = 1;
        if (supportsRanges && meta.TotalBytes is long totalBytes && totalBytes > 0)
        {
            long possible = Math.Max(1, totalBytes / MinSegmentSize);
            segments = (int)Math.Min(connections, possible);
        }

        string fileName = FilenameResolver.Resolve(meta.FinalUri, uri, meta.ContentDisposition, meta.ContentType);
        return new DownloadPlan(trimmed, meta.FinalUri, fileName, meta.TotalBytes, supportsRanges, segments, meta.ContentType, meta.ETag, meta.LastModified);
    }

    /// <summary>Downloads the payload into <paramref name="destinationPath"/>.</summary>
    public async Task<DownloadResult> DownloadAsync(DownloadPlan plan, string destinationPath, IProgress<DownloadProgress>? progress = null, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(destinationPath)) throw new ArgumentException("A staging path is required.", nameof(destinationPath));

        string? directory = Path.GetDirectoryName(Path.GetFullPath(destinationPath));
        if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);
        EnsureFreeSpace(plan.TotalBytes, destinationPath);

        var tracker = new ProgressTracker(progress, plan.TotalBytes, plan.Connections, plan.IsSegmented);
        var clock = new Stopwatch();
        bool segmentedUsed = false;
        int connectionsUsed = 1;

        try
        {
            bool singleStream = !(plan.SupportsRanges && plan.TotalBytes is > 0);
            if (!singleStream)
            {
                clock.Start();
                try
                {
                    await DownloadSegmentedAsync(plan, destinationPath, tracker, ct).ConfigureAwait(false);
                    segmentedUsed = plan.Connections > 1;
                    connectionsUsed = Math.Max(1, plan.Connections);
                }
                catch (RangeNotSupportedException)
                {
                    // The server advertised ranges but ignored one. Restart as a clean single stream.
                    clock.Reset();
                    TryDelete(destinationPath);
                    tracker.Reset(plan.TotalBytes);
                    tracker.SetConnections(1);
                    tracker.SetSegmented(false);
                    singleStream = true;
                }
            }

            if (singleStream)
            {
                if (!clock.IsRunning) clock.Start();
                await DownloadSingleAsync(plan, destinationPath, tracker, ct).ConfigureAwait(false);
                segmentedUsed = false;
                connectionsUsed = 1;
            }

            clock.Stop();
            tracker.Tick(force: true);
            long received = tracker.TotalReceived;
            double average = received / Math.Max(clock.Elapsed.TotalSeconds, 0.001);
            return new DownloadResult(destinationPath, plan.FileName, received, clock.Elapsed, average, segmentedUsed, connectionsUsed);
        }
        catch
        {
            TryDelete(destinationPath);
            throw;
        }
    }

    private async Task DownloadSegmentedAsync(DownloadPlan plan, string destinationPath, ProgressTracker tracker, CancellationToken ct)
    {
        long total = plan.TotalBytes!.Value;
        int count = plan.Connections;

        await using (var init = new FileStream(destinationPath, FileMode.Create, FileAccess.Write, FileShare.ReadWrite, 1, FileOptions.Asynchronous))
        {
            init.SetLength(total);
        }

        tracker.Reset(total);
        tracker.SetConnections(count);
        tracker.SetSegmented(count > 1);

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct);
        Exception? firstError = null;

        async Task RunAsync(long start, long endExclusive)
        {
            try
            {
                await DownloadSegmentAsync(plan, start, endExclusive, destinationPath, tracker, linked.Token).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                Interlocked.CompareExchange(ref firstError, ex, null);
                linked.Cancel();
            }
            finally
            {
                tracker.ConnectionFinished();
            }
        }

        var tasks = new Task[count];
        long baseLength = total / count;
        long remainder = total % count;
        long position = 0;
        for (int i = 0; i < count; i++)
        {
            long length = baseLength + (i < remainder ? 1 : 0);
            long start = position;
            long end = position + length;
            position = end;
            tasks[i] = RunAsync(start, end);
        }

        await Task.WhenAll(tasks).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        if (firstError is not null) ExceptionDispatchInfo.Capture(firstError).Throw();
        if (tracker.TotalReceived != total)
            throw new DownloadException("The download finished with an unexpected size. Please try again.");
    }

    private async Task DownloadSegmentAsync(DownloadPlan plan, long start, long endExclusive, string destinationPath, ProgressTracker tracker, CancellationToken ct)
    {
        long position = start;
        int attempt = 0;
        byte[] buffer = ArrayPool<byte>.Shared.Rent(BufferSize);
        try
        {
            while (position < endExclusive)
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    string range = $"bytes={position}-{endExclusive - 1}";
                    using HttpRequestMessage request = CreateRequest(HttpMethod.Get, plan.FinalUri, range, IfRangeValue(plan));
                    using var headerCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    headerCts.CancelAfter(HeaderTimeout);
                    using HttpResponseMessage response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, headerCts.Token).ConfigureAwait(false);

                    if (response.StatusCode == HttpStatusCode.PartialContent)
                    {
                        string? rawRange = RawContentRange(response);
                        var (rangeStart, rangeEnd, rangeTotal) = ParseContentRange(rawRange);
                        if (rangeStart is null || rangeStart != position) throw new RangeNotSupportedException();
                        if (rangeTotal is long t && t != plan.TotalBytes) throw new RangeNotSupportedException();
                        if (RawContentRange(response) is null) throw new RangeNotSupportedException();
                        long expectedStop = Math.Min(endExclusive, (rangeEnd ?? endExclusive - 1) + 1);
                        if (expectedStop <= position) throw new IOException("The server returned an empty byte range.");

                        await using var file = new FileStream(destinationPath, FileMode.Open, FileAccess.Write, FileShare.ReadWrite, BufferSize, FileOptions.Asynchronous | FileOptions.SequentialScan);
                        file.Seek(position, SeekOrigin.Begin);

                        using var readCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                        readCts.CancelAfter(ReadIdleTimeout);
                        Stream stream = await response.Content.ReadAsStreamAsync(readCts.Token).ConfigureAwait(false);
                        await using (stream.ConfigureAwait(false))
                        {
                            while (position < expectedStop)
                            {
                                int want = (int)Math.Min(buffer.Length, expectedStop - position);
                                int read = await stream.ReadAsync(buffer.AsMemory(0, want), readCts.Token).ConfigureAwait(false);
                                if (read == 0) break;
                                await file.WriteAsync(buffer.AsMemory(0, read), readCts.Token).ConfigureAwait(false);
                                position += read;
                                tracker.Add(read);
                                readCts.CancelAfter(ReadIdleTimeout);
                                tracker.Tick(force: false);
                            }
                        }

                        if (position < expectedStop)
                            throw new IOException("The connection closed before this byte range finished.");
                        attempt = 0;
                    }
                    else if (response.StatusCode == HttpStatusCode.OK)
                    {
                        // Range was ignored or If-Range did not match (content changed). Redownload cleanly.
                        throw new RangeNotSupportedException();
                    }
                    else if (IsTransientStatus(response.StatusCode))
                    {
                        throw new TransientHttpException((int)response.StatusCode);
                    }
                    else
                    {
                        throw StatusError(response.StatusCode);
                    }
                }
                catch (Exception ex) when (!ct.IsCancellationRequested && IsRetryable(ex))
                {
                    attempt++;
                    if (attempt > MaxSegmentRetries)
                        throw new DownloadException("The download kept getting interrupted. Check your connection and try again.", ex);
                    await Task.Delay(RetryDelay(attempt), ct).ConfigureAwait(false);
                }
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private async Task DownloadSingleAsync(DownloadPlan plan, string destinationPath, ProgressTracker tracker, CancellationToken ct)
    {
        int attempt = 0;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                tracker.Reset(plan.TotalBytes);
                tracker.SetConnections(1);
                tracker.SetSegmented(false);

                using HttpRequestMessage request = CreateRequest(HttpMethod.Get, plan.FinalUri, range: null, ifRange: null);
                using var headerCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                headerCts.CancelAfter(HeaderTimeout);
                using HttpResponseMessage response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, headerCts.Token).ConfigureAwait(false);

                if (IsTransientStatus(response.StatusCode)) throw new TransientHttpException((int)response.StatusCode);
                if (!response.IsSuccessStatusCode) throw StatusError(response.StatusCode);

                long? expectedLength = response.Content.Headers.ContentLength;
                long? total = expectedLength ?? plan.TotalBytes;
                if (total is >= 0) tracker.SetTotal(total);

                await using var file = new FileStream(destinationPath, FileMode.Create, FileAccess.Write, FileShare.Read, BufferSize, FileOptions.Asynchronous | FileOptions.SequentialScan);
                using var readCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                readCts.CancelAfter(ReadIdleTimeout);
                Stream stream = await response.Content.ReadAsStreamAsync(readCts.Token).ConfigureAwait(false);
                byte[] buffer = ArrayPool<byte>.Shared.Rent(BufferSize);
                try
                {
                    await using (stream.ConfigureAwait(false))
                    {
                        long written = 0;
                        while (true)
                        {
                            int read = await stream.ReadAsync(buffer.AsMemory(0, BufferSize), readCts.Token).ConfigureAwait(false);
                            if (read == 0) break;
                            await file.WriteAsync(buffer.AsMemory(0, read), readCts.Token).ConfigureAwait(false);
                            written += read;
                            tracker.Add(read);
                            readCts.CancelAfter(ReadIdleTimeout);
                            tracker.Tick(force: false);
                        }

                        if (expectedLength is long expected && written != expected)
                            throw new IOException($"The server sent {written} of {expected} bytes.");
                    }
                }
                finally
                {
                    ArrayPool<byte>.Shared.Return(buffer);
                }

                return;
            }
            catch (Exception ex) when (!ct.IsCancellationRequested && IsRetryable(ex))
            {
                attempt++;
                if (attempt > MaxSingleRetries)
                    throw new DownloadException("The download kept getting interrupted. Check your connection and try again.", ex);
                await Task.Delay(RetryDelay(attempt), ct).ConfigureAwait(false);
            }
        }
    }

    private async Task<HttpResponseMessage?> TryHeadAsync(Uri uri, CancellationToken ct)
    {
        using HttpRequestMessage request = CreateRequest(HttpMethod.Head, uri, range: null, ifRange: null);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(ProbeTimeout);
        try
        {
            return await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            return null;
        }
    }

    private async Task<Metadata?> TryProbeForRangesAsync(Metadata headMeta, CancellationToken ct)
    {
        try
        {
            using HttpResponseMessage probe = await SendProbeAsync(headMeta.FinalUri, ct).ConfigureAwait(false);
            if (probe.StatusCode == HttpStatusCode.PartialContent)
            {
                return ReadMetadata(probe, headMeta.FinalUri);
            }
            return null;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            // A failed optional probe simply means the transfer uses a single stream.
            return null;
        }
    }

    private async Task<HttpResponseMessage> SendProbeAsync(Uri uri, CancellationToken ct)
    {
        using HttpRequestMessage request = CreateRequest(HttpMethod.Get, uri, "bytes=0-0", ifRange: null);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(ProbeTimeout);
        try
        {
            return await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new DownloadException("The server took too long to respond. Try again in a moment.");
        }
        catch (HttpRequestException ex)
        {
            throw new DownloadException("Couldn't reach the server. Check the link and your internet connection.", ex);
        }
    }

    private static HttpRequestMessage CreateRequest(HttpMethod method, Uri uri, string? range, string? ifRange)
    {
        var request = new HttpRequestMessage(method, uri);
        request.Headers.TryAddWithoutValidation("Accept", "*/*");
        request.Headers.TryAddWithoutValidation("Accept-Encoding", "identity");
        if (!string.IsNullOrEmpty(range)) request.Headers.TryAddWithoutValidation("Range", range);
        if (!string.IsNullOrEmpty(ifRange)) request.Headers.TryAddWithoutValidation("If-Range", ifRange);
        return request;
    }

    private static string? IfRangeValue(DownloadPlan plan)
    {
        if (!string.IsNullOrWhiteSpace(plan.ETag) && !plan.ETag.StartsWith("W/", StringComparison.OrdinalIgnoreCase))
            return plan.ETag;
        return plan.LastModified?.ToUniversalTime().ToString("R", CultureInfo.InvariantCulture);
    }

    private static Metadata ReadMetadata(HttpResponseMessage response, Uri requestedUri)
    {
        Uri finalUri = response.RequestMessage?.RequestUri ?? requestedUri;
        string? rawDisposition = null;
        if (response.Content.Headers.TryGetValues("Content-Disposition", out var dispositions))
            rawDisposition = string.Join(", ", dispositions);

        string? rawRange = RawContentRange(response);
        var (_, _, rangeTotal) = ParseContentRange(rawRange);
        long? total = response.StatusCode == HttpStatusCode.PartialContent
            ? rangeTotal
            : response.Content.Headers.ContentLength;

        bool accepts = response.Headers.AcceptRanges.Any(static value => value.Equals("bytes", StringComparison.OrdinalIgnoreCase));
        string? contentType = response.Content.Headers.ContentType?.ToString();
        string? etag = response.Headers.ETag?.ToString();
        DateTimeOffset? lastModified = response.Content.Headers.LastModified;

        return new Metadata(finalUri, total, accepts, rawDisposition, contentType, etag, lastModified);
    }

    private static Metadata Merge(Metadata primary, Metadata probe) => primary with
    {
        TotalBytes = probe.TotalBytes ?? primary.TotalBytes,
        ContentDisposition = primary.ContentDisposition ?? probe.ContentDisposition,
        ContentType = primary.ContentType ?? probe.ContentType,
        ETag = primary.ETag ?? probe.ETag,
        LastModified = primary.LastModified ?? probe.LastModified
    };

    private static string? RawContentRange(HttpResponseMessage response)
    {
        return response.Content.Headers.TryGetValues("Content-Range", out var values) ? values.FirstOrDefault() : null;
    }

    internal static (long? Start, long? End, long? Total) ParseContentRange(string? header)
    {
        if (string.IsNullOrWhiteSpace(header)) return (null, null, null);
        Match match = ContentRangeRegex().Match(header.Trim());
        if (!match.Success) return (null, null, null);
        long? start = null, end = null, total = null;
        if (match.Groups["start"].Success) start = long.Parse(match.Groups["start"].Value, CultureInfo.InvariantCulture);
        if (match.Groups["end"].Success) end = long.Parse(match.Groups["end"].Value, CultureInfo.InvariantCulture);
        if (match.Groups["total"].Value != "*") total = long.Parse(match.Groups["total"].Value, CultureInfo.InvariantCulture);
        return (start, end, total);
    }

    [GeneratedRegex(@"^bytes\s+(?:(?<start>\d+)-(?<end>\d+)|\*)/(?<total>\d+|\*)$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ContentRangeRegex();

    private static void EnsureFreeSpace(long? totalBytes, string destinationPath)
    {
        if (totalBytes is not long total || total <= 0) return;
        try
        {
            string? root = Path.GetPathRoot(Path.GetFullPath(destinationPath));
            if (string.IsNullOrEmpty(root)) return;
            var drive = new DriveInfo(root);
            if (!drive.IsReady) return;
            long margin = 32L * 1024 * 1024;
            if (drive.AvailableFreeSpace < total + margin)
            {
                throw new DownloadException(
                    $"Not enough free disk space in the staging folder. This file needs {Format.Bytes(total)}, but only {Format.Bytes(drive.AvailableFreeSpace)} is available.");
            }
        }
        catch (DownloadException)
        {
            throw;
        }
        catch
        {
            // Drive checks are advisory; let the actual write surface any problem.
        }
    }

    private static bool IsRetryable(Exception ex)
    {
        return ex is IOException or HttpRequestException or TransientHttpException or OperationCanceledException or TimeoutException;
    }

    private static bool IsTransientStatus(HttpStatusCode code)
    {
        int value = (int)code;
        return value == 408 || value == 425 || value == 429 || value >= 500;
    }

    private static TimeSpan RetryDelay(int attempt)
    {
        double ms = Math.Min(8000, 400 * Math.Pow(2, Math.Max(0, attempt - 1)));
        return TimeSpan.FromMilliseconds(ms);
    }

    private static DownloadException StatusError(HttpStatusCode code)
    {
        string message = (int)code switch
        {
            400 => "The server rejected the request (HTTP 400).",
            401 => "The server requires a sign-in (HTTP 401). Use a direct download link instead.",
            403 => "The server refused access to this file (HTTP 403). The link may have expired.",
            404 => "The file wasn't found on the server (HTTP 404). Check the link and try again.",
            410 => "This link has expired (HTTP 410).",
            416 => "The server couldn't satisfy the download range (HTTP 416).",
            429 => "The server is rate-limiting requests (HTTP 429). Wait a moment and try again.",
            >= 500 => $"The server had a problem (HTTP {(int)code}). Try again shortly.",
            _ => $"The server returned HTTP {(int)code} ({code})."
        };
        return new DownloadException(message);
    }

    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path)) File.Delete(path);
        }
        catch
        {
            // The staging file will be removed at the next launch.
        }
    }

    private sealed record Metadata(
        Uri FinalUri,
        long? TotalBytes,
        bool AcceptsRanges,
        string? ContentDisposition,
        string? ContentType,
        string? ETag,
        DateTimeOffset? LastModified);

    private sealed class RangeNotSupportedException : Exception { }

    private sealed class TransientHttpException : Exception
    {
        public TransientHttpException(int statusCode) : base($"HTTP {statusCode}") { }
    }

    private sealed class ProgressTracker
    {
        private readonly IProgress<DownloadProgress>? _sink;
        private readonly Stopwatch _clock = Stopwatch.StartNew();
        private readonly object _gate = new();
        private long _bytes;
        private long _total = -1;
        private int _connections;
        private bool _segmented;
        private long _sampleBytes;
        private long _sampleTimestamp = Stopwatch.GetTimestamp();
        private long _lastReportTimestamp;
        private double _speed;

        public ProgressTracker(IProgress<DownloadProgress>? sink, long? total, int connections, bool segmented)
        {
            _sink = sink;
            _total = total ?? -1;
            _connections = connections;
            _segmented = segmented;
        }

        public long TotalReceived => Interlocked.Read(ref _bytes);

        public void SetTotal(long? total) => Interlocked.Exchange(ref _total, total ?? -1);
        public void SetConnections(int connections) => Interlocked.Exchange(ref _connections, connections);
        public void SetSegmented(bool segmented) => _segmented = segmented;
        public void Add(long bytes) => Interlocked.Add(ref _bytes, bytes);
        public void ConnectionFinished() => Interlocked.Decrement(ref _connections);

        public void Reset(long? total)
        {
            Interlocked.Exchange(ref _bytes, 0);
            Interlocked.Exchange(ref _total, total ?? -1);
            lock (_gate)
            {
                _sampleBytes = 0;
                _sampleTimestamp = Stopwatch.GetTimestamp();
                _lastReportTimestamp = 0;
                _speed = 0;
            }
        }

        public void Tick(bool force)
        {
            if (_sink is null) return;
            long now = Stopwatch.GetTimestamp();
            lock (_gate)
            {
                if (!force && _lastReportTimestamp != 0 && Stopwatch.GetElapsedTime(_lastReportTimestamp, now).TotalMilliseconds < 120) return;

                long bytes = TotalReceived;
                long total = Interlocked.Read(ref _total);
                double elapsed = Stopwatch.GetElapsedTime(_sampleTimestamp, now).TotalSeconds;
                if (elapsed > 0.001)
                {
                    double instant = Math.Max(0, bytes - _sampleBytes) / elapsed;
                    _speed = _speed <= 0 ? instant : (_speed * 0.65) + (instant * 0.35);
                    _sampleBytes = bytes;
                    _sampleTimestamp = now;
                }

                _lastReportTimestamp = now;
                TimeSpan? eta = null;
                if (total > 0 && _speed > 1)
                {
                    eta = TimeSpan.FromSeconds(Math.Max(0, total - bytes) / _speed);
                }

                _sink.Report(new DownloadProgress(
                    bytes,
                    total >= 0 ? total : null,
                    _speed,
                    eta,
                    Math.Max(0, Volatile.Read(ref _connections)),
                    _segmented));
            }
        }
    }
}
