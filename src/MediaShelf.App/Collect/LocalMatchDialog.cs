using MediaShelf.Collecting;
using System.Windows;
using System.Windows.Controls;

namespace MediaShelf.App.Collect;

/// <summary>保存先フォルダに既にあった動画の一覧。チェックしたものは保存履歴に記録してダウンロードしない。</summary>
static class LocalMatchDialog
{
    public enum Choice { Cancel, SkipChecked, DownloadAll }

    public sealed class Row(string videoId, string title, string path, bool byId)
    {
        public string VideoId { get; } = videoId;
        public string Title { get; } = title;
        public string Path { get; } = path;
        public bool Checked { get; set; } = true;
        public string How { get; } = byId ? "動画IDで一致" : "ファイル名で一致";
    }

    /// <param name="downloading">この操作でダウンロードしようとしている本数。0 なら照合だけ（記録するかどうか）。</param>
    public static Choice Show(Window? owner, IReadOnlyList<Row> rows, int downloading)
    {
        var header = new TextBlock
        {
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 0, 0, 8),
            Text = $"保存先フォルダに、既にあると思われる動画が {rows.Count}本 見つかりました。\n"
                 + "チェックした動画は MediaShelf の保存履歴（youtube-archive.txt）に記録し、ダウンロードしません。"
                 + "別の動画を誤って一致と判定している場合はチェックを外してください。",
        };

        var list = new StackPanel();
        foreach (var r in rows)
        {
            var box = new CheckBox { IsChecked = true, VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(0, 2, 6, 0) };
            box.Checked += (_, _) => r.Checked = true;
            box.Unchecked += (_, _) => r.Checked = false;
            var text = new StackPanel();
            text.Children.Add(new TextBlock { Text = r.Title, FontWeight = FontWeights.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis });
            text.Children.Add(new TextBlock
            {
                Text = $"{r.How}：{r.Path}",
                FontSize = 11,
                Opacity = 0.7,
                TextTrimming = TextTrimming.CharacterEllipsis,
                ToolTip = r.Path,
            });
            var line = new DockPanel { Margin = new Thickness(0, 0, 0, 6) };
            DockPanel.SetDock(box, Dock.Left);
            line.Children.Add(box);
            line.Children.Add(text);
            list.Children.Add(line);
        }
        var scroll = new ScrollViewer { Content = list, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };

        var all = new CheckBox { Content = "すべて選択", IsChecked = true, Margin = new Thickness(0, 0, 0, 6) };
        all.Click += (_, _) =>
        {
            foreach (var cb in list.Children.OfType<DockPanel>().Select(d => (CheckBox)d.Children[0])) cb.IsChecked = all.IsChecked == true;
        };

        var result = Choice.Cancel;
        Window? window = null;
        Button Make(string text, Choice c, bool primary = false)
        {
            var b = new Button { Content = text, Padding = new Thickness(14, 5, 14, 5), Margin = new Thickness(4, 0, 0, 0), IsDefault = primary };
            if (c == Choice.Cancel) b.IsCancel = true;
            b.Click += (_, _) => { result = c; window!.DialogResult = c != Choice.Cancel; };
            return b;
        }
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 10, 0, 0) };
        if (downloading > 0)
        {
            buttons.Children.Add(Make("チェックした分を記録して、残りを保存", Choice.SkipChecked, primary: true));
            buttons.Children.Add(Make($"照合を無視して {downloading}本すべて保存", Choice.DownloadAll));
        }
        else buttons.Children.Add(Make("チェックした分を記録", Choice.SkipChecked, primary: true));
        buttons.Children.Add(Make("キャンセル", Choice.Cancel));

        var panel = new DockPanel { Margin = new Thickness(14) };
        DockPanel.SetDock(header, Dock.Top);
        DockPanel.SetDock(all, Dock.Top);
        DockPanel.SetDock(buttons, Dock.Bottom);
        panel.Children.Add(header);
        panel.Children.Add(all);
        panel.Children.Add(buttons);
        panel.Children.Add(scroll);

        window = new Window
        {
            Title = "フォルダに既にある動画",
            Content = panel,
            Width = 760,
            Height = 520,
            Owner = owner,
            WindowStartupLocation = owner is null ? WindowStartupLocation.CenterScreen : WindowStartupLocation.CenterOwner,
            ShowInTaskbar = false,
        };
        DialogTheme.Apply(window);
        window.ShowDialog();
        return result;
    }
}
