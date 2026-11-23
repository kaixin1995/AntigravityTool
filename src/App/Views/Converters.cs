using System.Globalization;
using System.Windows;
using System.Windows.Data;

namespace AntigravityManager.App.Views;

public class BoolToVisibilityConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
        => value is true ? Visibility.Visible : Visibility.Collapsed;

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
        => value is Visibility.Visible;
}

public class StatusToVisibilityConverter : IValueConverter
{
    public string MatchKind { get; set; } = "success";

    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
        => string.Equals(value as string, MatchKind, StringComparison.OrdinalIgnoreCase)
            ? Visibility.Visible : Visibility.Collapsed;

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
        => throw new NotSupportedException();
}
