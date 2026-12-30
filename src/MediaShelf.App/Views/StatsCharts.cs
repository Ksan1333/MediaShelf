using System.Globalization;
using System.Windows;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using MediaShelf.App.ViewModels;

namespace MediaShelf.App.Views;

/// <summary>
/// 日ごとの濃さの表（1 年分。縦が月曜～日曜、右の端が今週）。濃さは、記録のある日の中での多さで 4 段。
/// 押すか、矢印キーで選んで Enter で、その日を知らせる。
/// </summary>
public sealed class DayGrid : FrameworkElement
{
    private const int Weeks = 53, LabelHeight = 20;

    public static readonly DependencyProperty DataProperty = DependencyProperty.Register(nameof(Data), typeof(StatsPageData), typeof(DayGrid),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender, (d, _) => ((DayGrid)d).SetSteps()));
    public static readonly DependencyProperty SelectedProperty = DependencyProperty.Register(nameof(Selected), typeof(DateOnly?), typeof(DayGrid),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));
    public static readonly DependencyProperty CommandProperty = DependencyProperty.Register(nameof(Command), typeof(ICommand), typeof(DayGrid));

    private static readonly double[] Strength = [0.28, 0.5, 0.74, 1];
    private long[] _steps = [];
    private DateOnly? _at;

    public DayGrid()
    {
        Focusable = true;
        Cursor = Cursors.Hand;
        FocusVisualStyle = null; // 選んでいる日に枠を出す
    }

    public StatsPageData? Data { get => (StatsPageData?)GetValue(DataProperty); set => SetValue(DataProperty, value); }
    public DateOnly? Selected { get => (DateOnly?)GetValue(SelectedProperty); set => SetValue(SelectedProperty, value); }
    public ICommand? Command { get => (ICommand?)GetValue(CommandProperty); set => SetValue(CommandProperty, value); }

    /// <summary>飛び抜けて多い日に合わせると、ほかが全部薄くなるので、記録のある日を 4 等分する。</summary>
    private void SetSteps()
    {
        var all = Data?.Days.Values.Where(v => v > 0).Order().ToList() ?? [];
        _steps = all.Count == 0 ? [] : [all[all.Count / 4], all[all.Count / 2], all[all.Count * 3 / 4]];
    }

    /// <summary>濃さ（0～3。記録のない日は -1）。</summary>
    internal int LevelOf(long seconds) => seconds <= 0 ? -1 : _steps.Count(s => seconds >= s);

    private static double CellOf(double width) => Math.Clamp(width / Weeks, 6, 20);

    protected override Size MeasureOverride(Size availableSize)
    {
        var width = double.IsInfinity(availableSize.Width) ? Weeks * 18 : availableSize.Width;
        return new(width, (CellOf(width) * 7) + LabelHeight);
    }

    protected override void OnRender(DrawingContext drawingContext)
    {
        drawingContext.DrawRectangle(Brushes.Transparent, null, new Rect(RenderSize)); // すき間も押せる
        if (Data is not { } data)
            return;
        var (cell, start) = (CellOf(ActualWidth), ShellViewModel.DayGridStart(data.Today));
        var (month, labelEnd) = (0, 0.0);
        for (var i = 0; start.AddDays(i) is var day && day <= data.Today; i++)
        {
            var (left, top) = (i / 7 * cell, i % 7 * cell);
            if (i % 7 == 0 && day.Month != month)
            {
                month = day.Month;
                if (day.Day <= 7 && left >= labelEnd)
                {
                    var label = ChartText.Of(this, $"{month}月");
                    drawingContext.DrawText(label, new Point(left, 0));
                    labelEnd = left + label.Width + 8;
                }
            }
            var size = Math.Max(2, Math.Round(cell) - 2);
            var box = new Rect(Math.Round(left), LabelHeight + Math.Round(top), size, size);
            drawingContext.DrawRoundedRectangle(Themes.Palette.Brush("Surface3"), null, box, 3, 3);
            if (LevelOf(data.Days.GetValueOrDefault(day)) is >= 0 and var level)
            {
                drawingContext.PushOpacity(Strength[level]);
                drawingContext.DrawRoundedRectangle(Themes.PageAccent.Brush(this, "Accent2"), null, box, 3, 3);
                drawingContext.Pop();
            }
            if (day == Selected || (IsKeyboardFocused && day == _at))
                drawingContext.DrawRoundedRectangle(null, Themes.Palette.Pen("Text", 2), box, 3, 3);
        }
    }

    internal DateOnly? DayAt(Point at)
    {
        if (Data is not { } data || at.Y < LabelHeight || at.X < 0)
            return null;
        var cell = CellOf(ActualWidth);
        var (week, row) = ((int)(at.X / cell), (int)((at.Y - LabelHeight) / cell));
        var day = ShellViewModel.DayGridStart(data.Today).AddDays((week * 7) + row);
        return row >= 7 || day > data.Today ? null : day;
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        ToolTip = DayAt(e.GetPosition(this)) is { } day && Data is { } data ? $"{day:yyyy年M月d日}　{ShellViewModel.TimeOf(data.Days.GetValueOrDefault(day))}" : null;
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonUp(e);
        if (DayAt(e.GetPosition(this)) is not { } day)
            return;
        Focus();
        Choose(day);
        e.Handled = true;
    }

    private void Choose(DateOnly day)
    {
        _at = day;
        if (Command?.CanExecute(day) == true)
            Command.Execute(day);
        InvalidateVisual();
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (Data is not { } data || Keyboard.Modifiers != ModifierKeys.None)
            return;
        var at = _at ?? Selected ?? data.Today;
        var move = e.Key switch { Key.Left => -7, Key.Right => 7, Key.Up => -1, Key.Down => 1, _ => 0 };
        if (move == 0 && e.Key is not (Key.Enter or Key.Space))
            return;
        e.Handled = true;
        if (move == 0)
            Choose(at);
        else if (at.AddDays(move) is var next && next <= data.Today && next >= ShellViewModel.DayGridStart(data.Today))
            _at = next;
        InvalidateVisual();
    }

    protected override void OnGotKeyboardFocus(KeyboardFocusChangedEventArgs e)
    {
        base.OnGotKeyboardFocus(e);
        _at ??= Selected ?? Data?.Today;
        InvalidateVisual();
    }

    protected override void OnLostKeyboardFocus(KeyboardFocusChangedEventArgs e)
    {
        base.OnLostKeyboardFocus(e);
        InvalidateVisual();
    }
}

/// <summary>時間帯ごとの棒（0～23 時）。</summary>
public sealed class HourBars : FrameworkElement
{
    private const int LabelHeight = 22;

    public static readonly DependencyProperty HoursProperty = DependencyProperty.Register(nameof(Hours), typeof(IReadOnlyList<long>), typeof(HourBars),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

    public IReadOnlyList<long>? Hours { get => (IReadOnlyList<long>?)GetValue(HoursProperty); set => SetValue(HoursProperty, value); }

    protected override void OnRender(DrawingContext drawingContext)
    {
        drawingContext.DrawRectangle(Brushes.Transparent, null, new Rect(RenderSize));
        if (Hours is not { Count: 24 } hours || ActualHeight <= LabelHeight)
            return;
        var (width, height, most) = (ActualWidth / 24, ActualHeight - LabelHeight, Math.Max(1, hours.Max()));
        for (var i = 0; i < 24; i++)
        {
            var left = Math.Round(i * width);
            if (hours[i] > 0)
            {
                var bar = Math.Max(2, Math.Round(height * hours[i] / most));
                drawingContext.DrawRoundedRectangle(Themes.PageAccent.Brush(this, "Accent2"), null, new Rect(left, height - bar, Math.Max(2, Math.Round(width) - 2), bar), 3, 3);
            }
            if (i % 6 == 0)
                drawingContext.DrawText(ChartText.Of(this, $"{i} 時"), new Point(left, height + 4));
        }
        drawingContext.DrawRectangle(Themes.Palette.Brush("Border"), null, new Rect(0, height, ActualWidth, 1));
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        var hour = (int)(e.GetPosition(this).X / Math.Max(1, ActualWidth / 24));
        ToolTip = Hours is { Count: 24 } hours && hour is >= 0 and < 24 ? $"{hour} 時台　{ShellViewModel.TimeOf(hours[hour])}" : null;
    }
}

/// <summary>グラフの中の小さい文字。</summary>
file static class ChartText
{
    public static FormattedText Of(FrameworkElement owner, string text) => new(text, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight,
        new Typeface(TextElement.GetFontFamily(owner), FontStyles.Normal, FontWeights.Normal, FontStretches.Normal), 13, Themes.Palette.Brush("SubtleText"), VisualTreeHelper.GetDpi(owner).PixelsPerDip);
}
