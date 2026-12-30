using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;
using MediaShelf.App.ViewModels;

namespace MediaShelf.App.Create;

/// <summary>生成のコツ（2026-12-16。Kiln のガイドを、MediaShelf の呼び方に直したもの。文は guide.json）。`…` の中は等幅で見せる。</summary>
public sealed class GuidePage : UserControl, ICreatePage
{
    internal sealed record Block(string? P, string[]? List, bool Ordered, string? Prompt, string? Label, string[][]? Rows);

    internal sealed record Card(string Title, Block[] Blocks);

    internal sealed record Part(string Id, string Label, string Lead, Card[] Cards, string? Note = null);

    private readonly ShellViewModel _shell;
    private readonly StackPanel _body = new() { Margin = new Thickness(18, 6, 18, 24), MaxWidth = 980, HorizontalAlignment = HorizontalAlignment.Left };
    private readonly ScrollViewer _scroll;

    internal static Part[] Load()
    {
        using var stream = typeof(GuidePage).Assembly.GetManifestResourceStream("MediaShelf.guide.json")!;
        return JsonSerializer.Deserialize<Part[]>(stream, JsonSerializerOptions.Web)!;
    }

    public GuidePage(ShellViewModel shell)
    {
        _shell = shell;
        Resources = new ResourceDictionary { Source = new Uri("/MediaShelf;component/Create/CreateParts.xaml", UriKind.Relative) };
        var tabs = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(18, 4, 18, 8) };
        foreach (var part in Load())
        {
            var tab = new RadioButton { Style = (Style)FindResource("PageTab"), GroupName = "GuideTabs", Content = part.Label };
            tab.Checked += (_, _) => Show(part);
            tabs.Children.Add(tab);
            _tabs[part.Id] = tab;
        }
        _scroll = new ScrollViewer { Content = _body, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Focusable = false };
        var page = new DockPanel();
        DockPanel.SetDock(tabs, Dock.Top);
        page.Children.Add(tabs);
        page.Children.Add(_scroll);
        Content = page;
        ((RadioButton)tabs.Children[0]).IsChecked = true;
    }

    private readonly Dictionary<string, RadioButton> _tabs = [];

    public void OnShown()
    {
        _shell.CreateCountText = "";
        Open(_shell.WantsGuidePart);
        _shell.WantsGuidePart = null;
    }

    /// <summary>決まった節を開く（なければ今のまま）。</summary>
    internal void Open(string? id)
    {
        if (id is not null && _tabs.TryGetValue(id, out var tab))
            tab.IsChecked = true;
    }

    private void Show(Part part)
    {
        _body.Children.Clear();
        _body.Children.Add(Text(part.Lead, "Sub", new Thickness(0, 0, 0, 12)));
        foreach (var card in part.Cards)
        {
            var inside = new StackPanel();
            inside.Children.Add(new TextBlock { Style = (Style)FindResource("Section"), Text = card.Title, Margin = new Thickness(0, 0, 0, 10) });
            foreach (var block in card.Blocks)
                inside.Children.Add(Draw(block));
            _body.Children.Add(new Border { Style = (Style)FindResource("Card"), Margin = new Thickness(0, 0, 0, 12), Child = inside });
        }
        if (part.Note is { } note)
            _body.Children.Add(Text(note, "Sub", new Thickness(0, 4, 0, 0)));
        _scroll.ScrollToTop();
    }

    private FrameworkElement Draw(Block block)
    {
        if (block.P is { } p)
            return Text(p, null, new Thickness(0, 0, 0, 10));
        if (block.Prompt is { } prompt)
        {
            var copy = new Button { Style = (Style)FindResource("SmallButton"), Content = "コピー", Margin = new Thickness(10, 0, 0, 0), VerticalAlignment = VerticalAlignment.Top };
            copy.Click += (_, _) => _shell.StatusText = CreatePages.Copy(prompt) ? "例をコピーしました" : "コピーできませんでした";
            DockPanel.SetDock(copy, Dock.Right);
            var words = new StackPanel();
            words.Children.Add(Text(block.Label ?? "", "Sub", new Thickness(0, 0, 0, 4)));
            words.Children.Add(new TextBlock { Text = prompt, FontFamily = Mono, FontSize = 13, TextWrapping = TextWrapping.Wrap });
            return new Border { CornerRadius = new CornerRadius(8), Padding = new Thickness(12, 10, 12, 10), Margin = new Thickness(0, 0, 0, 10), Background = (Brush)FindResource("Surface2Brush"), Child = new DockPanel { Children = { copy, words } } };
        }
        var grid = new Grid { Margin = new Thickness(0, 0, 0, 4) };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = block.Rows is null ? new GridLength(24) : new GridLength(190) });
        grid.ColumnDefinitions.Add(new ColumnDefinition());
        var rows = block.Rows ?? [.. (block.List ?? []).Select((l, i) => new[] { block.Ordered ? $"{i + 1}." : "・", l })];
        foreach (var row in rows)
        {
            var at = grid.RowDefinitions.Count;
            grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            for (var column = 0; column < 2; column++)
            {
                var text = Text(row[column], null, new Thickness(0, 0, column == 0 ? 12 : 0, 8));
                if (column == 0 && block.Rows is not null)
                    text.FontWeight = FontWeights.SemiBold;
                Grid.SetRow(text, at);
                Grid.SetColumn(text, column);
                grid.Children.Add(text);
            }
        }
        return grid;
    }

    private static readonly FontFamily Mono = new("Cascadia Mono, Consolas, Yu Gothic UI");

    private TextBlock Text(string text, string? style, Thickness margin)
    {
        var block = new TextBlock { FontSize = 14, LineHeight = 22, TextWrapping = TextWrapping.Wrap };
        if (style is not null)
            block.Style = (Style)FindResource(style);
        (block.Margin, block.Visibility) = (margin, Visibility.Visible); // 「Sub」は Text が空だと隠れる（ここは Inlines に入れるので、いつも空）
        var parts = text.Split('`');
        for (var i = 0; i < parts.Length; i++)
        {
            var run = new Run(parts[i]);
            if (i % 2 != 0)
            {
                run.FontFamily = Mono;
                run.SetResourceReference(TextElement.ForegroundProperty, "Accent2Brush");
            }
            block.Inlines.Add(run);
        }
        return block;
    }
}
