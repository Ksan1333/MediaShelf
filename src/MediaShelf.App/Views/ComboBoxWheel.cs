using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace MediaShelf.App.Views;

/// <summary>
/// 選ぶ欄（ComboBox）は、選んだあとも入力の相手に残り、その上でホイールを回すと値が変わってしまう（画面を送るつもりで設定が変わる）。
/// 開いていない欄の上のホイールは、値を変えずに外側の送りへ渡す。
/// </summary>
public static class ComboBoxWheel
{
    private static bool _registered;

    /// <summary>すべての ComboBox に効かせる（アプリの起動で 1 回）。</summary>
    public static void Register()
    {
        if (_registered)
            return;
        _registered = true;
        EventManager.RegisterClassHandler(typeof(ComboBox), UIElement.MouseWheelEvent, new MouseWheelEventHandler(OnWheel));
    }

    private static void OnWheel(object sender, MouseWheelEventArgs e)
    {
        if (e.Handled || sender is not ComboBox { IsDropDownOpen: false } box)
            return;
        e.Handled = true;
        (box.Parent as UIElement ?? System.Windows.Media.VisualTreeHelper.GetParent(box) as UIElement)?.RaiseEvent(
            new MouseWheelEventArgs(e.MouseDevice, e.Timestamp, e.Delta) { RoutedEvent = UIElement.MouseWheelEvent, Source = box });
    }
}
