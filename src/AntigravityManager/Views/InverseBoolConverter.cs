using System.Globalization;
using System.Windows.Data;

namespace AntigravityManager.App.Views;

public class InverseBoolConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
        => value is false;
    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
        => value is false;
}
