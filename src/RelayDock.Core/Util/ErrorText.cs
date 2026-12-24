using System.Text;
using RelayDock.Core.Adb;
using RelayDock.Core.Download;

namespace RelayDock.Core.Util;

/// <summary>Turns technical failures into short messages that make sense in the UI.</summary>
public static class ErrorText
{
    public static string Describe(Exception ex)
    {
        return ex switch
        {
            DownloadException d => d.Message,
            AdbException a => a.Message,
            UnauthorizedAccessException => "Windows blocked access to the staging folder. Check your permissions and try again.",
            HttpRequestException h => h.StatusCode is not null
                ? $"The server returned {(int)h.StatusCode.Value} ({h.StatusCode.Value})."
                : "Couldn't reach the server. Check the link and your internet connection.",
            TimeoutException => "The server took too long to respond. Try again in a moment.",
            TaskCanceledException => "The server took too long to respond. Try again in a moment.",
            IOException => "A disk or connection error interrupted the transfer. Check free space and try again.",
            _ => $"Unexpected error: {ex.Message}"
        };
    }
}

/// <summary>Error raised for failures we can explain directly to the user.</summary>
public sealed class DownloadException : Exception
{
    public DownloadException(string message) : base(message) { }
    public DownloadException(string message, Exception inner) : base(message, inner) { }
}
