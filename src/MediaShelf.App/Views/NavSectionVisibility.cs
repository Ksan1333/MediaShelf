using System.Globalization;
using System.Windows;
using System.Windows.Data;

namespace MediaShelf.App.Views;

/// <summary>左の一覧のまとまりを出すか（値: 見出し・閉じてある見出し・サイドバーを閉じているか）。閉じたサイドバーではいつも出す。</summary>
public sealed class NavSectionVisibility(bool whenClosed) : IMultiValueConverter
{
    /// <summary>項目: 見出しを閉じていなければ出す。</summary>
    public static NavSectionVisibility Instance { get; } = new(whenClosed: false);

    /// <summary>「閉じてある」のしるし: 閉じているときだけ出す。</summary>
    public static NavSectionVisibility WhenClosed { get; } = new(whenClosed: true);

    public object Convert(object?[] values, Type targetType, object? parameter, CultureInfo culture)
    {
        var closed = values is [string name, IReadOnlyCollection<string> sections, not true] && sections.Contains(name);
        return closed == whenClosed ? Visibility.Visible : Visibility.Collapsed;
    }

    public object[] ConvertBack(object? value, Type[] targetTypes, object? parameter, CultureInfo culture) => throw new NotSupportedException();
}
