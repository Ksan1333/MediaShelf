using System.Data.Common;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using MediaShelf.App.ViewModels;
using MediaShelf.Creating;

namespace MediaShelf.App.Create;

/// <summary>「生成結果」の上に重ねる、未評価の仕分け。付けたら次の 1 枚を出す。一覧は、終わったときに 1 回だけ読み直す。</summary>
public partial class ResultDeck : UserControl
{
    /// <summary>これだけ横へ動かして放すと、付ける。</summary>
    private const double Far = 110;

    private readonly ShellViewModel _shell;
    private readonly CreateHub _hub;
    private readonly List<KilnImage> _waiting;
    private readonly Stack<(KilnImage Image, string Level)> _done = new();
    private readonly Dictionary<long, Task<ImageSource?>> _pictures = [];
    private Point? _from;
    private bool _busy;

    internal ResultDeck(ShellViewModel shell, CreateHub hub, IReadOnlyList<KilnImage> waiting)
    {
        InitializeComponent();
        (_shell, _hub, _waiting) = (shell, hub, [.. waiting]);
        foreach (var level in ResultJudge.Levels)
        {
            var arrow = level.Key switch { Key.Left => "←", Key.Right => "→", Key.Up => "↑", _ => "↓" };
            var button = new Button { Style = (Style)FindResource("JudgeButton"), Content = new TextBlock { Text = $"{arrow}  {level.Label}", HorizontalAlignment = HorizontalAlignment.Center }, ToolTip = level.Rating == 0 ? "生成結果から外します。ファイルは残り、「除外」から戻せます" : $"★{level.Rating} を付けます" };
            System.Windows.Automation.AutomationProperties.SetName(button, level.Label);
            button.Click += (_, _) => Writing = JudgeAsync(level.Id);
            Buttons.Children.Add(button);
        }
        Show();
    }

    /// <summary>終わる（一覧に戻る）。</summary>
    internal event Action? Closed;

    /// <summary>1 枚でも付けたか（付けて戻したものも、一覧を読み直す）。</summary>
    internal bool HasJudged { get; private set; }

    internal KilnImage? Current => _waiting.Count > 0 ? _waiting[0] : null;

    internal int Left => _waiting.Count;

    /// <summary>今の絵を読み終えるまで（テスト・見本の絵）。</summary>
    internal Task PictureLoading { get; private set; } = Task.CompletedTask;

    /// <summary>付ける・戻すのを書き終えるまで（テスト）。</summary>
    internal Task Writing { get; private set; } = Task.CompletedTask;

    private void Show()
    {
        LeftText.Text = Current is null ? "未評価の仕分け" : $"未評価の仕分け　残り {_waiting.Count:N0} 枚";
        UndoButton.IsEnabled = _done.Count > 0;
        Move(0);
        Card.Visibility = AboutText.Visibility = Current is null ? Visibility.Collapsed : Visibility.Visible;
        Done.Visibility = Current is null ? Visibility.Visible : Visibility.Collapsed;
        foreach (UIElement button in Buttons.Children)
            button.IsEnabled = Current is not null;
        DoneText.Text = _done.Count == 0 ? "★を付けていない画像はありません。" : string.Join("・", ResultJudge.Levels.Select(l => (l.Label, Count: _done.Count(d => d.Level == l.Id))).Where(l => l.Count > 0).Select(l => $"{l.Label} {l.Count:N0} 枚"));
        if (Current is not { } image)
            return;
        AboutText.Text = $"{CreatePages.Short(image.Checkpoint)}・{CreatePages.When(image.CreatedAt)}";
        PlaceCard();
        PictureLoading = ShowPictureAsync(image);
    }

    private async Task ShowPictureAsync(KilnImage image)
    {
        Pic.Background = null;
        var picture = await PictureOf(image);
        if (ReferenceEquals(Current, image))
            Pic.Background = picture is null ? null : new ImageBrush(picture) { Stretch = Stretch.UniformToFill };
        foreach (var next in _waiting.Skip(1).Take(2)) // 次の絵を先に読んで、待たせない
            _ = PictureOf(next);
    }

    private Task<ImageSource?> PictureOf(KilnImage image)
    {
        if (_pictures.TryGetValue(image.Id, out var found))
            return found;
        if (_pictures.Count > 12)
            foreach (var old in _pictures.Keys.Where(id => !_waiting.Take(4).Any(w => w.Id == id)).ToList())
                _pictures.Remove(old);
        return _pictures[image.Id] = Task.Run(() => Collect.SitePicture.Load(image.Path, 1400));
    }

    private void OnStageSize(object sender, SizeChangedEventArgs e) => PlaceCard();

    private void PlaceCard()
    {
        if (Current is not { } image || Stage.ActualWidth < 40 || Stage.ActualHeight < 40)
            return;
        var ratio = image.Width > 0 && image.Height > 0 ? (double)image.Width / image.Height : 1;
        var height = Math.Min(Stage.ActualHeight - 8, (Stage.ActualWidth - 80) / ratio);
        (Card.Width, Card.Height) = (Math.Max(40, height * ratio), Math.Max(40, height));
    }

    // ---- 付ける・戻す ----

    internal async Task JudgeAsync(string level)
    {
        if (_busy || Current is not { } image)
            return;
        if (!await WriteAsync(image, level))
            return;
        HasJudged = true;
        _waiting.Remove(image);
        _done.Push((image, level));
        Show();
    }

    internal async Task UndoAsync()
    {
        if (_busy || _done.Count == 0 || !await WriteAsync(_done.Peek().Image, ResultJudge.Undo))
            return;
        _waiting.Insert(0, _done.Pop().Image);
        Show();
    }

    private async Task<bool> WriteAsync(KilnImage image, string level)
    {
        _busy = true;
        try
        {
            if (await Task.Run(() => ResultJudge.Apply(_hub.Store, image.Id, level)))
            {
                GoodPrompts.Rated(_hub, [image.Id], ResultJudge.RatingOf(level));
                return true;
            }
            _shell.StatusText = "この画像の記録が見つかりません";
        }
        catch (DbException e) { _shell.StatusText = "評価を保存できませんでした: " + e.Message; }
        finally { _busy = false; }
        Move(0);
        return false;
    }

    private void OnUndo(object sender, RoutedEventArgs e) => Writing = UndoAsync();

    private void OnClose(object sender, RoutedEventArgs e) => Closed?.Invoke();

    private void OnKey(object sender, KeyEventArgs e)
    {
        if (Keyboard.Modifiers is ModifierKeys.None or ModifierKeys.Control)
            e.Handled = HandleKey(e.Key, Keyboard.Modifiers == ModifierKeys.Control);
    }

    internal bool HandleKey(Key key, bool ctrl = false)
    {
        if (key == Key.Z)
            Writing = UndoAsync();
        else if (ctrl)
            return false;
        else if (key == Key.Escape)
            Closed?.Invoke();
        else if (ResultJudge.Levels.FirstOrDefault(l => l.Key == key) is { } level)
            Writing = JudgeAsync(level.Id);
        else
            return false;
        return true;
    }

    // ---- 払う（マウス・タッチ） ----

    private void OnCardDown(object sender, MouseButtonEventArgs e)
    {
        Focus();
        _from = e.GetPosition(Stage);
        Card.CaptureMouse();
        e.Handled = true;
    }

    private void OnCardMove(object sender, MouseEventArgs e)
    {
        if (_from is { } from)
            Move(e.GetPosition(Stage).X - from.X);
    }

    private void OnCardUp(object sender, MouseButtonEventArgs e)
    {
        if (_from is not { } from)
            return;
        var moved = e.GetPosition(Stage).X - from.X;
        _from = null;
        Card.ReleaseMouseCapture();
        Release(moved);
    }

    private void OnCardLost(object sender, MouseEventArgs e)
    {
        if (_from is null)
            return;
        _from = null;
        Move(0);
    }

    internal void Release(double moved)
    {
        if (Math.Abs(moved) < Far)
            Move(0);
        else
            Writing = JudgeAsync(moved < 0 ? "soso" : "good");
    }

    /// <summary>絵を横へずらして傾け、放すと付く段を出す。</summary>
    private void Move(double x)
    {
        (Slide.X, Turn.Angle) = (x, Math.Clamp(x / 28, -12, 12));
        Stamp.Opacity = Math.Clamp((Math.Abs(x) - 24) / (Far - 24), 0, 1);
        StampText.Text = ResultJudge.Levels.First(l => l.Id == (x < 0 ? "soso" : "good")).Label;
    }
}
