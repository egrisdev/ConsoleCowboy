using System.Globalization;
using System.Windows.Data;

namespace ConsoleCowboy.Controls;

/// <summary>
/// A tree row's width: the tree's visible width less the row's indent (the parameter).
/// Lets a connection row stretch so its files button sits at the right edge.
/// </summary>
public sealed class RowWidthConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        var indent = double.TryParse(parameter as string, NumberStyles.Float, CultureInfo.InvariantCulture, out var i) ? i : 0;
        return value is double width && width > indent ? width - indent : double.NaN;
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => throw new NotSupportedException();
}
