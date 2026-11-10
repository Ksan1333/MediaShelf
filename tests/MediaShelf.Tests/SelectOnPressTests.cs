using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using MediaShelf.App.Views;

namespace MediaShelf.Tests;

/// <summary>
/// 左の一覧・画面のタブは、押した項目だけを選ぶ（2026-11-10 ユーザー指摘「ゴーストタッチが起こって違う画面に行ったりする」）。
/// ListBox は押すとマウスを捕まえ、押したまま動かすと通った項目を選び直す。SelectOnPress は捕まえたらすぐ放す。
/// </summary>
public sealed class SelectOnPressTests
{
    [Fact]
    public void PressSelectsTheItem_ButTheListDoesNotKeepTheMouse()
    {
        var (plain, guarded) = StaRunner.Run(() => (Press(false), Press(true)));

        // ふつうの ListBox は押したあともマウスを捕まえたまま（押したまま動かすと選び直す）
        Assert.Equal((true, 0, true), plain);
        // SelectOnPress: 押した項目は選ばれ、マウスは捕まえたままにしない。文字のキーで飛ぶ機能も切る
        Assert.Equal((false, 0, false), guarded);
    }

    private static (bool Captured, int Selected, bool TextSearch) Press(bool guard)
    {
        var list = new ListBox { ItemsSource = new[] { "ホーム", "重複", "設定" } };
        if (guard)
            SelectOnPress.SetIsEnabled(list, true);
        var window = new Window { Content = list, Left = -10000, Top = -10000, Width = 200, Height = 200, ShowActivated = false, ShowInTaskbar = false };
        window.Show();
        try
        {
            list.UpdateLayout();
            var item = (ListBoxItem)list.ItemContainerGenerator.ContainerFromIndex(0);
            item.RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice, 0, MouseButton.Left) { RoutedEvent = UIElement.MouseLeftButtonDownEvent });
            var result = (ReferenceEquals(Mouse.Captured, list), list.SelectedIndex, list.IsTextSearchEnabled);
            Mouse.Capture(null);
            return result;
        }
        finally
        {
            window.Close();
        }
    }
}
