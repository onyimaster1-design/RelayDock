using System.Globalization;

namespace RelayDock.Core.Util;

/// <summary>Human-friendly formatting helpers shared by the UI and logs.</summary>
public static class Format
{
    private static readonly string[] ByteUnits = ["B", "KB", "MB", "GB", "TB"];

    public static string Bytes(long bytes)
    {
        if (bytes < 0) bytes = 0;
        if (bytes < 1024) return $"{bytes} B";

        double value = bytes;
        int unit = 0;
        while (value >= 1024 && unit < ByteUnits.Length - 1)
        {
            value /= 1024;
            unit++;
        }

        string format = value >= 100 ? "0" : value >= 10 ? "0.0" : "0.00";
        return $"{value.ToString(format, CultureInfo.InvariantCulture)} {ByteUnits[unit]}";
    }

    public static string Speed(double bytesPerSecond)
    {
        if (double.IsNaN(bytesPerSecond) || double.IsInfinity(bytesPerSecond) || bytesPerSecond <= 0)
            return "0 B/s";
        return $"{Bytes((long)bytesPerSecond)}/s";
    }

    public static string Duration(double seconds)
    {
        if (double.IsNaN(seconds) || seconds < 0) return "0s";
        if (seconds < 1) return $"{seconds.ToString("0.0", CultureInfo.InvariantCulture)}s";
        if (seconds < 60) return $"{seconds.ToString("0.#", CultureInfo.InvariantCulture)}s";

        var span = TimeSpan.FromSeconds(seconds);
        if (span.TotalHours >= 1)
            return $"{(int)span.TotalHours}h {span.Minutes:00}m";
        return $"{span.Minutes}m {span.Seconds:00}s";
    }

    public static string Eta(TimeSpan? eta)
    {
        if (eta is null) return "--";
        var span = eta.Value;
        if (span.TotalSeconds < 0) span = TimeSpan.Zero;
        if (span.TotalSeconds < 60) return $"{Math.Ceiling(span.TotalSeconds):0}s";
        if (span.TotalHours >= 1) return $"{(int)span.TotalHours}h {span.Minutes:00}m";
        return $"{span.Minutes}m {span.Seconds:00}s";
    }

    public static string Host(string url)
    {
        return Uri.TryCreate(url, UriKind.Absolute, out var uri)
            ? uri.Host.StartsWith("www.", StringComparison.OrdinalIgnoreCase) ? uri.Host[4..] : uri.Host
            : "direct link";
    }

    public static string RelativeTime(DateTimeOffset timestamp)
    {
        var local = timestamp.ToLocalTime();
        var now = DateTimeOffset.Now;
        var sameDay = local.Date == now.Date;
        if (sameDay) return $"Today, {local:HH:mm}";
        if (local.Date == now.Date.AddDays(-1)) return $"Yesterday, {local:HH:mm}";
        return local.Year == now.Year ? local.ToString("MMM d, HH:mm", CultureInfo.InvariantCulture) : local.ToString("MMM d, yyyy", CultureInfo.InvariantCulture);
    }
}
