using System.IO;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MediaShelf.App.Services;

namespace MediaShelf.App.ViewModels;

// ビューア・動画の画面のまま整理する（2026-11-08 ユーザー「整理のときに何か操作をするとビュワーが閉じてその操作が実行されるので、ビュワーにいたまま行ってほしい。
// ビュワーの一覧からも操作したい（一括操作とかも）」）。
//
// 作品を移す・消すとき: 左の一覧はすぐ直し、次の作品へ切り替えて（開いていたファイルはここで放す）、それから裏でファイルを動かす。一覧には戻らない。
// 次の作品がなければ（一覧が空になる）そのときだけ一覧に戻る。続けて押した操作は順に行う（押した分だけ次の作品へ進む。ShellViewModel.FileWork）。
// 名前を変えるときは同じ作品を見続けるので、ファイルを放す間だけ幕（IsViewedHolding）で隠して開き直す。
//
// 左の一覧の複数選択（Ctrl / Shift / チェック）: 選んだ作品（Picks）があれば、下の帯と右クリックの操作の相手は選んだ作品になる。
// 見ている作品（ViewerCurrent）とは別に持つので、選んでも見ている作品は変わらない。
public sealed partial class ShellViewModel
{
    /// <summary>左の一覧で選んでいる作品（Id。行は読み直しで作り直されるので Id で持つ）。</summary>
    private readonly HashSet<string> _picked = [];

    /// <summary>これから移す・消す作品（裏で動かしている間、一覧と「次の作品」から除く）。</summary>
    private readonly HashSet<string> _leaving = [];

    /// <summary>消した・移した作品の次に、開いている途中の作品（左の一覧は、映るのを待たずにこの作品を選ぶ）。</summary>
    private WorkRow? _openingNext;

    private string? _pickAnchor;
    private IReadOnlyList<WorkRow>? _targetsOverride;
    private int _viewedSwaps;

    /// <summary>名前の変更の間、見ている画面を幕で隠す（ファイルを放してから開き直すまで）。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsMediaListVisible), nameof(IsNavVisible))]
    public partial bool IsViewedHolding { get; private set; }

    private const string RenamingText = "名前を変更しています…";

    /// <summary>幕に出す文。</summary>
    [ObservableProperty]
    public partial string ViewedHoldingText { get; private set; } = RenamingText;

    partial void OnIsViewedHoldingChanged(bool value)
    {
        if (!value)
            UpdateViewerItems(); // 開き直せなかったときは、左の一覧をふだんの一覧へ戻す
    }

    /// <summary>左の一覧で選んでいる件数。</summary>
    public int PickCount => _picked.Count;

    public bool HasPicks => _picked.Count > 0;

    /// <summary>下の帯・右クリックの操作の相手（選んだ作品があればそれ、なければ見ている作品）。並びは左の一覧と同じ。</summary>
    public IReadOnlyList<WorkRow> ActionTargets =>
        _picked.Count > 0 ? ViewerDisplayOrder().Where(r => _picked.Contains(r.Work.Id) && !IsLoose(r.Work)).SelectMany(r => r.Album?.Tracks ?? [r]).ToList()
        : ActionWork is not { } viewed || IsLoose(viewed.Work) ? [] // ライブラリの外のファイル（v1.13.0）は操作しない
        : IsContentsOpen && AlbumOf(viewed.Work) is { } album ? [.. album.Tracks.Select(RowFor)] : [viewed]; // 1 曲ずつの作品が並ぶフォルダーは、その曲すべて

    /// <summary>操作の相手が 1 件のとき、その作品（名前の変更・場所を開くなど 1 件だけの操作に使う）。</summary>
    public WorkRow? ActionSingle => ActionTargets is { Count: 1 } targets ? targets[0] : null;

    public bool IsActionSingle => ActionSingle is not null;

    /// <summary>帯の先頭・右クリックの先頭に出す操作の相手。</summary>
    public string ActionTargetText => _picked.Count switch
    {
        0 => ActionWork?.Title ?? "",
        1 => ActionSingle?.Title ?? ViewerItems.FirstOrDefault(r => r.IsPicked)?.DisplayName ?? "",
        var count => $"{count:N0} 件を選択中",
    };

    /// <summary>左の一覧の見出しの「3 件を選択中」。</summary>
    public string PickText => $"{_picked.Count:N0} 件を選択中";

    /// <summary>
    /// 左の一覧の並び（2026-11-20 から種類の見出しは並びが変わらないときだけ付けるので、いつも ViewerItems の並び = ギャラリーの並び）。
    /// </summary>
    private IEnumerable<WorkRow> ViewerDisplayOrder() => ViewerItems;

    private void NotifyActionTargets()
    {
        if (IsInboxPage || ActionAuthorDestinations.Count > 0)
            RefreshAuthorDestinations(); // 2026-11-24: 仕分けの帯の先頭に、見ている作品の作者のフォルダー
        OnPropertyChanged(nameof(PickCount));
        OnPropertyChanged(nameof(HasPicks));
        OnPropertyChanged(nameof(PickText));
        OnPropertyChanged(nameof(ActionTargets));
        OnPropertyChanged(nameof(ActionSingle));
        OnPropertyChanged(nameof(IsActionSingle));
        OnPropertyChanged(nameof(ActionTargetText));
        OnPropertyChanged(nameof(ActionFavoriteText));
        OnPropertyChanged(nameof(ActionIsFavorite));
        OnPropertyChanged(nameof(CanShowActionAiPrompt));
        NotifyLooseTargets();
        OnPropertyChanged(nameof(CanEditViewed));
        OnPropertyChanged(nameof(EditToolTip));
    }

    /// <summary>Ctrl+クリック・チェック: 見ている作品を変えずに、選択に足す・外す。</summary>
    [RelayCommand]
    private void TogglePick(WorkRow? row)
    {
        if (row is null)
            return;
        if (!_picked.Remove(row.Work.Id))
            _picked.Add(row.Work.Id);
        _pickAnchor = row.Work.Id;
        SyncPickMarks();
    }

    /// <summary>Shift+クリック: 起点（最後に選んだ作品、なければ見ている作品）からその作品までを選ぶ。</summary>
    [RelayCommand]
    private void PickRange(WorkRow? row)
    {
        if (row is null)
            return;
        var order = ViewerDisplayOrder().ToList();
        var anchorId = _pickAnchor ?? ActionWork?.Work.Id;
        var from = order.FindIndex(r => r.Work.Id == anchorId);
        var to = order.FindIndex(r => r.Work.Id == row.Work.Id);
        if (to < 0)
            return;
        if (from < 0)
            from = to;
        _picked.Clear();
        for (var i = Math.Min(from, to); i <= Math.Max(from, to); i++)
            _picked.Add(order[i].Work.Id);
        SyncPickMarks();
    }

    /// <summary>Ctrl+A・「すべて選択」。巻を選んでいる間は、その書庫の巻をすべて選ぶ。</summary>
    [RelayCommand]
    private void PickAll()
    {
        if (HasVolumePicks)
        {
            ChangeVolumePicks(set => set.PickAll());
            return;
        }
        _picked.UnionWith(ViewerItems.Select(r => r.Work.Id));
        SyncPickMarks();
    }

    [RelayCommand]
    private void ClearPicks()
    {
        _picked.Clear();
        _pickAnchor = null;
        Viewer?.Volumes?.ClearPicks();
        SyncPickMarks();
    }

    /// <summary>左の一覧の右クリック: 選択に入っていない作品なら、その作品だけを相手にする（エクスプローラーと同じ）。見ている作品なら選択はいらない。</summary>
    public void PickForMenu(WorkRow row)
    {
        Viewer?.Volumes?.ClearPicks(); // 作品の行の右クリックは、作品が相手
        NotifyVolumePicks();
        if (_picked.Contains(row.Work.Id))
            return;
        _picked.Clear();
        // 1 曲ずつ並ぶ一覧の曲は、開いているフォルダーの曲でも選ぶ（相手を、フォルダーの曲すべてにしない）
        if (row.Work.Id != ActionWork?.Work.Id || IsContentsOpen && row.Album is null && AlbumOf(row.Work) is not null)
            _picked.Add(row.Work.Id);
        _pickAnchor = row.Work.Id;
        SyncPickMarks();
    }

    /// <summary>画面の書き出し用: 左の一覧の先頭から count 件を選ぶ。</summary>
    public void SeedPicks(int count)
    {
        _picked.UnionWith(ViewerDisplayOrder().Take(count).Select(r => r.Work.Id));
        SyncPickMarks();
    }

    /// <summary>行の印を選択に合わせる（一覧にない作品は選択から外す）。</summary>
    private void SyncPickMarks()
    {
        _picked.IntersectWith(ViewerItems.Select(r => r.Work.Id));
        foreach (var row in ViewerItems)
            row.IsPicked = _picked.Contains(row.Work.Id);
        if (HasPicks)
            Viewer?.Volumes?.ClearPicks(); // 作品を選んだら、巻の選択は外す（Delete の相手を 1 つに決める）
        NotifyActionTargets();
        NotifyVolumePicks();
    }

    /// <summary>操作の相手を決めて、右クリックと同じ手順を呼ぶ（手順の中の TargetsOf が相手を読むのは最初の await より前）。</summary>
    private Task WithTargets(IReadOnlyList<WorkRow> targets, Func<Task> run)
    {
        _targetsOverride = targets;
        try
        {
            return run();
        }
        finally
        {
            _targetsOverride = null;
        }
    }

    /// <summary>確認まで済んだ、作品を移す・消す手順（Rows が相手。Run でファイルを変える）。</summary>
    private sealed record PreparedChange(IReadOnlyList<WorkRow> Rows, Func<Task> Run);

    /// <summary>消す・移す前の下調べをしている作品（すばやく 2 回押しても、同じ作品に 2 回行わない）。</summary>
    private readonly HashSet<string> _preparing = [];

    /// <summary>下調べに入る作品を取る（もう移している・調べている作品は除く）。終わったら ReleaseViewedTargets で返す。</summary>
    private List<WorkRow> ClaimViewedTargets(IReadOnlyList<WorkRow> targets)
    {
        var free = targets.Where(r => !_leaving.Contains(r.Work.Id) && !_preparing.Contains(r.Work.Id)).ToList();
        _preparing.UnionWith(free.Select(r => r.Work.Id));
        return free;
    }

    private void ReleaseViewedTargets(IReadOnlyList<WorkRow> targets) => _preparing.ExceptWith(targets.Select(r => r.Work.Id));

    /// <summary>下調べと確認（prepare）を済ませてから、ビューアを出したまま行う。</summary>
    private async Task PrepareAndRunViewedChangeAsync(IReadOnlyList<WorkRow> targets, Func<IReadOnlyList<WorkRow>, Task<PreparedChange?>> prepare)
    {
        var free = ClaimViewedTargets(targets);
        if (free.Count == 0)
            return;
        PreparedChange? change;
        try
        {
            change = await prepare(free);
        }
        finally
        {
            ReleaseViewedTargets(free);
        }
        await RunViewedChangeAsync(change);
    }

    /// <summary>ビューアを出したまま、確認まで済んだ手順を行う。</summary>
    private Task RunViewedChangeAsync(PreparedChange? change) =>
        change is null ? Task.CompletedTask : ChangeViewedAsync(change.Rows, _ => change.Run());

    /// <summary>
    /// rows を一覧から外す変更を、ビューアを出したまま行う。見ている作品が rows にあれば先に次の作品を開き、前の変更が終わるのを待ってから apply を呼ぶ。
    /// apply には「一覧を直した直後に呼ぶ」手続きを渡す。
    /// </summary>
    private async Task ChangeViewedAsync(IReadOnlyList<WorkRow> rows, Func<Func<Task>, Task> apply)
    {
        var ids = IdsOf(rows);
        var wasInGroup = _openGroup is not null;
        var settled = false;
        async Task Settle()
        {
            if (settled)
                return;
            settled = true;
            await SettleViewedAsync(ids, wasInGroup);
        }
        var left = LeaveViewedAsync(ids);
        await InTurnAsync(async () =>
        {
            try
            {
                await left;
                await apply(Settle);
            }
            finally
            {
                await Settle();
            }
        });
    }

    /// <summary>pending の作品を、ビューアを出したまま外す。左の一覧とギャラリーはすぐ直し、見ている作品が入っていれば次の作品を開く。</summary>
    private async Task LeaveViewerAsync(PendingChange pending)
    {
        var ids = IdsOf(pending.Rows);
        var viewed = ViewedIn(ids);
        await LeaveViewedAsync(ids, () => TakeOut(pending.Rows));
        if (pending.Cancelled)
            return;
        if (viewed is not null)
            pending.MovedOn = (viewed, ViewedRow()?.Work.Id);
        RefreshImageList(ids);
        RebindViewedRows();
        await LeaveViewerOnlyIfNothingOpenAsync();
    }

    /// <summary>
    /// ids の作品を左の一覧から外し、見ている作品が入っていれば次の作品へ切り替える（開けなければその次。どれも開けなければ閉じる）。
    /// 切り替えると、開いていたファイルは放される。左の一覧は、次の作品が映るのを待たずに直す。takeOut は、ギャラリーから外す手続き。
    /// </summary>
    private async Task LeaveViewedAsync(IReadOnlySet<string> ids, Action? takeOut = null)
    {
        _leaving.UnionWith(ids);
        _picked.ExceptWith(ids);
        var viewed = ViewedIn(ids);
        List<WorkRow> nexts = viewed is null ? [] : [.. NextViewedCandidates(viewed.Work.Id).Take(5)];
        if (nexts is [var first, ..])
        {
            _openingNext = first;
            EnterGroupOf(first);
            FocusViewedWork(first);
        }
        takeOut?.Invoke();
        UpdateViewerItems();
        if (viewed is null)
            return;
        using var loading = BeginLoading("次の作品を開いています…");
        foreach (var next in nexts)
        {
            _openingNext = next;
            await OpenViewedAsync(next);
            if (!ReferenceEquals(_openingNext, next))
                return; // 映った。か、その間に、自分でほかの作品を選んだ・閉じた・やめた
            if (IsViewing(next))
            {
                _openingNext = null;
                return;
            }
        }
        _openingNext = null;
        CloseViewed();
    }

    /// <summary>row を開く（左の一覧ではすぐ選び、開いた知らせは出さない）。</summary>
    private async Task OpenQuietlyAsync(WorkRow row)
    {
        _openingNext = row;
        UpdateViewerItems();
        await OpenViewedAsync(row);
        if (ReferenceEquals(_openingNext, row))
            _openingNext = null;
    }

    /// <summary>次の作品を開いている途中なら、開くのをやめて、見ていた作品のままにする（外すのをやめたとき）。</summary>
    private void StayOnViewed(IReadOnlySet<string> ids)
    {
        if (_openingNext is null || ViewedRow() is not { } viewed || !ids.Contains(viewed.Work.Id))
            return;
        _openingNext = null;
        _viewerLoadingId = null;
        ++_viewerOpen;
        ++_playerOpen;
        ++_contentsOpen;
    }

    /// <summary>
    /// 見ている作品の次（なければ前）の作品を、グループの中 → 一覧全体の順に挙げる。左の一覧を絞っている（エクスプローラーから開いた
    /// 同じフォルダーの画像など）ときは、左の一覧の中だけ（尽きたら閉じる）。
    /// 2026-11-20 ユーザー指摘「ビュワーで削除するといちいちギャラリーに戻される」: フォルダー画面では一覧の行（ファイル）とビューアの作品が
    /// 別の行だったので次が見つからず、閉じて一覧に戻っていた（ViewedSource で同じ行にした）。
    /// </summary>
    private IEnumerable<WorkRow> NextViewedCandidates(string id)
    {
        var seen = new HashSet<string>();
        List<WorkRow>[] orders = NarrowedList is { } narrowed && narrowed.Any(r => r.Work.Id == id) ? [OpenableRows(narrowed)]
            : IsFolderMode ? [OpenableRows(ViewedSource)]
            : [OpenableRows(ViewerSource), OpenableRows(MergeAlbums(Works, row => row, AlbumRow))];
        foreach (var order in orders)
        {
            var at = order.FindIndex(r => r.Shows(id));
            var forward = order.Skip(at + 1);
            var backward = Enumerable.Range(0, Math.Max(at, 0)).Reverse().Select(i => order[i]);
            foreach (var row in forward.Concat(backward))
            {
                if (!_leaving.Contains(row.Work.Id) && seen.Add(row.Work.Id))
                    yield return row;
            }
        }
    }

    /// <summary>row を開く（入っているグループと違えば、そのグループに入り直す）。</summary>
    private async Task OpenViewedAsync(WorkRow row)
    {
        EnterGroupOf(row);
        FocusViewedWork(row);
        if (IsInAppAudio(row))
            await ShowContentsAsync(row, row.Album is not null, replaces: true);
        else if (IsInAppVideo(row))
            await OpenPlayerAsync(row);
        else
            await OpenViewerAsync(row);
    }

    /// <summary>
    /// フォルダーにまとめて入っているときに、row のグループへ入り直す。
    /// おまかせのシリーズは移すと名前が変わり、読み直しでグループから出てしまうので、入っていたかどうか（wasInGroup）も渡せる。
    /// 2026-11-22: フォルダーの階層では、今のフォルダーに並んでいなければ、その作品のフォルダーへ入る（いちばん上のフォルダーにいるときも）。
    /// </summary>
    private void EnterGroupOf(WorkRow row, bool wasInGroup = false)
    {
        if (IsTreeView)
        {
            if (AlbumOf(row.Work) is null || !IsContentsOpen && row.Album is null)
                EnterTreeFolderOf(row); // 曲をまとめたカードは、そのフォルダーには入らずに開く
        }
        else if ((_openGroup is not null || wasInGroup) && IsGrouped && ListGroupDisplay == GroupDisplay.Folders && _openGroup != row.GroupLabel)
            OpenGroup(row.GroupLabel);
    }

    /// <summary>
    /// 一覧を直したあと: 外した印を消し、見ている作品の行を新しいものに差し替える。
    /// 画像は前後の画像のパスを持っているので、外した画像が並びに残っていれば、見ている画像のまま並びを作り直す。
    /// </summary>
    private async Task SettleViewedAsync(IReadOnlySet<string> ids, bool wasInGroup)
    {
        _leaving.ExceptWith(ids);
        if (!IsMediaListVisible)
            return;
        if (ActionWork?.Work.Id is { } viewedId && ListedRow(viewedId) is { } fresh)
        {
            EnterGroupOf(fresh, wasInGroup);
            FocusViewedWork(fresh);
        }
        await PruneViewerListAsync(ids);
        RefreshImageList(ids);
        RebindViewedRows();
    }

    /// <summary>
    /// 左の一覧を絞っている（同じ投稿・同じフォルダー）とき、消した・移したファイルの行を外す（元の場所にファイルがないもの。消せなかったものは残す）。
    /// 2026-11-20: 前は絞った一覧に消したファイルが残っていた。
    /// </summary>
    private async Task PruneViewerListAsync(IReadOnlySet<string> ids)
    {
        if (_viewerList is not { } list || list.Where(r => ids.Contains(r.Work.Id)).ToList() is not { Count: > 0 } changed)
            return;
        var kept = await OnDiskAsync(changed);
        if (ReferenceEquals(list, _viewerList))
            _viewerList = list.Where(r => !ids.Contains(r.Work.Id) || kept.Contains(r.Work.Id)).ToList();
    }

    /// <summary>ファイル・フォルダーが元の場所にある行（作品の Id）。ディスクに聞くのは画面の外で。</summary>
    private Task<HashSet<string>> OnDiskAsync(IEnumerable<WorkRow> rows)
    {
        var paths = rows.Select(r => (r.Work.Id, Path: ImagePathOf(r))).ToList();
        return _drives.QueryAsync(() => paths.Where(p => p.Path is { } path && (File.Exists(path) || Directory.Exists(path))).Select(p => p.Id).ToHashSet(StringComparer.Ordinal));
    }

    /// <summary>
    /// Ctrl+Z で戻したあと、左の一覧を絞っていれば（同じ投稿・同じフォルダー）、消す・移す前の並びに戻す（戻したファイルも元の位置に出す）。
    /// before は消す・移す前の左の一覧。別のものを開いていれば何もしない。
    /// </summary>
    private async Task RestoreViewerListAsync((IReadOnlyList<WorkRow>? List, string Label) before)
    {
        if (before.List is not { } list || _viewerList is not { } now || _viewerListLabel != before.Label)
            return;
        var shown = IdsOf(now);
        var back = await OnDiskAsync(list.Where(r => !shown.Contains(r.Work.Id)));
        if (back.Count > 0 && ReferenceEquals(now, _viewerList))
            RestoreViewerList(before, back);
    }

    /// <summary>絞った左の一覧に、back の行を before の位置で入れ直す（ファイルが戻るのは待たない）。</summary>
    private void RestoreViewerList((IReadOnlyList<WorkRow>? List, string Label) before, IReadOnlySet<string> back)
    {
        if (before.List is not { } list || _viewerList is not { } now || _viewerListLabel != before.Label)
            return;
        var shown = now.ToDictionary(r => r.Work.Id, StringComparer.Ordinal);
        var known = IdsOf(list);
        _viewerList = [.. list.Where(r => shown.ContainsKey(r.Work.Id) || back.Contains(r.Work.Id)).Select(r => shown.GetValueOrDefault(r.Work.Id, r)),
            .. now.Where(r => !known.Contains(r.Work.Id))];
    }

    /// <summary>画像のビューアの並びに ids の画像があれば、見ている画像のまま作り直す。</summary>
    private void RefreshImageList(IReadOnlySet<string> ids)
    {
        if (Viewer is null || _viewerWork is not null || !_viewerImages.Any(r => ids.Contains(r.Work.Id)))
            return;
        ReopenImageList(ids);
    }

    /// <summary>
    /// 画像のビューアを、見ている画像のまま今の一覧の並びで作り直す（skip の画像を見ているときは作り直さない）。
    /// 2026-11-20: Ctrl+Z でごみ箱から戻した画像も、前後へ送れるようにする。
    /// </summary>
    private void ReopenImageList(IReadOnlySet<string>? skip = null)
    {
        if (Viewer is not { } viewer || _viewerWork is not null || _viewerImages.Count == 0)
            return;
        var page = viewer.CurrentPage;
        if (page >= _viewerImages.Count)
            return;
        var current = _viewerImages[page].Work.Id;
        if (skip?.Contains(current) == true)
            return;
        var pages = viewer.DisplayedPages;
        var status = StatusText;
        if (_viewerList is { } narrowed)
        {
            // 左の一覧を絞っている（同じ投稿・同じフォルダーの画像）: 外した画像を除いた並び（PruneViewerListAsync）のまま
            if (narrowed.FirstOrDefault(r => r.Work.Id == current) is not { } kept)
                return;
            OpenImages(kept, narrowed, _viewerListLabel, isRebuild: true);
        }
        else if (ListedRow(current) is { } row)
        {
            OpenImages(row, isRebuild: true);
        }
        else
        {
            return;
        }
        Viewer?.KeepShowing(pages);
        StatusText = status;
    }

    /// <summary>
    /// 一覧に出ている作品の行（読み直したあとの新しい行）。フォルダー画面では、ライブラリの作品のファイルはその作品の行（ViewedSource）。
    /// </summary>
    private WorkRow? ListedRow(string id) =>
        IsFolderMode ? ViewedSource.FirstOrDefault(r => r.Work.Id == id) : Works.FirstOrDefault(w => w.Work.Id == id);

    /// <summary>名前の変更（1 件）: 入力はビューアの上で聞く。見ている作品なら、ファイルを放す間だけ幕で隠し、同じ作品を同じ位置で開き直す。</summary>
    private async Task RenameViewedAsync(WorkRow row)
    {
        if (AskRename(row) is not { } name)
            return;
        await FileWork;
        var ids = new HashSet<string> { row.Work.Id };
        var wasInGroup = _openGroup is not null;
        if (ActionWork?.Work.Id != row.Work.Id)
        {
            await ApplyRenameAsync(row, name, () => SettleViewedAsync(ids, wasInGroup));
            return;
        }
        IsViewedHolding = true;
        var wasPlaying = IsPlayingShown;
        try
        {
            CloseViewed();
            await _progressSave; // 続きからの位置を残してから開き直す
            await ApplyRenameAsync(row, name, async () =>
            {
                await ReopenRenamedAsync(row.Work.Id, wasInGroup);
                IsViewedHolding = false;
                if (wasPlaying && IsContentsOpen)
                    Contents!.ResumeCommand.Execute(null);
            });
        }
        finally
        {
            IsViewedHolding = false;
        }
    }

    private async Task ReopenRenamedAsync(string id, bool wasInGroup)
    {
        if (IsFolderMode)
            await RereadFolderAsync(); // フォルダー画面: 新しい名前のファイルを一覧に出す
        if (ListedRow(id) is not { } row)
            return;
        var status = StatusText;
        EnterGroupOf(row, wasInGroup);
        await OpenViewedAsync(row);
        StatusText = status;
    }
}
