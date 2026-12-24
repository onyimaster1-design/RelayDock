using System.IO;
using System.Windows.Media;
using RelayDock.Core.Adb;
using RelayDock.Core.Download;
using RelayDock.Core.Util;

namespace RelayDock.ViewModels;

public enum JobState
{
    Queued,
    Resolving,
    Downloading,
    Pushing,
    Completed,
    Failed,
    Canceled
}

/// <summary>Observable state for one link-to-device transfer.</summary>
public sealed class JobItem : ObservableObject
{
    private readonly string _initialFileName;
    private string _fileName;
    private JobState _state = JobState.Queued;
    private long? _totalBytes;
    private long _bytesDownloaded;
    private long _bytesPushed;
    private double _downloadSpeed;
    private double _pushSpeed;
    private TimeSpan? _eta;
    private int _connectionsUsed;
    private bool _segmented;
    private bool _pushStarted;
    private string? _errorMessage;
    private string? _remotePath;
    private DateTimeOffset? _startedAt;
    private DateTimeOffset? _completedAt;
    private TimeSpan _duration;
    private double _peakSpeed;
    private double _finalAverageSpeed;

    public JobItem(string url, string targetSerial, string targetDeviceName, string targetFolder)
    {
        Id = Guid.NewGuid();
        Url = url;
        Host = Format.Host(url);
        TargetSerial = targetSerial;
        TargetDeviceName = targetDeviceName;
        TargetFolder = targetFolder;
        CreatedAt = DateTimeOffset.Now;
        _initialFileName = InitialNameFromUrl(url);
        _fileName = _initialFileName;
    }

    public Guid Id { get; }
    public string Url { get; }
    public string Host { get; }
    public string TargetSerial { get; }
    public string TargetDeviceName { get; }
    public string TargetFolder { get; }
    public DateTimeOffset CreatedAt { get; }

    public JobState State => _state;
    public string FileName => _fileName;
    public long? TotalBytes => _totalBytes;
    public long BytesDownloaded => _bytesDownloaded;
    public long BytesPushed => _bytesPushed;
    public double DownloadSpeed => _downloadSpeed;
    public double PushSpeed => _pushSpeed;
    public TimeSpan? Eta => _eta;
    public int ConnectionsUsed => Math.Max(1, _connectionsUsed);
    public bool Segmented => _segmented;
    public bool PushStarted => _pushStarted;
    public string? ErrorMessage => _errorMessage;
    public string? RemotePath => _remotePath;
    public DateTimeOffset? StartedAt => _startedAt;
    public DateTimeOffset? CompletedAt => _completedAt;
    public TimeSpan Duration => _duration;
    public double PeakSpeed => _peakSpeed;
    public double FinalAverageSpeed => _finalAverageSpeed;

    public bool IsActive => _state is JobState.Resolving or JobState.Downloading or JobState.Pushing;
    public bool IsTerminal => _state is JobState.Completed or JobState.Failed or JobState.Canceled;
    public bool CanCancel => !IsTerminal;
    public bool CanRetry => _state is JobState.Failed or JobState.Canceled;
    public bool CanRemove => IsTerminal;

    public double ProgressValue
    {
        get
        {
            double value;
            switch (_state)
            {
                case JobState.Completed:
                    value = 100;
                    break;
                case JobState.Downloading:
                case JobState.Resolving:
                    value = _totalBytes is > 0 ? _bytesDownloaded * 100.0 / _totalBytes.Value : 0;
                    break;
                case JobState.Pushing:
                    value = _totalBytes is > 0 ? _bytesPushed * 100.0 / _totalBytes.Value : 0;
                    break;
                case JobState.Failed:
                case JobState.Canceled:
                    long done = _pushStarted ? _bytesPushed : _bytesDownloaded;
                    value = _totalBytes is > 0 ? done * 100.0 / _totalBytes.Value : 0;
                    break;
                default:
                    value = 0;
                    break;
            }
            return Math.Clamp(value, 0, 100);
        }
    }

    public string PercentText => _state == JobState.Completed ? "100%" : $"{Math.Floor(ProgressValue):0}%";

    public string StateLabel => _state switch
    {
        JobState.Queued => "Queued",
        JobState.Resolving => "Checking link",
        JobState.Downloading => "Downloading",
        JobState.Pushing => "Pushing to Android",
        JobState.Completed => "Delivered",
        JobState.Failed => "Failed",
        _ => "Canceled"
    };

    public string BytesLine
    {
        get
        {
            switch (_state)
            {
                case JobState.Queued:
                    return $"Waiting for the current transfer  ·  {TargetFolder}";
                case JobState.Resolving:
                    return $"Reading headers from {Host}";
                case JobState.Downloading:
                    string size = _totalBytes is > 0
                        ? $"{Format.Bytes(_bytesDownloaded)} of {Format.Bytes(_totalBytes.Value)}"
                        : $"{Format.Bytes(_bytesDownloaded)} received";
                    string mode = _segmented
                        ? $"{ConnectionsUsed} parallel connections"
                        : "single connection";
                    return $"{size}  ·  {mode}";
                case JobState.Pushing:
                    return _totalBytes is > 0
                        ? $"{Format.Bytes(_bytesPushed)} of {Format.Bytes(_totalBytes.Value)}  ·  ADB push"
                        : $"{Format.Bytes(_bytesPushed)} pushed  ·  ADB push";
                case JobState.Completed:
                    string avg = _duration.TotalSeconds > 0.01 && _totalBytes is > 0
                        ? $"  ·  avg {Format.Speed(_totalBytes.Value / _duration.TotalSeconds)}"
                        : "";
                    return $"{Format.Bytes(_totalBytes ?? _bytesPushed)}  ·  {Format.Duration(_duration.TotalSeconds)}{avg}";
                case JobState.Failed:
                    return string.IsNullOrWhiteSpace(_errorMessage) ? "The transfer failed." : _errorMessage!;
                default:
                    return "Transfer stopped. Retry whenever you're ready.";
            }
        }
    }

    public Brush BytesLineBrush => _state == JobState.Failed ? UiBrushes.DangerFg : UiBrushes.TextSecondary;

    public string SpeedText
    {
        get
        {
            switch (_state)
            {
                case JobState.Resolving:
                    return "Checking server";
                case JobState.Downloading:
                    if (_downloadSpeed <= 0) return "Starting download";
                    return _eta is not null
                        ? $"{Format.Speed(_downloadSpeed)}  ·  ETA {Format.Eta(_eta)}"
                        : Format.Speed(_downloadSpeed);
                case JobState.Pushing:
                    return _pushSpeed > 0 ? $"{Format.Speed(_pushSpeed)}  ·  ADB push" : "Starting ADB push";
                default:
                    return "";
            }
        }
    }

    public string TargetLine => $"{TargetDeviceName}  ·  {TargetFolder}";

    // ---------------------------------------------------------------- stage pill visuals
    public bool DownloadDone => _state is JobState.Pushing or JobState.Completed || (_state == JobState.Failed && _pushStarted);
    public bool DownloadActive => _state is JobState.Resolving or JobState.Downloading;
    public bool DownloadFailed => _state == JobState.Failed && !_pushStarted;
    public bool PushDone => _state == JobState.Completed;
    public bool PushActive => _state == JobState.Pushing;
    public bool PushFailed => _state == JobState.Failed && _pushStarted;

    public Brush DownloadPillBackground => DownloadDone ? UiBrushes.DoneBg : DownloadFailed ? UiBrushes.DangerBg : DownloadActive ? UiBrushes.MintBg : UiBrushes.PendingBg;
    public Brush DownloadPillBorder => DownloadDone ? UiBrushes.DoneBorder : DownloadFailed ? UiBrushes.DangerBorder : DownloadActive ? UiBrushes.MintBorder : UiBrushes.PendingBorder;
    public Brush DownloadPillForeground => DownloadDone ? UiBrushes.DoneFg : DownloadFailed ? UiBrushes.DangerFg : DownloadActive ? UiBrushes.MintFg : UiBrushes.PendingFg;
    public string DownloadGlyph => DownloadDone ? "\uE73E" : DownloadFailed ? "\uE783" : "\uE896";

    public Brush PushPillBackground
    {
        get
        {
            if (PushDone) return UiBrushes.DoneBg;
            if (PushFailed) return UiBrushes.DangerBg;
            if (PushActive) return UiBrushes.BlueBg;
            if (_state == JobState.Canceled && DownloadDone) return UiBrushes.CanceledBg;
            return UiBrushes.PendingBg;
        }
    }

    public Brush PushPillBorder
    {
        get
        {
            if (PushDone) return UiBrushes.DoneBorder;
            if (PushFailed) return UiBrushes.DangerBorder;
            if (PushActive) return UiBrushes.BlueBorder;
            if (_state == JobState.Canceled && DownloadDone) return UiBrushes.CanceledBorder;
            return UiBrushes.PendingBorder;
        }
    }

    public Brush PushPillForeground
    {
        get
        {
            if (PushDone) return UiBrushes.DoneFg;
            if (PushFailed) return UiBrushes.DangerFg;
            if (PushActive) return UiBrushes.BlueFg;
            if (_state == JobState.Canceled && DownloadDone) return UiBrushes.CanceledFg;
            return UiBrushes.PendingFg;
        }
    }

    public string PushGlyph => PushDone ? "\uE73E" : PushFailed ? "\uE783" : "\uE72A";

    public Brush StatusBadgeBackground => _state switch
    {
        JobState.Queued => UiBrushes.QueuedBg,
        JobState.Resolving or JobState.Downloading => UiBrushes.MintBg,
        JobState.Pushing => UiBrushes.BlueBg,
        JobState.Completed => UiBrushes.DoneBg,
        JobState.Failed => UiBrushes.DangerBg,
        _ => UiBrushes.CanceledBg
    };

    public Brush StatusBadgeForeground => _state switch
    {
        JobState.Queued => UiBrushes.QueuedFg,
        JobState.Resolving or JobState.Downloading => UiBrushes.MintFg,
        JobState.Pushing => UiBrushes.BlueFg,
        JobState.Completed => UiBrushes.DoneFg,
        JobState.Failed => UiBrushes.DangerFg,
        _ => UiBrushes.CanceledFg
    };

    public Brush ProgressBrush => _state switch
    {
        JobState.Resolving or JobState.Downloading => UiBrushes.Accent,
        JobState.Pushing => UiBrushes.Blue,
        JobState.Completed => UiBrushes.Accent,
        JobState.Failed => UiBrushes.Danger,
        JobState.Canceled => UiBrushes.SoftGray,
        _ => UiBrushes.PendingBorder
    };

    // ---------------------------------------------------------------- file tile visuals
    public string FileGlyph => Category() switch
    {
        "video" => "\uE714",
        "audio" => "\uE8D6",
        "image" => "\uE8B9",
        "archive" => "\uE7B8",
        "document" => "\uE8A5",
        _ => "\uE896"
    };

    public Brush FileGlyphBrush => Category() switch
    {
        "video" => UiBrushes.Blue,
        "audio" => UiBrushes.Purple,
        "image" => UiBrushes.Amber,
        "archive" => UiBrushes.Amber,
        "document" => UiBrushes.Accent,
        _ => UiBrushes.Accent
    };

    public Brush FileTileBrush => Category() switch
    {
        "video" => UiBrushes.TileBlueBg,
        "audio" => UiBrushes.TilePurpleBg,
        "image" => UiBrushes.TileAmberBg,
        "archive" => UiBrushes.TileAmberBg,
        "document" => UiBrushes.TileMintBg,
        _ => UiBrushes.TileMintBg
    };

    private string Category()
    {
        string ext = Path.GetExtension(_fileName).ToLowerInvariant();
        return ext switch
        {
            ".mp4" or ".mkv" or ".mov" or ".webm" or ".avi" or ".m4v" or ".ts" => "video",
            ".mp3" or ".flac" or ".wav" or ".m4a" or ".ogg" or ".opus" or ".aac" => "audio",
            ".jpg" or ".jpeg" or ".png" or ".gif" or ".webp" or ".bmp" or ".heic" or ".svg" or ".avif" => "image",
            ".zip" or ".rar" or ".7z" or ".tar" or ".gz" or ".xz" or ".apk" or ".exe" or ".msi" or ".iso" or ".img" => "archive",
            ".pdf" or ".doc" or ".docx" or ".txt" or ".epub" or ".xls" or ".xlsx" or ".csv" or ".ppt" or ".pptx" or ".md" or ".json" => "document",
            _ => "other"
        };
    }

    // ---------------------------------------------------------------- transitions (called on the UI thread)
    public void ResetForRetry()
    {
        _fileName = _initialFileName;
        _totalBytes = null;
        _bytesDownloaded = 0;
        _bytesPushed = 0;
        _downloadSpeed = 0;
        _pushSpeed = 0;
        _eta = null;
        _connectionsUsed = 0;
        _segmented = false;
        _pushStarted = false;
        _errorMessage = null;
        _remotePath = null;
        _completedAt = null;
        _duration = TimeSpan.Zero;
        _peakSpeed = 0;
        _finalAverageSpeed = 0;
        _startedAt = null;
        _state = JobState.Queued;
        RaiseAll();
    }

    public void BeginAttempt()
    {
        _fileName = _initialFileName;
        _totalBytes = null;
        _bytesDownloaded = 0;
        _bytesPushed = 0;
        _downloadSpeed = 0;
        _pushSpeed = 0;
        _eta = null;
        _connectionsUsed = 0;
        _segmented = false;
        _pushStarted = false;
        _errorMessage = null;
        _remotePath = null;
        _completedAt = null;
        _duration = TimeSpan.Zero;
        _peakSpeed = 0;
        _finalAverageSpeed = 0;
        _startedAt = DateTimeOffset.Now;
        _state = JobState.Resolving;
        RaiseAll();
    }

    public void ApplyPlan(DownloadPlan plan)
    {
        _fileName = plan.FileName;
        _totalBytes = plan.TotalBytes;
        _connectionsUsed = plan.Connections;
        _segmented = plan.IsSegmented;
        _state = JobState.Downloading;
        RaiseAll();
    }

    public void UpdateDownload(DownloadProgress progress)
    {
        _bytesDownloaded = progress.BytesReceived;
        _totalBytes = progress.TotalBytes ?? _totalBytes;
        _downloadSpeed = progress.BytesPerSecond;
        _eta = progress.Eta;
        _segmented = progress.IsSegmented;
        if (progress.BytesPerSecond > _peakSpeed) _peakSpeed = progress.BytesPerSecond;
        if (_segmented) _connectionsUsed = Math.Max(_connectionsUsed, 1);
        RaiseAll();
    }

    public void CompleteDownload(DownloadResult result)
    {
        _bytesDownloaded = result.TotalBytes;
        _totalBytes = result.TotalBytes;
        _connectionsUsed = result.ConnectionsUsed;
        _segmented = result.Segmented;
        _downloadSpeed = result.AverageBytesPerSecond;
        _eta = TimeSpan.Zero;
        if (result.AverageBytesPerSecond > _peakSpeed) _peakSpeed = result.AverageBytesPerSecond;
        RaiseAll();
    }

    public void BeginPush()
    {
        _state = JobState.Pushing;
        _pushStarted = true;
        _bytesPushed = 0;
        _pushSpeed = 0;
        RaiseAll();
    }

    public void UpdatePush(PushProgress progress)
    {
        _bytesPushed = progress.BytesSent;
        if (_totalBytes is null or <= 0) _totalBytes = progress.TotalBytes;
        _pushSpeed = progress.BytesPerSecond;
        if (progress.BytesPerSecond > _peakSpeed) _peakSpeed = progress.BytesPerSecond;
        RaiseAll();
    }

    public void CompletePush(PushResult result)
    {
        _bytesPushed = result.Bytes;
        _totalBytes ??= result.Bytes;
        _fileName = result.FileName;
        _remotePath = result.RemotePath;
        _pushSpeed = result.AverageBytesPerSecond;
        _state = JobState.Completed;
        _completedAt = DateTimeOffset.Now;
        _duration = _completedAt.Value - (_startedAt ?? _completedAt.Value);
        _finalAverageSpeed = _duration.TotalSeconds > 0.001 ? (_totalBytes ?? result.Bytes) / _duration.TotalSeconds : 0;
        if (result.AverageBytesPerSecond > _peakSpeed) _peakSpeed = result.AverageBytesPerSecond;
        RaiseAll();
    }

    public void MarkFailed(string message)
    {
        _errorMessage = message;
        _state = JobState.Failed;
        _completedAt = DateTimeOffset.Now;
        _duration = _completedAt.Value - (_startedAt ?? _completedAt.Value);
        RaiseAll();
    }

    public void MarkCanceled()
    {
        _state = JobState.Canceled;
        _completedAt = DateTimeOffset.Now;
        _duration = _completedAt.Value - (_startedAt ?? _completedAt.Value);
        RaiseAll();
    }

    private static string InitialNameFromUrl(string url)
    {
        try
        {
            var uri = new Uri(url);
            return FilenameResolver.Resolve(uri, null, null, null);
        }
        catch
        {
            return "download";
        }
    }
}
