using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Threading;
using MediaShelf.App.ViewModels;

namespace MediaShelf.App.Views;

public partial class ReadingText : UserControl
{
    public static readonly DependencyProperty TextSizeProperty = DependencyProperty.Register(
        nameof(TextSize), typeof(double), typeof(ReadingText), new PropertyMetadata(15.0, (d, _) => ((ReadingText)d).ApplySize()));

    public static readonly DependencyProperty FollowsProperty = DependencyProperty.Register(
        nameof(Follows), typeof(bool), typeof(ReadingText), new PropertyMetadata(true, (d, _) => ((ReadingText)d).OnFollowsChanged()));

    private ContentPane? _pane;
    private int[] _starts = [0];
    private ScrollViewer? _viewer;
    private bool _marking, _away, _hadSelection;
    private Point? _press;
    private int _menuLine = -1;

    public ReadingText()
    {
        InitializeComponent();
        ApplySize();
        DataContextChanged += (_, e) => Use(e.NewValue as ContentPane);
        Box.SizeChanged += (_, _) => QueueMarks();
        Box.AddHandler(ScrollViewer.ScrollChangedEvent, new ScrollChangedEventHandler((_, _) => QueueMarks()));
        Box.AddHandler(ScrollBar.ScrollEvent, new ScrollEventHandler((_, _) => LeaveLine()));
        IsVisibleChanged += (_, _) => QueueMarks();
    }

    public double TextSize
    {
        get => (double)GetValue(TextSizeProperty);
        set => SetValue(TextSizeProperty, value);
    }

    /// <summary>再生に合わせて送る。</summary>
    public bool Follows
    {
        get => (bool)GetValue(FollowsProperty);
        set => SetValue(FollowsProperty, value);
    }

    private ScrollViewer? Viewer => _viewer ??= SmoothScroll.ViewerOf(Box);

    /// <summary>字のあるところの上からの位置（テスト）。</summary>
    internal double Offset => Viewer?.VerticalOffset ?? 0;

    private void ApplySize()
    {
        Box.FontSize = TextSize;
        TextBlock.SetLineHeight(Box, Math.Round(TextSize * 1.75));
        TextBlock.SetLineStackingStrategy(Box, LineStackingStrategy.BlockLineHeight);
        QueueMarks();
    }

    private void Use(ContentPane? pane)
    {
        if (_pane is not null)
            _pane.PropertyChanged -= OnPaneChanged;
        _pane = pane;
        if (pane is not null)
            pane.PropertyChanged += OnPaneChanged;
        ShowText();
    }

    private void OnPaneChanged(object? sender, PropertyChangedEventArgs e)
    {
        switch (e.PropertyName)
        {
            case nameof(ContentPane.Text):
                ShowText();
                break;
            case nameof(ContentPane.CurrentLine) or nameof(ContentPane.CanFollow):
                FollowLine();
                QueueMarks();
                break;
            case nameof(ContentPane.Matches):
                QueueMarks();
                break;
            case nameof(ContentPane.Match):
                ShowMatch();
                QueueMarks();
                break;
        }
    }

    private void ShowText()
    {
        var text = _pane?.Text ?? "";
        var starts = new List<int> { 0 };
        for (var at = text.IndexOf('\n'); at >= 0; at = text.IndexOf('\n', at + 1))
            starts.Add(at + 1);
        _starts = [.. starts];
        if (Viewer is { } viewer)
            SmoothScroll.Stop(viewer);
        Box.Text = text;
        Box.ScrollToHome();
        _away = false;
        QueueMarks();
    }

    private int LineOf(int character)
    {
        var at = Array.BinarySearch(_starts, character);
        return at >= 0 ? at : ~at - 1;
    }

    // ---- 今の行を追う ----

    private void OnFollowsChanged()
    {
        _away = false;
        FollowLine();
        QueueMarks();
    }

    /// <summary>自分で送った: 今の行が見えている間は追い、離れたら「今の行へ」を出して止める。</summary>
    private void LeaveLine() => _away = true;

    private void FollowLine()
    {
        if (_pane is not { CurrentLine: >= 0 and var line } || !Follows || Box.ActualHeight <= 0)
            return;
        if (_away && IsInView(line))
            _away = false; // 見える所へ戻ってきた
        if (!_away)
            BringLine(line);
    }

    private bool IsInView(int line) => Place(line) is { } place && place.Bottom > 0 && place.Top < Box.ActualHeight;

    /// <summary>行の場所（この部品の中の位置）。まだ並べ終わっていなければ null。</summary>
    private Rect? Place(int line)
    {
        if (line < 0 || line >= _starts.Length)
            return null;
        var end = line + 1 < _starts.Length ? _starts[line + 1] - 1 : Box.Text.Length;
        var (top, bottom) = (Box.GetRectFromCharacterIndex(_starts[line]), Box.GetRectFromCharacterIndex(Math.Max(_starts[line], end)));
        return top.IsEmpty || bottom.IsEmpty || double.IsInfinity(top.Top) ? null : new Rect(new Point(0, top.Top), new Point(Box.ActualWidth, bottom.Bottom));
    }

    /// <summary>行を、上から 4 割の所へ送る。</summary>
    private void BringLine(int line)
    {
        if (Viewer is not { } viewer || Place(line) is not { } place)
            return;
        SmoothScroll.To(viewer, viewer.VerticalOffset + place.Top + (place.Height / 2) - (Box.ActualHeight * 0.4));
    }

    private void OnBackToLine(object sender, RoutedEventArgs e)
    {
        _away = false;
        FollowLine();
        QueueMarks();
    }

    private void ShowMatch()
    {
        if (_pane is not { Match: >= 0 and var at } pane || at >= pane.Matches.Count)
            return;
        LeaveLine();
        var line = LineOf(pane.Matches[at].Start);
        if (!IsInView(line) || Place(line) is { } place && (place.Top < 20 || place.Bottom > Box.ActualHeight - 20))
            BringLine(line);
    }

    // ---- 字の後ろの印 ----

    private void QueueMarks()
    {
        if (_marking)
            return;
        _marking = true;
        Dispatcher.BeginInvoke(DispatcherPriority.Render, () =>
        {
            _marking = false;
            DrawMarks();
        });
    }

    internal void DrawMarks()
    {
        Marks.Children.Clear();
        var line = _pane?.CurrentLine ?? -1;
        BackToLine.Visibility = _away && Follows && line >= 0 && !IsInView(line) ? Visibility.Visible : Visibility.Collapsed;
        if (_pane is null || Visibility != Visibility.Visible || Box.Text.Length == 0)
            return;
        if (line >= 0 && Place(line) is { } now && now.Bottom > 0 && now.Top < ActualHeight)
            Add(new Rect(8, now.Top - 2, Math.Max(0, Box.ActualWidth - 22), now.Height + 4), "AccentSoftBrush", 8);
        var (first, last) = (Box.GetFirstVisibleLineIndex(), Box.GetLastVisibleLineIndex());
        if (first < 0 || last < first || last >= Box.LineCount) // 並べ直す前は、見えている行の番号が行の数を超えることがある。次の描き直しを待つ
            return;
        var from = Box.GetCharacterIndexFromLineIndex(first);
        _pane.VisibleFrom = from;
        if (_pane.Matches.Count == 0)
            return;
        var found = _pane.Matches;
        var (low, high) = (0, found.Count);
        while (low < high) // 見えている所より前を飛ばす
        {
            var middle = (low + high) / 2;
            if (found[middle].Start + found[middle].Length <= from)
                low = middle + 1;
            else
                high = middle;
        }
        for (var visual = first; visual <= last; visual++)
        {
            var (start, length) = (Box.GetCharacterIndexFromLineIndex(visual), Box.GetLineLength(visual));
            for (var i = low; i < found.Count && found[i].Start < start + length; i++)
            {
                var (a, b) = (Math.Max(start, found[i].Start), Math.Min(start + length, found[i].Start + found[i].Length));
                if (a >= b)
                    continue;
                var (left, right) = (Box.GetRectFromCharacterIndex(a), Box.GetRectFromCharacterIndex(b - 1, trailingEdge: true));
                if (!left.IsEmpty && !right.IsEmpty)
                    Add(new Rect(left.Left - 1, left.Top + 1, Math.Max(2, right.Left - left.Left + 2), Math.Max(2, left.Height - 2)), i == _pane.Match ? "WarningBrush" : "AccentBrush", 3, i == _pane.Match ? 0.55 : 0.35);
            }
        }

        void Add(Rect place, string brush, double corner, double opacity = 1)
        {
            var mark = new Rectangle { Width = place.Width, Height = place.Height, RadiusX = corner, RadiusY = corner, Opacity = opacity };
            mark.SetResourceReference(Shape.FillProperty, brush);
            Canvas.SetLeft(mark, place.X);
            Canvas.SetTop(mark, place.Y);
            Marks.Children.Add(mark);
        }
    }

    // ---- 押す・選ぶ ----

    private void OnWheel(object sender, MouseWheelEventArgs e)
    {
        if (Keyboard.Modifiers == ModifierKeys.Control)
        {
            if (Window.GetWindow(this) is not null && FindOwner() is { } contents)
                (e.Delta > 0 ? contents.LargerTextCommand : contents.SmallerTextCommand).Execute(null);
            e.Handled = true;
            return;
        }
        LeaveLine();
    }

    private WorkContentsViewModel? FindOwner()
    {
        for (DependencyObject? at = this; at is not null; at = VisualTreeHelper.GetParent(at))
        {
            if (at is WorkContentsView { DataContext: WorkContentsViewModel contents })
                return contents;
        }
        return null;
    }

    private void OnPress(object sender, MouseButtonEventArgs e) => (_press, _hadSelection) = (e.ClickCount == 1 ? e.GetPosition(Box) : null, Box.SelectionLength > 0);

    private void OnRelease(object sender, MouseButtonEventArgs e)
    {
        var at = e.GetPosition(Box);
        if (_press is { } press && !_hadSelection && Box.SelectionLength == 0 && Math.Abs(at.X - press.X) < 4 && Math.Abs(at.Y - press.Y) < 4 && at.X < (Viewer?.ViewportWidth ?? double.MaxValue))
            Choose(LineAt(at));
        _press = null;
    }

    private int LineAt(Point point) => Box.GetCharacterIndexFromPoint(point, snapToText: true) is >= 0 and var at ? LineOf(at) : -1;

    /// <summary>行を押した: 時刻の付いた行なら、そこから再生する。</summary>
    internal void Choose(int line)
    {
        if (line < 0)
            return;
        _away = false;
        _pane?.ChooseLine(line);
    }

    private void OnMenuOpening(object sender, ContextMenuEventArgs e)
    {
        _menuLine = e.CursorLeft >= 0 ? LineAt(Mouse.GetPosition(Box)) : LineOf(Box.CaretIndex);
        PlayHere.Visibility = _pane is { } pane && _menuLine >= 0 && _menuLine < pane.Starts.Count && pane.Starts[_menuLine] is not null ? Visibility.Visible : Visibility.Collapsed;
        FindItem.IsEnabled = Box.SelectionLength is > 0 and < 100 && !Box.SelectedText.Contains('\n');
    }

    private void OnPlayHere(object sender, RoutedEventArgs e) => Choose(_menuLine);

    private void OnFindSelection(object sender, RoutedEventArgs e)
    {
        if (_pane is not { } pane)
            return;
        var words = Box.SelectedText;
        if (!pane.IsFinding)
            pane.ToggleFindCommand.Execute(null);
        pane.Query = words;
    }
}
