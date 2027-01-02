using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MediaShelf.App.Services;
using MediaShelf.Reading;

namespace MediaShelf.App.ViewModels;

/// <summary>
/// 表示する 1 ページ。読めないページは Image が null で、Error に理由を出す。
/// Align は見開きでの寄せ方（左のページは右へ、右のページは左へ寄せ、間にすき間を空ける）。1 枚なら中央。
/// </summary>
public sealed record PageView(int Index, string Name, ImageSource? Image, string? Error)
{
    /// <summary>動く GIF・WebP（v0.31.0。動かないものは null。Image は最初のコマ）。</summary>
    public AnimatedImage? Animation { get; init; }

    /// <summary>最初のコマの Image を出すか（動かすときは上の動かす専用の Image だけを見せる。透過する GIF で下が透けないように）。</summary>
    public Visibility StillVisibility => Animation is null ? Visibility.Visible : Visibility.Hidden;

    public HorizontalAlignment Align { get; init; } = HorizontalAlignment.Center;

    /// <summary>動画のページ（ファンサイトの投稿。2026-11-13）: 再生するファイルの場所。画像のページは null。</summary>
    public string? VideoPath { get; init; }

    public bool IsVideo => VideoPath is not null;

    /// <summary>元の画像の大きさ（v0.67.0。情報の欄に出す。縮めてデコードしても元の大きさ。PDF のように描いたページは null）。</summary>
    public (int Width, int Height)? PixelSize { get; init; }

    /// <summary>見開きの 2 枚の間のすき間（画面上の px。半分ずつ両側に付ける）。</summary>
    public const double SpreadGap = 12;

    public Thickness Gap => Align switch
    {
        HorizontalAlignment.Right => new Thickness(0, 0, SpreadGap / 2, 0),
        HorizontalAlignment.Left => new Thickness(SpreadGap / 2, 0, 0, 0),
        _ => new Thickness(0),
    };
}

/// <summary>マンガの読み方（§5.5）。見開き・右綴じ・表紙単独。</summary>
public sealed record ReaderOptions(bool Spread, bool RightToLeft, bool CoverAlone, int SlideshowSeconds = 5);

/// <summary>
/// アプリ内のビューア（§5.5 マンガ / §5.7 画像）。ページの読み出しとデコードは裏のスレッドで行い、前後のページを先読みする。
/// 本（IsBook）は見開き・綴じ方向を選べ、開いたページを続きからのために知らせる（PageChanged）。
/// 画像は 1 枚ずつで、一覧の画像を前後に移る（ページの名前が作品のタイトル）。
/// 矢印キーは綴じ方向に合わせる（右綴じでは ← が次のページ）。
/// </summary>
public sealed partial class ViewerViewModel : ObservableObject, IDisposable
{
    /// <summary>デコードする画像の長辺の上限（巨大なページでメモリを使い切らない）。</summary>
    public const int MaxDecodeSide = 8192;

    /// <summary>PDF を描画するときの長辺（ピクセル）。画面に合わせて縮めてもぼやけにくい大きさ（拡大すると描き直す。v0.36.0）。</summary>
    public const int RenderLongSide = 2400;
    private const int CacheSize = 12;
    private static readonly double[] ZoomSteps = [1, 1.25, 1.5, 2, 3, 4];

    private readonly IPageSource _source;
    private readonly string _bookTitle;
    private readonly Dictionary<int, PageView> _cache = [];
    private readonly LinkedList<int> _cacheOrder = new();
    private readonly Lock _cacheGate = new();

    /// <summary>ページは 1 つずつ読む（先読みと表示で同じページを 2 度読まない・押しっぱなしで通り過ぎたページを並べて読まない）。</summary>
    private readonly Lock _readGate = new();
    private IReadOnlyList<int[]> _spreads = [];
    private int _version;
    private bool _disposed;

    public ViewerViewModel(string title, IPageSource source, bool isBook, ReaderOptions options, int startPage = 0)
    {
        _bookTitle = title;
        _source = source;
        IsBook = isBook;
        HasVideoPages = source is IVideoPageSource videos && Enumerable.Range(0, source.Pages.Count).Any(videos.IsVideo);
        _spreadSetting = options.Spread;
        // 画像は 1 枚ずつ。読み方の設定は本のときだけ使う。動画のページのある投稿も 1 枚ずつ（動画を見開きに並べない）
        IsSpread = isBook && options.Spread && !HasVideoPages;
        IsRightToLeft = isBook && options.RightToLeft;
        CoverAlone = options.CoverAlone;
        SlideshowSeconds = SlideshowChoices.Contains(options.SlideshowSeconds) ? options.SlideshowSeconds : 5;
        Title = title;
        PageText = "";
        DisplayedPages = [];
        Relayout(startPage);
        LoadOutline();
    }

    public bool IsBook { get; }

    /// <summary>動画のページがある（ファンサイトの投稿。2026-11-13）。見開き・綴じ方向の設定は出さない。</summary>
    public bool HasVideoPages { get; }

    /// <summary>見開き・綴じ方向・表紙単独のボタンを出すか。</summary>
    public bool ShowsBookLayout => IsBook && !HasVideoPages;

    /// <summary>動画のページを開く前の見開きの設定（動画のある投稿で 1 枚ずつにしても、設定は変えない）。</summary>
    private readonly bool _spreadSetting;

    /// <summary>ZIP の中の動画を書き出す場所（ライブラリのファイルは変えない）。</summary>
    public static string VideoCacheFolder { get; set; } = Path.Combine(Path.GetTempPath(), "MediaShelf", "post-videos");

    public int PageCount => _source.Pages.Count;

    /// <summary>今の組（見開き）の番号。</summary>
    public int SpreadIndex { get; private set; }

    /// <summary>今の組の最初のページ（続きからに保存する）。</summary>
    public int CurrentPage => _spreads.Count == 0 ? 0 : _spreads[SpreadIndex][0];

    /// <summary>巻ごとの書庫をまとめた書庫の 1 巻を開いているとき、その書庫と巻の一覧（ADR 0012）。ほかの本・画像は null。</summary>
    public BookVolumeSet? Volumes { get; init; }

    /// <summary>この巻の 1 ページ目の、書庫の全体でのページ番号（続きから・しおりは全体での番号で残す。ほかの本は 0）。</summary>
    public int PageOffset { get; init; }

    /// <summary>続きからに保存するページ（まとめた書庫では全体での番号）。</summary>
    public int BookPage => PageOffset + CurrentPage;

    /// <summary>下の帯の前後のボタン（Ctrl+← / →）の名前。まとめた書庫の巻では、書庫の中の前後の巻へ移るので「巻」。</summary>
    public string StepLabel => Volumes is null ? "作品" : "巻";

    public string StepLeftToolTip => Volumes is null ? "一覧で左の作品へ（Ctrl+←。綴じ方向に合わせる）" : "左の巻へ（Ctrl+←。綴じ方向に合わせる）";

    public string StepRightToolTip => Volumes is null ? "一覧で右の作品へ（Ctrl+→。綴じ方向に合わせる）" : "右の巻へ（Ctrl+→。綴じ方向に合わせる）";

    /// <summary>表示中のページの読み込み（テスト・画面書き出しで待つ）。</summary>
    public Task LoadTask { get; private set; } = Task.CompletedTask;

    /// <summary>ページが変わった（引数はその組の最初のページ）。</summary>
    public event Action<int>? PageChanged;

    /// <summary>見開き・綴じ方向・表紙単独が変わった（設定に保存する）。</summary>
    public event Action<ReaderOptions>? OptionsChanged;

    /// <summary>前後の巻へ移る（+1 次・-1 前）。</summary>
    public event Action<int>? VolumeRequested;

    /// <summary>閉じる（Esc・閉じるボタン）。</summary>
    public event Action? CloseRequested;



    public ReaderOptions Options => new(HasVideoPages ? _spreadSetting : IsSpread, IsRightToLeft, CoverAlone, SlideshowSeconds);

    [ObservableProperty]
    public partial string Title { get; private set; }

    /// <summary>「12-13 / 200」。</summary>
    [ObservableProperty]
    public partial string PageText { get; private set; }

    /// <summary>画面に左から並べるページ（右綴じの見開きは、読む順の 1 枚目が右）。</summary>
    [ObservableProperty]
    public partial IReadOnlyList<PageView> DisplayedPages { get; private set; }

    [ObservableProperty]
    public partial bool IsSpread { get; set; }

    [ObservableProperty]
    public partial bool IsRightToLeft { get; set; }

    [ObservableProperty]
    public partial bool CoverAlone { get; set; }

    /// <summary>拡大率（1 は画面に合わせる）。</summary>
    [ObservableProperty]
    public partial double Zoom { get; private set; } = 1;

    /// <summary>回転表示（度。元ファイルは変えない。ページを移ると 0 に戻る）。</summary>
    [ObservableProperty]
    public partial int Rotation { get; private set; }

    public string DirectionText => IsRightToLeft ? "右綴じ" : "左綴じ";

    // ---- 下の送りの操作（2026-11-08 ユーザー指摘「送りボタン、シークバーが押しづらい」。それまでビューアには送りのボタンがなかった） ----

    private bool CanGoNext => SpreadIndex < _spreads.Count - 1;

    private bool CanGoPrevious => SpreadIndex > 0;

    /// <summary>左の矢印で送れるか（右綴じでは次のページ）。</summary>
    public bool CanGoLeft => IsRightToLeft ? CanGoNext : CanGoPrevious;

    /// <summary>右の矢印で送れるか（右綴じでは前のページ）。</summary>
    public bool CanGoRight => IsRightToLeft ? CanGoPrevious : CanGoNext;

    public string LeftText => IsRightToLeft ? "次のページ（←）" : "前のページ（←）";

    public string RightText => IsRightToLeft ? "前のページ（→）" : "次のページ（→）";

    public bool HasManyPages => PageCount > 1;

    /// <summary>ページのスライダーの最大（0 から数える）。</summary>
    public double PageMaximum => Math.Max(1, PageCount - 1);

    /// <summary>ページのスライダー。動かすとそのページの組を出す。</summary>
    /// <remarks>
    /// 最後の組では最後のページ（端）にする。見開きで 2-3 ページを出しているとき、組の最初のページ（2）だと
    /// 端（3）に届かなかった（2026-11-13 ユーザー指摘「1~3ページの時、2-3の画面でシークバーが端に到達しない」）。
    /// </remarks>
    public double PagePosition
    {
        get => _spreads.Count > 0 && SpreadIndex == _spreads.Count - 1 ? _spreads[SpreadIndex][^1] : CurrentPage;
        set
        {
            var page = (int)Math.Round(value);
            if (_spreads.Count > 0 && !_spreads[SpreadIndex].Contains(page))
                ShowPage(page);
        }
    }

    /// <summary>作り直したビューアに、前のビューアで出していた絵を出しておく（読み終えるまで画面が暗くならない）。</summary>
    public void KeepShowing(IReadOnlyList<PageView> pages)
    {
        if (DisplayedPages.Count == 0)
            DisplayedPages = pages;
    }

    partial void OnIsSpreadChanged(bool value) => OnOptionsChanged();

    partial void OnIsRightToLeftChanged(bool value)
    {
        OnPropertyChanged(nameof(DirectionText));
        OnPropertyChanged(nameof(LeftText));
        OnPropertyChanged(nameof(RightText));
        OnOptionsChanged();
    }

    partial void OnCoverAloneChanged(bool value) => OnOptionsChanged();

    private void OnOptionsChanged()
    {
        if (_spreads.Count == 0)
            return; // コンストラクターの中
        Relayout(CurrentPage);
        OptionsChanged?.Invoke(Options);
    }

    private void Relayout(int page)
    {
        _spreads = SpreadLayout.Build(PageCount, IsSpread, CoverAlone);
        GoTo(SpreadLayout.IndexOfPage(_spreads, page), notify: false);
    }

    private void GoTo(int spreadIndex, bool notify = true)
    {
        spreadIndex = Math.Clamp(spreadIndex, 0, Math.Max(0, _spreads.Count - 1));
        var changed = spreadIndex != SpreadIndex;
        SpreadIndex = spreadIndex;
        ResetDetail();
        Zoom = 1;
        Rotation = 0;
        var pages = _spreads.Count == 0 ? [] : _spreads[spreadIndex];
        PageText = pages.Length switch
        {
            0 => "",
            1 => $"{pages[0] + 1} / {PageCount}",
            _ => $"{pages[0] + 1}-{pages[^1] + 1} / {PageCount}",
        };
        Title = IsBook || pages.Length == 0 ? _bookTitle : _source.Pages[pages[0]];
        OnPropertyChanged(nameof(IsBookmarked));
        OnPropertyChanged(nameof(CanGoLeft));
        OnPropertyChanged(nameof(CanGoRight));
        OnPropertyChanged(nameof(PagePosition));
        var version = ++_version;
        LoadTask = ShowAsync(pages, version);
        if (notify && changed)
            PageChanged?.Invoke(CurrentPage);
    }

    /// <summary>今のページを読んでいる途中（2026-11-12。読み込み中の印を出す）。</summary>
    [ObservableProperty]
    public partial bool IsPageLoading { get; private set; }

    private async Task ShowAsync(int[] pages, int version)
    {
        IsPageLoading = true;
        var read = await Task.Run(() => pages.Select(p => Decode(p, version)).ToList());
        if (version != _version || _disposed)
            return; // 新しいページの読み込みが印を消す
        var views = read.OfType<PageView>().ToList();
        IsPageLoading = false;
        if (IsRightToLeft)
            views.Reverse();
        if (views.Count == 2)
            views = [views[0] with { Align = HorizontalAlignment.Right }, views[1] with { Align = HorizontalAlignment.Left }];
        DisplayedPages = views;
        // 次の組を先読みする（待たない）
        if (SpreadIndex + 1 < _spreads.Count)
        {
            var next = _spreads[SpreadIndex + 1];
            _ = Task.Run(() =>
            {
                foreach (var page in next)
                    Decode(page, version);
            });
        }
    }

    /// <summary>ページを読んで画像にする（裏のスレッド）。読めなければ理由付きのページを返す。順番を待つ間に別のページへ移ったら、読まずに null。</summary>
    private PageView? Decode(int page, int version)
    {
        lock (_readGate)
            return version != Volatile.Read(ref _version) || _disposed ? null : Decode(page);
    }

    private PageView Decode(int page)
    {
        lock (_cacheGate)
        {
            if (_cache.TryGetValue(page, out var cached))
                return cached;
        }
        var name = _source.Pages[page];
        PageView view;
        try
        {
            view = _source is IVideoPageSource videos && videos.IsVideo(page) ? new PageView(page, name, null, null) { VideoPath = videos.VideoFile(page, VideoCacheFolder) }
                : _source is IRenderedPageSource rendered ? new PageView(page, name, ToImage(rendered.RenderPage(page, RenderLongSide)), null)
                : DecodePage(page, name, _source.ReadPage(page));
        }
        catch (Exception ex)
        {
            // 壊れた画像は、どの例外になるか決まっていない。たまたま読めなかっただけのこともあるので、覚えずに、開き直したら読み直す
            return new PageView(page, name, null, ex is ReadingException ? ex.Message : $"「{Path.GetFileName(name)}」は画像として読めません");
        }
        lock (_cacheGate)
        {
            _cache[page] = view;
            _cacheOrder.Remove(page);
            _cacheOrder.AddLast(page);
            while (_cacheOrder.Count > CacheSize)
            {
                _cache.Remove(_cacheOrder.First!.Value);
                _cacheOrder.RemoveFirst();
            }
        }
        return view;
    }

    /// <summary>画像のページ。動く GIF・WebP ならコマも付ける。</summary>
    private static PageView DecodePage(int page, string name, byte[] bytes) =>
        AnimatedImage.Decode(bytes, MaxDecodeSide) is { } animation
            ? new PageView(page, name, animation.First, null) { Animation = animation, PixelSize = ProbeSize(bytes) }
            : new PageView(page, name, DecodeImage(bytes), null) { PixelSize = ProbeSize(bytes) };

    /// <summary>画像の元の大きさ（見出しだけ読む。読めなければ null）。</summary>
    private static (int, int)? ProbeSize(byte[] bytes)
    {
        try
        {
            using var probe = new MemoryStream(bytes, writable: false);
            var frame = BitmapFrame.Create(probe, BitmapCreateOptions.DelayCreation, BitmapCacheOption.None);
            return PhotoUpright.IsSideways(PhotoUpright.Of(frame)) ? (frame.PixelHeight, frame.PixelWidth) : (frame.PixelWidth, frame.PixelHeight);
        }
        catch (Exception e) when (e is NotSupportedException or FileFormatException or ArgumentException or InvalidOperationException)
        {
            return null;
        }
    }

    /// <summary>描画済みのページ（PDF）を画像にする。</summary>
    public static BitmapSource ToImage(PageBitmap page)
    {
        var image = BitmapSource.Create(page.Width, page.Height, 96, 96, PixelFormats.Bgra32, null, page.Bgra, page.Width * 4);
        image.Freeze();
        return image;
    }

    /// <summary>画像のバイト列をデコードする。長辺が MaxDecodeSide を超えるものは縮めてデコードする。</summary>
    public static BitmapSource DecodeImage(byte[] bytes)
    {
        using var probe = new MemoryStream(bytes, writable: false);
        var frame = BitmapFrame.Create(probe, BitmapCreateOptions.DelayCreation, BitmapCacheOption.None);
        var (width, height, orientation) = (frame.PixelWidth, frame.PixelHeight, PhotoUpright.Of(frame));

        var image = new BitmapImage();
        image.BeginInit();
        image.CacheOption = BitmapCacheOption.OnLoad;
        image.StreamSource = new MemoryStream(bytes, writable: false);
        if (Math.Max(width, height) > MaxDecodeSide)
        {
            if (width >= height)
                image.DecodePixelWidth = MaxDecodeSide;
            else
                image.DecodePixelHeight = MaxDecodeSide;
        }
        image.EndInit();
        image.Freeze();
        return PhotoUpright.Apply(image, orientation);
    }

    [RelayCommand]
    public void Next() => GoTo(SpreadIndex + 1);

    [RelayCommand]
    public void Previous() => GoTo(SpreadIndex - 1);

    [RelayCommand]
    private void First() => GoTo(0);

    [RelayCommand]
    private void Last() => GoTo(_spreads.Count - 1);

    /// <summary>← / 左側のクリック。右綴じでは次のページ。</summary>
    [RelayCommand]
    public void Left()
    {
        if (IsRightToLeft)
            Next();
        else
            Previous();
    }

    /// <summary>→ / 右側のクリック。右綴じでは前のページ。</summary>
    [RelayCommand]
    public void Right()
    {
        if (IsRightToLeft)
            Previous();
        else
            Next();
    }

    /// <summary>Ctrl+← / Ctrl+→: 前後の巻（矢印の向きはページと同じく綴じ方向に合わせる）。</summary>
    [RelayCommand]
    private void VolumeLeft() => VolumeRequested?.Invoke(IsRightToLeft ? 1 : -1);

    [RelayCommand]
    private void VolumeRight() => VolumeRequested?.Invoke(IsRightToLeft ? -1 : 1);

    [RelayCommand]
    private void ZoomIn() => Zoom = ZoomSteps.FirstOrDefault(z => z > Zoom, ZoomSteps[^1]);

    [RelayCommand]
    private void ZoomOut() => Zoom = ZoomSteps.LastOrDefault(z => z < Zoom, ZoomSteps[0]);

    [RelayCommand]
    private void ResetZoom() => Zoom = 1;

    [RelayCommand]
    private void Rotate() => Rotation = (Rotation + 90) % 360;

    [RelayCommand]
    private void ToggleSpread() => IsSpread = !IsSpread;

    [RelayCommand]
    private void ToggleDirection() => IsRightToLeft = !IsRightToLeft;

    [RelayCommand]
    private void ToggleCoverAlone() => CoverAlone = !CoverAlone;

    [RelayCommand]
    private void Close() => CloseRequested?.Invoke();

    /// <summary>続きからの記録と最後に合わせた時刻（ここで送ったページを残した・スマホの記録に移った）。これより新しい記録は、ほかの端末で読んだもの。</summary>
    internal DateTime SyncedUtc { get; set; }

    /// <summary>スマホの記録に合わせて移ったまま、まだここでページを送っていない（閉じるときに書き直さない）。</summary>
    internal bool IsFollowing { get; set; }

    /// <summary>今出している組に page が入っているか（見開きなら 2 ページ）。</summary>
    internal bool Shows(int page) => _spreads.Count > 0 && _spreads[SpreadIndex].Contains(page);

    /// <summary>スマホで読んだページへ移る（読んだのはここではないので、続きからは書き直さない）。</summary>
    internal void FollowTo(int page) => GoTo(SpreadLayout.IndexOfPage(_spreads, Math.Clamp(page, 0, Math.Max(0, PageCount - 1))), notify: false);

    /// <summary>page を含む組を出す（一覧で選んだ画像へ移る）。</summary>
    public void ShowPage(int page)
    {
        for (var i = 0; i < _spreads.Count; i++)
        {
            if (_spreads[i].Contains(page))
            {
                GoTo(i);
                return;
            }
        }
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        StopSlideshow();
        _version++;
        // 画面のスレッドでは待たない: ファイルを閉じるだけでも、混んでいる外付けドライブでは何秒も止まる（2026-12-17 に 10 秒）
        if (SynchronizationContext.Current is System.Windows.Threading.DispatcherSynchronizationContext)
            _ = Task.Run(_source.Dispose);
        else
            _source.Dispose();
    }
}
