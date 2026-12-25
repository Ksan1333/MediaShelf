using System.Globalization;
using System.Windows.Data;
using System.Windows.Media;

namespace MediaShelf.App.Views;

/// <summary>
/// 進み具合（0〜100）を、円の線の「描く長さ・描かない長さ」にする（直径 18・線の太さ 2.5 の円。長さは線の太さを 1 として数える）。
/// 割合が分からないときは、4 分の 1 だけ描く。
/// </summary>
public sealed class RingDash : IValueConverter
{
    public static readonly RingDash Converter = new();

    private const double Around = Math.PI * (18 - 2.5) / 2.5;

    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        new DoubleCollection([Around * Math.Clamp(value as double? ?? 25, 0, 100) / 100, 100]);

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) => throw new NotSupportedException();
}
