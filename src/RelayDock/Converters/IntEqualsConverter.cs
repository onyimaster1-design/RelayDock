using System.Globalization;
using System.Windows;
using System.Windows.Data;

namespace RelayDock.Converters;

/// <summary>Returns true when the bound integer equals the converter parameter (for connection chips).</summary>
public sealed class IntEqualsConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        try
        {
            return value is not null && parameter is not null && System.Convert.ToInt32(value, CultureInfo.InvariantCulture) == System.Convert.ToInt32(parameter, CultureInfo.InvariantCulture);
        }
        catch
        {
            return false;
        }
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => Binding.DoNothing;
}

public sealed class NullToVisibilityConverter : IValueConverter
{
    public bool Invert { get; set; }

    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        bool visible = value is not null;
        if (Invert) visible = !visible;
        return visible ? Visibility.Visible : Visibility.Collapsed;
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => Binding.DoNothing;
}
