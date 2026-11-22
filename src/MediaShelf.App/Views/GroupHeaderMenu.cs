using System.Globalization;
using System.Windows.Data;
using MediaShelf.App.ViewModels;

namespace MediaShelf.App.Views;

/// <summary>見出しの右クリックのメニューの文（2026-11-23。「「名前」の 3 件をごみ箱へ」）。</summary>
public static class GroupHeaderMenu
{
    public static IValueConverter DeleteText { get; } = new DeleteTextConverter();

    private sealed class DeleteTextConverter : IValueConverter
    {
        public object Convert(object value, Type targetType, object parameter, CultureInfo culture) =>
            value is GroupHeaderRow header ? ShellViewModel.GroupDeleteText(header) : "ごみ箱へ";

        public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => throw new NotSupportedException();
    }
}
