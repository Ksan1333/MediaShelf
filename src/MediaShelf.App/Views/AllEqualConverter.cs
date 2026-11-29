using System.Globalization;
using System.Windows;
using System.Windows.Data;

namespace MediaShelf.App.Views;

/// <summary>
/// 渡した値がすべて同じか（null・未設定の値があれば false。片方向）。
/// サイドバーで、巻を枝で出す作品の行だけに巻を出すのに使う（ADR 0012）。
/// </summary>
public sealed class AllEqualConverter : IMultiValueConverter
{
    public static readonly AllEqualConverter Instance = new();

    public object Convert(object[] values, Type targetType, object parameter, CultureInfo culture) =>
        values.Length >= 2 && values[0] is not null && values[0] != DependencyProperty.UnsetValue && values.Skip(1).All(v => Equals(v, values[0]));

    public object[] ConvertBack(object value, Type[] targetTypes, object parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}
