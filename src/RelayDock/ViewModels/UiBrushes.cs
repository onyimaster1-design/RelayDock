using System.Windows.Media;

namespace RelayDock.ViewModels;

/// <summary>Frozen brushes used by computed view-model properties. Kept in sync with Themes/Theme.xaml.</summary>
public static class UiBrushes
{
    public static readonly Brush Accent = Freeze("#55F0A8");
    public static readonly Brush Blue = Freeze("#6BACFF");
    public static readonly Brush Amber = Freeze("#F1BE6B");
    public static readonly Brush Danger = Freeze("#FF7E89");
    public static readonly Brush Purple = Freeze("#C29BFF");
    public static readonly Brush Muted = Freeze("#7F8EA3");
    public static readonly Brush SoftGray = Freeze("#93A2B6");
    public static readonly Brush Transparent = Brushes.Transparent;
    public static readonly Brush TextSecondary = Freeze("#A6B4C6");

    // Stage / badge backgrounds and borders
    public static readonly Brush MintBg = Freeze("#153026");
    public static readonly Brush MintBorder = Freeze("#2B7658");
    public static readonly Brush MintFg = Freeze("#7BF2BD");

    public static readonly Brush BlueBg = Freeze("#142A40");
    public static readonly Brush BlueBorder = Freeze("#2C5E8E");
    public static readonly Brush BlueFg = Freeze("#86C0FF");

    public static readonly Brush DoneBg = Freeze("#13291F");
    public static readonly Brush DoneBorder = Freeze("#285B45");
    public static readonly Brush DoneFg = Freeze("#67E2AA");

    public static readonly Brush DangerBg = Freeze("#341B20");
    public static readonly Brush DangerBorder = Freeze("#6C3039");
    public static readonly Brush DangerFg = Freeze("#FF97A1");

    public static readonly Brush PendingBg = Freeze("#121A24");
    public static readonly Brush PendingBorder = Freeze("#253243");
    public static readonly Brush PendingFg = Freeze("#74859A");

    public static readonly Brush QueuedBg = Freeze("#2B2415");
    public static readonly Brush QueuedBorder = Freeze("#5C4923");
    public static readonly Brush QueuedFg = Freeze("#F1BE6B");

    public static readonly Brush CanceledBg = Freeze("#181F29");
    public static readonly Brush CanceledBorder = Freeze("#2C3949");
    public static readonly Brush CanceledFg = Freeze("#8E9CB0");

    // File tiles
    public static readonly Brush TileMintBg = Freeze("#162C25");
    public static readonly Brush TileBlueBg = Freeze("#16283D");
    public static readonly Brush TileAmberBg = Freeze("#2D2517");
    public static readonly Brush TilePurpleBg = Freeze("#271F3A");
    public static readonly Brush TileDangerBg = Freeze("#311B20");

    // Chrome
    public static readonly Brush ToastNormalBg = Freeze("#15281F");
    public static readonly Brush ToastNormalBorder = Freeze("#2E6E54");
    public static readonly Brush ToastNormalFg = Freeze("#CDF8E0");
    public static readonly Brush ToastErrorBg = Freeze("#331B20");
    public static readonly Brush ToastErrorBorder = Freeze("#6C3039");
    public static readonly Brush ToastErrorFg = Freeze("#FFD4D8");

    private static Brush Freeze(string hex)
    {
        var brush = (SolidColorBrush)new BrushConverter().ConvertFromString(hex)!;
        brush.Freeze();
        return brush;
    }
}
