using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using MediaShelf.Collecting;

namespace MediaShelf.App.Collect;

/// <summary>
/// BOOTH で買った商品のうち、どれを保存するか選ぶ窓（ADR 0027）。商品名・ショップ・ファイルの数を並べる。
/// 素材・3D モデル・ソフトなど、MediaShelf で開けないものは、はじめは選ばない。
/// </summary>
internal static class BoothPickDialog
{
    /// <summary>窓を出し、保存すると決めた商品を返す（やめたら空）。</summary>
    public static IReadOnlyList<BoothItem> Show(Window? owner, IReadOnlyList<BoothItem> items, int saved)
    {
        var window = Create(owner, items, saved, out var chosen);
        return window.ShowDialog() == true ? chosen() : [];
    }

    static Window Create(Window? owner, IReadOnlyList<BoothItem> items, int saved, out Func<IReadOnlyList<BoothItem>> chosen)
    {
        Window? window = null;
        var content = Build(items, saved, ok => window!.DialogResult = ok, out chosen);
        window = new Window
        {
            Title = "BOOTH で買った商品を保存する", Content = content, Width = 860, Height = 640, MinWidth = 520, MinHeight = 360, Owner = owner,
            WindowStartupLocation = owner is null ? WindowStartupLocation.CenterScreen : WindowStartupLocation.CenterOwner, ShowInTaskbar = false,
        };
        DialogTheme.Apply(window);
        return window;
    }

    /// <summary>見本の画面を描くための窓（商品・ショップはすべて架空）。</summary>
    internal static Window CreateSample()
    {
        static BoothItem Item(int id, string title, string shop, params string[] files) => new(id.ToString(), title, shop, "sample", null, [.. files.Select((f, i) => new BoothFile($"{id}{i}", f))]);
        var window = Create(null,
        [
            Item(1, "架空の漫画 1巻", "架空の絵描き", "本.zip"), Item(2, "【VRChat想定】架空の3Dモデル「見本」", "架空の工房", "model_v1.zip", "texture.zip"),
            Item(3, "架空の音声作品 とても長い題名のときは、窓の幅に収まる所までを出して、残りは乗せたときに見せます（特典つき・完全版）", "架空の声", "本編.zip", "台本.pdf", "特典.zip"),
            Item(4, "架空の画集 第2版", "架空の絵描き", "画集.pdf"), Item(5, "手描き風ブラシ 10種", "架空の画材店", "brush.zip"),
        ], 128, out _);
        ((FrameworkElement)window.Content).Width = 828;
        ((FrameworkElement)window.Content).Height = 560;
        return window;
    }

    /// <summary>窓の中身。</summary>
    /// <param name="saved">もう保存してある商品の数（一覧には出さない）。</param>
    /// <param name="close">「保存する」で true、「やめる」で false。</param>
    /// <param name="chosen">印の付いた商品。</param>
    public static FrameworkElement Build(IReadOnlyList<BoothItem> items, int saved, Action<bool> close, out Func<IReadOnlyList<BoothItem>> chosen)
    {
        // 開けるものを先に。同じ中では、サイトの並び（新しい順）のまま
        var rows = items.OrderBy(i => !i.Opens).ToList();
        var others = rows.Count(i => !i.Opens);
        var header = new TextBlock
        {
            TextWrapping = TextWrapping.Wrap, FontSize = 14, Margin = new Thickness(0, 0, 0, 10),
            Text = $"まだ保存していない商品が {items.Count:N0} 件あります。" + (saved > 0 ? $"（保存済みの {saved:N0} 件は出していません）" : "")
                + (others > 0 ? $"\n素材・3D モデル・ソフトなど、MediaShelf で開けなさそうな {others:N0} 件は、下にまとめて、選ばずにあります。" : ""),
        };
        var boxes = new List<CheckBox>();
        Button save = new() { Padding = new Thickness(16, 6, 16, 6), Margin = new Thickness(6, 0, 0, 0), IsDefault = true, FontSize = 14 };
        save.SetResourceReference(FrameworkElement.StyleProperty, "PrimaryButton");
        save.Click += (_, _) => close(true);
        var all = new CheckBox { Content = "すべて選ぶ", FontSize = 14, Margin = new Thickness(0, 0, 0, 8) };
        void Refresh()
        {
            var count = boxes.Count(b => b.IsChecked == true);
            save.Content = $"{count:N0} 件を保存する";
            save.IsEnabled = count > 0;
            all.IsChecked = count == boxes.Count;
        }
        var list = new StackPanel();
        for (var i = 0; i < rows.Count; i++)
        {
            if (others > 0 && i == rows.Count - others)
                list.Children.Add(new TextBlock { Text = "開けなさそうなもの", FontSize = 14, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, i == 0 ? 0 : 10, 0, 8) });
            list.Children.Add(Row(rows[i]));
        }
        all.Click += (_, _) =>
        {
            var on = all.IsChecked == true;
            foreach (var box in boxes) box.IsChecked = on;
        };
        Refresh();

        var cancel = new Button { Content = "やめる", Padding = new Thickness(16, 6, 16, 6), Margin = new Thickness(6, 0, 0, 0), IsCancel = true, FontSize = 14 };
        cancel.SetResourceReference(FrameworkElement.StyleProperty, "BarButton");
        cancel.Click += (_, _) => close(false);
        var note = new TextBlock { Text = "1 つずつ、間をあけて保存します。止めても、続きから始められます。", FontSize = 13, TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center };
        note.SetResourceReference(TextBlock.ForegroundProperty, "SubtleTextBrush");
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Children = { save, cancel } };
        var bottom = new DockPanel { Margin = new Thickness(0, 12, 0, 0) };
        DockPanel.SetDock(buttons, Dock.Right);
        bottom.Children.Add(buttons);
        bottom.Children.Add(note);

        var panel = new DockPanel { Margin = new Thickness(16) };
        DockPanel.SetDock(header, Dock.Top);
        DockPanel.SetDock(all, Dock.Top);
        DockPanel.SetDock(bottom, Dock.Bottom);
        panel.Children.Add(header);
        panel.Children.Add(all);
        panel.Children.Add(bottom);
        panel.Children.Add(new ScrollViewer { Content = list, VerticalScrollBarVisibility = ScrollBarVisibility.Auto });
        chosen = () => [.. rows.Where((_, i) => boxes[i].IsChecked == true)];
        return panel;

        CheckBox Row(BoothItem item)
        {
            var title = new TextBlock { Text = item.Title, FontSize = 14, TextTrimming = TextTrimming.CharacterEllipsis };
            var under = new TextBlock { Text = $"{item.Shop ?? "ショップ不明"}・ファイル {item.Files.Count:N0} 個", FontSize = 13, TextTrimming = TextTrimming.CharacterEllipsis };
            under.SetResourceReference(TextBlock.ForegroundProperty, "SubtleTextBrush");
            var box = new CheckBox
            {
                IsChecked = item.Opens, Margin = new Thickness(0, 0, 8, 10), HorizontalContentAlignment = HorizontalAlignment.Stretch,
                Content = new StackPanel { Children = { title, under } },
                ToolTip = item.Title + "\n" + string.Join("\n", item.Files.Take(12).Select(f => f.Name.Length > 0 ? f.Name : f.Id)) + (item.Files.Count > 12 ? $"\nほか {item.Files.Count - 12} 個" : ""),
            };
            AutomationProperties.SetName(box, $"{item.Title}、{under.Text}");
            box.Checked += (_, _) => Refresh();
            box.Unchecked += (_, _) => Refresh();
            boxes.Add(box);
            return box;
        }
    }
}
