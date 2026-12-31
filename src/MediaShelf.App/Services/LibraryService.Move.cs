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

/// <summary>入れる先へ移す（計画・実行・途中で止まった移動の片付け）。</summary>
public sealed partial class LibraryService
{
    // ---- 入れる先へ移す（§5.10 / §5.11。v0.79.0 の受信箱の「入れる先」。v0.81.0 で移動先プリセット・移動の計画を消した） ----

    /// <summary>移せない理由（保管フォルダーの作品・ゲーム）。移せるなら null。</summary>
    public string? MoveBlockReason(WorkSummary work) =>
        KeptReason(work) ?? (work.Kind == MediaKind.Game ? "ゲームはアプリで移しません（§5.8）" : null);

    /// <summary>
    /// 入れる先へ移すときの移し方を作って検査する（§5.11 ①②。ファイルは変えない）。newFolder は「新しいフォルダーを作って入れる」の名前
    /// （入れる先の中に作る。名前に使えない文字は止める）。numbered なら、同じ名前のものがあるときに番号を付ける。name は、移した先での名前（null なら今のまま）。
    /// </summary>
    public MovePreview PreviewMoveTo(WorkSummary work, string rootId, string relativePath, IReadOnlyList<RootStatus> roots, string? newFolder = null,
        bool numbered = false, string? name = null)
    {
        if (MoveBlockReason(work) is { } blocked)
            return MovePreview.Invalid(blocked);
        var root = roots.FirstOrDefault(r => r.Root.Id == rootId);
        var folder = root is { State: RootState.Online, CurrentPath: { } path } ? Path.Combine(path, relativePath) : null;
        return MovePlanner.Plan(RootPathOf(work, roots), work.SourcePath, work.Unit, AssetPaths(work), folder, newFolder,
            new HashSet<string>(StringComparer.OrdinalIgnoreCase), numbered, name);
    }

    /// <summary>移す処理の部品（テストで空き容量・同じドライブかを差し替える）。</summary>
    public IMoveEnvironment MoveEnvironment { get; init; } = FileSystemMoveEnvironment.Instance;

    /// <summary>テスト用: 別ドライブへのコピーで 1 ファイルを書き終えるたびに呼ぶ。</summary>
    public Action<string>? AfterFileCopied { get; init; }

    private MoveExecutor ExecutorOf(OperationJournal journal, Action<Action>? turn = null) =>
        new(journal, MoveEnvironment) { AfterFileCopied = AfterFileCopied, Memos = Memos, Turn = turn };

    /// <summary>
    /// 完全バックアップでバックアップ元のファイル ID を読む部品（2026-11-20 段階④。null なら読まない。アプリでは NTFS のファイル ID、テストでは差し替える）。
    /// </summary>
    public IFileIdReader? FileIds { get; init; }

    /// <summary>
    /// 作品を入れる先のフォルダー（ルートと相対パス。newFolder があればその中に作るフォルダー）へすぐ移す（§5.11 ③〜⑥）。
    /// 直前に検査し（保管・ゲーム・衝突・ドライブ）、ジャーナルに残して移し、成功したら DB を移動先のルート・パスに付け替える
    /// （作品 ID・タグ・手動の値は保つ）。上書きはしない（numbered・name は <see cref="PreviewMoveTo"/> と同じ）。
    /// busy は再生中・表示中の作品（延期する）。結果の Error が null なら成功。
    /// </summary>
    public MoveResult MoveWorkTo(WorkSummary work, string rootId, string relativePath, IReadOnlyList<RootStatus> roots,
        bool busy = false, IProgress<long>? progress = null, CancellationToken cancellationToken = default, string? newFolder = null, bool numbered = false, string? name = null) =>
        ChangingFiles(() => MoveWorkToCore(work, rootId, relativePath, roots, busy, progress, newFolder, numbered, name, cancellationToken));

    private MoveResult MoveWorkToCore(WorkSummary work, string rootId, string relativePath, IReadOnlyList<RootStatus> roots,
        bool busy, IProgress<long>? progress, string? newFolder, bool numbered, string? name, CancellationToken cancellationToken)
    {
        if (journal is null)
            return new MoveResult("ファイル操作の記録先が設定されていません");
        if (busy)
            return new MoveResult("再生中・表示中のため延期しました（閉じてからもう一度実行してください）");
        var preview = PreviewMoveTo(work, rootId, relativePath, roots, newFolder, numbered, name);
        if (!preview.IsValid)
            return new MoveResult(preview.Error);
        var result = ExecutorOf(journal).ExecuteInPhases(preview.Moves, LettingOthersGo(progress), cancellationToken);
        if (!result.Succeeded)
            return result;
        NoteMoved(work, preview.Moves, rootId, relativePath);

        var sourceRoot = RootPathOf(work, roots)!;
        var targetRoot = roots.First(r => r.Root.Id == rootId).CurrentPath!;
        var moves = preview.Moves.Select(m => (Path.GetRelativePath(sourceRoot, m.From), Path.GetRelativePath(targetRoot, m.To))).ToList();
        // ファイルの束は束の名前のファイルが無いので、移した先の束の名前から作る
        var newSource = work.Unit == WorkUnit.Group ? Path.GetRelativePath(targetRoot, preview.To!) : moves[0].Item2;
        var parsed = ReadName(CreateNameParser(), work, newSource);
        var title = work.Unit == WorkUnit.Group ? FolderFormats.TitleOf(Path.GetFileName(newSource)) : parsed.Title;
        try
        {
            RetryWhileBusy(() => store.RelocateWork(work.Id, WithGroupPath(work, moves, newSource), title, parsed.Facts, rootId));
            KeepAsOneWork(rootId, targetRoot, newSource, work.Unit);
        }
        catch (Exception ex) when (ex is SqliteException or InvalidOperationException)
        {
            return new MoveResult(null, $"移動しましたが、DB の更新に失敗しました（再走査で反映されます）: {ex.Message}");
        }
        return result;
    }

    /// <summary>
    /// 新着の整理で移すとき、フォルダーの作品は中身だけを移すか（2026-11-22 ユーザー指摘「整理で移動したとき、フォルダごと移動してる節がある。
    /// 中身のファイルだけを移動してほしい」・同日の回答「新着の整理の移動だけ・本はそのまま」）。画像だけのフォルダー（1 冊の本）と、巻を入れた作品のフォルダーはフォルダーのまま。
    /// </summary>
    public static bool MovesContents(WorkSummary work, IReadOnlyList<RootStatus> roots) =>
        work.Unit == WorkUnit.Folder && work.Policy.Handling == FolderHandling.Inbox && !IsVolumeFolder(work)
        && RootPathOf(work, roots) is { } root && !MovePlanner.IsImageBook(Path.Combine(root, work.SourcePath));

    /// <summary>
    /// フォルダーの作品の中身（直下のファイル・フォルダー）だけを入れる先へ移す。空になった元のフォルダーは消し、作品は DB から外す
    /// （中身は呼ぶ側が入れる先を走査して作品にする。結果の ContentsMovedTo）。上書きはしない。
    /// </summary>
    public MoveResult MoveFolderContentsTo(WorkSummary work, string rootId, string relativePath, IReadOnlyList<RootStatus> roots,
        bool busy = false, IProgress<long>? progress = null, CancellationToken cancellationToken = default, string? newFolder = null) =>
        ChangingFiles(() =>
        {
            if (journal is null)
                return new MoveResult("ファイル操作の記録先が設定されていません");
            if (busy)
                return new MoveResult("再生中・表示中のため延期しました（閉じてからもう一度実行してください）");
            if (MoveBlockReason(work) is { } blocked)
                return new MoveResult(blocked);
            var root = roots.FirstOrDefault(r => r.Root.Id == rootId);
            var folder = root is { State: RootState.Online, CurrentPath: { } path } ? Path.Combine(path, relativePath) : null;
            var preview = MovePlanner.PlanContents(RootPathOf(work, roots), work.SourcePath, folder, newFolder, new HashSet<string>(StringComparer.OrdinalIgnoreCase));
            if (!preview.IsValid)
                return new MoveResult(preview.Error);
            var result = ExecutorOf(journal).ExecuteInPhases(preview.Moves, LettingOthersGo(progress), cancellationToken);
            if (!result.Succeeded)
                return result;
            var source = Path.Combine(RootPathOf(work, roots)!, work.SourcePath);
            NoteMoved(work, [new PlannedMove(source, folder!)], rootId, relativePath);
            string? leftover = result.Leftover;
            try
            {
                if (Directory.Exists(source) && !Directory.EnumerateFileSystemEntries(source).Any())
                    Directory.Delete(source);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                leftover ??= $"空になった元のフォルダー「{Path.GetFileName(source)}」を消せませんでした: {ex.Message}";
            }
            try
            {
                RetryWhileBusy(() => store.RemoveWork(work.Id));
            }
            catch (Exception ex) when (ex is SqliteException or InvalidOperationException)
            {
                leftover ??= $"中身は移しましたが、DB の更新に失敗しました（再走査で反映されます）: {ex.Message}";
            }
            var target = newFolder is null ? relativePath : Path.Combine(relativePath, newFolder);
            return new MoveResult(null, leftover) { ContentsMovedTo = target };
        });

    /// <summary>中断した操作（ジャーナルが途中で終わっているもの）。</summary>
    /// 途中で止まったバックアップへのコピーは自動で片付けて出さない（2026-11-23 ユーザー指摘「バックアップで途中で止まった操作が高頻度で出る」）。
    public IReadOnlyList<InterruptedOperation> FindInterrupted() => journal is null ? [] : JournalRecovery.FindAndAutoResolve(journal);

    /// <summary>中断した操作の途中のコピーを消して片付ける。</summary>
    public string? CleanUpInterrupted(InterruptedOperation operation) =>
        journal is null ? "ファイル操作の記録先が設定されていません" : JournalRecovery.CleanUp(operation, journal);

    /// <summary>中断した操作を確かめたことにする（ファイルには触れない）。</summary>
    public void ResolveInterrupted(InterruptedOperation operation)
    {
        if (journal is not null)
            JournalRecovery.Resolve(operation, journal);
    }
}
