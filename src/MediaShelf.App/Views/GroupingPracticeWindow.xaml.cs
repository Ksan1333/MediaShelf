using System.Windows;
using System.Windows.Controls;
using MediaShelf.App.ViewModels;

namespace MediaShelf.App.Views;

/// <summary>
/// ガイド「作品のまとめ方とグループ」の練習（v0.75.0）。v0.76.0 から操作は右クリック（木 → 作品のまとめ方、一覧 → グループで表示）と上のボタンだけ。
/// メニューは開くたびに ViewModel の TreeMenu / CardMenu から作る（いま付いているものに印）。
/// </summary>
public partial class GroupingPracticeWindow : Window
{
    private readonly GroupingPracticeViewModel _practice;

    public GroupingPracticeWindow(GroupingPracticeViewModel practice)
    {
        InitializeComponent();
        _practice = practice;
        DataContext = practice;
    }

    private void OnTreeMenuOpening(object sender, ContextMenuEventArgs e) => Fill(TreePane.ContextMenu, _practice.TreeMenu());

    private void OnCardMenuOpening(object sender, ContextMenuEventArgs e) => Fill(CardPane.ContextMenu, _practice.CardMenu());

    /// <summary>メニューの項目を作り直す（テストからも使う）。</summary>
    public static void Fill(ItemsControl menu, IReadOnlyList<GroupingPracticeMenuItem> items)
    {
        menu.Items.Clear();
        foreach (var item in items)
        {
            if (item.IsSeparator)
            {
                menu.Items.Add(new Separator());
                continue;
            }
            // 「_」はアクセスキーの印として消えるので二重にする（30_manga）
            var entry = new MenuItem { Header = item.Label.Replace("_", "__", StringComparison.Ordinal), IsChecked = item.IsChecked };
            var run = item.Run!;
            entry.Click += (_, _) => run();
            menu.Items.Add(entry);
        }
    }

    /// <summary>
    /// 画面を出さずに描くとき（--render-snapshot）だけ: 右クリックのメニューを開いたように、その場所に置く。
    /// ContextMenu は画面の中に置けないので、同じ見た目（DarkContextMenu の枠と項目の見た目）で同じ項目を並べる。
    /// </summary>
    public void ShowMenuPreview(bool cards)
    {
        var look = (Style)FindResource("DarkContextMenu");
        var list = new ItemsControl { FontSize = 13, Foreground = (System.Windows.Media.Brush)FindResource("TextBrush") };
        list.Resources.MergedDictionaries.Add(look.Resources);
        Fill(list, cards ? _practice.CardMenu() : _practice.TreeMenu());
        var frame = new Border
        {
            CornerRadius = new CornerRadius(10),
            Background = (System.Windows.Media.Brush)FindResource("Surface2Brush"),
            BorderBrush = (System.Windows.Media.Brush)FindResource("BorderBrush"),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(4),
            MinWidth = 200,
            Child = list,
        };
        Canvas.SetLeft(frame, cards ? 640 : 170);
        Canvas.SetTop(frame, 140);
        MenuPreviewLayer.Children.Add(frame);
    }
}
