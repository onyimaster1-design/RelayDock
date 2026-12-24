using System.Text;

namespace RelayDock.Core.Util;

/// <summary>Small thread-safe file logger. Logging failures are swallowed on purpose.</summary>
public static class AppLog
{
    private static readonly object Gate = new();

    public static void Info(string message) => Write("INFO", message, null);

    public static void Warn(string message, Exception? ex = null) => Write("WARN", message, ex);

    public static void Error(string message, Exception? ex = null) => Write("ERROR", message, ex);

    private static void Write(string level, string message, Exception? ex)
    {
        try
        {
            Directory.CreateDirectory(AppPaths.LogDir);
            string path = AppPaths.LogFile;
            lock (Gate)
            {
                RotateIfNeeded(path);
                var sb = new StringBuilder();
                sb.Append(DateTimeOffset.Now.ToString("yyyy-MM-dd HH:mm:ss.fff zzz")).Append(" [").Append(level).Append("] ").Append(message);
                if (ex != null) sb.AppendLine().Append(ex);
                sb.AppendLine();
                File.AppendAllText(path, sb.ToString(), Encoding.UTF8);
            }
        }
        catch
        {
            // Intentionally ignored.
        }
    }

    private static void RotateIfNeeded(string path)
    {
        var info = new FileInfo(path);
        if (!info.Exists || info.Length < 2 * 1024 * 1024) return;
        string old = path + ".old";
        try
        {
            if (File.Exists(old)) File.Delete(old);
            File.Move(path, old);
        }
        catch
        {
            // Keep appending to the current file if it cannot be rotated.
        }
    }
}
