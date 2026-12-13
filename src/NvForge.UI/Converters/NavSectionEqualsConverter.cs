using System.Globalization;
using System.Windows.Data;
using NvForge.UI.ViewModels;

namespace NvForge.UI.Converters;

public sealed class NavSectionEqualsConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        if (value is NavSection current && parameter is NavSection target)
        {
            return current == target;
        }

        if (value is NavSection currentSection && parameter is string paramName &&
            Enum.TryParse<NavSection>(paramName, ignoreCase: true, out NavSection parsedTarget))
        {
            return currentSection == parsedTarget;
        }

        return false;
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        Binding.DoNothing;
}
