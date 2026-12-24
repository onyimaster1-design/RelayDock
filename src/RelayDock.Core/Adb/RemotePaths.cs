namespace RelayDock.Core.Adb;

/// <summary>Helpers for Android destination paths and ADB shell quoting.</summary>
public static class RemotePaths
{
    public const string DefaultFolder = "/sdcard/Download";

    /// <summary>Normalizes a device folder and rejects traversal or control characters.</summary>
    public static string NormalizeDirectory(string? folder)
    {
        string input = string.IsNullOrWhiteSpace(folder) ? DefaultFolder : folder.Trim();
        input = input.Replace('\\', '/');
        foreach (char c in input)
        {
            if (c < 32 || c == 127) throw new AdbException("The device folder contains characters that aren't allowed.");
        }

        var segments = new List<string>();
        foreach (string raw in input.Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            string segment = raw.Trim();
            if (segment == ".") continue;
            if (segment == "..") throw new AdbException("The device folder can't contain '..'.");
            segments.Add(segment);
        }

        string result = "/" + string.Join("/", segments);
        if (result.Length > 900) throw new AdbException("The device folder path is too long.");
        return result;
    }

    public static string Combine(string folder, string fileName)
    {
        string normalized = NormalizeDirectory(folder);
        return normalized == "/" ? "/" + fileName : normalized + "/" + fileName;
    }

    /// <summary>Quotes a value for the POSIX shell that adbd runs commands in.</summary>
    public static string ShellQuote(string value) => "'" + value.Replace("'", "'\\''") + "'";

    public static string ToFileUri(string remotePath)
    {
        string normalized = "/" + string.Join("/", remotePath.Replace('\\', '/').Split('/', StringSplitOptions.RemoveEmptyEntries));
        return "file://" + string.Join("/", normalized.Split('/').Select(Uri.EscapeDataString));
    }
}
