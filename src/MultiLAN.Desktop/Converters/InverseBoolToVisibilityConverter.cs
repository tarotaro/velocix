using System.Globalization;
using System.Windows;
using System.Windows.Data;

namespace MultiLAN.Desktop.Converters;

/// <summary>Maps <c>false</c> to <see cref="Visibility.Visible"/> and <c>true</c> to Collapsed.</summary>
[ValueConversion(typeof(bool), typeof(Visibility))]
public sealed class InverseBoolToVisibilityConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
        => value is true ? Visibility.Collapsed : Visibility.Visible;

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
        => value is Visibility.Collapsed or Visibility.Hidden;
}
