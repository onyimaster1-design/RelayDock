namespace RelayDock.Core.Adb;

public sealed record AdbDevice(
    string Serial,
    string State,
    string? Model,
    string? Product,
    string? FriendlyName,
    int TransportId)
{
    public bool IsReady => string.Equals(State, "device", StringComparison.OrdinalIgnoreCase);

    public string StateLabel => State.ToLowerInvariant() switch
    {
        "device" => "Connected",
        "unauthorized" => "Waiting for USB debugging approval",
        "offline" => "Offline",
        "no permissions" => "No USB access",
        "recovery" => "Recovery mode",
        "sideload" => "Sideload mode",
        "bootloader" => "Bootloader",
        _ => State
    };

    public string ModelText
    {
        get
        {
            if (IsReady && !string.IsNullOrWhiteSpace(FriendlyName)) return FriendlyName!.Trim();
            if (!string.IsNullOrWhiteSpace(Model)) return Model!.Replace('_', ' ').Trim();
            return IsReady ? "Android device" : StateLabel;
        }
    }

    public string DisplayName => IsReady ? ModelText : StateLabel;

    public string Detail => IsReady
        ? $"{(string.IsNullOrWhiteSpace(Model) ? "Android device" : Model!.Replace('_', ' '))}  ·  {Serial}"
        : $"{Serial}  ·  {StateLabel}";

    public string SelectorLabel => IsReady ? $"{DisplayName}  ·  {Serial}" : $"{DisplayName}  ·  {Serial}";

    public override string ToString() => IsReady ? $"{DisplayName} ({Serial})" : $"{DisplayName} ({Serial})";
}

public sealed record StorageInfo(long TotalBytes, long UsedBytes, long AvailableBytes, double UsePercent);

public sealed record AdbVersionInfo(string Version, string Path);

public sealed record PushProgress(long BytesSent, long TotalBytes, double BytesPerSecond, TimeSpan Elapsed);

public sealed record PushResult(string RemotePath, string FileName, long Bytes, TimeSpan Elapsed, double AverageBytesPerSecond);

/// <summary>Error raised for ADB failures that already carry a user-friendly explanation.</summary>
public sealed class AdbException : Exception
{
    public AdbException(string message) : base(message) { }
    public AdbException(string message, Exception inner) : base(message, inner) { }
}
