using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;

namespace MediaShelf.App.Views;

/// <summary>
/// 進み具合の棒（2026-12-23 ユーザー希望「複数のファイルを対象とする操作は２つの進捗バーを用意しよう。上がそのファイルの進捗率、下が黄色で全体の進捗率」）。
/// 1 つのものを扱う間は青の 1 本。いくつものファイルを扱う間は、全体を黄にし、ファイルの途中が分かるものは、その上に今のファイルの青い棒を足す。
/// </summary>
public sealed class ProgressBars : Grid
{
    public static readonly DependencyProperty PercentProperty = Register(nameof(Percent), typeof(double?));
    public static readonly DependencyProperty FilePercentProperty = Register(nameof(FilePercent), typeof(double?));
    public static readonly DependencyProperty IsManyProperty = Register(nameof(IsMany), typeof(bool), false);
    public static readonly DependencyProperty IsFlowingProperty = Register(nameof(IsFlowing), typeof(bool), false);

    private readonly ProgressBar _file = Bar("このファイルの進み具合"), _whole = Bar("全体の進み具合");
    private readonly TextBlock _fileName = Text("このファイル"), _wholeName = Text("全体"), _fileText = Text(), _wholeText = Text();

    public ProgressBars()
    {
        ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        ColumnDefinitions.Add(new());
        ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        RowDefinitions.Add(new() { Height = GridLength.Auto });
        RowDefinitions.Add(new() { Height = GridLength.Auto });
        UIElement[][] rows = [[_fileName, _file, _fileText], [_wholeName, _whole, _wholeText]];
        for (var row = 0; row < rows.Length; row++)
            for (var column = 0; column < rows[row].Length; column++)
            {
                SetRow(rows[row][column], row);
                SetColumn(rows[row][column], column);
                Children.Add(rows[row][column]);
            }
        foreach (var name in new[] { _fileName, _wholeName })
            name.Margin = new Thickness(0, 0, 10, 0);
        foreach (var text in new[] { _fileText, _wholeText })
            (text.MinWidth, text.TextAlignment) = (46, TextAlignment.Right); // 桁が増えても、棒の長さを変えない
        foreach (var part in new FrameworkElement[] { _fileName, _file, _fileText })
            part.Margin = new Thickness(0, 0, part.Margin.Right, 5);
        _file.SetResourceReference(ForegroundProperty, "AccentBrush");
        Show();
    }

    /// <summary>全体の進み具合（0〜100。null・負の数は分からない）。</summary>
    public double? Percent { get => (double?)GetValue(PercentProperty); set => SetValue(PercentProperty, value); }

    /// <summary>今のファイルの進み具合（0〜100。負の数は分からない。null は出さない）。</summary>
    public double? FilePercent { get => (double?)GetValue(FilePercentProperty); set => SetValue(FilePercentProperty, value); }

    /// <summary>いくつものファイルを扱っているか。</summary>
    public bool IsMany { get => (bool)GetValue(IsManyProperty); set => SetValue(IsManyProperty, value); }

    /// <summary>数えている間など、まだ割合が分からない（バーを動かし続ける）。</summary>
    public bool IsFlowing { get => (bool)GetValue(IsFlowingProperty); set => SetValue(IsFlowingProperty, value); }

    private void Show()
    {
        var known = !IsFlowing && Percent is >= 0;
        var both = known && IsMany && FilePercent is not null;
        foreach (var part in new UIElement[] { _file, _fileName, _fileText, _wholeName, _wholeText })
            part.Visibility = both ? Visibility.Visible : Visibility.Collapsed;
        Fill(_file, _fileText, both ? FilePercent : null, both);
        Fill(_whole, _wholeText, known ? Percent : null, true);
        _whole.SetResourceReference(ForegroundProperty, known && IsMany ? "WarningFillBrush" : "AccentBrush");
    }

    private static void Fill(ProgressBar bar, TextBlock text, double? percent, bool shown)
    {
        var value = percent is >= 0 and { } p ? Math.Min(100, p) : (double?)null;
        bar.IsIndeterminate = shown && value is null;
        bar.Value = value ?? 0;
        text.Text = value is { } v ? $"{Math.Floor(v):0}%" : "";
    }

    private static readonly DependencyProperty ForegroundProperty = Control.ForegroundProperty;

    private static ProgressBar Bar(string name)
    {
        var bar = new ProgressBar { VerticalAlignment = VerticalAlignment.Center };
        bar.SetResourceReference(StyleProperty, "ThinProgressBar");
        AutomationProperties.SetName(bar, name);
        return bar;
    }

    private static TextBlock Text(string text = "")
    {
        var block = new TextBlock { Text = text, FontSize = 13 };
        block.SetResourceReference(TextBlock.ForegroundProperty, "SubtleTextBrush");
        return block;
    }

    private static DependencyProperty Register(string name, Type type, object? value = null) =>
        DependencyProperty.Register(name, type, typeof(ProgressBars), new PropertyMetadata(value, (d, _) => ((ProgressBars)d).Show()));
}
