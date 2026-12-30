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
        IReadOnlyList<(string Id, string FullPath)>? Recycled = null);

    /// <summary>覚えている操作（古い順。最後が次に戻すもの）。</summary>
    private readonly List<UndoStep> _undoSteps = [];

    private bool _undoing;

    /// <summary>戻せる操作がある（ごみ箱へ移している途中のものも。戻している途中は押せない）。</summary>
    public bool CanUndo => (_undoSteps.Count > 0 || LastPendingDelete is not null) && !_undoing;

    /// <summary>状態欄の「元に戻す」に添える、次に戻す操作。</summary>
    public string UndoText => LastPendingDelete is { } pending ? $"元に戻す: {pending.What}をごみ箱へ移した"
        : _undoSteps.Count > 0 ? $"元に戻す: {_undoSteps[^1].Label}" : "元に戻す";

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

    private void PushUndo(UndoStep step)
    {
        _undoSteps.Add(step);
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

    /// <summary>Ctrl+Z・状態欄の「元に戻す」: いちばん新しい操作を戻す。</summary>
    [RelayCommand(CanExecute = nameof(CanUndo))]
    private async Task UndoAsync()
    {
        if (!CanUndo)
            return;
        var pending = LastPendingDelete;
        if (pending is { Started: false })
        {
            CancelPendingDelete(pending);
            return;
        }
        _undoing = true;
        NotifyUndo();
        if (pending is not null)
            await pending.Done; // 消したばかりのもの: ごみ箱へ移し終わってから、それを戻す（その前の操作を戻さない）
        if (_undoSteps.Count == 0)
        {
            _undoing = false;
            NotifyUndo();
            return;
        }
        var step = _undoSteps[^1];
        _undoSteps.RemoveAt(_undoSteps.Count - 1);
        NotifyUndo();
        try
        {
            using var loading = BeginLoading("元に戻しています…");
            var error = await step.Undo();
            await FollowUndoInContentsAsync();
            StatusText = error is null ? step.Undone : $"{step.Undone}。戻せなかったものがあります: {error}";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or System.Data.Common.DbException)
        {
            StatusText = $"元に戻せませんでした: {ex.Message}";
            if (!ReferenceEquals(step, _failedUndo))
                _undoSteps.Add(step); // もう一度だけ試せる（何度も失敗する操作で、前の操作を戻せなくしない）
            _failedUndo = step;
        }
        finally
        {
            _undoing = false;
            NotifyUndo();
        }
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
    /// viewerBefore は消す前のビューアの左の一覧（絞っていたとき。戻したら元の並びに戻す）。
    /// </summary>
    private void RememberRecycled(IReadOnlyList<(WorkSummary Work, DeletePlan Plan)> works, IReadOnlyList<string> files, DateTime since, string label,
        (IReadOnlyList<WorkRow>? List, string Label) viewerBefore = default)
    {
        var count = works.Count + files.Count;
        if (count == 0)
            return;
        var ids = works.Select(r => r.Work.Id).ToList();
        var undone = count > 1 ? $"{count:N0} {(works.Count == 0 ? "個の項目" : "件")}をごみ箱から戻しました"
            : works.Count == 1 ? $"「{UndoName(works[0].Work.Title)}」をごみ箱から戻しました"
            : $"「{UndoName(Path.GetFileName(files[0]))}」をごみ箱から戻しました";
        PushUndo(new UndoStep(label, undone, async () =>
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
            if (ids.Count > 0)
                await MergeWorksAsync(ids);
            await AfterFilesReturnedAsync(viewerBefore);
            await NoteLooseChangesAsync(files);
            return errors.FirstOrDefault(e => e is not null);
        }, ids.Count == 0 ? null : () => _library.ForgetRecycled(ids), ids,
            [.. works.SelectMany(r => r.Plan.Paths.Select(p => (r.Work.Id, Path.Combine(r.Plan.RootPath, p)))), .. files.Select(f => ("", f))]));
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
        await RestoreViewerListAsync(viewerBefore.List, viewerBefore.Label ?? "");
        if (IsMediaListVisible)
            RebindViewedRows();
        ReopenImageList();
    }
}
