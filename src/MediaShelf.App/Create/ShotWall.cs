using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using MediaShelf.App.Collect.Downloads;
using MediaShelf.App.ViewModels;

namespace MediaShelf.App.Create;

/// <summary>並べる絵 1 枚（File は絵を作るファイル、Shown は押したときに開くファイル）。Ratio が 0 なら、絵を読んでから決める。</summary>
internal sealed record Shot(string File, string Shown, double Ratio, string Tip)
{
    public static Shot Of(ResultItem item) => new(item.PictureFile, item.Shown, item.Ratio, item.Title);
}

/// <summary>絵を切らずに、段の幅をそろえて並べる（2026-12-16 ユーザー「作る関係の画面が何だか見にくい」）。押すとビューアで開く。生成の画面・進み具合の欄・プロンプトの画面で使う。</summary>
internal sealed class ShotWall : Panel
{
    private readonly ShellViewModel _shell;
    private readonly double _rowHeight;
    private readonly SemaphoreSlim _reading = new(4);
    private readonly Dictionary<string, (Shot Shot, Button Tile)> _made = new(StringComparer.OrdinalIgnoreCase);
    private List<double> _ratios = [];

    /// <param name="owner">CreateParts.xaml を読んでいる画面。</param>
    /// <param name="rowHeight">1 段の高さの目安。</param>
    /// <param name="label">ビューアで開いたときの、並びの呼び名。</param>
    public ShotWall(FrameworkElement owner, ShellViewModel shell, double rowHeight, string label = ResultsName) =>
        (_shell, _rowHeight, _label, _style) = (shell, rowHeight, label, (Style)owner.FindResource("Tile"));

    private const string ResultsName = "生成結果";

    private readonly string _label;

    private readonly Style _style;

    /// <summary>絵の読み込み（テスト・見本の画面）。</summary>
    internal Task Loading => Task.WhenAll(_loads);

    private readonly List<Task> _loads = [];

    public IReadOnlyList<Shot> Shots { get; private set; } = [];

    /// <summary>並べ直す。前からある絵は、読み直さずに使う。</summary>
    public void Show(IEnumerable<Shot> shots)
    {
        Shots = [.. shots.DistinctBy(s => s.File, StringComparer.OrdinalIgnoreCase)];
        foreach (var gone in _made.Keys.Except(Shots.Select(s => s.File), StringComparer.OrdinalIgnoreCase).ToList())
            _made.Remove(gone);
        InternalChildren.Clear();
        var blur = CreatePages.Blur(_shell);
        foreach (var shot in Shots)
        {
            if (!_made.TryGetValue(shot.File, out var made))
            {
                made = (shot, Make(shot));
                _made[shot.File] = made;
                _loads.RemoveAll(t => t.IsCompleted);
                _loads.Add(LoadAsync(shot, made.Tile));
            }
            made.Tile.Effect = blur;
            InternalChildren.Add(made.Tile);
        }
        Measured();
    }

    private void Measured()
    {
        _ratios = [.. Shots.Select(s => ArrivalRows.Shape(_made[s.File].Shot.Ratio is > 0 and var r ? r : 0.7))];
        InvalidateMeasure();
    }

    private Button Make(Shot shot)
    {
        var tile = new Button { Style = _style, ToolTip = shot.Tip };
        AutomationProperties.SetName(tile, shot.Tip + "を大きく見る");
        tile.Click += (_, _) => _ = _shell.OpenArrivalsAsync(shot.Shown, [.. Shots.Select(s => s.Shown)], _label, showInfo: _label == ResultsName);
        return tile;
    }

    private async Task LoadAsync(Shot shot, Button tile)
    {
        await _reading.WaitAsync();
        BitmapSource? picture;
        try { picture = await Task.Run(() => CreatePages.Picture(_shell, shot.File)); }
        finally { _reading.Release(); }
        if (picture is null)
            return;
        tile.Background = new ImageBrush(picture) { Stretch = Stretch.UniformToFill };
        RenderOptions.SetBitmapScalingMode(tile, BitmapScalingMode.HighQuality);
        if (shot.Ratio > 0 || !_made.TryGetValue(shot.File, out var made))
            return;
        _made[shot.File] = (shot with { Ratio = (double)picture.PixelWidth / picture.PixelHeight }, made.Tile);
        if (Shots.Contains(shot))
            Measured();
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        var width = double.IsInfinity(availableSize.Width) ? 600 : Math.Floor(availableSize.Width);
        return new Size(width, Walk(width, (tile, place) => tile.Measure(place.Size)));
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        Walk(Math.Floor(finalSize.Width), (tile, place) => tile.Arrange(place));
        return finalSize;
    }

    /// <summary>1 枚ずつ場所を決めて act に渡し、全体の高さを返す。</summary>
    private double Walk(double width, Action<UIElement, Rect> act)
    {
        if (_ratios.Count == 0 || width < 40)
            return 0;
        var top = 0.0;
        foreach (var row in ArrivalRows.Break(_ratios, width, _rowHeight))
        {
            var places = ArrivalRows.Place(_ratios, row, width);
            var height = Math.Round(row.Height);
            for (var i = 0; i < row.Count; i++)
                act(InternalChildren[row.First + i], new Rect(places[i].Left, top, places[i].Width, height));
            top += height + ArrivalRows.Gap;
        }
        return top - ArrivalRows.Gap;
    }
}
