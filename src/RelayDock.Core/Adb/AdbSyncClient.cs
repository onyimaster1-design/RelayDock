using System.Buffers;
using System.Buffers.Binary;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace RelayDock.Core.Adb;

/// <summary>
/// Sends a file to the device using the ADB sync "SEND" protocol, which is the same
/// stream protocol that <c>adb push</c> uses. Talking it directly gives byte-accurate
/// push progress (adb.exe hides its progress bar when output is redirected).
/// </summary>
public sealed class AdbSyncClient
{
    private const int ChunkSize = 64 * 1024;
    private static readonly TimeSpan HandshakeTimeout = TimeSpan.FromSeconds(12);

    public async Task PushAsync(int port, string serial, string localPath, string remotePath, IProgress<PushProgress>? progress, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(serial)) throw new AdbException("No Android device is selected.");
        FileInfo info = new(localPath);
        if (!info.Exists) throw new AdbException("The staged file is missing. Please try the transfer again.");
        long total = info.Length;

        byte[] spec = Encoding.UTF8.GetBytes(remotePath + ",0644");
        if (spec.Length > 1024) throw new AdbException("The destination path is too long for ADB.");

        using var client = new TcpClient();
        using (var connectCts = CancellationTokenSource.CreateLinkedTokenSource(ct))
        {
            connectCts.CancelAfter(TimeSpan.FromSeconds(8));
            try
            {
                await client.ConnectAsync(IPAddress.Loopback, port, connectCts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex) when (ex is OperationCanceledException or SocketException)
            {
                throw new AdbException("Couldn't reach the ADB server. Reconnect the device and try again.", ex);
            }
        }

        client.NoDelay = true;
        using NetworkStream stream = client.GetStream();

        using (var handshakeCts = CancellationTokenSource.CreateLinkedTokenSource(ct))
        {
            handshakeCts.CancelAfter(HandshakeTimeout);
            try
            {
                await SendHostRequestAsync(stream, "host:transport:" + serial, handshakeCts.Token).ConfigureAwait(false);
                await SendHostRequestAsync(stream, "sync:", handshakeCts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (OperationCanceledException ex)
            {
                throw new AdbException("ADB didn't respond. Unplug and reconnect the device, then try again.", ex);
            }
            catch (IOException ex)
            {
                throw new AdbException("The connection to the Android device was interrupted.", ex);
            }
        }

        byte[] fileBuffer = ArrayPool<byte>.Shared.Rent(ChunkSize);
        byte[] packet = ArrayPool<byte>.Shared.Rent(ChunkSize + 8);
        try
        {
            WritePacketHeader(packet, "SEND"u8, spec.Length);
            spec.CopyTo(packet, 8);
            await stream.WriteAsync(packet.AsMemory(0, 8 + spec.Length), ct).ConfigureAwait(false);

            var clock = Stopwatch.StartNew();
            long sent = 0;
            long lastBytes = 0;
            TimeSpan lastTime = TimeSpan.Zero;
            double speed = 0;

            void Report(bool force)
            {
                if (progress is null) return;
                TimeSpan now = clock.Elapsed;
                if (!force && (now - lastTime).TotalMilliseconds < 100) return;
                double seconds = (now - lastTime).TotalSeconds;
                if (seconds > 0.001)
                {
                    double instant = Math.Max(0, sent - lastBytes) / seconds;
                    speed = speed <= 0 ? instant : (speed * 0.65) + (instant * 0.35);
                    lastBytes = sent;
                    lastTime = now;
                }
                progress.Report(new PushProgress(sent, total, speed, now));
            }

            await using (var file = new FileStream(localPath, FileMode.Open, FileAccess.Read, FileShare.Read, 1024 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan))
            {
                while (true)
                {
                    ct.ThrowIfCancellationRequested();
                    int read = await file.ReadAsync(fileBuffer.AsMemory(0, ChunkSize), ct).ConfigureAwait(false);
                    if (read == 0) break;
                    WritePacketHeader(packet, "DATA"u8, read);
                    fileBuffer.AsSpan(0, read).CopyTo(packet.AsSpan(8));
                    await stream.WriteAsync(packet.AsMemory(0, 8 + read), ct).ConfigureAwait(false);
                    sent += read;
                    Report(force: false);
                }
            }

            WritePacketHeader(packet, "DONE"u8, (int)(DateTimeOffset.UtcNow.ToUnixTimeSeconds() & 0xFFFFFFFF));
            await stream.WriteAsync(packet.AsMemory(0, 8), ct).ConfigureAwait(false);

            byte[] response = new byte[8];
            await ReadExactlyAsync(stream, response, ct).ConfigureAwait(false);
            string id = Encoding.ASCII.GetString(response, 0, 4);
            if (id == "FAIL")
            {
                int length = checked((int)BinaryPrimitives.ReadUInt32LittleEndian(response.AsSpan(4)));
                string reason = await ReadReasonAsync(stream, length, ct).ConfigureAwait(false);
                throw new AdbException($"The device couldn't save the file: {reason}");
            }
            if (id != "OKAY")
                throw new AdbException("ADB push returned an unexpected response.");

            clock.Stop();
            Report(force: true);
            if (progress is not null)
            {
                double average = sent / Math.Max(clock.Elapsed.TotalSeconds, 0.001);
                progress.Report(new PushProgress(sent, total, average, clock.Elapsed));
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (AdbException)
        {
            throw;
        }
        catch (Exception ex) when (ex is IOException or SocketException or EndOfStreamException)
        {
            throw new AdbException("The connection to the Android device was interrupted during the push.", ex);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(fileBuffer);
            ArrayPool<byte>.Shared.Return(packet);
        }
    }

    private static void WritePacketHeader(byte[] destination, ReadOnlySpan<byte> id, int length)
    {
        id.CopyTo(destination);
        BinaryPrimitives.WriteUInt32LittleEndian(destination.AsSpan(4), unchecked((uint)length));
    }

    private static async Task SendHostRequestAsync(NetworkStream stream, string payload, CancellationToken ct)
    {
        byte[] body = Encoding.UTF8.GetBytes(payload);
        if (body.Length > 0xFFFF) throw new AdbException("The ADB request is too long.");
        byte[] frame = new byte[4 + body.Length];
        Encoding.ASCII.GetBytes(body.Length.ToString("x4")).CopyTo(frame, 0);
        body.CopyTo(frame, 4);
        await stream.WriteAsync(frame, ct).ConfigureAwait(false);

        byte[] status = new byte[4];
        await ReadExactlyAsync(stream, status, ct).ConfigureAwait(false);
        string code = Encoding.ASCII.GetString(status);
        if (code == "OKAY") return;

        int length = 0;
        if (code == "FAIL")
        {
            byte[] lengthBytes = new byte[4];
            await ReadExactlyAsync(stream, lengthBytes, ct).ConfigureAwait(false);
            length = checked((int)BinaryPrimitives.ReadUInt32LittleEndian(lengthBytes));
        }
        string message = code == "FAIL" ? await ReadReasonAsync(stream, length, ct).ConfigureAwait(false) : "unexpected response";

        if (payload.StartsWith("host:transport:", StringComparison.Ordinal))
            throw new AdbException("The Android device is no longer connected. Reconnect it and try again.");
        throw new AdbException($"ADB couldn't start the file transfer: {message}");
    }

    private static async Task<string> ReadReasonAsync(NetworkStream stream, int length, CancellationToken ct)
    {
        if (length <= 0 || length > 1024 * 1024) return "unknown error";
        byte[] reason = new byte[length];
        await ReadExactlyAsync(stream, reason, ct).ConfigureAwait(false);
        return Encoding.UTF8.GetString(reason).Trim();
    }

    private static async Task ReadExactlyAsync(NetworkStream stream, Memory<byte> buffer, CancellationToken ct)
    {
        int offset = 0;
        while (offset < buffer.Length)
        {
            int read = await stream.ReadAsync(buffer[offset..], ct).ConfigureAwait(false);
            if (read == 0) throw new EndOfStreamException("ADB closed the connection.");
            offset += read;
        }
    }
}
