using System.Globalization;
using System.Windows;
using System.Windows.Data;
using MediaShelf.App.ViewModels;

namespace MediaShelf.App.Views;

/// <summary>
/// リスト表示の見出し（CollectionViewGroup の Name）が畳まれているか（2026-11-22。カードの見出しと同じ開け閉めの状態）。
/// 値は [見出しの名前, ShellViewModel, GroupToggleVersion]。3 つ目は開け閉めを変えたときに描き直すためだけに受け取る。
/// ConverterParameter が "Visibility" なら、畳まれていれば Collapsed（中の行）、ほかは bool（畳まれているか）を返す。
/// </summary>
public sealed class GroupCollapsedConverter : IMultiValueConverter
{
    public static readonly GroupCollapsedConverter Instance = new();

    public object Convert(object[] values, Type targetType, object parameter, CultureInfo culture)
    {
        var collapsed = values.Length >= 2 && values[1] is ShellViewModel shell && shell.IsGroupLabelCollapsed(values[0] as string);
        return parameter as string == "Visibility" ? collapsed ? Visibility.Collapsed : Visibility.Visible : collapsed;
    }

    public object[] ConvertBack(object value, Type[] targetTypes, object parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}
