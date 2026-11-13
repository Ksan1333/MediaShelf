using CommunityToolkit.Mvvm.Input;
using MediaShelf.App.Services;
using MediaShelf.Core.Catalog;

namespace MediaShelf.App.ViewModels;

// ビューア・動画のプレイヤーの下の操作の帯（v0.24.0。2026-10-29 ユーザー希望: 右クリックメニューと同じことをボタンで）。
// 対象は見ている作品、左の一覧で選んだ作品があればその作品（ShellViewModel.ViewedOrganize）。
// 移す・消す・名前を変えるときもビューア・プレイヤーを閉じない（2026-11-08 ユーザー希望）。「中身を表示」だけは別の画面へ移るので閉じる。
public sealed partial class ShellViewModel
{
    /// <summary>見ている作品: 動画を開いていれば再生中の作品、そうでなければビューアで見ている作品（情報の欄もこの作品）。</summary>
    public WorkRow? ActionWork => IsVideoOpen ? PlayingWork : ViewerCurrent;

    /// <remarks>ライブラリの外のファイルを開いたとき（v1.13.0）は、DB にない作品なので帯を出さない。</remarks>
    public bool HasActionWork => ActionWork is { } work && !IsLoose(work.Work);

    private void NotifyActionWork()
    {
        OnPropertyChanged(nameof(ActionWork));
        OnPropertyChanged(nameof(HasActionWork));
        NotifyActionTargets();
        RefreshWorkInfo(); // v0.67.0: 情報の欄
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
    /// 帯のボタン。action は favorite / tags / rename / reveal / external / delete / permanent / exclude / return /
    /// copy-path / copy-title / contents / browser / exe、年齢区分は age:inherit などで指定する。入れる先は ActionMoveToCommand。
    /// 相手は ActionTargets（1 件だけの操作は、2 件以上を選んでいるときは何もしない。ボタンも隠す）。
    /// 続けて押せるよう、前の操作の途中でもボタンを押せないようにしない。
    /// </summary>
    [RelayCommand(AllowConcurrentExecutions = true)]
    private async Task WorkActionAsync(string? action)
    {
        var targets = ActionTargets;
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
            case "return":
                await WithTargets(targets, () => ReturnToInboxAsync(null));
                break;
            case "delete":
                await PrepareAndRunViewedChangeAsync(targets, PrepareDeleteAsync);
                break;
            case "permanent":
                await PrepareAndRunViewedChangeAsync(targets, PreparePermanentDeleteAsync);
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
            case "contents":
                ClearPicks();
                CloseViewed();
                await ShowContentsAsync(row);
                break;
            case "exe":
                await EditGameSettingsAsync(row);
                break;
        }
    }

    /// <summary>rows のうち、ビューア・プレイヤーで開ける作品。</summary>
    private List<WorkRow> OpenableRows(IEnumerable<WorkRow> rows) =>
        rows.Where(r => (CanOpenInApp(r.Work) && RootPathOf(r) is not null) || IsInAppVideo(r)).ToList();

    /// <summary>ビューア・プレイヤーで前後に移れる作品（サイドバーの一覧と同じ。入っているグループの中だけ。裏で移している作品は除く）。</summary>
    private List<WorkRow> ViewableRows() => OpenableRows(ShownWorks.Where(r => !_leaving.Contains(r.Work.Id)));

    /// <summary>見ている作品だけを一覧で選ぶ（ビューアを閉じたときに、その作品が一覧で選ばれているように。複数選択に広げない）。</summary>
    private void FocusViewedWork(WorkRow row)
    {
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
        if (IsVideoOpen)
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
        foreach (var r in _viewerImages.Append(_viewerWork).Append(_playerWork))
            if (r is not null)
                ids.Add(r.Work.Id);
        var listed = new Dictionary<string, WorkRow>(StringComparer.Ordinal);
        foreach (var w in Works)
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
            if (!next.HasThumbnail && previous.HasThumbnail)
                next.SetThumbnail(previous.Thumbnail);
            return next;
        }
        _viewerWork = Current(_viewerWork);
        if (_viewerImages.Count > 0)
            _viewerImages = [.. _viewerImages.Select(r => Current(r)!)];
        _playerWork = Current(_playerWork);
        UpdateViewerItems(); // 見ている作品（ViewerCurrent）も新しい行にする
        OnPropertyChanged(nameof(PlayingWork));
        NotifyActionWork();
    }
}
