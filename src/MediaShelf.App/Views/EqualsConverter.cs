using System.Globalization;
using System.Windows.Data;

namespace MediaShelf.App.Views;

/// <summary>値が ConverterParameter と等しいかを返す（メニューのチェック表示用。片方向）。</summary>
public sealed class EqualsConverter : IValueConverter
{
    public static readonly EqualsConverter Instance = new();

    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) => Equals(value, parameter);

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}
