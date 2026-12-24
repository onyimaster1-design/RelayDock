using System.Windows.Media;
using RelayDock.Core.Storage;
using RelayDock.Core.Util;

namespace RelayDock.ViewModels;

public sealed record NavItem(string Key, string Label, string Glyph)
{
    public override string ToString() => Label;
}

public sealed record FolderOption(string Label, string Path, string Glyph)
{
    public override string ToString() => $"{Label} ({Path})";
}

/// <summary>Presentation wrapper for a persisted <see cref="HistoryEntry"/>.</summary>
public sealed class HistoryItem
{
    public HistoryItem(HistoryEntry entry) => Entry = entry;

    public HistoryEntry Entry { get; }
    public string FileName => Entry.FileName;
    public string Url => Entry.Url;
    public string Host => string.IsNullOrWhiteSpace(Entry.Host) ? "direct link" : Entry.Host;
    public string RemotePath => Entry.RemotePath;
    public string DeviceName => string.IsNullOrWhiteSpace(Entry.DeviceName) ? "Android device" : Entry.DeviceName;
    public string Status => Entry.Status;
    public string StatusLabel => Entry.Status == "Delivered" ? "Delivered" : Entry.Status == "Failed" ? "Failed" : "Canceled";
    public string ErrorText => Entry.Error ?? "";
    public bool HasError => !string.IsNullOrWhiteSpace(Entry.Error) && Entry.Status != "Delivered";
    public string RemoteText => string.IsNullOrWhiteSpace(Entry.RemotePath) ? Entry.Folder : Entry.RemotePath;

    public string MetaLine
    {
        get
        {
            string text = Format.Bytes(Entry.SizeBytes) + "  ·  " + DeviceName + "  ·  " + Format.RelativeTime(Entry.Timestamp);
            if (Entry.DurationSeconds > 0.05) text += "  ·  " + Format.Duration(Entry.DurationSeconds);
            return text;
        }
    }

    public Brush BadgeBackground => Status == "Delivered" ? UiBrushes.DoneBg : Status == "Failed" ? UiBrushes.DangerBg : UiBrushes.CanceledBg;
    public Brush BadgeForeground => Status == "Delivered" ? UiBrushes.DoneFg : Status == "Failed" ? UiBrushes.DangerFg : UiBrushes.CanceledFg;
    public Brush IconBackground => Status == "Delivered" ? UiBrushes.DoneBg : Status == "Failed" ? UiBrushes.DangerBg : UiBrushes.CanceledBg;
    public Brush IconForeground => Status == "Delivered" ? UiBrushes.DoneFg : Status == "Failed" ? UiBrushes.DangerFg : UiBrushes.CanceledFg;
    public string IconGlyph => Status == "Delivered" ? "\uE73E" : Status == "Failed" ? "\uE783" : "\uE711";
}
