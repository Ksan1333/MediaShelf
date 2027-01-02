using CommunityToolkit.Mvvm.Input;
using MediaShelf.Core.Catalog;
using MediaShelf.Core.Model;

namespace MediaShelf.App.ViewModels;

// ビューア・動画のプレイヤーの下の操作の帯（v0.24.0。2026-10-29 ユーザー希望: 右クリックメニューと同じことをボタンで）。
// 対象は見ている作品、左の一覧で選んだ作品があればその作品（ShellViewModel.ViewedOrganize）。
// 移す・消す・名前を変えるときもビューア・プレイヤーを閉じない（2026-11-08 ユーザー希望）。「中身を表示」だけは別の画面へ移るので閉じる。
public sealed partial class ShellViewModel
{
    /// <summary>
    /// 見ている作品（★・情報の欄・下の段の相手）: 音声の画面を出していればその作品、動画を開いていれば再生中の作品、
    /// そうでなければビューアで見ている作品。消した・移したあとは、次の作品（映る前から）。
    /// </summary>
    public WorkRow? ActionWork => _openingNext ?? (IsContentsOpen ? Contents!.Work : IsVideoOpen ? PlayingWork : ViewerCurrent);

    /// <remarks>ライブラリの外のファイルを開いたとき（v1.13.0）は、DB にない作品なので帯を出さない。</remarks>
    public bool HasActionWork => ActionWork is { } work && !IsLoose(work.Work);

    /// <summary>何かを見ているか（情報の欄は、ライブラリの外のファイルでも出せる）。</summary>
    public bool HasViewedWork => ActionWork is not null;

    private void NotifyActionWork()
    {
        OnPropertyChanged(nameof(ActionWork));
        OnPropertyChanged(nameof(HasViewedWork));
        OnPropertyChanged(nameof(HasActionWork));
        NotifyActionTargets();
        RefreshWorkInfo(); // v0.67.0: 情報の欄
        RefreshViewedRating(); // 2026-12-16: 上の帯の★
        FollowViewedInGallery(); // 2026-11-22: ギャラリーと並べているときは、左のギャラリーでも見ている作品を選ぶ
    }

    public string ActionFavoriteText
    {
        get
        {
            var targets = ActionTargets;
            var text = ActionIsFavorite ? "お気に入りから外す" : "お気に入り";
            return targets.Count > 1 ? $"{text}（{targets.Count:N0} 件）" : text;
        }
    }

    /// <summary>帯の相手がすべてお気に入りか（星を塗る）。</summary>
    public bool ActionIsFavorite => ActionTargets is { Count: > 0 } targets && targets.All(t => IsFavoriteShown(t.Work));

    /// <summary>
    /// 帯のボタン。action は favorite / tags / rename / reveal / external / delete / exclude / return /
    /// copy-path / copy-title / contents / browser / exe、年齢区分は age:inherit などで指定する。入れる先は ActionMoveToCommand。
    /// 相手は ActionTargets（1 件だけの操作は、2 件以上を選んでいるときは何もしない。ボタンも隠す）。
    /// 続けて押せるよう、前の操作の途中でもボタンを押せないようにしない。
    /// </summary>
    [RelayCommand(AllowConcurrentExecutions = true)]
    private async Task WorkActionAsync(string? action)
    {
        if (action == "delete" && !IsNewPress("delete", DeletePressGap))
            return;
        if (action == "delete" && HasVolumePicks)
        {
            await DeleteViewerVolumeAsync(null); // 2026-12-19: 巻を選んでいる間は、下の帯のごみ箱も巻が相手（作品ごと消さない）
            return;
        }
        var targets = ActionTargets;
        if (action == "delete" && (targets.Count > 0 || LooseTargets.Count > 0))
        {
            // 2026-11-20: ライブラリの作品とライブラリの外のファイル（フォルダー画面のファイル）が混ざっていても、確認なしでまとめてごみ箱へ移す。
            // 見ている作品を消すときは先に次の作品を開く（ビューアを閉じない）。Ctrl+Z で戻せる
            await DeleteViewedAsync([.. targets, .. LooseTargets]);
            RebindViewedRows();
            await LeaveViewerOnlyIfNothingOpenAsync();
            return;
        }
        if (action is not null && targets.Count == 0 && LooseTargets is { Count: > 0 } loose)
        {
            await LooseActionAsync(action, loose); // ライブラリの外のファイル（v1.14.0）
            return;
        }
        if (action is null || targets.Count == 0)
            return;
        var single = targets.Count == 1 ? targets[0] : null;
        switch (action)
        {
            case "favorite":
                await WithTargets(targets, () => ToggleFavoriteAsync(null));
                break;
            case "tags":
                await WithTargets(targets, () => EditTagsAsync(null));
                break;
            case "collect":
                await AddToCollectionAsync(targets);
                break;
            case "return":
                await WithTargets(targets, () => ReturnToInboxAsync(null));
                break;
            case "exclude":
                await RunViewedChangeAsync(PrepareExclude(targets));
                break;
            default:
                if (action.StartsWith("age:", StringComparison.Ordinal))
                    await WithTargets(targets, () => SetWorkAgeRatingAsync(action[4..]));
                else if (single is not null)
                    await SingleWorkActionAsync(action, single);
                break;
        }
        RebindViewedRows();
    }

    /// <summary>これより短い間に続けて押したごみ箱は、連打とみなす（ミリ秒）。</summary>
    private const long DeletePressGap = 700;

    /// <summary>入れる先・確認済みの連打とみなす間（ミリ秒）。見ながら続けて仕分けるので、ダブルクリックだけを除く長さにする。</summary>
    private const long SortPressGap = 400;

    /// <summary>作品を一覧から外す操作を、最後に押した時刻（操作ごと）。</summary>
    private readonly Dictionary<string, long> _lastPresses = [];

    /// <summary>時計（テストで差し替える）。</summary>
    internal Func<long> PressClock { get; set; } = () => Environment.TickCount64;

    /// <summary>
    /// ごみ箱・入れる先・確認済みを連打しても、押し始めたときに見ていた作品だけを相手にする（作品を外すと次の作品に替わるので、
    /// 2 回目からは次の作品が相手になってしまう）。ビューアでは、次の作品がまだ映っていない間（HDD が遅いときなど）に押したものも数えない。
    /// </summary>
    private bool IsNewPress(string action, long gap)
    {
        var now = PressClock();
        long? last = _lastPresses.TryGetValue(action, out var at) ? at : null;
        _lastPresses[action] = now; // 連打が続く間は、数え直す
        var (target, previous) = (KeyOf(SelectedItem), _lastPressed);
        _lastPressed = target;
        if (last is null || HasAnyPicks)
            return true; // 左の一覧で選んだものは、持ち主が選び直している
        if (now - last < gap) // 一覧で、持ち主が自分でほかの作品を選び直していれば、連打ではない
            return (!IsMediaListVisible || IsGalleryActive) && target is not null && !target.Equals(previous) && !target.Equals(_autoSelected);
        if (!IsMediaListVisible || IsGalleryActive)
            return true;
        if (_openingNext is null && Viewer is not { IsPageLoading: true } && _viewerLoadingId is null && !(IsVideoOpen && Player is { IsLoading: true }))
            return true;
        StatusText = "次の作品を開いています。映ってからもう一度押してください";
        return false;
    }

    /// <summary>作品を外したあとに自動で選んだものと、最後に操作を押したときに選んでいたもの。</summary>
    private object? _autoSelected, _lastPressed;

    private static object? KeyOf(GalleryItem? item) => item is WorkRow row ? row.Work.Id : item;

    /// <summary>1 件だけの操作。</summary>
    private async Task SingleWorkActionAsync(string action, WorkRow row)
    {
        switch (action)
        {
            case "reveal":
                Reveal(row);
                break;
            case "external":
                OpenExternal(row);
                break;
            case "copy-path":
                CopyPath(row);
                break;
            case "copy-title":
                CopyTitle(row);
                break;
            case "browser":
                OpenInBrowser(row);
                break;
            case "prompt":
                await ShowAiPromptAsync(row);
                break;
            case "rename":
                await RenameViewedAsync(row);
                break;
            case "edit":
                await EditContentAsync(row);
                break;
            case "contents":
                ClearPicks();
                if (!IsContentsOpen)
                    CloseViewed();
                await ShowContentsAsync(row, row.Album is not null);
                break;
            case "exe":
                await EditGameSettingsAsync(row);
                break;
        }
    }

    /// <summary>
    /// rows のうち、ビューア・プレイヤーで開ける作品。フォルダー画面のライブラリの外のファイルは、アプリの中で見る・再生する画像・動画・ZIP・PDF
    /// （2026-11-20: 前はフォルダー画面のファイルを左の一覧に出さず、エクスプローラーから開いたときと同じく同じフォルダーの同じ種類のファイルを並べていた）。
    /// </summary>
    private List<WorkRow> OpenableRows(IEnumerable<WorkRow> rows) =>
        rows.Where(r => IsLoose(r.Work) ? IsViewableFile(r) : (CanOpenInApp(r.Work) && RootPathOf(r) is not null) || IsInAppVideo(r) || IsInAppAudio(r)).ToList();

    /// <summary>ライブラリの外のファイルの行で、アプリの中で見る・再生するもの（画像・動画・ZIP・PDF）。</summary>
    private bool IsViewableFile(WorkRow row) =>
        row.Work.Unit == WorkUnit.File && FileClassifier.Classify(row.Work.SourcePath) switch
        {
            FileCategory.Image or FileCategory.Archive or FileCategory.Pdf => true,
            FileCategory.Video => _players is not null,
            _ => false,
        };

    /// <summary>ビューア・プレイヤーで前後に移れる作品（サイドバーの一覧と同じ。入っているグループの中だけ。裏で移している作品は除く）。</summary>
    private List<WorkRow> ViewableRows() => OpenableRows(ViewerSource.Where(r => !_leaving.Contains(r.Work.Id)));

    /// <summary>見ている作品だけを一覧で選ぶ（ビューアを閉じたときに、その作品が一覧で選ばれているように。複数選択に広げない）。</summary>
    private void FocusViewedWork(WorkRow row)
    {
        row = GalleryRowOf(row); // フォルダー画面: ライブラリの作品はそのファイルの行
        if (!Items.Contains(row) || (ReferenceEquals(SelectedItem, row) && !IsMultiSelected))
            return;
        _syncingSelection = true;
        try
        {
            if (ReferenceEquals(SelectedItem, row))
                ClearSelectionFlags(row);
            SelectedItem = row;
        }
        finally
        {
            _syncingSelection = false;
        }
    }

    /// <summary>見ているビューア・動画を閉じる（次に開ける作品がないとき・別の画面へ移るとき）。</summary>
    private void CloseViewed()
    {
        if (IsContentsOpen)
        {
            if (Contents!.NowPlaying is not null)
                StopPlayer();
            LeaveContents();
            Contents = null;
        }
        else if (IsVideoOpen)
            StopPlayer();
        else
            DisposeViewer();
    }

    /// <summary>一覧を読み直すと作品の行が作り直されるので、見ている作品の行を新しいものに差し替える（帯の表示を最新にする）。</summary>
    private void RebindViewedRows()
    {
        // 一覧（Works）にない作品（アーティストの画面の欄などから開いたもの）は、読み直した作品から行を作る。
        // 前は古い行のままで、お気に入りなどを押しても帯・情報に出なかった（2026-11-13 ユーザー指摘「ビュワーでお気に入り推しても反映されない」）
        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var r in _viewerImages.Append(_viewerWork).Append(_playerWork).Append(Contents?.Work))
            if (r is not null)
                ids.Add(r.Work.Id);
        var listed = new Dictionary<string, WorkRow>(StringComparer.Ordinal);
        foreach (var w in IsFolderMode ? ViewedSource : Works) // フォルダー画面: ライブラリの作品のファイルはその作品の行
            if (ids.Contains(w.Work.Id))
                listed.TryAdd(w.Work.Id, w);
        var fresh = new Dictionary<string, WorkSummary>(StringComparer.Ordinal);
        if (listed.Count < ids.Count)
            foreach (var w in _allWorks)
                if (ids.Contains(w.Id) && !listed.ContainsKey(w.Id))
                    fresh.TryAdd(w.Id, w);
        WorkRow? Current(WorkRow? row) => row is null ? null
            : listed.TryGetValue(row.Work.Id, out var shown) ? shown
            : fresh.TryGetValue(row.Work.Id, out var updated) && !ReferenceEquals(updated, row.Work) ? WithThumbnailOf(RowFor(updated), row)
            : row;
        // 作り直した行は、前の行の絵を引き継ぐ（読み直すまでサムネイルが消えないように）
        static WorkRow WithThumbnailOf(WorkRow next, WorkRow previous)
        {
            if (!next.HasThumbnail && previous.HasThumbnail && next.Work.ThumbnailPath == previous.Work.ThumbnailPath)
                next.SetThumbnail(previous.Thumbnail);
            return next;
        }
        _viewerWork = Current(_viewerWork);
        if (_viewerImages.Count > 0)
            _viewerImages = [.. _viewerImages.Select(r => Current(r)!)];
        _playerWork = Current(_playerWork);
        if (Contents is { } contents && Current(contents.Work) is { } shownRow && !ReferenceEquals(shownRow, contents.Work))
            contents.Rebind(shownRow);
        UpdateViewerItems(); // 見ている作品（ViewerCurrent）も新しい行にする
        OnPropertyChanged(nameof(PlayingWork));
        NotifyActionWork();
    }
}
