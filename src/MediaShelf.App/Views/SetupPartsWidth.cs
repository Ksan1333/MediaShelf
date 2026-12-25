using System.Globalization;
using System.Windows.Data;

namespace MediaShelf.App.Views;

/// <summary>「できあがり」の左の欄の幅（全体の 4 割。狭すぎず広すぎず）。</summary>
public sealed class SetupPartsWidth : IValueConverter
{
    public static SetupPartsWidth Instance { get; } = new();

    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) => value is double width ? Math.Clamp(width * .4, 300, 520) : 400.0;

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => throw new NotSupportedException();
}
