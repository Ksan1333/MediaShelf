using System.Windows;
using System.Windows.Controls;
using MediaShelf.Collecting;

namespace MediaShelf.App.Collect;

/// <summary>
/// 前の形（作者^名前\作品名）で保存した DLsite の作品を、新しい形（Dlsite\[名前] 作品名）へ移す前の確認（2026-11-29 ユーザーの回答
/// 「今までの分は新しい形に移す」。移す前に、何をどこへ移すかの一覧を見せる。ADR 0011）。チェックを外した作品は動かさない。
/// </summary>
public static class DlsiteMoveDialog
{
    /// <summary>一覧を見せ、移すと決めた計画を返す（やめたら空）。</summary>
    public static IReadOnlyList<DlsiteMove> Show(Window? owner, IReadOnlyList<DlsiteMove> moves)
    {
        Window? window = null;
        var content = Build(moves, ok => window!.DialogResult = ok, out var chosen);
        window = new Window
        {
            Title = "DLsite の作品を新しい形へ移す",
            Content = content,
            Width = 860,
            Height = 600,
            Owner = owner,
            WindowStartupLocation = owner is null ? WindowStartupLocation.CenterScreen : WindowStartupLocation.CenterOwner,
            ShowInTaskbar = false,
        };
        DialogTheme.Apply(window);
        return window.ShowDialog() == true ? chosen() : [];
    }

    /// <summary>窓の中身（見出し・一覧・ボタン）。close は「移す」で true、「やめる」で false。chosen はチェックの入った計画を返す。</summary>
    public static FrameworkElement Build(IReadOnlyList<DlsiteMove> moves, Action<bool> close, out Func<IReadOnlyList<DlsiteMove>> chosen)
    {
        var header = new TextBlock
        {
            TextWrapping = TextWrapping.Wrap,
            FontSize = 14,
            Margin = new Thickness(0, 0, 0, 10),
            Text = $"前の形（保存先\\作者^名前\\作品名）で保存した DLsite の作品が {moves.Count} 件あります。チェックした作品を、同じ保存先の中の"
                 + "「Dlsite\\[名前] 作品名」へ移します（ファイルの中身は変えず、フォルダーの場所と名前だけを変えます）。"
                 + "空になった「作者^名前」のフォルダーは消します。ASMR Online で保存した作品は動かしません。",
        };

        var picked = moves.Select(_ => true).ToArray();
        var list = new StackPanel();
        var boxes = new List<CheckBox>();
        var all = new CheckBox { Content = "すべて選択", IsChecked = true, FontSize = 14, Margin = new Thickness(0, 0, 0, 8) };
        Button? moveButton = null;
        void Refresh()
        {
            var count = picked.Count(p => p);
            moveButton!.Content = $"{count} 件を移す";
            moveButton.IsEnabled = count > 0;
            all.IsChecked = count == picked.Length; // 一部だけならチェックを外す（押すとすべてを選ぶ）
        }
        for (var i = 0; i < moves.Count; i++)
        {
            var index = i;
            var m = moves[i];
            var box = new CheckBox { IsChecked = true, VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(0, 3, 8, 0) };
            box.Checked += (_, _) => { picked[index] = true; Refresh(); };
            box.Unchecked += (_, _) => { picked[index] = false; Refresh(); };
            boxes.Add(box);
            var text = new StackPanel();
            text.Children.Add(new TextBlock
            {
                Text = System.IO.Path.GetFileName(m.To),
                FontSize = 14,
                FontWeight = FontWeights.SemiBold,
                TextTrimming = TextTrimming.CharacterEllipsis,
            });
            text.Children.Add(PathLine("前：", m.From));
            text.Children.Add(PathLine("後：", m.To));
            var line = new DockPanel { Margin = new Thickness(0, 0, 0, 10) };
            DockPanel.SetDock(box, Dock.Left);
            line.Children.Add(box);
            line.Children.Add(text);
            list.Children.Add(line);
        }
        var scroll = new ScrollViewer { Content = list, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };

        all.Click += (_, _) =>
        {
            var on = all.IsChecked == true;
            foreach (var box in boxes)
                box.IsChecked = on;
        };

        moveButton = new Button { Padding = new Thickness(16, 6, 16, 6), Margin = new Thickness(6, 0, 0, 0), IsDefault = true, FontSize = 14 };
        moveButton.SetResourceReference(FrameworkElement.StyleProperty, "PrimaryButton");
        moveButton.Click += (_, _) => close(true);
        Refresh();
        var cancel = new Button { Content = "やめる", Padding = new Thickness(16, 6, 16, 6), Margin = new Thickness(6, 0, 0, 0), IsCancel = true, FontSize = 14 };
        cancel.SetResourceReference(FrameworkElement.StyleProperty, "BarButton");
        cancel.Click += (_, _) => close(false);
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 12, 0, 0) };
        buttons.Children.Add(moveButton);
        buttons.Children.Add(cancel);

        var panel = new DockPanel { Margin = new Thickness(16) };
        DockPanel.SetDock(header, Dock.Top);
        DockPanel.SetDock(all, Dock.Top);
        DockPanel.SetDock(buttons, Dock.Bottom);
        panel.Children.Add(header);
        panel.Children.Add(all);
        panel.Children.Add(buttons);
        panel.Children.Add(scroll);
        chosen = () => [.. moves.Where((_, i) => picked[i])];
        return panel;
    }

    static TextBlock PathLine(string label, string path)
    {
        var line = new TextBlock
        {
            Text = label + path,
            FontSize = 13,
            TextTrimming = TextTrimming.CharacterEllipsis,
            ToolTip = path,
        };
        line.SetResourceReference(TextBlock.ForegroundProperty, "SubtleTextBrush");
        return line;
    }
}
