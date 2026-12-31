using System.IO;
using System.Text.RegularExpressions;
using MediaShelf.Core.Catalog;
using MediaShelf.Core.Model;
using MediaShelf.Core.Platform;
using MediaShelf.Data;
using MediaShelf.Games;
using MediaShelf.Organizing;
using MediaShelf.Playback;
using MediaShelf.Reading;
using Microsoft.Data.Sqlite;
using MediaShelf.Scanning;
using MediaShelf.Scanning.Naming;

namespace MediaShelf.App.Services;

/// <summary>ごみ箱へ移す・戻す、ライブラリの外との出し入れ、ライブラリから解除。</summary>
public sealed partial class LibraryService
{
    /// <summary>
    /// ライブラリの外のファイル・フォルダー（エクスプローラーから開いたもの。v1.14.0）をごみ箱へ移す。失敗したら理由を返す。
    /// ごみ箱が使えないドライブでは消さない。
    /// </summary>
    public string? RecycleLoose(string full)
    {
        using var own = OwnChanges.Begin();
        if (!File.Exists(full) && !Directory.Exists(full))
            return "見つかりません";
        if (recycleBin is null)
            return "ごみ箱が使えません";
        if (recycleBin.CheckAvailable(full) is { } unavailable)
            return unavailable;
        var error = HeldFiles.While([full], () => recycleBin.MoveToRecycleBin([full]));
        if (error is null && (File.Exists(full) || Directory.Exists(full)))
            error = "ごみ箱へ移せませんでした";
        return error;
    }

    /// <summary>ごみ箱へ移す計画。ごみ箱が使えないドライブでは理由を返す。</summary>
    public DeletePlan PlanDelete(WorkSummary work, IReadOnlyList<RootStatus> roots)
    {
        if (recycleBin is null)
            return DeletePlan.Invalid("ごみ箱が使えません");
        if (KeptReason(work) is { } kept)
            return DeletePlan.Invalid(kept);
        return RootPathOf(work, roots) is { } rootPath
            ? WorkFileOperations.PlanDelete(rootPath, work.SourcePath, work.Unit, AssetPaths(work), recycleBin)
            : DeletePlan.Invalid("ドライブが接続されていません");
    }

    /// <summary>ごみ箱へ移し、作品を一覧から除く。失敗したら理由を返す。</summary>
    public string? Delete(WorkSummary work, DeletePlan plan) => ChangingFiles(() => DeleteCore(work, plan));

    private string? DeleteCore(WorkSummary work, DeletePlan plan)
    {
        if (recycleBin is null || journal is null)
            return "ごみ箱が使えません";
        if (KeptReason(work) is { } kept)
            return kept;
        if (WorkFileOperations.ExecuteDelete(plan, recycleBin, journal) is { } error)
            return error;
        try
        {
            RetryWhileBusy(() => store.RemoveWork(work.Id));
        }
        catch (SqliteException ex)
        {
            return $"ごみ箱へ移しましたが、DB の更新に失敗しました（再走査で「見つからない」になります）: {ex.Message}";
        }
        return null;
    }

    /// <summary>一覧から先に外し、まだファイルを動かし終わっていない作品（ごみ箱へ・新着の整理から移す）。DB ではまだ前の場所にあるので、読み直しても <see cref="WithoutLocked"/> で外す。</summary>
    private System.Collections.Immutable.ImmutableHashSet<string> _removing = System.Collections.Immutable.ImmutableHashSet.Create<string>(StringComparer.Ordinal);

    public void BeginRemoval(IReadOnlyCollection<string> ids) => System.Collections.Immutable.ImmutableInterlocked.Update(ref _removing, s => s.Union(ids));

    /// <summary>動かし終わったか、動かさなかった: また一覧に出す。</summary>
    public void EndRemoval(IReadOnlyCollection<string> ids) => System.Collections.Immutable.ImmutableInterlocked.Update(ref _removing, s => s.Except(ids));

    /// <summary>まだ動かし終わっていない（ごみ箱へ移し終えたものは、<see cref="Recycle"/> が外す）。</summary>
    public bool IsBeingRemoved(string id) => Volatile.Read(ref _removing).Contains(id);

    /// <summary>
    /// ごみ箱へ移し、作品を「見つからない」にして一覧から外す（2026-11-20 ユーザー指摘「削除の取り消しができない」）。
    /// 取り消せるよう、作品の記録（タグ・お気に入り・続きの位置など）は DB に残す。取り消さないと決まったら <see cref="ForgetRecycled"/> で消す。
    /// 失敗したら理由を返す。
    /// </summary>
    public string? Recycle(WorkSummary work, DeletePlan plan) => ChangingFiles(() =>
    {
        if (recycleBin is null || journal is null)
            return "ごみ箱が使えません";
        if (KeptReason(work) is { } kept)
            return kept;
        if (WorkFileOperations.ExecuteDelete(plan, recycleBin, journal) is { } error)
            return error;
        if (work.IsInInbox)
            Sorting?.Add([.. plan.Paths.Select(p => Path.Combine(plan.RootPath, p))], kept: false);
        try
        {
            RetryWhileBusy(() => store.SetWorksMissing([work.Id], missing: true));
        }
        catch (SqliteException ex)
        {
            return $"ごみ箱へ移しましたが、DB の更新に失敗しました（再走査で「見つからない」になります）: {ex.Message}";
        }
        EndRemoval([work.Id]); // DB でも見えなくなった
        return null;
    });

    /// <summary>
    /// <see cref="Recycle"/> を取り消す: ごみ箱から元の場所へ戻し、作品を見えるようにする（タグ・お気に入りなどは消す前のまま）。
    /// deletedAfterUtc はごみ箱へ移す前の時刻。戻せなかったものがあれば理由を返す（少しでも戻せたら作品は見えるようにする）。
    /// </summary>
    public string? Unrecycle(WorkSummary work, DeletePlan plan, DateTime deletedAfterUtc) => ChangingFiles(() =>
    {
        if (recycleBin is null)
            return "ごみ箱が使えません";
        var paths = plan.Paths.Select(p => Path.Combine(plan.RootPath, p)).ToList();
        var error = recycleBin.Restore(paths, deletedAfterUtc);
        if (paths.Any(p => File.Exists(p) || Directory.Exists(p)))
        {
            Sorting?.Add(paths, kept: null);
            try
            {
                RetryWhileBusy(() => store.SetWorksMissing([work.Id], missing: false));
            }
            catch (SqliteException ex)
            {
                return $"ごみ箱から戻しましたが、DB の更新に失敗しました（再走査すると一覧に戻ります）: {ex.Message}";
            }
        }
        return error;
    });

    /// <summary>ごみ箱へ移したまま取り消せなくなった作品（履歴からあふれた・アプリを閉じた）を DB から消す（まだ見つからないものだけ。前の版の削除と同じ結果）。</summary>
    public void ForgetRecycled(IReadOnlyCollection<string> workIds)
    {
        try
        {
            RetryWhileBusy(() => store.RemoveMissingWorks(workIds));
        }
        catch (SqliteException)
        {
            // 消せなくても「見つからない」のまま一覧には出ない（次に消すときにまた消す）
        }
    }

    /// <summary>ライブラリの外のファイル・フォルダー（フォルダー画面のファイルなど）をごみ箱から元の場所へ戻す（2026-11-20）。失敗したら理由を返す。</summary>
    public string? RestoreLoose(IReadOnlyList<string> fullPaths, DateTime deletedAfterUtc) =>
        recycleBin is null ? "ごみ箱が使えません" : OwnChanges.Run(() => recycleBin.Restore(fullPaths, deletedAfterUtc));

    /// <summary>ごみ箱に入っているもの（新しく入れた順）。</summary>
    public IReadOnlyList<RecycledItem> ListRecycled() => [.. (recycleBin?.List() ?? []).OrderByDescending(i => i.DeletedUtc)];

    /// <summary>
    /// ごみ箱の画面で選んだものを元の場所へ戻す。記録の残っている作品（hidden: 取り消せるように「見つからない」にしてあるもの）は、見えるようにして Works に返す。
    /// 記録のないものは、フォルダーの見張りが見つけて一覧に入れる（自分の変更とは印を付けない）。
    /// </summary>
    public (IReadOnlyList<RecycledItem> Done, string? Error, IReadOnlyList<string> Works) RestoreRecycled(IReadOnlyList<RecycledItem> items, IReadOnlyList<(string Id, string FullPath)> hidden)
    {
        if (recycleBin is null)
            return ([], "ごみ箱が使えません", []);
        var (done, error) = recycleBin.Restore(items);
        var paths = done.Select(i => i.OriginalPath).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var works = hidden.Where(w => paths.Contains(w.FullPath)).Select(w => w.Id).Distinct().ToList();
        Sorting?.Add([.. paths], kept: null);
        try
        {
            RetryWhileBusy(() => store.SetWorksMissing(works, missing: false));
        }
        catch (SqliteException ex)
        {
            error ??= $"ごみ箱から戻しましたが、DB の更新に失敗しました（再走査すると一覧に戻ります）: {ex.Message}";
        }
        return (done, error, works);
    }

    /// <summary>ごみ箱の画面で選んだものを完全に消す（戻せない。画面で確かめてから呼ぶ）。</summary>
    public (IReadOnlyList<RecycledItem> Done, string? Error) PurgeRecycled(IReadOnlyList<RecycledItem> items) =>
        recycleBin?.Purge(items) ?? ([], "ごみ箱が使えません");

    /// <summary>
    /// エクスプローラーから落としたファイル・フォルダーを入れる（2026-11-22 ユーザー希望「エクスプローラーからファイルをドラッグアンドドロップして入れることができるようにしてほしい(MediaShelfに)」）。
    /// from（フルパス）を to（フルパス。まだないこと）へ写すか移す。整理で移すのと同じ部品（<see cref="MoveExecutor"/>）で、同じドライブへ移すときは名前の付け替え、
    /// 別のドライブへは先の隣に一時の名前で写して照合してから先の名前にする（移すときは、そのあと元を消す）。先のフォルダーがなければ作る。上書きはしない。
    /// ジャーナルに残すので、強制終了などで止まったものは整理の画面の「中断した操作」で片付けられる。
    /// inLibrary は from か to が登録したフォルダーの中にあるとき（走査の書き込みと重ねない）。結果の Error が null なら成功。
    /// </summary>
    public MoveResult ImportItem(string from, string to, bool move, bool inLibrary, IProgress<CopyProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        MoveResult Run()
        {
            if (journal is null)
                return new MoveResult("ファイル操作の記録先が設定されていません");
            var executor = new MoveExecutor(journal, MoveEnvironment) { AfterFileCopied = AfterFileCopied };
            PlannedMove[] moves = [new(from, to)];
            return move ? executor.ExecuteInPhases(moves, progress, cancellationToken) : executor.Copy(moves, progress, cancellationToken);
        }
        return inLibrary ? ChangingFiles(Run) : Run();
    }

    /// <summary>
    /// ファイル（フォルダー画面のファイル）を folder の中へ移す（2026-11-20 ユーザー指摘「フォルダなのにファイルを一覧のフォルダに移動できない」）。
    /// 名前は変えない。移す先に同じ名前のものがあれば移さない（上書きしない）。移した先のパスか、移せなかった理由を返す。
    /// </summary>
    public static (string? Error, string? Target) MoveLoose(string full, string folder)
    {
        var target = Path.Combine(folder, Path.GetFileName(full));
        if (string.Equals(Path.GetFullPath(target), Path.GetFullPath(full), StringComparison.OrdinalIgnoreCase))
            return ("移す先が同じフォルダーです", null);
        if (!File.Exists(full) && !Directory.Exists(full))
            return ("見つかりません", null);
        if (!Directory.Exists(folder))
            return ("移す先のフォルダーが見つかりません", null);
        if (File.Exists(target) || Directory.Exists(target))
            return ("移す先に同じ名前のものがあります（上書きしません）", null);
        try
        {
            if (Directory.Exists(full))
                HeldFiles.MoveFolder(full, target);
            else
                File.Move(full, target);
            return (null, target);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return (ex.Message, null);
        }
    }

    /// <summary>ライブラリの外のファイル・フォルダーの名前を変える。文字起こし・AI の結果・コレクションの行も付いていく。失敗したら理由を返す。</summary>
    public string? RenameOutside(string full, string target) => OwnChanges.Run(() =>
    {
        var error = RenameLoose(full, target);
        if (error is null)
            CarryHashes([new PlannedMove(full, target)]);
        return error;
    });

    /// <summary>ライブラリの外のファイルを folder の中へ移す（<see cref="MoveLoose"/> と、記録の引き継ぎ）。</summary>
    public (string? Error, string? Target) MoveOutside(string full, string folder) => OwnChanges.Run(() => MoveKeeping(full, folder));

    private (string? Error, string? Target) MoveKeeping(string full, string folder)
    {
        var moved = MoveLoose(full, folder);
        if (moved.Target is { } target)
            CarryHashes([new PlannedMove(full, target)]);
        return moved;
    }

    /// <summary>
    /// 作品のファイルを登録したフォルダーの外へ移す（フォルダー画面でライブラリの外のフォルダーへドラッグした）。作品は「見つからない」にして一覧から外す
    /// （記録は残すので、戻せば同じ作品として戻る）。保管フォルダーの作品・ゲームは移さない。移した先のパスか理由を返す。
    /// </summary>
    public (string? Error, string? Target) MoveOutOfLibrary(WorkSummary work, string full, string folder) => ChangingFiles<(string? Error, string? Target)>(() =>
    {
        if (MoveBlockReason(work) is { } blocked)
            return (blocked, null);
        var moved = MoveKeeping(full, folder);
        if (moved.Target is null)
            return moved;
        if (work.IsInInbox)
            Sorting?.Add([full], kept: true);
        try
        {
            RetryWhileBusy(() => store.SetWorksMissing([work.Id], missing: true));
        }
        catch (SqliteException ex)
        {
            return ($"移しましたが、DB の更新に失敗しました（再走査で「見つからない」になります）: {ex.Message}", moved.Target);
        }
        return moved;
    });

    /// <summary><see cref="MoveOutOfLibrary"/> を取り消す: 元の場所へ戻し、作品を見えるようにする。失敗したら理由を返す。</summary>
    public string? MoveBackIntoLibrary(WorkSummary work, string movedTo, string original) => ChangingFiles(() =>
    {
        var (error, _) = MoveKeeping(movedTo, Path.GetDirectoryName(original)!);
        if (error is not null)
            return error;
        if (work.IsInInbox)
            Sorting?.Add([original], kept: null);
        try
        {
            RetryWhileBusy(() => store.SetWorksMissing([work.Id], missing: false));
        }
        catch (SqliteException ex)
        {
            return $"戻しましたが、DB の更新に失敗しました（再走査すると一覧に戻ります）: {ex.Message}";
        }
        return null;
    });

    // ---- ライブラリから解除（§5.13。ファイルは残す） ----

    /// <summary>作品をライブラリから外し、再走査でも取り込まない。ファイルは変えない（保管フォルダーの作品も外せる）。</summary>
    public void ExcludeWorks(IReadOnlyCollection<WorkSummary> works) => store.ExcludeWorks(works.Select(w => w.Id).ToList());

    public IReadOnlyList<ExcludedWork> GetExcludedWorks() => store.GetExcludedWorks();

    /// <summary>解除を取り消す。次の走査でまた取り込まれる。</summary>
    public void RestoreExcludedWork(ExcludedWork excluded) => store.RestoreExcludedWork(excluded.RootId, excluded.PathKey);
}
