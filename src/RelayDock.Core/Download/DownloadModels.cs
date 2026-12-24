namespace RelayDock.Core.Download;

/// <summary>The result of inspecting a link before any payload is downloaded.</summary>
public sealed record DownloadPlan(
    string OriginalUrl,
    Uri FinalUri,
    string FileName,
    long? TotalBytes,
    bool SupportsRanges,
    int Connections,
    string? ContentType,
    string? ETag,
    DateTimeOffset? LastModified)
{
    public bool IsSegmented => SupportsRanges && Connections > 1;
}

public sealed record DownloadProgress(
    long BytesReceived,
    long? TotalBytes,
    double BytesPerSecond,
    TimeSpan? Eta,
    int ActiveConnections,
    bool IsSegmented);

public sealed record DownloadResult(
    string FilePath,
    string FileName,
    long TotalBytes,
    TimeSpan Elapsed,
    double AverageBytesPerSecond,
    bool Segmented,
    int ConnectionsUsed);
