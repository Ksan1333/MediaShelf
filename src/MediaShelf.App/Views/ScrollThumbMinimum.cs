using System.Globalization;
using System.Windows;
using System.Windows.Data;

namespace MediaShelf.App.Views;

/// <summary>
/// スクロールバーのつまみの長さを MinimumLength 以上にする（2026-11-23 ユーザー指摘「ギャラリーのスクロールバーが小さくてつまみにくい」）。
/// WPF の Track はつまみの長さを「見えている量 ÷ 全体」で決め、15 万件の一覧では数 px になる（Thumb の MinHeight は位置の計算に使われず、下の端ではみ出す）。
/// Track に渡す見えている量（ViewportSize）を、つまみがちょうど MinimumLength になる量まで増やす。位置（Value）と範囲はそのままなので、
/// つまみの上の端から下の端までで、一覧の始めから終わりまでを動かせる。
/// 値は ViewportSize・Minimum・Maximum・Track の長さ（縦なら ActualHeight）の順。
/// </summary>
public sealed class ScrollThumbMinimum : IMultiValueConverter
{
    public double MinimumLength { get; set; } = 40;

    public object Convert(object[] values, Type targetType, object parameter, CultureInfo culture)
    {
        if (values.Length < 4 || values[0] is not double viewport || values[1] is not double min || values[2] is not double max || values[3] is not double track)
            return values.Length > 0 && values[0] is double v ? v : DependencyProperty.UnsetValue;
        return Inflate(viewport, max - min, track, MinimumLength);
    }

    /// <summary>つまみの長さ（track × viewport ÷ (range + viewport)）が minimum 以上になる viewport。</summary>
    public static double Inflate(double viewport, double range, double track, double minimum)
    {
        if (double.IsNaN(viewport) || range <= 0 || track <= minimum || viewport < 0)
            return viewport;
        var length = track * viewport / (range + viewport);
        if (length >= minimum)
            return viewport;
        return minimum * range / (track - minimum);
    }

    public object[] ConvertBack(object value, Type[] targetTypes, object parameter, CultureInfo culture) => throw new NotSupportedException();
}
