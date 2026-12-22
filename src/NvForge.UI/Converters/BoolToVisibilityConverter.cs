using System.Globalization;
using System.Windows;
using System.Windows.Data;

namespace NvForge.UI.Converters;

public sealed class BoolToVisibilityConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        bool flag = value is bool b && b;
        bool invert = parameter is string p && string.Equals(p, "Invert", StringComparison.OrdinalIgnoreCase);
        if (invert)
        {
            flag = !flag;
        }

        return flag ? Visibility.Visible : Visibility.Collapsed;
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        bool isVisible = value is Visibility.Visible;
        bool invert = parameter is string p && string.Equals(p, "Invert", StringComparison.OrdinalIgnoreCase);
        return invert ? !isVisible : isVisible;
    }
}
