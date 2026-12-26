using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using MediaShelf.App.ViewModels;

namespace MediaShelf.App.Views;

/// <summary>編集の画面。ビューアの上に、サイドバーも覆って出す。DataContext は EditViewModel、上のボタンは ShellViewModel。</summary>
public partial class EditView : UserControl
{
    public EditView()
    {
        InitializeComponent();
        Frame.Dragged += (_, _) => (DataContext as EditViewModel)?.EndStep();
        IsVisibleChanged += (_, e) =>
        {
            if (e.NewValue is true)
                Dispatcher.BeginInvoke(() => Focus()); // 後ろの一覧に矢印のキーを取られないように
        };
    }

    /// <summary>スライダーを離した: 次に同じ所を動かしたら、別の「1 つ戻す」にする。</summary>
    private void OnSliderReleased(object sender, MouseButtonEventArgs e) => Dispatcher.BeginInvoke(() => (DataContext as EditViewModel)?.EndStep());
}

/// <summary>文字があるときだけ出す。</summary>
public sealed class HasTextConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) => value is string { Length: > 0 } ? Visibility.Visible : Visibility.Collapsed;

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) => throw new NotSupportedException();
}

/// <summary>値が ConverterParameter と同じ文字か（選んでいるボタンの印）。</summary>
public sealed class SameTextConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        string.Equals(System.Convert.ToString(value, CultureInfo.InvariantCulture), parameter as string, StringComparison.Ordinal);

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) => throw new NotSupportedException();
}
