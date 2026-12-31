using System.IO;
using System.Windows;
using System.Windows.Controls;
using CommunityToolkit.Mvvm.ComponentModel;
using MediaShelf.App.ViewModels;

namespace MediaShelf.App.Collect;

/// <summary>もう持っている作品 1 件（手元とサイトを比べる行）。</summary>
internal sealed partial class OwnedRow(SiteFound item, OwnedCopy mine, SiteCopy site, bool picks) : ObservableObject
{
    public SiteFound Item => item;
    public OwnedCopy Mine => mine;
    public SiteCopy Site { get; private set; } = site;

    /// <summary>もう一度保存する。はじめは、違うものだと分かったときだけ選んでおく。</summary>
    [ObservableProperty]
    public partial bool IsChosen { get; set; } = OwnedCompare.DifferenceOf(mine, site) is not null;

    /// <summary>容量を調べているところ。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SiteSize))]
    public partial bool IsMeasuring { get; set; }

    /// <summary>容量を調べ終えた（分からなかったときも）。</summary>
    public bool IsMeasured { get; private set; } = site.Size is not null;

    public string Title => item.Title ?? item.Id;
    public Visibility PickVisibility => picks ? Visibility.Visible : Visibility.Collapsed;
    public string Reason => mine.SameNumber ? mine.Path is null ? "前に保存した・今はない" : "保存済み" : mine.More > 0 ? $"同じ題名（{mine.More + 1} 件）" : "同じ題名";
    public string? Difference => OwnedCompare.DifferenceOf(mine, Site);
    public Visibility DifferenceVisibility => Difference is null ? Visibility.Collapsed : Visibility.Visible;

    public string MineLength => LengthText(mine.Length, mine.Pages);
    public string MineSize => mine.Size is { } size ? WorkRow.FormatSize(size) : "―";
    public string? MinePath => mine.Path;
    public string MinePlace => mine.Path is null ? "移したか、消したようです" : Path.Combine(Path.GetFileName(Path.GetDirectoryName(mine.Path)) ?? "", Path.GetFileName(mine.Path));

    public string SiteLength => LengthText(Site.Length, Site.Pages);
    public string SiteSize => Site.Size is { } size ? WorkRow.FormatSize(size) : IsMeasuring ? "調べています…" : IsMeasured ? "分かりません" : "―";
    public string SiteNote => string.Join("・", new[] { Site.Quality > 0 ? $"{Site.Quality}p" : "", OwnedCompare.SizeNote(mine.Size, Site.Size) }.Where(t => t.Length > 0));

    /// <summary>サイトで調べたものを入れる（分からなかったところは、前のまま）。</summary>
    public void Learn(SiteCopy? found)
    {
        IsMeasured = true;
        if (found is not null)
            Site = new(found.Length ?? Site.Length, found.Pages ?? Site.Pages, found.Size ?? Site.Size, found.Quality > 0 ? found.Quality : Site.Quality);
        IsMeasuring = false;
        OnPropertyChanged(string.Empty);
    }

    private static string LengthText(TimeSpan? length, int? pages) => length is { } l ? PlayerViewModel.Clock(l.TotalSeconds) : pages is { } p ? $"{p:N0} ページ" : "―";
}

/// <summary>もう持っている作品を、もう一度保存するか聞く窓（2027-01-01 ユーザー希望。容量・長さを比べる。全部保存のときも聞く）。</summary>
internal sealed partial class OwnedPanel : UserControl
{
    private readonly IReadOnlyList<OwnedRow> _rows;
    private readonly int _fresh;
    private readonly bool _picks;
    private readonly Func<OwnedRow, CancellationToken, Task<SiteCopy?>>? _measure;
    private readonly CancellationTokenSource _closed = new();

    /// <summary>「保存する」で true、「やめる」で false。</summary>
    public event Action<bool>? Closed;

    /// <param name="fresh">一緒に保存する、まだ持っていないものの数。</param>
    /// <param name="picks">一覧から選ぶ（false なら、1 件をもう一度保存するかだけを聞く）。</param>
    /// <param name="measure">サイトの容量などを 1 件調べる（調べられないサイトなら null）。</param>
    public OwnedPanel(string header, IReadOnlyList<OwnedRow> rows, int fresh, bool picks, Func<OwnedRow, CancellationToken, Task<SiteCopy?>>? measure)
    {
        InitializeComponent();
        (_rows, _fresh, _picks, _measure) = (rows, fresh, picks, measure);
        Header.Text = header;
        Rows.ItemsSource = rows;
        Tools.Visibility = picks ? Visibility.Visible : Visibility.Collapsed;
        MeasureButton.Visibility = measure is null ? Visibility.Collapsed : Visibility.Visible;
        if (measure is null)
            Note.Text += "\nサイトの容量は、保存するまで分かりません。";
        SaveButton.IsDefault = picks;
        CancelButton.IsDefault = !picks; // 続けて Enter を押して、二重に保存しないように
        foreach (var row in rows)
            row.PropertyChanged += (_, e) => { if (e.PropertyName == nameof(OwnedRow.IsChosen)) ShowCount(); };
        ShowCount();
        if (!picks && measure is not null)
            Measuring = MeasureAsync();
    }

    /// <summary>容量を調べている仕事（テスト用）。</summary>
    internal Task Measuring { get; private set; } = Task.CompletedTask;

    public IReadOnlyList<OwnedRow> Chosen => _picks ? [.. _rows.Where(r => r.IsChosen)] : _rows;

    private void ShowCount()
    {
        var count = _rows.Count(r => r.IsChosen);
        SaveButton.Content = !_picks ? "もう一度保存する"
            : _fresh == 0 ? $"選んだ {count:N0} 件を保存する" : count == 0 ? $"新しい {_fresh:N0} 件だけ保存する" : $"新しい {_fresh:N0} 件と、選んだ {count:N0} 件を保存する";
        SaveButton.IsEnabled = !_picks || _fresh + count > 0;
        All.IsChecked = count == _rows.Count;
    }

    private void OnAll(object sender, RoutedEventArgs e)
    {
        var on = All.IsChecked == true;
        foreach (var row in _rows)
            row.IsChosen = on;
    }

    private void OnMeasure(object sender, RoutedEventArgs e)
    {
        MeasureButton.IsEnabled = false;
        Measuring = MeasureAsync();
    }

    /// <summary>上から 1 件ずつ、間をあけて調べる。窓を閉じたら止める。</summary>
    private async Task MeasureAsync()
    {
        var first = true;
        foreach (var row in _rows.Where(r => !r.IsMeasured))
        {
            if (_closed.IsCancellationRequested)
                return;
            row.IsMeasuring = true;
            try
            {
                if (!first)
                    await Task.Delay(TimeSpan.FromSeconds(1.5), _closed.Token);
                first = false;
                row.Learn(await _measure!(row, _closed.Token));
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }

    private void OnSave(object sender, RoutedEventArgs e) => Close(true);

    private void OnCancel(object sender, RoutedEventArgs e) => Close(false);

    private void Close(bool save)
    {
        _closed.Cancel();
        Closed?.Invoke(save);
    }

    /// <summary>窓を出して、もう一度保存するものを返す（やめたら null）。</summary>
    public static IReadOnlyList<OwnedRow>? Ask(Window? owner, OwnedPanel panel)
    {
        var window = CreateWindow(owner, panel);
        panel.Closed += save => window.DialogResult = save;
        window.Closed += (_, _) => panel._closed.Cancel();
        return window.ShowDialog() == true ? panel.Chosen : null;
    }

    private static Window CreateWindow(Window? owner, OwnedPanel panel)
    {
        var window = new Window
        {
            Title = panel._picks ? "MediaShelf - 全部保存" : "MediaShelf - もう持っています", Content = panel, Owner = owner,
            Width = panel._picks ? 860 : 720, MinWidth = 560, MinHeight = 220, ShowInTaskbar = false,
            WindowStartupLocation = owner is null ? WindowStartupLocation.CenterScreen : WindowStartupLocation.CenterOwner,
        };
        if (panel._picks)
            window.Height = Math.Min(680, 260 + panel._rows.Count * 92);
        else
            window.SizeToContent = SizeToContent.Height;
        DialogTheme.Apply(window);
        return window;
    }

    /// <summary>見本の画面を描くための窓（題名・場所はすべて架空）。</summary>
    internal static Window CreateSample(bool picks)
    {
        const long mb = 1024 * 1024;
        static SiteFound Item(string id, string title) => new(id, "https://example.com/" + id, title);
        OwnedRow Row(string id, string title, OwnedCopy mine, SiteCopy site) => new(Item(id, title), mine, site, picks);
        List<OwnedRow> rows =
        [
            Row("1", "架空の動画 夜の散歩", new(@"E:\架空\作者^架空の作者\架空の動画 夜の散歩.mp4", true, 182 * mb, TimeSpan.FromSeconds(201)), new(TimeSpan.FromSeconds(201), null, 241 * mb, 1080)),
            Row("2", "架空の動画 とても長い題名のときは、窓の幅に収まる所までを出して、残りは乗せたときに見せます（完全版）", new(@"E:\架空\動画\架空の動画.mp4", false, 96 * mb, TimeSpan.FromSeconds(75), null, 1), new(TimeSpan.FromSeconds(312))),
            Row("3", "架空の動画 消したもの", new(null, true), new(TimeSpan.FromSeconds(60))),
            Row("4", "架空の漫画", new(@"E:\架空\作者^架空の作者\架空の漫画.pdf", false, 48 * mb, null, 24), new(null, 32)),
        ];
        var panel = picks ? new OwnedPanel("「架空の作者」の作品が 120 件見つかりました（保存待ち 2 件）。\nこのうち 4 件は、もう持っているか、同じ題名のものが手元にあります。もう一度保存するものだけ選んでください。", rows, 114, true, (_, _) => Task.FromResult<SiteCopy?>(null))
            : new OwnedPanel("この作品は、もう持っているようです。もう一度保存しますか？", rows[..1], 0, false, null);
        var window = CreateWindow(null, panel);
        panel.Width = window.Width - 16;
        if (picks) panel.Height = 560;
        return window;
    }
}
