using System.Data.Common;
using System.IO;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MediaShelf.Core.Catalog;
using MediaShelf.Core.Model;
using MediaShelf.Reading;

namespace MediaShelf.App.ViewModels;

// アプリ内で開く（P2-1: マンガ ZIP/CBZ・画像フォルダーのマンガ・画像/写真、P2-2: PDF）。
// マンガは続きから（開いたページを保存）。画像は表示中の一覧の画像を前後に移る。
// 並べて表示（v0.23.0。2026-10-29 ユーザー希望）: 作品を単クリックすると一覧の右に「並べて表示」の欄を出し、マンガ・画像はそこにビューアを出す
// （それ以外は作品の情報）。ダブルクリックはビューアだけ（一覧を隠す）。ビューアだけのときは、サイドバーにメディアの一覧を出す。
// v0.27.0: 動画は並べて表示の欄にプレイヤー、音声は作品の中身（曲の一覧）を出す。動画だけのときもサイドバーにメディアの一覧（動画を含む）。
public sealed partial class ShellViewModel
{
    private ReaderOptions _readerOptions = new(true, true, true);
    private WorkRow? _viewerWork;
    private IReadOnlyList<WorkRow> _viewerImages = [];
    private Task _progressSave = Task.CompletedTask;

    /// <summary>開く操作の番号（あとから始めた読み込みが先に済んだら、古い結果は捨てる）。</summary>
    private int _viewerOpen;
    /// <summary>読み込み中の作品（同じ作品のダブルクリックは読み込みを待って「ビューアだけ」にする）。</summary>
    private string? _viewerLoadingId;
    /// <summary>読み込み中の作品を開いたら並べて出すか。</summary>
    private bool _viewerWantSplit;
    /// <summary>ビューアの動きに合わせて一覧の選択を変えている間 true（並べて表示を作り直さない）。</summary>
    private bool _syncingSelection;

    /// <summary>開いているビューア（なければ null）。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsViewerOpen), nameof(IsViewerFull), nameof(SplitViewer), nameof(FullViewer), nameof(HasSplitViewer), nameof(ShowDetailPane), nameof(IsMediaListVisible))]
    public partial ViewerViewModel? Viewer { get; private set; }

    /// <summary>ビューアを一覧の横に並べて出しているとき true（false ならビューアだけ）。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsViewerFull), nameof(SplitViewer), nameof(FullViewer), nameof(HasSplitViewer), nameof(ShowDetailPane), nameof(IsMediaListVisible))]
    public partial bool IsViewerSplit { get; private set; }

    public bool IsViewerOpen => Viewer is not null;

    /// <summary>ビューアだけを出している（サイドバーにメディアの一覧を出す）。</summary>
    public bool IsViewerFull => Viewer is not null && !IsViewerSplit;

    /// <summary>サイドバーにメディアの一覧を出す（ビューアだけ・動画だけのとき）。</summary>
    public bool IsMediaListVisible => IsViewerFull || IsVideoFull;

    public bool IsNavVisible => !IsMediaListVisible;

    public ViewerViewModel? SplitViewer => IsViewerSplit ? Viewer : null;

    public ViewerViewModel? FullViewer => IsViewerSplit ? null : Viewer;

    public bool HasSplitViewer => SplitViewer is not null;

    /// <summary>「並べて表示」の欄を出している（作品の単クリックで入り、Esc・閉じるで出る）。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowSplitPane), nameof(ShowDetailPane))]
    public partial bool IsSplitMode { get; set; }

    public bool ShowSplitPane => IsSplitMode && IsGalleryPage;

    /// <summary>右の欄に作品の情報を出す: 受信箱の「大きく表示」か、並べて表示でビューア・動画・中身で出せない作品を選んでいるとき。</summary>
    public bool ShowDetailPane => (ShowInboxPreview && !ShowSplitPane) || (ShowSplitPane && !HasSplitViewer && !HasSplitPlayer && !HasSplitContents);

    /// <summary>並べて表示の欄に出している音声の作品の中身（v0.27.0。まだ再生しない）。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasSplitContents), nameof(ShowDetailPane))]
    public partial WorkContentsViewModel? SplitContents { get; private set; }

    public bool HasSplitContents => SplitContents is not null;

    /// <summary>設定: 単クリックで並べて表示に入る（既定は入る）。</summary>
    [ObservableProperty]
    public partial bool ClickToPreview { get; set; } = true;

    partial void OnClickToPreviewChanged(bool value)
    {
        if (!value)
            IsSplitMode = false;
        SaveSettings();
    }

    /// <summary>ビューアだけのとき、サイドバーに出すメディアの一覧（表示中の一覧でアプリ内で開ける作品）。</summary>
    [ObservableProperty]
    public partial IReadOnlyList<WorkRow> ViewerItems { get; private set; } = [];

    /// <summary>ビューアで見ている作品（サイドバーの一覧で選ぶと、その作品に移る）。</summary>
    [ObservableProperty]
    public partial WorkRow? ViewerCurrent { get; set; }

    public string ViewerItemsText => $"メディア（{ViewerItems.Count:N0}）";

    partial void OnViewerItemsChanged(IReadOnlyList<WorkRow> value) => OnPropertyChanged(nameof(ViewerItemsText));

    partial void OnViewerChanged(ViewerViewModel? value)
    {
        OnPropertyChanged(nameof(IsNavVisible));
        UpdateViewerItems();
    }

    partial void OnIsViewerSplitChanged(bool value)
    {
        if (Viewer is { } viewer)
            viewer.IsSplit = value;
        OnPropertyChanged(nameof(IsNavVisible));
        UpdateViewerItems();
    }

    partial void OnIsSplitModeChanged(bool value)
    {
        if (value)
        {
            _ = UpdateSplitAsync();
            return;
        }
        if (IsSplitViewerActive)
            DisposeViewer();
        if (IsPlayerSplit)
            StopPlayer();
        ++_splitContentsOpen;
        SplitContents = null;
    }

    partial void OnViewerCurrentChanged(WorkRow? value)
    {
        NotifyActionWork();
        if (_syncingSelection || value is null)
            return;
        // サイドバーのメディアの一覧で選んだ: 動画は動画だけで再生し、マンガ・画像はビューアだけで開く
        if (IsSplitVideo(value))
        {
            if (_playerWork?.Work.Id != value.Work.Id)
            {
                DisposeViewer();
                _ = OpenPlayerAsync(value);
            }
            return;
        }
        if (IsVideoOpen)
            StopPlayer();
        if (!ViewerShows(value))
            _ = ShowInViewerAsync(value, split: IsViewerSplit);
    }

    /// <summary>アプリ内で開ける作品か（それ以外は既定のアプリで開く）。</summary>
    public static bool CanOpenInApp(WorkSummary work) => work.Kind switch
    {
        MediaKind.Manga => work.Unit == WorkUnit.Folder || FileClassifier.Classify(work.SourcePath) is FileCategory.Archive or FileCategory.Pdf,
        MediaKind.Image or MediaKind.Photo => IsImageFile(work),
        _ => false,
    };

    private static bool IsImageFile(WorkSummary work) =>
        work.Unit == WorkUnit.File && FileClassifier.Classify(work.SourcePath) == FileCategory.Image;

    /// <summary>並べて出しているビューアがある（読み込み中も含む）。</summary>
    private bool IsSplitViewerActive => IsViewerSplit || (_viewerLoadingId is not null && _viewerWantSplit);

    /// <summary>続きからの保存が終わるまで待つ（テスト用）。</summary>
    public Task WhenProgressSaved() => _progressSave;

    /// <summary>並べて表示の読み込みが終わるまで待つ（テスト・画面書き出し用）。</summary>
    public Task SplitLoadTask { get; private set; } = Task.CompletedTask;

    /// <summary>
    /// 作品の単クリック: 選び、設定が有効なら作品の上に小さいビューアを出す（v0.30.0。2026-10-30 ユーザー希望: 一覧を狭めない。
    /// 出すのは画面 = ShellView。Ctrl / Shift のクリックは出さない）。
    /// </summary>
    [RelayCommand]
    private void Click(GalleryItem? item)
    {
        Select(item);
        if (item is WorkRow row && ClickToPreview && IsGalleryPage)
            ClickPreviewRequested?.Invoke(row);
    }

    /// <summary>単クリックで小さいビューアを出してほしい。</summary>
    public event Action<WorkRow>? ClickPreviewRequested;

    /// <summary>右クリック「横に並べて表示」: 選んで、一覧の横に並べて表示する（v0.23.0 の並べて表示。v0.30.0 から単クリックでは入らない）。</summary>
    [RelayCommand]
    private void ShowBeside(GalleryItem? item)
    {
        Select(item);
        if (item is WorkRow && IsGalleryPage)
            IsSplitMode = true;
    }

    /// <summary>並べて表示を閉じる（Esc・閉じるボタン）。</summary>
    [RelayCommand]
    private void CloseSplit() => IsSplitMode = false;

    /// <summary>
    /// 並べて表示の欄を、選んでいる作品に合わせる（マンガ・画像はビューア、動画はプレイヤー、音声は中身、それ以外は作品の情報）。
    /// 音声・動画だけで再生中のものは止めない（その間に選んだ動画は作品の情報になる）。
    /// </summary>
    private Task UpdateSplitAsync()
    {
        if (!IsSplitMode || _syncingSelection)
            return Task.CompletedTask;
        if (IsViewerFull || IsVideoFull)
            return Task.CompletedTask; // ビューアだけ・動画だけのときは一覧の選択が変わっても切り替えない（閉じると並べて表示に戻る）
        var row = SelectedWork;
        var video = row is not null && IsSplitVideo(row);
        var audio = row is not null && HasContents(row.Work) && CanPlay(row.Work) && RootPathOf(row) is not null;
        if (!audio)
        {
            ++_splitContentsOpen;
            SplitContents = null;
        }
        if (!video && IsPlayerSplit)
            StopPlayer();
        if (row is not null && (video || audio))
        {
            if (IsSplitViewerActive)
                DisposeViewer();
            if (audio)
                return SplitLoadTask = ShowSplitContentsAsync(row);
            if (Player is not null && !IsPlayerSplit)
                return Task.CompletedTask; // 音声を聞いている間は止めない（作品の情報を出す）
            if (IsPlayerSplit && _playerWork?.Work.Id == row.Work.Id)
                return Task.CompletedTask;
            return SplitLoadTask = OpenPlayerAsync(row, split: true);
        }
        if (row is null || !CanOpenInApp(row.Work) || RootPathOf(row) is null)
        {
            if (IsSplitViewerActive)
                DisposeViewer();
            return Task.CompletedTask;
        }
        if (Viewer is not null && IsViewerSplit && ViewerShows(row))
            return Task.CompletedTask;
        return SplitLoadTask = ShowInViewerAsync(row, split: true);
    }

    /// <summary>ビューアがその作品を出しているか（画像は、一覧の画像を順に見ているならそのページへ移る）。</summary>
    private bool ViewerShows(WorkRow row)
    {
        if (Viewer is not { } viewer)
            return false;
        if (_viewerWork is { } book)
            return book.Work.Id == row.Work.Id;
        var index = IndexOfImage(row);
        if (index < 0)
            return false;
        if (index != viewer.CurrentPage)
            viewer.ShowPage(index);
        return true;
    }

    private int IndexOfImage(WorkRow row)
    {
        for (var i = 0; i < _viewerImages.Count; i++)
        {
            if (_viewerImages[i].Work.Id == row.Work.Id)
                return i;
        }
        return -1;
    }

    /// <summary>開く（ダブルクリック・Enter）: ビューアだけで開く。並べて出している同じ作品なら、そのまま大きくする。</summary>
    private Task OpenViewerAsync(WorkRow row) => ShowInViewerAsync(row, split: false);

    private async Task ShowInViewerAsync(WorkRow row, bool split)
    {
        if (Viewer is not null && ViewerShows(row))
        {
            IsViewerSplit = split;
            return;
        }
        if (_viewerLoadingId == row.Work.Id)
        {
            _viewerWantSplit = split; // 単クリックで読み込み中の作品をダブルクリックした
            return;
        }
        if (row.Work.Kind == MediaKind.Manga)
            await OpenBookAsync(row, split);
        else
            OpenImages(row, split);
    }

    private async Task OpenBookAsync(WorkRow row, bool split)
    {
        var work = row.Work;
        var roots = _roots;
        var open = ++_viewerOpen;
        _viewerLoadingId = work.Id;
        _viewerWantSplit = split;
        var (source, progress, bookmarks, error) = await Task.Run(() =>
        {
            var (book, reason) = _library.OpenBook(work, roots);
            return book is null
                ? (book, null, [], reason)
                : (book, _library.GetProgress(work), _library.GetBookmarks(work), reason);
        });
        if (open != _viewerOpen)
        {
            source?.Dispose(); // あとから別の作品を開いた
            return;
        }
        _viewerLoadingId = null;
        split = _viewerWantSplit;
        if (source is null)
        {
            StatusText = $"「{row.Title}」をアプリ内で開けません: {error}";
            return;
        }
        if (split && !IsSplitMode)
        {
            source.Dispose(); // 読み込み中に並べて表示を閉じた
            return;
        }
        DisposeViewer(); // 次の巻は読み込めてから切り替える（一覧に戻らない）
        var start = Math.Clamp(progress?.Page ?? 0, 0, source.Pages.Count - 1);
        var viewer = new ViewerViewModel(row.Title, source, isBook: true, _readerOptions, start) { IsSplit = split };
        viewer.PageChanged += page => SaveProgress(work, page);
        viewer.LoadBookmarks(bookmarks);
        viewer.BookmarkChanged += (page, on) => SaveBookmark(work, page, on);
        viewer.OptionsChanged += options =>
        {
            _readerOptions = options;
            SaveSettings();
        };
        viewer.VolumeRequested += delta => _ = OpenVolumeAsync(delta);
        Attach(viewer);
        _viewerWork = row;
        IsViewerSplit = split;
        Viewer = viewer;
        SetViewerCurrent(row);
        SaveProgress(work, viewer.CurrentPage); // 最後に開いた日時も残す
        StatusText = start > 0
            ? $"「{row.Title}」を {start + 1} ページ目から開きました（続きから）"
            : $"「{row.Title}」を開きました";
    }

    /// <summary>画像: 表示中の一覧にある画像を順に見られるようにして、row から開く。</summary>
    private void OpenImages(WorkRow row, bool split)
    {
        ++_viewerOpen;
        _viewerLoadingId = null;
        DisposeViewer();
        var rows = Works.Where(r => IsImageFile(r.Work) && RootPathOf(r) is not null).ToList();
        var index = rows.IndexOf(row);
        if (index < 0)
        {
            rows = [row];
            index = 0;
        }
        var paths = rows.Select(r => Path.Combine(RootPathOf(r)!, r.Work.SourcePath)).ToList();
        var viewer = new ViewerViewModel(row.Title, new FilePageSource(paths, rows.Select(r => r.Title).ToList()), isBook: false, _readerOptions, index) { IsSplit = split };
        viewer.PageChanged += page =>
        {
            if (page < _viewerImages.Count)
                SetViewerCurrent(_viewerImages[page]);
        };
        // 画像では読み方（見開きなど）を使わないので、スライドショーの間隔だけ残す
        viewer.OptionsChanged += options =>
        {
            _readerOptions = _readerOptions with { SlideshowSeconds = options.SlideshowSeconds };
            SaveSettings();
        };
        Attach(viewer);
        _viewerImages = rows;
        IsViewerSplit = split;
        Viewer = viewer;
        SetViewerCurrent(row);
        StatusText = $"「{row.Title}」を開きました（{index + 1} / {rows.Count}）";
    }

    private void Attach(ViewerViewModel viewer)
    {
        viewer.CloseRequested += () =>
        {
            if (IsViewerSplit)
                CloseSplit();
            else
                CloseViewer();
        };
        viewer.SplitToggleRequested += () =>
        {
            if (IsViewerSplit)
            {
                IsViewerSplit = false;
                return;
            }
            IsSplitMode = true;
            IsViewerSplit = true;
        };
    }

    /// <summary>見ている作品を覚え、並べて表示なら一覧でも選ぶ（並べて表示は作り直さない）。</summary>
    private void SetViewerCurrent(WorkRow row)
    {
        _syncingSelection = true;
        try
        {
            ViewerCurrent = row;
            if (IsViewerSplit && Works.Contains(row) && !ReferenceEquals(SelectedItem, row))
                SelectedItem = row;
        }
        finally
        {
            _syncingSelection = false;
        }
    }

    private void UpdateViewerItems()
    {
        _syncingSelection = true;
        try
        {
            ViewerItems = IsMediaListVisible ? Works.Where(r => (CanOpenInApp(r.Work) && RootPathOf(r) is not null) || IsSplitVideo(r)).ToList() : [];
            if (IsVideoFull && _playerWork is { } playing)
                ViewerCurrent = playing;
            if (IsMediaListVisible && ViewerCurrent is { } current && !ViewerItems.Contains(current))
                ViewerItems = [.. ViewerItems, current];
        }
        finally
        {
            _syncingSelection = false;
        }
        if (_thumbnails is not null)
        {
            foreach (var row in ViewerItems.Where(r => r.Thumbnail is null).Take(200))
                _ = LoadThumbnailAsync(row);
        }
    }

    /// <summary>Ctrl+← / → : 一覧で前後にあるマンガを開く。</summary>
    private async Task OpenVolumeAsync(int delta)
    {
        if (_viewerWork is not { } current)
            return;
        var books = Works.Where(r => r.Work.Kind == MediaKind.Manga && CanOpenInApp(r.Work)).ToList();
        var index = books.FindIndex(r => r.Work.Id == current.Work.Id) + delta;
        if (index < 0 || index >= books.Count)
        {
            StatusText = delta > 0 ? "一覧の最後のマンガです" : "一覧の最初のマンガです";
            return;
        }
        await ShowInViewerAsync(books[index], IsViewerSplit);
    }

    /// <summary>
    /// ビューアだけのとき閉じる（Esc・「一覧に戻る」）。並べて表示から大きくしていたなら、並べて表示に戻る。
    /// そうでなければビューアを閉じ、見ていた作品を一覧で選ぶ。
    /// </summary>
    [RelayCommand]
    private void CloseViewer()
    {
        if (Viewer is not { } viewer)
            return;
        if (IsSplitMode && IsGalleryPage && !IsViewerSplit)
        {
            IsViewerSplit = true;
            return;
        }
        var last = _viewerWork ?? (viewer.CurrentPage < _viewerImages.Count ? _viewerImages[viewer.CurrentPage] : null);
        DisposeViewer();
        if (last is not null && Works.Contains(last))
            SelectedItem = last;
    }

    /// <summary>ビューアを閉じる（一覧の選択は変えない）。</summary>
    private void DisposeViewer()
    {
        ++_viewerOpen;
        _viewerLoadingId = null;
        if (Viewer is not { } viewer)
            return;
        if (_viewerWork is { } book)
            SaveProgress(book.Work, viewer.CurrentPage);
        viewer.Dispose();
        _viewerWork = null;
        _viewerImages = [];
        IsViewerSplit = false;
        Viewer = null;
        _syncingSelection = true;
        try
        {
            ViewerCurrent = null;
        }
        finally
        {
            _syncingSelection = false;
        }
    }

    /// <summary>続きからのページを裏で保存する（順番どおりに、1 つずつ）。</summary>
    /// <summary>しおりを残す（続きからの保存と同じ順に、UI を止めずに）。</summary>
    private void SaveBookmark(WorkSummary work, int page, bool on)
    {
        _progressSave = _progressSave.ContinueWith(_ =>
        {
            try
            {
                _library.SetBookmark(work, page, on);
            }
            catch (DbException)
            {
                // 残せなくても読むのは続ける
            }
        }, TaskScheduler.Default);
    }

    private void SaveProgress(WorkSummary work, int page)
    {
        _progressSave = _progressSave.ContinueWith(_ =>
        {
            try
            {
                _library.SaveProgress(work, page, null);
            }
            catch (DbException)
            {
                // 保存できなくても読むのは続ける（次のページで再び保存する）
            }
        }, TaskScheduler.Default);
    }
}
