using MediaShelf.App.Services;
using MediaShelf.Core.Catalog;
using MediaShelf.Core.Model;

namespace MediaShelf.App.ViewModels;

// ---- 消す・移す・元に戻すは、先に一覧へ反映する（2026-12-31 ユーザー指摘「新着の整理で削除したり移動したり、キャンセルしたときにすぐに一覧やギャラリーに反映されない」）----
// 押したその場でギャラリーとビューアの左の一覧を直し、ファイルは裏で、押した順に 1 つずつ動かす（FileWork）。動かせなかったものは一覧に戻す。
// 前は、ファイルを動かし終えて DB を直すまで一覧に残り（別のドライブへは写して照合するので長い）、その間は次の操作も押せなかった。
// 移す作品を先に外すのは新着の整理だけ（ほかの画面では、移しても同じ一覧に残ることが多い）。
// フォルダー画面はディスクの中身を並べているので、動かし終えてから直す（ShellViewModel.ViewedOrganize の ChangeViewedAsync）。
public sealed partial class ShellViewModel
{
    /// <summary>一覧から先に外した、まだファイルを動かし終わっていない操作。to は入れる先（null なら、ごみ箱へ）。</summary>
    private sealed class PendingChange(IReadOnlyList<WorkRow> rows, long order, MoveDestination? to = null)
    {
        public IReadOnlyList<WorkRow> Rows { get; } = rows;

        /// <summary>押した順（「元に戻す」は新しいものから）。</summary>
        public long Order { get; } = order;

        public bool IsDelete => to is null;

        /// <summary>外す前のビューアの左の一覧（絞っていたとき。戻したら元の並びに戻す）。</summary>
        public (IReadOnlyList<WorkRow>? List, string Label) ViewerBefore { get; init; }

        /// <summary>ファイルを動かし始めた（ここからは、やめずに、終わってから戻す）。</summary>
        public bool Started { get; set; }

        /// <summary>動かし始める前に「元に戻す」を押した。</summary>
        public bool Cancelled { get; set; }

        /// <summary>動かしている途中に「元に戻す」を押した（終わりしだい Step で戻す）。</summary>
        public bool Undone { get; set; }

        /// <summary>動かし終えたものの戻し方（1 件も動かせなかったら null のまま）。</summary>
        public UndoStep? Step { get; set; }

        /// <summary>次の操作を待たせずに、終わったあとですること（中身だけを移したフォルダーの走査）。</summary>
        public Func<Task>? Then { get; set; }

        /// <summary>1 件も消せないと分かった（ごみ箱が使えない場所など。何もしていない）。</summary>
        public bool Refused { get; set; }

        /// <summary>外したとき、ビューアで見ていた作品と、代わりに開いた作品（消せなければ、見ていた作品に戻す）。</summary>
        public (WorkRow Viewed, string? Next)? MovedOn { get; set; }

        public string What => Rows is [var one] ? $"「{UndoName(one.Title)}」" : $"{Rows.Count:N0} 件";

        /// <summary>「元に戻す」に添える文（覚えた操作の Label と同じ形）。</summary>
        public string Label => What + (to is null ? "をごみ箱へ移した" : to.Kind == DestinationKind.Shelf ? "をしまった" : $"を{UndoName($"「{to.FolderText}」")}へ移した");

        /// <summary>「〇〇のをやめました」に入れる言葉。</summary>
        public string Doing => to is null ? "消す" : to.Kind == DestinationKind.Shelf ? "しまう" : "移す";
    }

    /// <summary>押した順。</summary>
    private readonly List<PendingChange> _pendingChanges = [];

    /// <summary>元に戻している作品と、ファイルが戻り終わるまで（一覧にはもう出ているので、開くのはそれを待ってから）。</summary>
    private readonly Dictionary<string, Task> _comingBack = new(StringComparer.Ordinal);

    /// <summary>ほかの窓にまだ知らせていない、外した・戻した作品。</summary>
    private readonly HashSet<string> _unpublished = new(StringComparer.Ordinal);

    /// <summary>順番を待っている操作と、動かしている操作の数。</summary>
    private int _fileWorks;

    private bool _rootCountsStale;

    /// <summary>一覧に先に反映した分のファイルを、全部動かし終わるまで（失敗しない）。</summary>
    internal Task FileWork { get; private set; } = Task.CompletedTask;

    /// <summary>分けた窓の分も、全部動かし終わるまで。</summary>
    internal Task AllFileWork => Task.WhenAll((Group?.Shells ?? [this]).Select(s => s.FileWork));

    /// <summary>まだ動かし終わっていない操作のうち、次に「元に戻す」で戻すもの。</summary>
    private PendingChange? LastPending => _pendingChanges.LastOrDefault(p => p is { Cancelled: false, Undone: false, Rows.Count: > 0 });

    private static HashSet<string> IdsOf(IEnumerable<WorkRow> rows) => rows.Select(r => r.Work.Id).ToHashSet(StringComparer.Ordinal);

    /// <summary>前の操作が終わってから run する（呼んだ順）。run の中から、もう一度呼ばないこと（自分を待って止まる）。</summary>
    private async Task InTurnAsync(Func<Task> run)
    {
        var previous = FileWork;
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        FileWork = done.Task;
        Interlocked.Increment(ref _fileWorks);
        try
        {
            await previous;
            await run();
        }
        finally
        {
            Interlocked.Decrement(ref _fileWorks);
            done.SetResult();
        }
    }

    /// <summary>targets をすぐ一覧から外し、裏でごみ箱へ移す（then は、移したあと続けてすること）。1 件でも移したら true。</summary>
    private async Task<bool> DeleteAtOnceAsync(IReadOnlyList<WorkRow> targets, Func<Task>? then = null)
    {
        targets = [.. targets.Where(t => !IsLeaving(t))];
        if (targets.Count == 0)
            return false;
        // 保管フォルダーの作品は一覧に残す（消さない理由は PrepareDeleteAsync が出す）。ライブラリの外のファイルは、ビューアの左の一覧からだけ先に外す
        var pending = new PendingChange([.. targets.Where(t => !t.Work.IsKept && (IsMediaListVisible || !IsLoose(t.Work)))], ++_undoOrder)
        {
            ViewerBefore = (_viewerList, _viewerListLabel),
        };
        var deleted = false;
        await RunPendingAsync(pending, async () =>
        {
            if (await PrepareDeleteAsync(targets, pending) is not { } change)
            {
                pending.Refused = true;
                return;
            }
            await change.Run();
            deleted = true;
            if (then is not null)
                await then();
        });
        await NoteStoppedAuthorsAsync();
        return deleted;
    }

    /// <summary>ビューアを出したまま、見ている作品（左の一覧で選んだもの）をごみ箱へ移す。フォルダー画面では、移し終えてから一覧を直す。</summary>
    private async Task DeleteViewedAsync(IReadOnlyList<WorkRow> targets)
    {
        await (IsFolderMode ? PrepareAndRunViewedChangeAsync(targets, PrepareDeleteAsync) : DeleteAtOnceAsync(targets));
        if (Contents is { } contents && AudioAlbum.Of(contents.Work.Work) is { } album && targets.Any(t => album.IsSame(AudioAlbum.Of(t.Work))))
            await RefreshAlbumInContentsAsync(); // 開いているフォルダーの曲の一部だけを消した
    }

    /// <summary>消している・移している途中か。</summary>
    private bool IsLeaving(WorkRow row) => _library.IsBeingRemoved(row.Work.Id) || _leaving.Contains(row.Work.Id);

    /// <summary>新着の整理の画面で、移すと一覧から出る作品（先に外してよい）。保管フォルダーの作品とゲームは移せないので入れない。</summary>
    private List<WorkRow> LeavingOnMove(IReadOnlyList<WorkRow> targets) => !IsInboxPage ? []
        : [.. targets.Where(t => t.Work is { IsInInbox: true, IsKept: false } && t.Work.Kind != MediaKind.Game && !IsLoose(t.Work) && !IsLeaving(t))];

    /// <summary>新着の整理の作品 leaving をすぐ一覧から外し、裏で入れる先へ移す。skipped は、一緒に選んだが移せない（保管・ゲーム）件数。</summary>
    private Task MoveAtOnceAsync(IReadOnlyList<WorkRow> leaving, MoveDestination destination, int skipped)
    {
        var pending = new PendingChange(leaving, ++_undoOrder, destination) { ViewerBefore = (_viewerList, _viewerListLabel) };
        return RunPendingAsync(pending, () => RunMovesAsync([.. leaving.Select(r => r.Work)], destination, -1, skipped, pending: pending));
    }

    /// <summary>pending の作品を一覧から外し、順番が来たら run でファイルを動かす。</summary>
    private async Task RunPendingAsync(PendingChange pending, Func<Task> run)
    {
        _pendingChanges.Add(pending);
        var left = Task.CompletedTask;
        if (IsMediaListVisible)
            left = LeaveViewerAsync(pending);
        else
            TakeOut(pending.Rows);
        NotifyUndo();
        await InTurnAsync(async () =>
        {
            try
            {
                await left;
                if (pending.IsDelete)
                    await WaitForScanAsync(pending);
                while (IsExecuting && !pending.Cancelled)
                    await Task.Delay(100); // フォルダーのカードへのドラッグなど、順番に並ばない移動
                if (pending.Cancelled)
                    return;
                pending.Started = true;
                await run();
            }
            finally
            {
                _pendingChanges.Remove(pending);
                if (pending is { Cancelled: false, Undone: false })
                    await SettlePendingAsync(pending);
                NotifyUndo();
            }
        });
        if (pending.Then is { } then)
            await then();
        await FinishFileWorkAsync();
    }

    /// <summary>走査の途中で消すと、走査が書く記録と食い違うので、終わるのを待つ（一覧からは、もう外れている）。</summary>
    private async Task WaitForScanAsync(PendingChange pending)
    {
        if (!IsScanning || pending.Rows.All(r => IsLoose(r.Work)))
            return;
        StatusText = $"{pending.What}は、走査が終わりしだいごみ箱へ移します（Ctrl+Z でやめられます）";
        while (IsScanning && !pending.Cancelled)
            await Task.Delay(200);
    }

    /// <summary>まだファイルを動かし始めていない分を、やめて一覧に戻す。</summary>
    private void CancelPending(PendingChange pending)
    {
        pending.Cancelled = true;
        StayOnViewed(IdsOf(pending.Rows));
        ShowAgain(pending);
        StatusText = $"{pending.What}を{pending.Doing}のをやめました";
        NotifyUndo();
    }

    /// <summary>動かし終えた: 動かせなかった作品は一覧に戻し、移した作品は新しい場所で出す。</summary>
    private async Task SettlePendingAsync(PendingChange pending)
    {
        var ids = IdsOf(pending.Rows);
        await PruneViewerListAsync(ids);
        await RestoreViewerListAsync(pending.ViewerBefore); // 消せなかったファイルは、左の一覧に残す
        _leaving.ExceptWith(ids);
        List<WorkRow> stayed = [.. pending.Rows.Where(r => _library.IsBeingRemoved(r.Work.Id))];
        if (stayed.Count > 0)
        {
            ShowBack([.. stayed.Select(r => r.Work)]);
            ReopenImageList();
        }
        else if (IsMediaListVisible)
            UpdateViewerItems();
        if (pending is { Refused: true, MovedOn: var (viewed, next) } && pending.Order == _undoOrder && ViewedRow()?.Work.Id == next)
            await OpenQuietlyAsync(ListedRow(viewed.Work.Id) ?? viewed); // そのあと何もしていなければ、見ていた作品に戻る
        if (stayed.Count > 0 || !pending.IsDelete)
            await SettleAsync(ids);
    }

    /// <summary>外した作品を、ファイルを動かさずに元の位置へ戻す（ビューアの左の一覧・画像の並びも）。</summary>
    private void ShowAgain(PendingChange pending)
    {
        var ids = IdsOf(pending.Rows);
        _leaving.ExceptWith(ids);
        RestoreViewerList(pending.ViewerBefore, ids);
        ShowBack([.. pending.Rows.Where(r => !IsLoose(r.Work)).Select(r => r.Work)]);
        if (!IsMediaListVisible)
            return;
        RebindViewedRows();
        ReopenImageList();
    }

    /// <summary>全部動かし終えたら、タグの件数などを数え直し、ほかの窓にも知らせる。</summary>
    private async Task FinishFileWorkAsync()
    {
        if (Volatile.Read(ref _fileWorks) > 0 || _unpublished.Count == 0)
            return;
        string[] ids = [.. _unpublished];
        _unpublished.Clear();
        await RecountTagsAsync();
        if (_rootCountsStale)
        {
            _rootCountsStale = false;
            var works = _allWorks;
            RefreshRootRows(await Task.Run(() => CountByRoot(works)));
        }
        PublishLibrary(ids);
        UpdateWorksCacheLater(_allWorks, MergedCacheDelay); // 次の起動で、動かす前の一覧を出さない
    }

    // ---- 一覧から外す・戻す ----

    /// <summary>rows を今の一覧から外し、同じ位置の次の作品を選ぶ。</summary>
    private void TakeOut(IReadOnlyList<WorkRow> rows)
    {
        List<WorkSummary> works = [.. rows.Where(r => !IsLoose(r.Work)).Select(r => r.Work)];
        if (works.Count == 0)
            return;
        var ids = Ids(works);
        _library.BeginRemoval(ids);
        _unpublished.UnionWith(ids);
        var next = FirstIndexOf(ids);
        if (SelectedWork is { } selected && ids.Contains(selected.Work.Id))
            SelectedWork = null;
        ChangeWorks([.. ListedWorks(ids, works).Select(w => new WorkChange(w, null))]);
        OnSelectionChanged();
        SelectNextAfterRemoval(next);
    }

    /// <summary>works を一覧の元の位置に戻し、選ぶ（自分でほかの作品を選んでいれば、そのまま）。</summary>
    private void ShowBack(IReadOnlyList<WorkSummary> works)
    {
        if (works.Count == 0)
            return;
        var ids = Ids(works);
        _library.EndRemoval(ids);
        _leaving.ExceptWith(ids);
        _unpublished.UnionWith(ids);
        ShowAs(ids, works);
        if ((!IsMediaListVisible || IsGalleryActive) && (SelectedItem is null || KeyOf(SelectedItem)?.Equals(_autoSelected) == true) && ShownRowsOf(ids).Count > 0)
        {
            RestoreSelection(ids);
            _autoSelected = KeyOf(SelectedItem);
            if (SelectedItem is { } back)
                RevealItemRequested?.Invoke(back);
        }
        else
            OnSelectionChanged();
        if (IsMediaListVisible)
            RebindViewedRows(); // 左の一覧にも出す
    }

    /// <summary>一覧の中の ids の作品。known は、今の内容だと思うもの（合っていれば、一覧をたどらずに済む）。</summary>
    private IReadOnlyList<WorkSummary> ListedWorks(IReadOnlySet<string> ids, IReadOnlyList<WorkSummary> known) =>
        _allWorks is List<WorkSummary> list && known.All(k => list.BinarySearch(k, Data.CatalogStore.WorkOrder) is var at && at >= 0 && ReferenceEquals(list[at], k))
            ? known : [.. _allWorks.Where(w => ids.Contains(w.Id))];

    /// <summary>一覧の中の ids の作品を now にそろえる（now にないものは外す）。</summary>
    private void ShowAs(IReadOnlySet<string> ids, IReadOnlyList<WorkSummary> now)
    {
        if (ChangesTo(_allWorks, ids, now) is { Count: > 0 } changes)
            ChangeWorks(changes);
    }

    private static List<WorkChange> ChangesTo(IReadOnlyList<WorkSummary> listed, IReadOnlySet<string> ids, IReadOnlyList<WorkSummary> now)
    {
        var next = now.Where(w => ids.Contains(w.Id)).ToDictionary(w => w.Id, StringComparer.Ordinal);
        var changes = new List<WorkChange>();
        foreach (var work in listed)
        {
            if (!ids.Contains(work.Id))
                continue;
            next.Remove(work.Id, out var fresh);
            if (fresh is null || !SameContent(work, fresh))
                changes.Add(new WorkChange(work, fresh));
        }
        changes.AddRange(next.Values.Select(w => new WorkChange(null, w)));
        return changes;
    }

    /// <summary>
    /// ids の作品を、DB の今の内容にそろえる（なくなっていれば外し、移っていれば新しい場所で出す。ライブラリ全体は読み直さない）。
    /// そのあとで消した・移した・元に戻した作品は、その操作の側が直すので触らない。
    /// </summary>
    private async Task SettleAsync(IReadOnlySet<string> ids)
    {
        for (var attempt = 0; ; attempt++)
        {
            var shown = _allWorks;
            var newer = _pendingChanges.Where(p => p is { Cancelled: false, Undone: false }).SelectMany(p => IdsOf(p.Rows)).Concat(_comingBack.Keys).ToHashSet(StringComparer.Ordinal);
            var settled = ids.Where(id => !newer.Contains(id)).ToHashSet(StringComparer.Ordinal);
            if (settled.Count == 0)
                return;
            var changes = await Task.Run(() => ChangesTo(shown, settled, _library.WithoutLocked(_library.ListWorks(settled, includeMissing: false))));
            if (ReferenceEquals(shown, _allWorks))
            {
                if (changes.Count > 0)
                    ChangeWorks(changes);
                return;
            }
            if (attempt < 20)
                continue; // 読む間に一覧が変わった
            await ReloadAsync();
            return;
        }
    }

    // ---- 元に戻す ----

    /// <summary>works をその場で一覧に戻し、ファイルは順番が来たら裏で戻す。stepOf は、そのとき分かっている戻し方（動かせていなかったら null）。</summary>
    private async Task ReturnAsync(IReadOnlyList<WorkSummary> works, Func<UndoStep?> stepOf, (IReadOnlyList<WorkRow>? List, string Label) viewerBefore)
    {
        var ids = Ids(works);
        var back = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        foreach (var id in ids)
            _comingBack[id] = back.Task;
        RestoreViewerList(viewerBefore, ids);
        ShowBack(works);
        NotifyUndo();
        await InTurnAsync(async () =>
        {
            UndoStep? step = null;
            try
            {
                step = stepOf();
                if (step is not null)
                    await UndoFilesAsync(step);
            }
            finally
            {
                foreach (var id in ids)
                {
                    if (_comingBack.GetValueOrDefault(id) == back.Task)
                        _comingBack.Remove(id);
                }
                await SettleAsync(ids); // 戻せなかったものは、また外れる
                await PruneViewerListAsync(ids);
                back.SetResult();
            }
            await AfterFilesReturnedAsync(viewerBefore);
            await RefreshAlbumInContentsAsync();
        });
        await FinishFileWorkAsync();
    }

    private async Task UndoFilesAsync(UndoStep step)
    {
        try
        {
            var undoing = step.Undo();
            if (await Task.WhenAny(undoing, Task.Delay(700)) != undoing)
                StatusText = "ファイルを元の場所へ戻しています…";
            var error = await undoing;
            StatusText = error is null ? step.Undone : $"{step.Undone}。戻せなかったものがあります: {error}";
        }
        catch (Exception ex) when (IsUndoFailure(ex))
        {
            NoteFailedUndo(step, ex);
        }
    }

    /// <summary>元に戻している途中の作品を開くとき: ファイルが戻り終わるまで待つ。待つ間に、ほかの作品を開いた・閉じたら false。</summary>
    private async Task<bool> IsBackAsync(WorkRow row)
    {
        if (!_comingBack.TryGetValue(row.Work.Id, out var back))
            return true;
        var (open, play) = (++_viewerOpen, ++_playerOpen);
        _viewerLoadingId = row.Work.Id;
        using (BeginLoading($"「{row.Title}」を元の場所へ戻しています…"))
            await back;
        if (open != _viewerOpen || play != _playerOpen)
            return false;
        _viewerLoadingId = null;
        return true;
    }
}
