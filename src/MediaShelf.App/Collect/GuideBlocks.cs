using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using MediaShelf.Collecting;
using MediaShelf.Core.Catalog;

namespace MediaShelf.App.Collect;

/// <summary>お役立ち情報の本文を探す。</summary>
internal static class GuideSearch
{
    private static readonly ConditionalWeakTable<GuideBlock, string> Texts = [];

    public static string[] WordsOf(string text) => text.Nfkc().ToLowerInvariant().Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);

    public static bool Matches(GuideBlock block, string[] words)
    {
        var text = Texts.GetValue(block, b => b.AllText().Nfkc().ToLowerInvariant());
        return Array.TrueForAll(words, w => text.Contains(w, StringComparison.Ordinal));
    }

    /// <summary>言葉の入ったかたまりだけを、その見出しと一緒に残す。</summary>
    /// <param name="count">見つかった数（見出しは、その見出しだけが合ったときに数える）。</param>
    public static List<GuideBlock> Filter(IReadOnlyList<GuideBlock> blocks, string[] words, out int count)
    {
        count = 0;
        var (kept, waiting) = (new List<GuideBlock>(), new List<GuideBlock>());
        foreach (var block in blocks)
        {
            var hit = Matches(block, words);
            if (block.Kind == GuideKinds.Heading)
            {
                waiting.RemoveAll(h => h.Level >= block.Level);
                waiting.Add(block);
                if (!hit) continue;
                kept.AddRange(waiting);
                waiting.Clear();
                count++;
            }
            else if (hit)
            {
                kept.AddRange(waiting);
                waiting.Clear();
                count++;
                // 長い折りたたみは、中も合ったものだけにする
                kept.Add(block is { Kind: GuideKinds.Fold, Blocks: { } inside } && !Matches(block with { Blocks = null }, words) ? block with { Blocks = Filter(inside, words, out _) } : block);
            }
        }
        return kept;
    }
}

/// <summary>本文を描くときに使うもの。</summary>
/// <param name="Open">リンクを開く。</param>
/// <param name="Picture">絵を読む（なければ null）。</param>
/// <param name="Enlarge">絵を大きく見せる（絵の URL）。</param>
/// <param name="Opened">開いてある折りたたみ（画面の外へ出て作り直しても、開いたままにする）。</param>
/// <param name="Words">探している言葉（印を付ける。空なら、何も探していない）。</param>
internal sealed record GuideLook(Action<string> Open, Func<string, Task<ImageSource?>> Picture, Action<string> Enlarge, HashSet<GuideBlock> Opened, string[] Words);

/// <summary>本文の 1 かたまりを、アプリの見た目で描く。一覧（ListBox）の 1 行になる。</summary>
internal sealed class GuideBlockView : Decorator
{
    public static readonly DependencyProperty BlockProperty = DependencyProperty.Register(nameof(Block), typeof(GuideBlock), typeof(GuideBlockView), new(null, (d, _) => ((GuideBlockView)d).Build()));

    public static readonly DependencyProperty LookProperty = DependencyProperty.RegisterAttached("Look", typeof(GuideLook), typeof(GuideBlockView),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.Inherits, (d, _) => (d as GuideBlockView)?.Build()));

    public GuideBlock? Block { get => (GuideBlock?)GetValue(BlockProperty); set => SetValue(BlockProperty, value); }

    public static void SetLook(DependencyObject at, GuideLook? value) => at.SetValue(LookProperty, value);

    private const double Indent = 20, PictureWidth = 760;

    private void Build() => Child = Block is { } block && GetValue(LookProperty) is GuideLook look ? Make(block, look, boxed: false) : null;

    private static FrameworkElement Make(GuideBlock block, GuideLook look, bool boxed)
    {
        switch (block.Kind)
        {
            case GuideKinds.Heading:
                var heading = Text(block.Runs, look, block.Level switch { 2 when !boxed => 19, <= 3 => 16, _ => 14 });
                heading.FontWeight = FontWeights.SemiBold;
                if (block.Level != 2 || boxed)
                {
                    heading.Margin = new Thickness(0, boxed ? 2 : 14, 0, 4);
                    return heading;
                }
                var line = new Border { BorderThickness = new Thickness(0, 0, 0, 1), Padding = new Thickness(0, 0, 0, 7), Margin = new Thickness(0, 24, 0, 8), Child = heading };
                line.SetResourceReference(Border.BorderBrushProperty, "BorderBrush");
                return line;
            case GuideKinds.Item:
                var item = new DockPanel { Margin = new Thickness(block.Level * Indent, 2, 0, 2) };
                var mark = new TextBlock { Text = block.Mark ?? "・", FontSize = 14, LineHeight = 23, MinWidth = 18, Margin = new Thickness(0, 0, 4, 0) };
                mark.SetResourceReference(TextBlock.ForegroundProperty, "SubtleTextBrush");
                item.Children.Add(mark);
                item.Children.Add(Text(block.Runs, look));
                return item;
            case GuideKinds.Note:
                return Box(Stack(block, look), "WarningSoftBrush", 8);
            case GuideKinds.Card:
                return Box(Stack(block, look), "SurfaceBrush", 10);
            case GuideKinds.Fold:
                return Fold(block, look);
            case GuideKinds.Table:
                return Table(block, look);
            case GuideKinds.Picture:
                return Picture(block, look);
            case GuideKinds.Diagram:
                return Diagram(block, look);
            default:
                var text = Text(block.Runs, look);
                text.Margin = new Thickness(block.Level * Indent, 4, 0, 4);
                return text;
        }
    }

    private static Border Box(UIElement child, string brush, double corner)
    {
        var box = new Border { CornerRadius = new CornerRadius(corner), Padding = new Thickness(16, 10, 16, 10), Margin = new Thickness(0, 5, 0, 7), Child = child };
        box.SetResourceReference(Border.BackgroundProperty, brush);
        return box;
    }

    private static StackPanel Stack(GuideBlock block, GuideLook look)
    {
        var stack = new StackPanel();
        if (block.Runs is { Count: > 0 } && block.Kind != GuideKinds.Fold)
            stack.Children.Add(Text(block.Runs, look));
        foreach (var child in block.Blocks ?? [])
            stack.Children.Add(Make(child, look, boxed: true));
        return stack;
    }

    private static TextBlock Text(IReadOnlyList<GuideRun>? runs, GuideLook look, double size = 14)
    {
        var text = new TextBlock { FontSize = size, LineHeight = Math.Round(size * 1.65), TextWrapping = TextWrapping.Wrap };
        text.SetResourceReference(TextBlock.ForegroundProperty, "TextBrush");
        foreach (var run in runs ?? [])
        {
            if (run.Url is not { } url)
            {
                AddMarked(text.Inlines, run, look.Words);
                continue;
            }
            var link = new Hyperlink { TextDecorations = null, ToolTip = url, Focusable = true, Cursor = Cursors.Hand };
            link.SetResourceReference(TextElement.ForegroundProperty, "Accent2Brush");
            AddMarked(link.Inlines, run, look.Words);
            link.MouseEnter += (_, _) => link.TextDecorations = TextDecorations.Underline;
            link.MouseLeave += (_, _) => link.TextDecorations = null;
            link.Click += (_, _) => look.Open(url);
            text.Inlines.Add(link);
        }
        return text;
    }

    /// <summary>文字を足す。探している言葉には、地に色を付ける。</summary>
    private static void AddMarked(InlineCollection inlines, GuideRun run, string[] words)
    {
        void Add(string text, bool marked)
        {
            var made = new Run(text);
            if (run.Bold) made.FontWeight = FontWeights.SemiBold;
            if (marked)
            {
                made.SetResourceReference(TextElement.BackgroundProperty, "WarningFillBrush");
                made.Foreground = Brushes.Black;
            }
            inlines.Add(made);
        }

        if (words.Length == 0) { Add(run.Text, false); return; }
        var at = 0;
        foreach (Match match in Regex.Matches(run.Text, string.Join('|', words.OrderByDescending(w => w.Length).Select(Regex.Escape)), RegexOptions.IgnoreCase | RegexOptions.CultureInvariant))
        {
            if (match.Index > at) Add(run.Text[at..match.Index], false);
            Add(match.Value, true);
            at = match.Index + match.Length;
        }
        if (at < run.Text.Length) Add(run.Text[at..], false);
    }

    private static StackPanel Fold(GuideBlock block, GuideLook look)
    {
        var arrow = new TextBlock { Text = "\uE76C", FontSize = 11, Margin = new Thickness(0, 1, 9, 0), VerticalAlignment = VerticalAlignment.Center };
        arrow.SetResourceReference(TextBlock.FontFamilyProperty, "IconFont");
        arrow.SetResourceReference(TextBlock.ForegroundProperty, "SubtleTextBrush");
        var name = Text([.. (block.Runs ?? []).Select(r => r with { Url = null })], look);
        name.FontWeight = FontWeights.SemiBold;
        var head = new DockPanel();
        head.Children.Add(arrow);
        head.Children.Add(name);
        var button = new ToggleButton { Content = head, HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Left, Cursor = Cursors.Hand };
        button.SetResourceReference(StyleProperty, "GuideFoldButton");
        System.Windows.Automation.AutomationProperties.SetName(button, block.Text);
        var stack = new StackPanel { Margin = new Thickness(0, 2, 0, 2) };
        stack.Children.Add(button);
        void Show(bool open)
        {
            arrow.Text = open ? "\uE70D" : "\uE76C";
            if (open && stack.Children.Count == 1)
            {
                var inside = Stack(block, look);
                inside.Margin = new Thickness(22, 0, 0, 6);
                stack.Children.Add(inside);
            }
            else if (!open && stack.Children.Count > 1)
                stack.Children.RemoveAt(1);
        }
        button.IsChecked = look.Opened.Contains(block) || look.Words.Length > 0 && GuideSearch.Matches(block, look.Words);
        Show(button.IsChecked == true);
        button.Click += (_, _) =>
        {
            if (button.IsChecked == true) look.Opened.Add(block); else look.Opened.Remove(block);
            Show(button.IsChecked == true);
        };
        return stack;
    }

    private static Border Table(GuideBlock block, GuideLook look)
    {
        var grid = new Grid();
        var taken = new HashSet<(int Row, int Column)>();
        var widths = new List<double>();
        var rows = block.Rows ?? [];
        for (var row = 0; row < rows.Count; row++)
        {
            grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            var column = 0;
            foreach (var cell in rows[row])
            {
                while (taken.Contains((row, column))) column++;
                for (var down = 0; down < cell.Down; down++)
                    for (var across = 0; across < cell.Across; across++)
                        taken.Add((row + down, column + across));
                while (widths.Count < column + cell.Across) widths.Add(4);
                if (cell.Across == 1)
                    widths[column] = Math.Max(widths[column], Math.Min(36, cell.Runs.Sum(r => r.Text.Length)));
                var text = Text(cell.Runs, look);
                if (cell.Head) text.FontWeight = FontWeights.SemiBold;
                var frame = new Border { Padding = new Thickness(11, 6, 11, 6), BorderThickness = new Thickness(0, 0, 1, 1), Child = text };
                frame.SetResourceReference(Border.BorderBrushProperty, "BorderBrush");
                if (cell.Head) frame.SetResourceReference(Border.BackgroundProperty, "SurfaceBrush");
                Grid.SetRow(frame, row);
                Grid.SetColumn(frame, column);
                Grid.SetColumnSpan(frame, cell.Across);
                Grid.SetRowSpan(frame, Math.Min(cell.Down, rows.Count - row));
                grid.Children.Add(frame);
                column += cell.Across;
            }
        }
        foreach (var width in widths)
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(Math.Sqrt(width), GridUnitType.Star), MinWidth = 60 });
        var border = new Border { BorderThickness = new Thickness(1, 1, 0, 0), Margin = new Thickness(0, 6, 0, 10), Child = grid };
        border.SetResourceReference(Border.BorderBrushProperty, "BorderBrush");
        return border;
    }

    private static StackPanel Picture(GuideBlock block, GuideLook look)
    {
        var stack = new StackPanel { Margin = new Thickness(0, 8, 0, 10), HorizontalAlignment = HorizontalAlignment.Left, MaxWidth = PictureWidth };
        var image = new Image { Stretch = Stretch.Uniform, StretchDirection = StretchDirection.DownOnly, HorizontalAlignment = HorizontalAlignment.Left, Cursor = Cursors.Hand, ToolTip = "押すと大きく見る", MinHeight = 60 };
        RenderOptions.SetBitmapScalingMode(image, BitmapScalingMode.HighQuality);
        System.Windows.Automation.AutomationProperties.SetName(image, block.Alt ?? block.Text);
        image.MouseLeftButtonUp += (_, e) => { look.Enlarge(block.Image!); e.Handled = true; };
        stack.Children.Add(image);
        if (block.Runs is { Count: > 0 })
        {
            var caption = Text(block.Runs, look, 13);
            caption.Margin = new Thickness(0, 5, 0, 0);
            caption.SetResourceReference(TextBlock.ForegroundProperty, "SubtleTextBrush");
            stack.Children.Add(caption);
        }
        _ = ShowAsync();
        return stack;

        async Task ShowAsync()
        {
            if (await look.Picture(block.Image!) is { } source)
            {
                (image.Source, image.MinHeight) = (source, 0);
                return;
            }
            // 取れなかった絵は、説明の文を出す
            image.Visibility = Visibility.Collapsed;
            if (block.Alt is { Length: > 0 } alt)
                stack.Children.Insert(0, Box(Text([new("（絵）" + alt)], look, 13), "SurfaceBrush", 8));
        }
    }

    /// <summary>元のページにしかない図（動く地図など）。</summary>
    private static Border Diagram(GuideBlock block, GuideLook look)
    {
        var icon = new TextBlock { Text = "\uE707", FontSize = 18, Margin = new Thickness(0, 0, 12, 0), VerticalAlignment = VerticalAlignment.Center };
        icon.SetResourceReference(TextBlock.FontFamilyProperty, "IconFont");
        icon.SetResourceReference(TextBlock.ForegroundProperty, "SubtleTextBrush");
        var open = new Button { Content = "元のページで見る", Margin = new Thickness(12, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
        open.SetResourceReference(StyleProperty, "PillButton");
        open.Click += (_, _) => look.Open(block.Url!);
        DockPanel.SetDock(open, Dock.Right);
        var panel = new DockPanel();
        panel.Children.Add(icon);
        panel.Children.Add(open);
        panel.Children.Add(Text(block.Runs, look));
        return Box(panel, "SurfaceBrush", 10);
    }
}
