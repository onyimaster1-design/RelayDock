using System.Net;
using System.Net.Sockets;
using System.Text;

namespace RelayDock.Tests;

/// <summary>
/// A tiny HTTP/1.1 test server built on TcpListener so the tests need no URL ACLs or admin rights.
/// It implements HEAD, GET, byte ranges, redirects, close-delimited bodies and failure injection.
/// </summary>
internal sealed class TestHttpServer : IAsyncDisposable
{
    public const int FileSize = 5 * 1024 * 1024 + 600 * 1024 + 123; // ~5.6 MB
    public const int SmallSize = 2 * 1024 * 1024 + 321;

    private readonly TcpListener _listener;
    private readonly CancellationTokenSource _cts = new();
    private readonly Task _acceptLoop;
    private int _segmentRequests;
    private int _rangeProbeRequests;
    private int _flakyFailures;

    public int Port { get; }
    public string BaseUrl => $"http://127.0.0.1:{Port}";

    public byte[] Data { get; } = MakeData(FileSize);
    public byte[] SmallData { get; } = MakeData(SmallSize);

    public int SegmentRequests => Volatile.Read(ref _segmentRequests);
    public int RangeProbeRequests => Volatile.Read(ref _rangeProbeRequests);
    public int FlakyFailuresInjected => Volatile.Read(ref _flakyFailures);

    public TestHttpServer()
    {
        _listener = new TcpListener(IPAddress.Loopback, 0);
        _listener.Start();
        Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        _acceptLoop = Task.Run(AcceptLoopAsync);
    }

    public static byte[] MakeData(int size)
    {
        byte[] data = new byte[size];
        for (int i = 0; i < size; i++) data[i] = (byte)((i * 31 + 7) ^ (i >> 8));
        return data;
    }

    private async Task AcceptLoopAsync()
    {
        try
        {
            while (!_cts.IsCancellationRequested)
            {
                TcpClient client = await _listener.AcceptTcpClientAsync(_cts.Token).ConfigureAwait(false);
                _ = Task.Run(() => HandleClientAsync(client));
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (ObjectDisposedException)
        {
        }
    }

    private async Task HandleClientAsync(TcpClient client)
    {
        using (client)
        {
            client.NoDelay = true;
            try
            {
                using NetworkStream stream = client.GetStream();
                (string method, string path, Dictionary<string, string> headers) = await ReadRequestAsync(stream).ConfigureAwait(false);
                if (method.Length == 0) return;
                await RespondAsync(stream, method, path, headers).ConfigureAwait(false);
            }
            catch (IOException)
            {
            }
            catch (SocketException)
            {
            }
            catch (ObjectDisposedException)
            {
            }
        }
    }

    private static async Task<(string Method, string Path, Dictionary<string, string> Headers)> ReadRequestAsync(NetworkStream stream)
    {
        var buffer = new List<byte>(1024);
        byte[] one = new byte[1];
        while (buffer.Count < 64 * 1024)
        {
            int read = await stream.ReadAsync(one.AsMemory(0, 1)).ConfigureAwait(false);
            if (read == 0) return ("", "", new Dictionary<string, string>());
            buffer.Add(one[0]);
            int n = buffer.Count;
            if (n >= 4 && buffer[n - 4] == '\r' && buffer[n - 3] == '\n' && buffer[n - 2] == '\r' && buffer[n - 1] == '\n') break;
        }

        string text = Encoding.ASCII.GetString(buffer.ToArray());
        string[] lines = text.Split("\r\n", StringSplitOptions.RemoveEmptyEntries);
        string[] first = lines[0].Split(' ');
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (string line in lines.Skip(1))
        {
            int colon = line.IndexOf(':');
            if (colon <= 0) continue;
            headers[line[..colon].Trim()] = line[(colon + 1)..].Trim();
        }
        return (first.Length > 0 ? first[0] : "", first.Length > 1 ? first[1] : "/", headers);
    }

    private async Task RespondAsync(NetworkStream stream, string method, string rawPath, Dictionary<string, string> headers)
    {
        string path = rawPath.Split('?')[0];
        bool isHead = method.Equals("HEAD", StringComparison.OrdinalIgnoreCase);

        if (path == "/redirect")
        {
            await WriteHeadersAsync(stream, 302, "Found", [("Location", "/file.bin")], 0).ConfigureAwait(false);
            return;
        }

        if (path == "/file.bin")
        {
            bool hasRange = headers.TryGetValue("Range", out string? rangeHeader);
            if (hasRange && rangeHeader != null)
            {
                var (start, end) = ParseRange(rangeHeader, Data.Length);
                if (rangeHeader == "bytes=0-0") Interlocked.Increment(ref _rangeProbeRequests);
                else Interlocked.Increment(ref _segmentRequests);
                await ServeSliceAsync(stream, isHead, Data, start, end, asyncHeaders: true, contentType: "application/octet-stream",
                    disposition: "attachment; filename=\"file.bin\"", etag: "\"relay-v1\"", delayMs: isHead ? 0 : 30).ConfigureAwait(false);
            }
            else
            {
                await ServeSliceAsync(stream, isHead, Data, 0, Data.Length - 1, asyncHeaders: true, contentType: "application/octet-stream",
                    disposition: "attachment; filename=\"file.bin\"", etag: "\"relay-v1\"", delayMs: 0).ConfigureAwait(false);
            }
            return;
        }

        if (path == "/slow.bin")
        {
            bool hasRange = headers.TryGetValue("Range", out string? slowRange);
            if (hasRange && slowRange != null)
            {
                var (start, end) = ParseRange(slowRange, Data.Length);
                if (slowRange == "bytes=0-0") Interlocked.Increment(ref _rangeProbeRequests);
                else Interlocked.Increment(ref _segmentRequests);
                await ServeSliceAsync(stream, isHead, Data, start, end, asyncHeaders: true, contentType: "application/octet-stream",
                    disposition: "attachment; filename=\"slow.bin\"", etag: "\"slow-1\"", delayMs: 20, chunkDelayMs: 18).ConfigureAwait(false);
            }
            else
            {
                await ServeSliceAsync(stream, isHead, Data, 0, Data.Length - 1, asyncHeaders: true, contentType: "application/octet-stream",
                    disposition: "attachment; filename=\"slow.bin\"", etag: "\"slow-1\"", delayMs: 0, chunkDelayMs: 18).ConfigureAwait(false);
            }
            return;
        }

        if (path == "/flaky.bin")
        {
            bool hasRange = headers.TryGetValue("Range", out string? rangeHeader);
            if (hasRange && rangeHeader != null)
            {
                var (start, end) = ParseRange(rangeHeader, Data.Length);
                if (rangeHeader == "bytes=0-0")
                {
                    Interlocked.Increment(ref _rangeProbeRequests);
                    await ServeSliceAsync(stream, isHead, Data, start, end, asyncHeaders: true, contentType: "application/octet-stream", disposition: "attachment; filename=\"flaky.bin\"", etag: "\"flaky-1\"", delayMs: 0).ConfigureAwait(false);
                    return;
                }

                Interlocked.Increment(ref _segmentRequests);
                int failNumber = Interlocked.Increment(ref _flakyFailures);
                if (!isHead && failNumber <= 2 && end - start > 200_000)
                {
                    // Promise the whole range, send a small prefix, then drop the connection.
                    long promised = end - start + 1;
                    await WriteHeadersAsync(stream, 206, "Partial Content",
                    [
                        ("Content-Type", "application/octet-stream"),
                        ("Content-Range", $"bytes {start}-{end}/{Data.Length}"),
                        ("Accept-Ranges", "bytes"),
                        ("Content-Length", promised.ToString())
                    ], promised).ConfigureAwait(false);
                    await stream.WriteAsync(Data.AsMemory((int)start, 50_000)).ConfigureAwait(false);
                    await stream.FlushAsync().ConfigureAwait(false);
                    return;
                }

                await ServeSliceAsync(stream, isHead, Data, start, end, asyncHeaders: true, contentType: "application/octet-stream", disposition: "attachment; filename=\"flaky.bin\"", etag: "\"flaky-1\"", delayMs: 0).ConfigureAwait(false);
                return;
            }
        }

        if (path == "/norange.bin")
        {
            await ServeSliceAsync(stream, isHead, SmallData, 0, SmallData.Length - 1, asyncHeaders: false, contentType: "application/octet-stream", disposition: "attachment; filename=\"norange.bin\"", etag: "\"small-1\"", delayMs: 0).ConfigureAwait(false);
            return;
        }

        if (path == "/lie.bin")
        {
            bool hasRange = headers.TryGetValue("Range", out _);
            if (isHead)
            {
                await WriteHeadersAsync(stream, 200, "OK",
                [
                    ("Content-Type", "application/octet-stream"),
                    ("Content-Length", SmallData.Length.ToString()),
                    ("Accept-Ranges", "bytes"),
                    ("Content-Disposition", "attachment; filename=\"lie.bin\""),
                    ("ETag", "\"lie-1\"")
                ], SmallData.Length).ConfigureAwait(false);
                return;
            }
            if (hasRange && headers["Range"] == "bytes=0-0")
                Interlocked.Increment(ref _rangeProbeRequests);
            else if (hasRange)
                Interlocked.Increment(ref _segmentRequests);
            // Ignores Range completely and always answers 200 with the full body.
            await ServeSliceAsync(stream, false, SmallData, 0, SmallData.Length - 1, asyncHeaders: false, contentType: "application/octet-stream", disposition: "attachment; filename=\"lie.bin\"", etag: "\"lie-1\"", delayMs: 0).ConfigureAwait(false);
            return;
        }

        if (path == "/nohead.bin")
        {
            if (isHead)
            {
                await WriteHeadersAsync(stream, 405, "Method Not Allowed", [("Allow", "GET")], 0).ConfigureAwait(false);
                return;
            }
            bool hasRange = headers.TryGetValue("Range", out string? rangeHeader);
            if (hasRange && rangeHeader != null)
            {
                var (start, end) = ParseRange(rangeHeader, SmallData.Length);
                if (rangeHeader == "bytes=0-0") Interlocked.Increment(ref _rangeProbeRequests);
                else Interlocked.Increment(ref _segmentRequests);
                await ServeSliceAsync(stream, false, SmallData, start, end, asyncHeaders: true, contentType: "application/octet-stream", disposition: "attachment; filename=\"nohead.bin\"", etag: "\"nohead-1\"", delayMs: 0).ConfigureAwait(false);
                return;
            }
        }

        if (path == "/unknown.bin")
        {
            if (isHead)
            {
                await WriteHeadersAsync(stream, 405, "Method Not Allowed", [("Allow", "GET")], 0).ConfigureAwait(false);
                return;
            }
            // 200 without Content-Length, no range support, body ends when the socket closes.
            long total = SmallData.Length;
            await WriteHeadersAsync(stream, 200, "OK",
            [
                ("Content-Type", "application/octet-stream"),
                ("Connection", "close")
            ], contentLength: null).ConfigureAwait(false);
            await stream.WriteAsync(SmallData).ConfigureAwait(false);
            await stream.FlushAsync().ConfigureAwait(false);
            return;
        }

        if (path == "/special")
        {
            await ServeSliceAsync(stream, isHead, SmallData, 0, SmallData.Length - 1, asyncHeaders: false, contentType: "video/mp4",
                disposition: "attachment; filename=\"fallback.bin\"; filename*=UTF-8''caf%C3%A9%20video.mp4", etag: null, delayMs: 0).ConfigureAwait(false);
            return;
        }

        if (path == "/empty.bin")
        {
            await WriteHeadersAsync(stream, 200, "OK",
            [
                ("Content-Type", "application/octet-stream"),
                ("Content-Length", "0"),
                ("Content-Disposition", "attachment; filename=\"empty.bin\"")
            ], 0).ConfigureAwait(false);
            return;
        }

        await WriteHeadersAsync(stream, 404, "Not Found", [("Content-Type", "text/plain"), ("Content-Length", "9")], 9).ConfigureAwait(false);
        if (!isHead) await stream.WriteAsync("not found"u8.ToArray()).ConfigureAwait(false);
    }

    private static async Task ServeSliceAsync(NetworkStream stream, bool isHead, byte[] data, int start, int end, bool asyncHeaders, string contentType, string? disposition, string? etag, int delayMs, int chunkDelayMs = 0)
    {
        if (delayMs > 0) await Task.Delay(delayMs).ConfigureAwait(false);
        int length = end - start + 1;
        bool partial = start > 0 || end < data.Length - 1;
        int status = partial ? 206 : 200;
        var headers = new List<(string, string)>
        {
            ("Content-Type", contentType),
            ("Content-Length", length.ToString())
        };
        if (asyncHeaders) headers.Add(("Accept-Ranges", "bytes"));
        if (partial) headers.Add(("Content-Range", $"bytes {start}-{end}/{data.Length}"));
        if (disposition != null) headers.Add(("Content-Disposition", disposition));
        if (etag != null) headers.Add(("ETag", etag));
        headers.Add(("Last-Modified", "Wed, 23 Dec 2026 10:00:00 GMT"));

        await WriteHeadersAsync(stream, status, partial ? "Partial Content" : "OK", headers, length).ConfigureAwait(false);
        if (isHead) return;

        const int chunk = 48 * 1024;
        int offset = start;
        while (offset <= end)
        {
            if (chunkDelayMs > 0) await Task.Delay(chunkDelayMs).ConfigureAwait(false);
            int count = Math.Min(chunk, end - offset + 1);
            await stream.WriteAsync(data.AsMemory(offset, count)).ConfigureAwait(false);
            offset += count;
        }
        await stream.FlushAsync().ConfigureAwait(false);
    }

    private static async Task WriteHeadersAsync(NetworkStream stream, int status, string reason, IEnumerable<(string Name, string Value)> headers, long? contentLength)
    {
        var sb = new StringBuilder();
        sb.Append("HTTP/1.1 ").Append(status).Append(' ').Append(reason).Append("\r\n");
        foreach (var (name, value) in headers) sb.Append(name).Append(": ").Append(value).Append("\r\n");
        if (contentLength.HasValue && !headers.Any(h => h.Name.Equals("Content-Length", StringComparison.OrdinalIgnoreCase)))
            sb.Append("Content-Length: ").Append(contentLength.Value).Append("\r\n");
        sb.Append("Connection: close\r\n\r\n");
        await stream.WriteAsync(Encoding.ASCII.GetBytes(sb.ToString())).ConfigureAwait(false);
        await stream.FlushAsync().ConfigureAwait(false);
    }

    private static (int Start, int End) ParseRange(string header, int total)
    {
        string value = header.Replace("bytes=", "", StringComparison.OrdinalIgnoreCase).Trim();
        string[] parts = value.Split('-');
        int start = int.Parse(parts[0]);
        int end = parts.Length > 1 && parts[1].Length > 0 ? int.Parse(parts[1]) : total - 1;
        return (Math.Clamp(start, 0, Math.Max(0, total - 1)), Math.Clamp(end, 0, Math.Max(0, total - 1)));
    }

    public async ValueTask DisposeAsync()
    {
        _cts.Cancel();
        _listener.Stop();
        try
        {
            await _acceptLoop.ConfigureAwait(false);
        }
        catch
        {
        }
        _cts.Dispose();
    }
}
