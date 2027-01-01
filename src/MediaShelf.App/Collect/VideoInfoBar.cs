using System.Windows;
using System.Windows.Controls;

namespace MediaShelf.App.Collect;

/// <summary>開いているページから読んだ情報と、それを作品に入れるボタンの段（docs/design/features/av-info.md）。</summary>
internal sealed class VideoInfoBar : Border
{
    /// <param name="work">情報を入れる作品。</param>
    /// <param name="found">ページから読めた項目と値。</param>
    /// <param name="note">まだ読めないとき・品番が違うときなどの説明。</param>
    public VideoInfoBar(string work, IReadOnlyList<(string Name, string Value)> found, string? note = null)
    {
        Margin = new Thickness(0, 0, 0, 8);
        Padding = new Thickness(14, 10, 10, 10);
        CornerRadius = new CornerRadius(8);
        SetResourceReference(BackgroundProperty, "SurfaceBrush");
        var items = new WrapPanel { Margin = new Thickness(0, 6, 0, 0) };
        foreach (var (name, value) in found)
            items.Children.Add(new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 18, 2), Children = { Text(name, "SubtleTextBrush", right: 6), Text(value, "TextBrush") } });
        var close = new Button { Content = "やめる", Margin = new Thickness(8, 0, 0, 0) };
        close.SetResourceReference(StyleProperty, "GhostButton");
        close.Click += (_, _) => Closed?.Invoke();
        var apply = new Button { Content = "この情報を入れる", IsEnabled = found.Count > 0 };
        apply.SetResourceReference(StyleProperty, "PrimaryButton");
        Apply = apply;
        apply.Click += (_, _) => Applied?.Invoke();
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(16, 0, 0, 0), Children = { apply, close } };
        DockPanel.SetDock(buttons, Dock.Right);
        var title = Text(found.Count == 0 ? $"「{work}」の情報を調べています" : $"「{work}」に、このページの情報を入れます", "TextBrush");
        title.FontWeight = FontWeights.SemiBold;
        title.MaxWidth = double.PositiveInfinity;
        var lines = new StackPanel { Children = { title } };
        if (note is not null)
        {
            var line = Text(note, found.Count == 0 ? "SubtleTextBrush" : "WarningBrush");
            (line.MaxWidth, line.TextWrapping, line.Margin) = (double.PositiveInfinity, TextWrapping.Wrap, new Thickness(0, 6, 0, 0));
            lines.Children.Add(line);
        }
        if (found.Count > 0)
            lines.Children.Add(items);
        Child = new DockPanel { Children = { buttons, lines } };
    }

    /// <summary>「この情報を入れる」（テスト用）。</summary>
    internal Button Apply { get; }

    public Action? Applied { get; init; }

    public Action? Closed { get; init; }

    private static TextBlock Text(string text, string brush, double right = 0)
    {
        var block = new TextBlock { Text = text, FontSize = 13, TextTrimming = TextTrimming.CharacterEllipsis, MaxWidth = 420, HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 0, right, 0) };
        block.SetResourceReference(TextBlock.ForegroundProperty, brush);
        return block;
    }
}
