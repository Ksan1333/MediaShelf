namespace MediaShelf.App.ViewModels;

// ---- 一覧から消す（2026-12-31 ユーザー指摘「新着の整理で削除を推してもすぐ反映されない」）----
// 押したらすぐ一覧から外して次の作品を選び、ごみ箱へ移すのは裏で、押した順に 1 つずつ行う。移せなかったものは一覧に戻す。
// 前は、移し終えて DB とタグの件数を直すまで一覧に残り、その間は次の削除も押せず、走査中は何も起きなかった。
public sealed partial class ShellViewModel
{
    /// <summary>一覧から先に外し、ごみ箱へ移し終わっていない作品。</summary>
    private sealed class PendingDelete(IReadOnlyList<WorkRow> rows, Task done)
    {
        public IReadOnlyList<WorkRow> Rows { get; } = rows;

        /// <summary>移し終わるか、やめるまで（失敗しない）。</summary>
        public Task Done { get; } = done;

        /// <summary>ごみ箱へ移し始めた（ここからは、やめずに、終わってから戻す）。</summary>
        public bool Started { get; set; }

        /// <summary>移し始める前に「元に戻す」を押した。</summary>
        public bool Cancelled { get; set; }

        public string What => Rows is [var one] ? $"「{UndoName(one.Title)}」" : $"{Rows.Count:N0} 件";
    }

    /// <summary>押した順。</summary>
    private readonly List<PendingDelete> _pendingDeletes = [];

    /// <summary>ほかの窓にまだ知らせていない、一覧から外した作品。</summary>
    private readonly HashSet<string> _unpublishedDeletes = new(StringComparer.Ordinal);

    /// <summary>一覧で押した削除が、全部ごみ箱へ移り終わるまで（失敗しない）。</summary>
    internal Task Recycling { get; private set; } = Task.CompletedTask;

    private PendingDelete? LastPendingDelete => _pendingDeletes.LastOrDefault(p => !p.Cancelled);

    /// <summary>targets を一覧から外し、裏でごみ箱へ移す。1 件でも移したら true。</summary>
    private async Task<bool> DeleteFromListAsync(IReadOnlyList<WorkRow> targets)
    {
        if (targets.Count == 0)
            return false;
        var previous = Recycling;
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        // 保管フォルダーの作品は一覧に残す（消さない理由は PrepareDeleteAsync が出す）
        var pending = new PendingDelete([.. targets.Where(t => !IsLoose(t.Work) && !t.Work.IsKept)], done.Task);
        Recycling = done.Task;
        _pendingDeletes.Add(pending);
        var deleted = false;
        try
        {
            TakeOut(pending.Rows);
            NotifyUndo();
            await previous;
            await WaitForScanAsync(pending);
            if (pending.Cancelled)
                return false;
            pending.Started = true;
            if (await PrepareDeleteAsync(targets, takenOut: true) is { } change)
            {
                await change.Run();
                deleted = true;
            }
        }
        finally
        {
            PutBack(pending.Rows);
            _pendingDeletes.Remove(pending);
            done.SetResult();
            NotifyUndo();
        }
        if (_pendingDeletes.Count == 0)
        {
            await RecountTagsAsync();
            PublishLibrary([.. _unpublishedDeletes]);
            _unpublishedDeletes.Clear();
        }
        await NoteStoppedAuthorsAsync();
        return deleted;
    }

    /// <summary>走査の途中で消すと、走査が書く記録と食い違うので、終わるのを待つ（一覧からは、もう外れている）。</summary>
    private async Task WaitForScanAsync(PendingDelete pending)
    {
        if (!IsScanning)
            return;
        StatusText = $"{pending.What}は、走査が終わりしだいごみ箱へ移します（Ctrl+Z でやめられます）";
        while (IsScanning && !pending.Cancelled)
            await Task.Delay(200);
    }

    /// <summary>まだごみ箱へ移し始めていない分を、やめて一覧に戻す。</summary>
    private void CancelPendingDelete(PendingDelete pending)
    {
        pending.Cancelled = true;
        PutBack(pending.Rows);
        StatusText = $"{pending.What}を消すのをやめました";
        NotifyUndo();
    }

    /// <summary>これから消す作品を今の一覧から外し、同じ位置の次の作品を選ぶ。</summary>
    private void TakeOut(IReadOnlyList<WorkRow> rows)
    {
        if (rows.Count == 0)
            return;
        var ids = rows.Select(r => r.Work.Id).ToHashSet(StringComparer.Ordinal);
        _library.BeginRemoval(ids);
        _unpublishedDeletes.UnionWith(ids);
        var next = FirstIndexOf(ids);
        if (SelectedWork is { } selected && ids.Contains(selected.Work.Id))
            SelectedWork = null;
        ChangeWorks([.. rows.Select(r => new WorkChange(r.Work, null))]);
        OnSelectionChanged();
        SelectNextAfterRemoval(next);
    }

    /// <summary>ごみ箱へ移さなかった・移せなかった作品を、一覧の元の位置に戻す（移したものは戻さない）。</summary>
    private void PutBack(IReadOnlyList<WorkRow> rows)
    {
        var back = rows.Where(r => _library.IsBeingRemoved(r.Work.Id)).Select(r => r.Work).ToList();
        if (back.Count == 0)
            return;
        var ids = back.Select(w => w.Id).ToList();
        _library.EndRemoval(ids);
        ChangeWorks([.. back.Select(w => new WorkChange(null, w))]);
        if (SelectedItem is null || KeyOf(SelectedItem)?.Equals(_autoSelected) == true) // 消えなかったことが分かるように選ぶ。自分で選び直していれば、そのまま
            RestoreSelection(ids);
        else
            OnSelectionChanged();
    }
}
