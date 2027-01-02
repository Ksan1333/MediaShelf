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
// ビューアは一覧の上に重ねて開き、サイドバーにメディアの一覧を出す（v0.23.0）。動画だけのときもサイドバーにメディアの一覧（動画を含む。v0.27.0）。
// 一覧の横に並べる「並べて表示」（v0.23.0〜v0.34.0）は v0.35.0 で外した（2026-10-30 ユーザー決定: 不要。単クリックは小さいビューア）。
// 2026-11-22 から、開いたビューア・動画の帯の「ギャラリーと並べる」で左にギャラリーを並べられる（ShellViewModel.ViewerSplit）。
public sealed partial class ShellViewModel
{
    private ReaderOptions _readerOptions = new(true, true, true);
    private WorkRow? _viewerWork;
    private IReadOnlyList<WorkRow> _viewerImages = [];
    private Task _progressSave = Task.CompletedTask;

    /// <summary>開く操作の番号（あとから始めた読み込みが先に済んだら、古い結果は捨てる）。</summary>
    private int _viewerOpen;
    /// <summary>読み込み中の作品（同じ作品をもう一度開いても読み込み直さない）。</summary>
    private string? _viewerLoadingId;
    /// <summary>ビューアの動きに合わせてサイドバーの選択を変えている間 true（選択で開き直さない）。</summary>
    private bool _syncingSelection;

    /// <summary>開いているビューア（なければ null）。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsViewerOpen), nameof(IsViewerFull), nameof(FullViewer), nameof(IsMediaListVisible), nameof(ViewerVolumes), nameof(ViewerVolumesOwner), nameof(HasVolumePicks), nameof(HasAnyPicks), nameof(SidebarPickText), nameof(VolumeDeleteText), nameof(CanRenameVolume))]
    public partial ViewerViewModel? Viewer { get; private set; }

    public bool IsViewerOpen => Viewer is not null;

    /// <summary>ビューアを出している（サイドバーにメディアの一覧を出す）。</summary>
    public bool IsViewerFull => Viewer is not null;

    /// <summary>サイドバーにメディアの一覧を出す（ビューア・動画・音声の画面を出しているとき）。</summary>
    public bool IsMediaListVisible => IsViewerFull || IsVideoFull || IsContentsOpen || IsViewedHolding;

    public bool IsNavVisible => !IsMediaListVisible;

    public ViewerViewModel? FullViewer => Viewer;

    /// <summary>右の欄に作品の情報を出す（新着の整理の右の欄）。</summary>
    public bool ShowDetailPane => ShowInboxPreview;

    /// <summary>ビューアだけのとき、サイドバーに出すメディアの一覧（表示中の一覧でアプリ内で開ける作品）。</summary>
    [ObservableProperty]
    public partial IReadOnlyList<WorkRow> ViewerItems { get; private set; } = [];

    /// <summary>ビューアで見ている作品（サイドバーの一覧で選ぶと、その作品に移る）。</summary>
    [ObservableProperty]
    public partial WorkRow? ViewerCurrent { get; set; }

    /// <summary>v0.60.0: どの一覧から開いたかを見出しに出す（「すべて」の作品（16） など）。</summary>
    /// 2026-11-13: 「『メディア別』の作品（11…」と数が切れていたので、「の作品」とかぎかっこを外して短くした。
    public string ViewerItemsText => $"{ViewerListName}（{ViewerItems.Count:N0}）";

    /// <summary>左の一覧の名前。作者のページ・タグの画面では、その人・タグの名前（札でメディアを選んでいれば、それも）。</summary>
    private string ViewerListName => NarrowedList is not null ? _viewerListLabel
        : IsAuthorView ? _openGroup is null ? AuthorViewName : $"{AuthorViewName} · {_openGroup}"
        : IsTagView ? TagViewName
        : IsCollectionView ? CollectionViewName
        : SelectedNav?.Label ?? "一覧";

    /// <summary>
    /// v0.60.0: サイドバーの一覧を種類（画像・動画・ドキュメント…）の見出しで分けて出す。
    /// 2026-11-20 ユーザー指摘「ギャラリーの並びとビュワーの一覧の並びが一致しない」: 見出しで分けると、種類が混ざって並ぶ一覧（名前順・日付順）では
    /// 種類ごとに並べ替わっていた。見出しは同じ種類がまとまって並ぶとき（並びが変わらないとき）だけ付け、並びはいつも一覧と同じにする。
    /// </summary>
    [ObservableProperty]
    public partial System.Windows.Data.ListCollectionView? ViewerItemsView { get; private set; }

    /// <summary>左の一覧の中身（作り直さずに差分だけ変える。スクロールの位置が飛ばない）。</summary>
    private ViewerRowList _viewerItemRows = new([]);

    /// <summary>これより多くの行が変わるときは、1 行ずつ直さずに一度に入れ替える。</summary>
    private const int MaxViewerRowEdits = 50;

    /// <summary>左の一覧の行。1 行ずつの知らせのほかに、一度に入れ替えられる。</summary>
    private sealed class ViewerRowList(IEnumerable<WorkRow> rows) : System.Collections.ObjectModel.ObservableCollection<WorkRow>(rows)
    {
        public void ReplaceAll(IEnumerable<WorkRow> rows)
        {
            CheckReentrancy();
            Items.Clear();
            foreach (var row in rows)
                Items.Add(row);
            OnPropertyChanged(new System.ComponentModel.PropertyChangedEventArgs(nameof(Count)));
            OnPropertyChanged(new System.ComponentModel.PropertyChangedEventArgs("Item[]"));
            OnCollectionChanged(new System.Collections.Specialized.NotifyCollectionChangedEventArgs(System.Collections.Specialized.NotifyCollectionChangedAction.Reset));
        }
    }

    partial void OnViewerItemsChanged(IReadOnlyList<WorkRow> value)
    {
        OnPropertyChanged(nameof(ViewerItemsText));
        // 一覧の見え方は作ったスレッドでしか変えられない（テストは続きが別のスレッドで動く）
        if (ViewerItemsView is { } view && view.CheckAccess())
        {
            SyncViewerItemRows(value);
            SetKindHeadings(view, KindsAreContiguous(value));
            return;
        }
        _viewerItemRows = new(value);
        var created = new System.Windows.Data.ListCollectionView(_viewerItemRows);
        SetKindHeadings(created, KindsAreContiguous(value));
        ViewerItemsView = created;
    }

    /// <summary>左の一覧に種類の見出しを付ける・外す（変わるときだけ。付け外しは一覧を作り直すので）。</summary>
    private static void SetKindHeadings(System.Windows.Data.ListCollectionView view, bool on)
    {
        if (on == view.GroupDescriptions.Count > 0)
            return;
        if (on)
            view.GroupDescriptions.Add(new System.Windows.Data.PropertyGroupDescription(nameof(WorkRow.KindLabel)));
        else
            view.GroupDescriptions.Clear();
    }

    /// <summary>同じ種類の行がまとまって並んでいるか（見出しで分けても並びが変わらないか）。</summary>
    public static bool KindsAreContiguous(IReadOnlyList<WorkRow> rows)
    {
        var done = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i < rows.Count; i++)
        {
            var kind = rows[i].KindLabel;
            if (i > 0 && rows[i - 1].KindLabel == kind)
                continue;
            if (!done.Add(kind))
                return false; // 前にまとまって出た種類が、別の種類のあとにまた出た
        }
        return true;
    }

    /// <summary>
    /// 今の行を value の並びに揃える（なくなった行を除いてから、足りない行を入れ、順を直す）。
    /// 2026-12-15: 閉じる（空にする）・別の場所の一覧に替わるなど、ほとんどの行が変わるときは一度に入れ替える。1 行ずつだと、行の数だけ一覧を
    /// 並べ直すので、5,800 行の真ん中の作品を閉じると 11 秒止まっていた（crash.log の「画面の停止の場所」の ViewerListScroll）。
    /// </summary>
    private void SyncViewerItemRows(IReadOnlyList<WorkRow> value)
    {
        var rows = _viewerItemRows;
        var keep = value.ToHashSet();
        var shown = rows.ToHashSet();
        if (rows.Count(r => !keep.Contains(r)) + value.Count(r => !shown.Contains(r)) > MaxViewerRowEdits)
        {
            rows.ReplaceAll(value);
            return;
        }
        // 同じ作品の行が作り直された（お気に入り・タグを変えた）なら、その場で差し替える（消して入れ直すと一覧の位置が動く）
        var renewed = value.Where(r => !shown.Contains(r)).GroupBy(r => r.Work.Id).ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
        for (var i = 0; i < rows.Count && renewed.Count > 0; i++)
        {
            if (!keep.Contains(rows[i]) && renewed.Remove(rows[i].Work.Id, out var next))
                rows[i] = next;
        }
        for (var i = rows.Count - 1; i >= 0; i--)
        {
            if (!keep.Contains(rows[i]))
                rows.RemoveAt(i);
        }
        var edits = 0;
        for (var i = 0; i < value.Count; i++)
        {
            if (i < rows.Count && ReferenceEquals(rows[i], value[i]))
                continue;
            if (++edits > MaxViewerRowEdits)
            {
                rows.ReplaceAll(value); // 並べ替えで順がほとんど変わった
                return;
            }
            var at = rows.IndexOf(value[i]);
            if (at >= 0)
                rows.Move(at, i);
            else
                rows.Insert(i, value[i]);
        }
    }

    partial void OnViewerChanged(ViewerViewModel? value)
    {
        if (value is null)
            RefreshRecommend();
            RefreshStats();
        if (value is null)
            ResumeWatchedChanges(); // 2026-11-22: 読んでいる間に待たせたファイルの変更を反映する
        OnPropertyChanged(nameof(IsNavVisible));
        UpdateViewerItems();
        UpdateTabTitle(); // 2026-11-12: タブの名前は見ている作品
    }

    partial void OnViewerCurrentChanged(WorkRow? value)
    {
        var isVideo = value is not null && (IsInAppVideo(value) || (IsLoose(value.Work) && value.Work.Kind == MediaKind.Video));
        if (!_syncingSelection && value is not null && !isVideo)
            ForgetOpeningVideo(); // 前に選んだ動画がまだ開く途中なら、あとから出さない（出したままの音声へ戻ったときも）
        FollowViewing(); // 見た記録（画像は、送るたびに作品が替わる）
        if (!_syncingSelection)
            _openingNext = null; // 消したあとの次の作品を待たずに、自分で選んだ
        NotifyActionWork();
        UpdateTabTitle();
        if (_syncingSelection || value is null)
            return;
        // サイドバーのメディアの一覧で選んだ: 動画は動画だけで再生し、マンガ・画像はビューアだけで、音声は音声の画面で開く
        // （前の作品は読み込めてから切り替える。途中で一覧の画面が見えない。あとから選んだほうを残す）
        ++_contentsOpen;
        if (IsInAppAudio(value))
        {
            if (!IsContentsOpen || !IsViewing(value))
                _ = ShowContentsAsync(value, value.Album is not null, replaces: true);
            return;
        }
        if (isVideo)
        {
            if (IsLoose(value.Work))
            {
                if (!IsVideoOpen || _playerWork?.Work.Id != value.Work.Id)
                    _ = OpenLooseRowAsync(value); // ライブラリの外の動画（v1.14.1）
                else
                    LeaveContents();
                return;
            }
            if (IsVideoOpen && _playerWork?.Work.Id == value.Work.Id)
                LeaveContents(); // 音声の画面の後ろで開いている動画
            else
            {
                ++_viewerOpen;
                _viewerLoadingId = null;
                _ = OpenVideoAsync(value);
            }
            return;
        }
        _ = OpenViewerAsync(value);
    }

    /// <summary>
    /// 見ている作品を入れ替える間（閉じてすぐ開く）: 左の一覧を空にして作り直さない。入れ替えの最後に EndViewedSwap で一覧を揃える。
    /// </summary>
    private void BeginViewedSwap() => _viewedSwaps++;

    private void EndViewedSwap()
    {
        _viewedSwaps--;
        UpdateViewerItems();
    }

    /// <summary>アプリ内で開ける作品か（それ以外は既定のアプリで開く）。</summary>
    public static bool CanOpenInApp(WorkSummary work) => work.Kind switch
    {
        // 番号で束ねた投稿（v0.50.0 からマンガ）も中の画像をページとして開く
        MediaKind.Manga => work.Unit is WorkUnit.Folder or WorkUnit.Group || FileClassifier.Classify(work.SourcePath) is FileCategory.Archive or FileCategory.Pdf,
        // フォルダーの形式で束ねた投稿（v0.44.0）は中の画像をページとして開く
        MediaKind.Image => IsImageFile(work) || IsImageSet(work),
        // ファンサイトの投稿の ZIP・PSD など（2026-11-13）: ZIP の中の画像・動画をページとして開く（PostPageSource）
        MediaKind.Mixed => Services.LibraryService.IsPost(work),
        _ => false,
    };

    /// <summary>画像の束・投稿のフォルダー（v0.44.0）。</summary>
    private static bool IsImageSet(WorkSummary work) => work.Kind == MediaKind.Image && work.Unit != WorkUnit.File;

    private static bool IsImageFile(WorkSummary work) =>
        work.Unit == WorkUnit.File && FileClassifier.Classify(work.SourcePath) == FileCategory.Image;

    /// <summary>続きからの保存が終わるまで待つ（テスト用）。</summary>
    public Task WhenProgressSaved() => _progressSave;

    /// <summary>
    /// 作品の単クリック: 選ぶ。ギャラリーと並べているときは、右のビューアにも出す。
    /// </summary>
    [RelayCommand]
    private void Click(GalleryItem? item)
    {
        Select(item);
        if (item is WorkRow clicked && IsGalleryActive)
        {
            ShowInSplitViewer(clicked); // 2026-11-22: ギャラリーと並べているときは、右のビューアに出す
        }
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

    /// <summary>開く（ダブルクリック・Enter）: 一覧の上に重ねてビューアで開く。</summary>
    private async Task OpenViewerAsync(WorkRow row)
    {
        if (ViewerShows(row))
        {
            LeaveContents(); // 音声の画面の後ろで開いている
            return;
        }
        if (_viewerLoadingId == row.Work.Id || !await IsBackAsync(row))
            return;
        // ライブラリの外のファイル（エクスプローラーから開いたフォルダーの動画・ZIP・PDF。v1.14.1）
        if (IsLoose(row.Work))
        {
            await OpenLooseRowAsync(row);
            return;
        }
        // マンガと、フォルダーの形式で束ねた画像の投稿（v0.44.0）はページの並びとして開く
        if (row.Work.Kind == MediaKind.Manga || IsImageSet(row.Work) || Services.LibraryService.IsPost(row.Work))
            await OpenBookAsync(row);
        else
            OpenImages(row);
    }

    private async Task OpenBookAsync(WorkRow row)
    {
        var work = row.Work;
        var roots = _roots;
        var open = ++_viewerOpen;
        _viewerLoadingId = work.Id;
        var isNext = ReferenceEquals(_openingNext, row); // 消した・移したあとの次の作品: 結果の知らせを、開いた知らせで上書きしない
        var saved = _progressSave;
        var (source, progress, bookmarks, error) = await Task.Run<(IPageSource?, WorkProgress?, IReadOnlyList<int>, string?)>(() =>
        {
            IPageSource? book = null;
            try
            {
                (book, var reason) = _library.OpenBook(work, roots);
                if (book is null)
                    return (book, null, [], reason);
                WaitForSaves(saved); // 閉じてすぐ開き直したときに、前の位置を読まない（まとめた書庫では開く巻が変わる）
                return (book, _library.GetProgress(work), _library.GetBookmarks(work), reason);
            }
            catch (Exception ex)
            {
                book?.Dispose();
                return (null, null, [], ex.Message);
            }
        });
        if (open != _viewerOpen)
        {
            if (source is not null)
                _ = Task.Run(source.Dispose); // あとから別の作品を開いた
            return;
        }
        _viewerLoadingId = null;
        if (source is null && work.Kind == MediaKind.Mixed)
        {
            OpenExternal(row); // 投稿の中に画像・動画のない ZIP・PSD など（前と同じく既定のアプリで開く）
            UpdateViewerItems();
            return;
        }
        if (source is null)
        {
            StatusText = $"「{row.Title}」をアプリ内で開けません: {error}";
            UpdateViewerItems(); // 左の一覧の選択を、見ている作品へ戻す
            return;
        }
        BeginViewedSwap();
        // 左の一覧を絞っている（同じフォルダーの投稿）とき、その中の作品へ移るなら絞ったまま
        var (list, label) = KeptViewerList(row);
        // 次の巻は読み込めてから切り替える（一覧に戻らない）
        if (IsVideoOpen)
            StopPlayer();
        DisposeViewer();
        (_viewerList, _viewerListLabel) = (list, label);
        var start = Math.Clamp(progress?.Page ?? 0, 0, source.Pages.Count - 1);
        // 巻ごとの書庫をまとめた書庫は、続きのページを含む巻だけを開く（ADR 0012）
        var viewer = CreateBookViewer(row, source, start, bookmarks, library: true);
        Attach(viewer);
        _viewerWork = row;
        Viewer = viewer;
        LeaveContents();
        SetViewerCurrent(row);
        EndViewedSwap();
        SaveProgress(work, viewer); // 最後に開いた日時も残す
        if (isNext)
            return;
        var page = start - viewer.PageOffset; // 巻の中のページ
        StatusText = start > 0
            ? $"「{row.Title}」{VolumeText(viewer)}を{(page > 0 ? $" {page + 1} ページ目から" : "")}開きました（続きから）"
            : $"「{row.Title}」{VolumeText(viewer)}を開きました";
    }

    /// <summary>
    /// 画像: 表示中の一覧にある画像を順に見られるようにして、row から開く。
    /// images（同じ投稿の画像など。ライブラリの外の画像も可）を渡したら、その並びだけを見せ、左の一覧にもそれだけを出す。
    /// </summary>
    /// <param name="isRebuild">開いている画像の並びを作り直すだけ（手前に出している音声の画面は、そのまま）。</param>
    private void OpenImages(WorkRow row, IReadOnlyList<WorkRow>? images = null, string label = "同じ投稿の画像", bool isRebuild = false)
    {
        ++_viewerOpen;
        _viewerLoadingId = null;
        var isNext = ReferenceEquals(_openingNext, row);
        BeginViewedSwap();
        var kept = images is null ? KeptViewerList(row) : (null, ""); // 同じフォルダーの投稿の中で移るなら、左の一覧は絞ったまま
        if (IsVideoOpen)
            StopPlayer();
        DisposeViewer();
        var rows = (images ?? kept.List ?? ViewedSource).Where(r => IsImageFile(r.Work) && ImagePathOf(r) is not null && !_leaving.Contains(r.Work.Id)).ToList();
        var index = rows.IndexOf(row);
        if (index < 0)
        {
            rows = [row];
            index = 0;
        }
        var paths = rows.Select(r => ImagePathOf(r)!).ToList();
        var viewer = new ViewerViewModel(row.DisplayName, new FilePageSource(paths, rows.Select(r => r.DisplayName).ToList()), isBook: false, _readerOptions, index);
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
        (_viewerList, _viewerListLabel) = images is null ? kept : (rows, label);
        Viewer = viewer;
        if (!isRebuild)
            LeaveContents();
        SetViewerCurrent(row);
        EndViewedSwap();
        if (!isNext)
            Note($"「{row.Title}」を開きました（{index + 1} / {rows.Count}）");
    }

    /// <summary>画像のフルパス（ライブラリの外の画像はそのパス。ドライブが接続されていなければ null）。</summary>
    private string? ImagePathOf(WorkRow row) =>
        IsLoose(row.Work) ? row.Work.SourcePath : RootPathOf(row) is { } root ? Path.Combine(root, row.Work.SourcePath) : null;

    /// <summary>左の一覧に出す作品をこれだけにする（同じ投稿の画像・同じフォルダーの投稿を開いたとき）。null なら表示中の一覧。</summary>
    private IReadOnlyList<WorkRow>? _viewerList;

    /// <summary>絞った左の一覧の見出し（「同じ投稿の画像」など）。</summary>
    private string _viewerListLabel = "";

    /// <summary>row へ移るときに残す、絞った左の一覧（row がその中になければ残さない）。</summary>
    private (IReadOnlyList<WorkRow>? List, string Label) KeptViewerList(WorkRow row) =>
        _viewerList is { } list && list.Any(r => r.Work.Id == row.Work.Id) ? (list, _viewerListLabel) : (null, "");

    /// <summary>左の一覧を絞っている並び（絞っていなければ null）。音声の画面の後ろのビューアが絞った並びは、その音声が入っているときだけ使う。</summary>
    private IReadOnlyList<WorkRow>? NarrowedList => IsContentsOpen && _viewerList?.Any(IsViewing) != true ? null : _viewerList;

    private void Attach(ViewerViewModel viewer)
    {
        viewer.CloseRequested += CloseViewer;
    }

    /// <summary>見ている作品を覚える（サイドバーのメディアの一覧で選ぶ）。</summary>
    private void SetViewerCurrent(WorkRow? row)
    {
        _syncingSelection = true;
        try
        {
            ViewerCurrent = row;
        }
        finally
        {
            _syncingSelection = false;
        }
    }

    /// <summary>今見ている作品の行（読み直しのあとの新しい行）。何も開いていなければ null。</summary>
    private WorkRow? ViewedRow()
    {
        if (IsContentsOpen)
            return Contents!.Work;
        if (IsVideoFull)
            return _playerWork;
        if (Viewer is not { } viewer)
            return null;
        return _viewerWork ?? (viewer.CurrentPage < _viewerImages.Count ? _viewerImages[viewer.CurrentPage] : null);
    }

    private void UpdateViewerItems()
    {
        if (_viewedSwaps > 0)
            return;
        _syncingSelection = true;
        try
        {
            var viewed = _openingNext ?? ViewedRow();
            List<WorkRow> items = !IsMediaListVisible ? [] : NarrowedList is { } only ? [.. only.Where(r => !_leaving.Contains(r.Work.Id))] : ViewableRows();
            if (IsMediaListVisible && viewed is not null)
                viewed = RowInList(items, viewed);
            // 行を先に揃えてから選ぶ（一覧にない行は選べない。一覧から外した行の選択は一覧が null に戻す）
            ViewerItems = items;
            if (viewed is not null)
                ViewerCurrent = viewed;
        }
        finally
        {
            _syncingSelection = false;
        }
        SyncPickMarks(); // サムネイルは、左の一覧で見えた行だけが頼む（先に 200 件を読ませると、開いた動画・本と HDD を取り合う）
    }

    /// <summary>見ている作品の、左の一覧での行（なければ足す）。</summary>
    private WorkRow RowInList(List<WorkRow> items, WorkRow viewed)
    {
        if (_openingNext is null && IsContentsOpen)
        {
            if (Contents!.OpenedTrackId is { } opened && items.Find(r => r.Shows(opened)) is { } track)
                return track; // 1 曲ずつ並ぶ一覧では、開いた曲の行
            if (AlbumOf(viewed.Work) is { } album)
            {
                if (items.Find(IsViewing) is { } listed)
                    return listed;
                viewed = AlbumRow([.. album.Tracks.Select(RowFor)]);
            }
        }
        if (items.Contains(viewed))
            return viewed;
        // 同じ作品の別の行（ライブラリの外のファイルは開くたびに行を作る）なら、見ている行に置き換える（v1.14.1）
        var same = items.FindIndex(r => r.Work.Id == viewed.Work.Id);
        if (same >= 0)
            items[same] = viewed;
        else
            items.Add(viewed);
        return viewed;
    }

    /// <summary>Ctrl+← / → : 一覧で前後にある同じ種類の作品（マンガ・画像の投稿）を開く。まとめた書庫の巻を開いているときは、まず書庫の中の前後の巻（ADR 0012）。</summary>
    private async Task OpenVolumeAsync(int delta)
    {
        if (_viewerWork is not { } current)
            return;
        // まとめた書庫の巻を開いているときは、まず書庫の中の前後の巻へ（ADR 0012）。最後の巻の次は一覧の次の作品
        if (Viewer?.Volumes is { } set)
        {
            if (ShowViewerVolume(set.Current + delta))
                return;
            if (IsLoose(current.Work))
            {
                StatusText = delta > 0 ? "最後の巻です" : "最初の巻です";
                return;
            }
        }
        var books = (_viewerList ?? ViewableRows()).Where(r => r.Work.Kind == current.Work.Kind && CanOpenInApp(r.Work) && !_leaving.Contains(r.Work.Id)).ToList();
        var at = books.FindIndex(r => r.Work.Id == current.Work.Id);
        var index = at + delta;
        if (at < 0 || index < 0 || index >= books.Count)
        {
            StatusText = delta > 0 ? "一覧の最後の作品です" : "一覧の最初の作品です";
            return;
        }
        await OpenViewerAsync(books[index]);
    }

    /// <summary>閉じる（Esc・「一覧に戻る」）: ビューアを閉じ、見ていた作品を一覧で選ぶ。</summary>
    [RelayCommand]
    private void CloseViewer()
    {
        if (Viewer is not { } viewer)
            return;
        var last = _viewerWork ?? (viewer.CurrentPage < _viewerImages.Count ? _viewerImages[viewer.CurrentPage] : null);
        DisposeViewer();
        if (last is not null && GalleryRowOf(last) is var shown && Works.Contains(shown))
            SelectedItem = shown; // フォルダー画面ではそのファイルの行
        // ビュワーだけのモードで開いていたら、ここからふつうの MediaShelf として動く（v1.13.0）
        _ = LeaveViewerOnlyAsync();
    }

    /// <summary>ビューアを閉じる（一覧の選択は変えない）。</summary>
    private void DisposeViewer()
    {
        ++_viewerOpen;
        _viewerLoadingId = null;
        _openingNext = null;
        if (Viewer is not { } viewer)
            return;
        if (_viewerWork is { } book)
            SaveProgressOnLeaving(book.Work, viewer);
        viewer.Dispose();
        _viewerWork = null;
        _viewerImages = [];
        _viewerList = null;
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

    /// <summary>裏で保存している続きから・しおりを待つ（裏のスレッドで呼ぶ。保存が止まっていても 5 秒で先へ進む）。</summary>
    private static void WaitForSaves(Task saved)
    {
        try
        {
            saved.Wait(TimeSpan.FromSeconds(5));
        }
        catch (AggregateException)
        {
            // 保存に失敗していても開く（保存の側で知らせる）
        }
    }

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

    /// <summary>開いた・ページを送った: 続きからのページを裏で保存する（順番どおりに、1 つずつ）。</summary>
    private void SaveProgress(WorkSummary work, ViewerViewModel viewer)
    {
        (viewer.SyncedUtc, viewer.IsFollowing) = (DateTime.UtcNow, false);
        SaveProgress(work, viewer.BookPage, viewer.SyncedUtc, null);
    }

    /// <summary>
    /// 閉じる・ほかのタブへ移る: 今のページと日時を残す。開いたままの間にスマホで読み進めていたら、そちらを残す
    /// （2027-01-02 ユーザー指摘「Pocket や Go で読んだ漫画の状況が PC 版に反映されない」。前は、開いていた古いページで書き直していた）。
    /// </summary>
    private void SaveProgressOnLeaving(WorkSummary work, ViewerViewModel viewer)
    {
        if (!viewer.IsFollowing)
            SaveProgress(work, viewer.BookPage, DateTime.UtcNow, viewer.SyncedUtc);
    }

    private void SaveProgress(WorkSummary work, int page, DateTime at, DateTime? unlessAfter)
    {
        _progressSave = _progressSave.ContinueWith(_ =>
        {
            try
            {
                _library.SaveProgress(work, page, null, at, unlessAfter);
            }
            catch (DbException)
            {
                // 保存できなくても読むのは続ける（次のページで再び保存する）
            }
        }, TaskScheduler.Default);
    }
}
