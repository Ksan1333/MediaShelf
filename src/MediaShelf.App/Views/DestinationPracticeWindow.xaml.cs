using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using MediaShelf.App.ViewModels;

namespace MediaShelf.App.Views;

/// <summary>
/// ガイド「受信箱」の練習（v0.79.0。v1.0.1 で v0.81.0 の帯に合わせた）。メディアの ▾・最近使った先・入れる先を探す ですぐ移し、
/// Delete でごみ箱へ（受信箱と同じ）。
/// </summary>
public partial class DestinationPracticeWindow : Window
{
    private readonly DestinationPracticeViewModel _practice;

    public DestinationPracticeWindow(DestinationPracticeViewModel practice)
    {
        InitializeComponent();
        DataContext = _practice = practice;
        PreviewKeyDown += (_, e) =>
        {
            // 探す欄の中の Delete は文字を消す
            if (e.Key != Key.Delete || e.OriginalSource is TextBox)
                return;
            practice.DeleteCommand.Execute(null);
            e.Handled = true;
        };
    }

    /// <summary>「動画 ▾」: 受信箱の帯と同じく、フォルダー ›（ここに入れる・中のフォルダー）のメニューを下に出す。</summary>
    private void GroupClick(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: DestinationPracticeGroup group } button)
            return;
        var menu = BuildMenu(group);
        menu.PlacementTarget = button;
        menu.Placement = PlacementMode.Bottom;
        menu.IsOpen = true;
    }

    /// <summary>メニューを作る（テストからも呼ぶ）。</summary>
    public ContextMenu BuildMenu(DestinationPracticeGroup group)
    {
        var menu = new ContextMenu { Style = (Style)FindResource("DarkContextMenu") };
        var itemStyle = (Style)FindResource("DarkMenuItem");
        foreach (var top in group.Tops)
        {
            var parent = new MenuItem { Header = top.Leaf.Replace("_", "__"), Style = itemStyle };
            parent.Items.Add(new MenuItem { Header = "ここに入れる", Style = itemStyle, Command = _practice.MoveCommand, CommandParameter = top });
            foreach (var child in group.ChildrenOf(top))
                parent.Items.Add(new MenuItem { Header = child.Leaf.Replace("_", "__"), Style = itemStyle, Command = _practice.MoveCommand, CommandParameter = child });
            menu.Items.Add(parent);
        }
        return menu;
    }
}
