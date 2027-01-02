using System.IO;
using CommunityToolkit.Mvvm.Input;
using MediaShelf.Core.Catalog;
using MediaShelf.Core.Platform;
using MediaShelf.Organizing;

namespace MediaShelf.App.ViewModels;

// 取り消し（2026-11-20 ユーザー指摘「削除の取り消しができない」）。
// ごみ箱へ移した操作と、フォルダー画面でファイルをドラッグして移した操作を新しい順に UndoLimit まで覚え、Ctrl+Z か状態欄の「元に戻す」で 1 つずつ戻す（エクスプローラーと同じ）。
// ごみ箱へ移した作品は、DB では「見つからない」にして記録（タグ・お気に入り・続きの位置など）を残し、戻したら見えるようにする。
// 覚えていられなくなった（UndoLimit を超えた・窓を閉じた）ときに DB から消す（前の版で削除したときと同じ結果になる）。
public sealed partial class ShellViewModel
{
    /// <summary>覚えておく操作の数。</summary>
    public const int UndoLimit = 20;

    /// <summary>
    /// 取り消せる 1 つの操作。Label は「「名前」をごみ箱へ移した」の形、Undone は戻したときの知らせ。
    /// Undo は戻して、戻せなかったものの理由を返す（null はすべて戻せた）。Forget は取り消せなくなったときの片付け。
    /// Recycled は、ごみ箱へ移したもの（Id は作品。ライブラリの外のものは空。2026-12-17）。
    /// Works は、戻すまで記録を「見つからない」にしてある作品（データの掃除で消さないように。2026-12-15）。
    /// </summary>
    private sealed record UndoStep(string Label, string Undone, Func<Task<string?>> Undo, Action? Forget = null, IReadOnlyCollection<string>? Works = null,
        IReadOnlyList<(string Id, string FullPath)>? Recycled = null)
    {
        /// <summary>押した順（PushUndo が入れる）。</summary>
        public long Order { get; set; }

        /// <summary>消す・移す前の作品。戻すときは、ファイルが戻るのを待たずに一覧へ出す（Undo が戻すのはファイルだけ）。</summary>
        public IReadOnlyList<WorkSummary> Shows { get; init; } = [];

        /// <summary>消す・移す前のビューアの左の一覧（絞っていたとき。戻したら元の並びに戻す）。</summary>
        public (IReadOnlyList<WorkRow>? List, string Label) ViewerBefore { get; init; }
    }

    /// <summary>覚えている操作（押した順。最後が次に戻すもの）。</summary>
    private readonly List<UndoStep> _undoSteps = [];

    private bool _undoing;

    /// <summary>最後に操作を押した順の番号。</summary>
    private long _undoOrder;

    /// <summary>次に戻すもの: 覚えている操作と、まだファイルを動かし終わっていない操作のうち、あとから押したほう。</summary>
    private (PendingChange? Pending, UndoStep? Step) NextUndo()
    {
        var step = _undoSteps.LastOrDefault();
        return LastPending is { } pending && pending.Order > (step?.Order ?? 0) ? (pending, null) : (null, step);
    }

    /// <summary>次に戻す操作の名前（戻せる操作がなければ null）。</summary>
    private string? NextUndoLabel => NextUndo() is var (pending, step) ? pending?.Label ?? step?.Label : null;

    /// <summary>戻せる操作がある（ファイルを動かしている途中のものも。ほかの操作を戻している途中は押せない）。</summary>
    public bool CanUndo => !_undoing && (NextUndoLabel is not null || _leavingFiles.Count > 0);

    /// <summary>状態欄の「元に戻す」に添える、次に戻す操作。</summary>
    public string UndoText => NextUndoLabel is { } label ? $"元に戻す: {label}" : "元に戻す";

    /// <summary>覚えている操作の数（テスト用）。</summary>
    public int UndoCount => _undoSteps.Count;

    /// <summary>「元に戻す」のメニュー・知らせに出す名前の長さ（これより長い名前は先頭だけにする）。</summary>
    public const int UndoNameLength = 16;

    /// <summary>
    /// 「元に戻す」のメニュー・知らせに出す名前。長い名前は先頭の UndoNameLength 文字に「…」を付ける
    /// （2026-11-20 ユーザー指摘「これが長すぎる」: 長い題名で「その他 ▾」のメニューが窓の幅いっぱいに広がり、状態欄の「Ctrl+Z で元に戻せます」も切れた）。
    /// </summary>
    public static string UndoName(string name)
    {
        if (name.Length <= UndoNameLength)
            return name;
        var cut = char.IsHighSurrogate(name[UndoNameLength - 1]) ? UndoNameLength - 1 : UndoNameLength; // 絵文字などを途中で切らない
        return name[..cut].TrimEnd() + "…";
    }

    /// <summary>操作を覚える（一覧に先に反映した操作は、ファイルを動かし終えてから、押した順の位置に入る）。</summary>
    private void PushUndo(UndoStep step)
    {
        if (step.Order == 0)
            step.Order = ++_undoOrder;
        _undoSteps.Insert(_undoSteps.FindLastIndex(s => s.Order < step.Order) + 1, step);
        while (_undoSteps.Count > UndoLimit)
        {
            var oldest = _undoSteps[0];
            _undoSteps.RemoveAt(0);
            if (oldest.Forget is { } forget)
                _ = Task.Run(forget);
        }
        NotifyUndo();
    }

    private void NotifyUndo()
    {
        OnPropertyChanged(nameof(CanUndo));
        OnPropertyChanged(nameof(UndoText));
        OnPropertyChanged(nameof(UndoCount));
        UndoCommand.NotifyCanExecuteChanged();
    }

    /// <summary>画面の書き出し用: 戻せる操作がある状態にする（ファイルは変えない）。</summary>
    public void SeedUndo(string label) => PushUndo(new UndoStep(label, "", () => Task.FromResult<string?>(null)));

    private UndoStep? _failedUndo;

    /// <summary>
    /// Ctrl+Z・状態欄の「元に戻す」: いちばん新しい操作を戻す。消した・移した作品は、押したその場で一覧に出し、ファイルは裏で戻す（続けて押せる）。
    /// </summary>
    [RelayCommand(CanExecute = nameof(CanUndo), AllowConcurrentExecutions = true)]
    private async Task UndoAsync()
    {
        if (!CanUndo)
            return;
        if (_leavingFiles.Count > 0)
        {
            // 作品の中のファイルを移している途中: 移し終えてから戻す（移せなかったのなら、その前の操作には手を付けない）
            var pressed = _undoOrder;
            await FileWork;
            if (!CanUndo || (NextUndo() is var next ? next.Pending?.Order ?? next.Step?.Order : 0) < pressed)
                return;
        }
        var (pending, step) = NextUndo();
        if (pending is { Started: false })
        {
            CancelPending(pending);
            return;
        }
        if (pending is not null)
        {
            pending.Undone = true; // 動かし終わりしだい戻す
            await ReturnAsync([.. pending.Rows.Where(r => !IsLoose(r.Work)).Select(r => r.Work)], () => pending.Step, pending.ViewerBefore);
            return;
        }
        _undoSteps.Remove(step!);
        if (step!.Shows.Count > 0 && !IsFolderMode)
        {
            await ReturnAsync(step.Shows, () => step, step.ViewerBefore);
            return;
        }
        _undoing = true;
        NotifyUndo();
        try
        {
            using var loading = BeginLoading("元に戻しています…");
            await InTurnAsync(() => UndoInTurnAsync(step));
        }
        finally
        {
            _undoing = false;
            NotifyUndo();
        }
    }

    private async Task UndoInTurnAsync(UndoStep step)
    {
        try
        {
            var error = await step.Undo();
            if (step.Shows.Count > 0)
            {
                await MergeWorksAsync(Ids(step.Shows));
                await AfterFilesReturnedAsync(step.ViewerBefore);
            }
            await RefreshAlbumInContentsAsync();
            StatusText = UndoneText(step, error);
        }
        catch (Exception ex) when (IsUndoFailure(ex))
        {
            NoteFailedUndo(step, ex);
        }
    }

    private static string UndoneText(UndoStep step, string? error) => error is null ? step.Undone : $"{step.Undone}。戻せなかったものがあります: {error}";

    private static bool IsUndoFailure(Exception ex) => ex is IOException or UnauthorizedAccessException or InvalidOperationException or System.Data.Common.DbException;

    private void NoteFailedUndo(UndoStep step, Exception ex)
    {
        StatusText = $"元に戻せませんでした: {ex.Message}";
        if (!ReferenceEquals(step, _failedUndo))
            PushUndo(step); // もう一度だけ試せる（何度も失敗する操作で、前の操作を戻せなくしない）
        _failedUndo = step;
    }

    /// <summary>窓を閉じる: もう取り消せないので、ごみ箱へ移した作品の記録を DB から消す。</summary>
    public void ForgetUndo()
    {
        var steps = _undoSteps.ToList();
        _undoSteps.Clear();
        foreach (var step in steps)
        {
            try
            {
                step.Forget?.Invoke();
            }
            catch (Exception ex) when (ex is IOException or InvalidOperationException or Microsoft.Data.Sqlite.SqliteException)
            {
                // 消せなくても「見つからない」のまま一覧には出ない
            }
        }
        NotifyUndo();
    }

    /// <summary>
    /// ごみ箱へ移した作品とライブラリの外のファイル（フォルダー画面のファイルなど）を、1 つの操作として覚える。
    /// 戻すとごみ箱から元の場所へ戻し、作品は一覧に入れ直す。since はごみ箱へ移す前の時刻。
    /// viewerBefore は消す前のビューアの左の一覧（絞っていたとき。戻したら元の並びに戻す）。pending は、一覧から先に外していた操作。
    /// </summary>
    private void RememberRecycled(IReadOnlyList<(WorkSummary Work, DeletePlan Plan)> works, IReadOnlyList<string> files, DateTime since, string label,
        (IReadOnlyList<WorkRow>? List, string Label) viewerBefore = default, PendingChange? pending = null)
    {
        var count = works.Count + files.Count;
        if (count == 0)
            return;
        var ids = works.Select(r => r.Work.Id).ToList();
        var undone = count > 1 ? $"{count:N0} {(works.Count == 0 ? "個の項目" : "件")}をごみ箱から戻しました"
            : works.Count == 1 ? $"「{UndoName(works[0].Work.Title)}」をごみ箱から戻しました"
            : $"「{UndoName(Path.GetFileName(files[0]))}」をごみ箱から戻しました";
        Remember(new UndoStep(label, undone, async () =>
        {
            var errors = await Task.Run(() =>
            {
                // ファイル・フォルダーを先に戻す（2026-11-22: フォルダーを消したときは、中の作品を作品ごとに、残りをフォルダーごとにごみ箱へ移す。
                // 作品を先に戻すとフォルダーが先にでき、フォルダーの残り（作品でないファイル）が戻らない）
                var list = new List<string?>();
                if (files.Count > 0)
                    list.Add(_library.RestoreLoose(files, since));
                list.AddRange(works.Select(r => _library.Unrecycle(r.Work, r.Plan, since)));
                return list;
            });
            if (ids.Count == 0)
                await AfterFilesReturnedAsync(viewerBefore);
            await NoteLooseChangesAsync(files);
            return errors.FirstOrDefault(e => e is not null);
        }, ids.Count == 0 ? null : () => _library.ForgetRecycled(ids), ids,
            [.. works.SelectMany(r => r.Plan.Paths.Select(p => (r.Work.Id, Path.Combine(r.Plan.RootPath, p)))), .. files.Select(f => ("", f))])
        {
            Shows = [.. works.Select(r => r.Work)],
            ViewerBefore = viewerBefore,
        }, pending);
    }

    /// <summary>ファイルを動かし終えた操作を覚える。動かしている間に「元に戻す」を押していれば、覚えずに、これから戻す（ReturnAsync）。</summary>
    private void Remember(UndoStep step, PendingChange? pending)
    {
        if (pending is not null)
        {
            step.Order = pending.Order;
            pending.Step = step;
        }
        if (pending is not { Undone: true })
            PushUndo(step);
    }

    /// <summary>「ごみ箱を開く」: アプリの画面の上に重ねて出す（<see cref="RecycleBinViewModel"/>）。</summary>
    [RelayCommand]
    private void OpenRecycleBin() =>
        _dialogs.ShowRecycleBin(new RecycleBinViewModel(new RecycleBinActions(_library.ListRecycled, RestoreFromBinAsync, PurgeFromBinAsync)));

    private async Task<(IReadOnlyList<RecycledItem> Done, string? Error)> RestoreFromBinAsync(IReadOnlyList<RecycledItem> items)
    {
        var hidden = _undoSteps.SelectMany(s => s.Recycled ?? []).Where(r => r.Id.Length > 0).ToList();
        var (done, error, works) = await Task.Run(() => _library.RestoreRecycled(items, hidden));
        DropUndoOf(done);
        if (works.Count > 0)
            await MergeWorksAsync(works);
        if (done.Count > 0)
            await AfterFilesReturnedAsync();
        return (done, error);
    }

    private async Task<(IReadOnlyList<RecycledItem> Done, string? Error)> PurgeFromBinAsync(IReadOnlyList<RecycledItem> items)
    {
        var result = await Task.Run(() => _library.PurgeRecycled(items));
        DropUndoOf(result.Done);
        return result;
    }

    /// <summary>ごみ箱の画面で戻した・消したものは、「元に戻す」から外す（1 つの操作の一部だけなら、残りのために残す）。</summary>
    private void DropUndoOf(IReadOnlyList<RecycledItem> items)
    {
        var paths = items.Select(i => i.OriginalPath).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var step in _undoSteps.Where(s => s.Recycled is { Count: > 0 } files && files.All(f => paths.Contains(f.FullPath))).ToList())
        {
            _undoSteps.Remove(step);
            if (step.Forget is { } forget)
                _ = Task.Run(forget); // 戻したもの（見えるもの）の記録は消さない
        }
        NotifyUndo();
    }

    /// <summary>
    /// 戻したあと: フォルダー画面なら開いているフォルダーを読み直し、ビューアの左の一覧（絞っていれば消す前の並び）も入れ直す。
    /// 画像のビューアは、見ている画像のまま並びを作り直す（戻した画像も前後へ送れるように）。
    /// </summary>
    private async Task AfterFilesReturnedAsync((IReadOnlyList<WorkRow>? List, string Label) viewerBefore = default)
    {
        if (IsFolderMode)
            await RereadFolderAsync();
        await RestoreViewerListAsync(viewerBefore);
        if (IsMediaListVisible)
            RebindViewedRows();
        ReopenImageList();
    }
}
