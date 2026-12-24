using System.Globalization;
using System.Text;

namespace RelayDock.Core.Download;

/// <summary>Extracts and sanitizes file names from Content-Disposition, URLs and MIME types.</summary>
public static class FilenameResolver
{
    private const int MaxLength = 160;

    private static readonly HashSet<string> ReservedNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9"
    };

    private static readonly Dictionary<string, string> ExtensionByMime = new(StringComparer.OrdinalIgnoreCase)
    {
        ["video/mp4"] = ".mp4",
        ["video/webm"] = ".webm",
        ["video/x-matroska"] = ".mkv",
        ["video/quicktime"] = ".mov",
        ["audio/mpeg"] = ".mp3",
        ["audio/mp4"] = ".m4a",
        ["audio/ogg"] = ".ogg",
        ["audio/flac"] = ".flac",
        ["audio/wav"] = ".wav",
        ["image/jpeg"] = ".jpg",
        ["image/png"] = ".png",
        ["image/webp"] = ".webp",
        ["image/gif"] = ".gif",
        ["application/pdf"] = ".pdf",
        ["application/zip"] = ".zip",
        ["application/x-7z-compressed"] = ".7z",
        ["application/x-rar-compressed"] = ".rar",
        ["application/vnd.rar"] = ".rar",
        ["application/x-tar"] = ".tar",
        ["application/gzip"] = ".gz",
        ["application/x-msdownload"] = ".exe",
        ["application/vnd.android.package-archive"] = ".apk",
        ["application/epub+zip"] = ".epub",
        ["text/plain"] = ".txt"
    };

    public static string Resolve(Uri finalUri, Uri? originalUri, string? contentDisposition, string? contentType)
    {
        string? name = FromContentDisposition(contentDisposition);
        name ??= FromUrl(finalUri);
        if (string.IsNullOrWhiteSpace(name) && originalUri != null) name = FromUrl(originalUri);
        name = Sanitize(name) ?? "download";

        if (string.IsNullOrEmpty(Path.GetExtension(name)) && !string.IsNullOrWhiteSpace(contentType))
        {
            string mime = contentType.Split(';')[0].Trim();
            if (ExtensionByMime.TryGetValue(mime, out string? ext)) name += ext;
        }

        return Sanitize(name) ?? "download";
    }

    public static string? FromContentDisposition(string? header)
    {
        if (string.IsNullOrWhiteSpace(header)) return null;

        var parts = SplitParameters(header);
        string? plain = null;
        string? extended = null;

        foreach (string part in parts.Skip(1))
        {
            int eq = part.IndexOf('=');
            if (eq <= 0) continue;
            string key = part[..eq].Trim().ToLowerInvariant();
            string value = part[(eq + 1)..].Trim();
            if (key == "filename*") extended = value;
            else if (key == "filename") plain = value;
        }

        string? decoded = DecodeExtended(extended);
        if (!string.IsNullOrWhiteSpace(decoded)) return StripPath(decoded);
        if (string.IsNullOrWhiteSpace(plain)) return null;

        plain = plain.Trim();
        if (plain.Length >= 2 && plain[0] == '"' && plain[^1] == '"') plain = plain[1..^1];
        plain = plain.Replace("\\\"", "\"").Replace("\\\\", "\\");
        return StripPath(plain);
    }

    private static string? DecodeExtended(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        raw = raw.Trim();
        if (raw.Length >= 2 && raw[0] == '"' && raw[^1] == '"') raw = raw[1..^1];

        int first = raw.IndexOf('\'');
        int second = first >= 0 ? raw.IndexOf('\'', first + 1) : -1;
        if (first < 0 || second < 0) return PercentDecode(raw, Encoding.UTF8);

        string charset = raw[..first].Trim();
        string encoded = raw[(second + 1)..];
        Encoding encoding;
        try
        {
            encoding = string.IsNullOrEmpty(charset) ? Encoding.UTF8 : Encoding.GetEncoding(charset);
        }
        catch
        {
            encoding = Encoding.UTF8;
        }
        return PercentDecode(encoded, encoding);
    }

    private static string PercentDecode(string input, Encoding encoding)
    {
        var bytes = new List<byte>(input.Length);
        for (int i = 0; i < input.Length; i++)
        {
            if (input[i] == '%' && i + 2 < input.Length
                && byte.TryParse(input.AsSpan(i + 1, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out byte b))
            {
                bytes.Add(b);
                i += 2;
            }
            else
            {
                bytes.AddRange(encoding.GetBytes(input[i].ToString()));
            }
        }
        return encoding.GetString(bytes.ToArray());
    }

    private static List<string> SplitParameters(string header)
    {
        var parts = new List<string>();
        var current = new StringBuilder();
        bool quoted = false;
        bool escaped = false;

        foreach (char c in header)
        {
            if (escaped) { current.Append(c); escaped = false; continue; }
            if (c == '\\' && quoted) { current.Append(c); escaped = true; continue; }
            if (c == '"') quoted = !quoted;
            if (c == ';' && !quoted)
            {
                parts.Add(current.ToString());
                current.Clear();
            }
            else
            {
                current.Append(c);
            }
        }
        parts.Add(current.ToString());
        return parts;
    }

    private static string? FromUrl(Uri? uri)
    {
        if (uri is null) return null;
        string path = uri.AbsolutePath.TrimEnd('/');
        int slash = path.LastIndexOf('/');
        string segment = slash >= 0 ? path[(slash + 1)..] : path;
        if (string.IsNullOrWhiteSpace(segment)) return null;
        try
        {
            return Uri.UnescapeDataString(segment);
        }
        catch
        {
            return segment;
        }
    }

    private static string StripPath(string value)
    {
        int slash = value.LastIndexOfAny(['/', '\\']);
        return slash >= 0 ? value[(slash + 1)..] : value;
    }

    /// <summary>Produces a name that is safe both as a Windows staging file and on Android storage.</summary>
    public static string? Sanitize(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return null;

        var sb = new StringBuilder(name.Length);
        foreach (char c in name.Trim())
        {
            if (c < 32 || c == 127 || "<>:\"/\\|?*".Contains(c)) sb.Append('_');
            else sb.Append(c);
        }

        string result = sb.ToString().TrimEnd(' ', '.');
        if (string.IsNullOrEmpty(result) || result == "." || result == "..") return null;

        string stem = Path.GetFileNameWithoutExtension(result);
        if (ReservedNames.Contains(stem)) result = "_" + result;

        if (result.Length > MaxLength)
        {
            string ext = Path.GetExtension(result);
            if (ext.Length > 16) ext = "";
            int stemLength = Math.Max(1, MaxLength - ext.Length);
            result = result[..stemLength].TrimEnd(' ', '.') + ext;
        }

        return result;
    }

    /// <summary>Inserts " (n)" before the extension for collision-safe naming.</summary>
    public static string WithSuffix(string fileName, int index)
    {
        if (index <= 0) return fileName;
        string ext = Path.GetExtension(fileName);
        string stem = ext.Length > 0 ? fileName[..^ext.Length] : fileName;
        string suffix = $" ({index})";
        int maxStem = Math.Max(1, MaxLength - ext.Length - suffix.Length);
        if (stem.Length > maxStem) stem = stem[..maxStem].TrimEnd(' ', '.');
        return stem + suffix + ext;
    }
}
