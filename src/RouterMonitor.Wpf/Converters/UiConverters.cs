using System.Globalization;
using System.Windows;
using System.Windows.Data;
using RouterMonitor.Core.Models;

namespace RouterMonitor.Wpf.Converters;

/// <summary>Collapses a badge when the count is zero (or, with parameter "inverse", shows an empty state only when it is zero).</summary>
public sealed class CountToVisibilityConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        var visible = value is int n && n > 0;
        if (parameter as string == "inverse")
            visible = !visible;
        return visible ? Visibility.Visible : Visibility.Collapsed;
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => throw new NotSupportedException();
}

/// <summary>Hides a text line when it is empty or the "–" placeholder.</summary>
public sealed class TextToVisibilityConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
        => value is string s && !string.IsNullOrWhiteSpace(s) && s != "–" ? Visibility.Visible : Visibility.Collapsed;

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => throw new NotSupportedException();
}

/// <summary>Picks a Segoe Fluent/MDL2 glyph for a device from its connection type and name.</summary>
public sealed class DeviceGlyphConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        if (value is not NetworkDevice device)
            return "\uE701";

        var conn = (device.ConnectionType ?? "").ToLowerInvariant();
        if (conn.Contains("eth") || conn.Contains("lan") || conn.Contains("kab"))
            return "\uE839"; // Ethernet

        var name = device.Name.ToLowerInvariant();
        if (name.Contains("iphone") || name.Contains("pixel") || name.Contains("galaxy") || name.Contains("android") || name.Contains("phone"))
            return "\uE8EA"; // CellPhone
        if (name.Contains("ipad") || name.Contains("tab"))
            return "\uE70A"; // Tablet
        if (name.Contains("mac") || name.Contains("laptop") || name.Contains("desktop") || name.Contains("pc"))
            return "\uE7F8"; // Laptop
        if (name.Contains("tv") || name.Contains("playstation") || name.Contains("xbox"))
            return "\uE7F4"; // TVMonitor
        return "\uE701"; // Wifi
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => throw new NotSupportedException();
}

/// <summary>Status lines starting with "Błąd" are shown in red, everything else in the secondary text color.</summary>
public sealed class ErrorTextBrushConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
        => value is string s && s.StartsWith("Błąd", StringComparison.Ordinal)
            ? System.Windows.Application.Current.Resources["Brush.Danger"]
            : System.Windows.Application.Current.Resources["Brush.TextSecondary"];

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => throw new NotSupportedException();
}
