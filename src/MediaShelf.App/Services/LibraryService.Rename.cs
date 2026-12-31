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

/// <summary>作品・フォルダー・ライブラリの外のファイルの名前を変える、フォルダーを移す・まとめる。</summary>
public sealed partial class LibraryService
{
    /// <summary>ライブラリの外のファイル・フォルダーの名前を変える（v1.14.0）。newName はフォルダーなら名前、ファイルなら拡張子を除いた名前。</summary>
    public static (string? Error, string? NewPath) PlanLooseRename(string full, string newName) =>
        PlanLooseRename(full, newName, Directory.Exists(full), path => File.Exists(path) || Directory.Exists(path));

    /// <summary>ディスクに聞かずに確かめる（打っている間。isTaken はそのパスにもう何かあるか）。</summary>
    public static (string? Error, string? NewPath) PlanLooseRename(string full, string newName, bool isFolder, Func<string, bool> isTaken)
    {
        var name = newName.Trim();
        if (name.Length == 0)
            return ("名前を入力してください", null);
        if (name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
            return ("名前に使えない文字があります（\\ / : * ? \" < > |）", null);
        if (name.EndsWith(".", StringComparison.Ordinal))
            return ("名前の最後に「.」は使えません", null);
        var target = Path.Combine(Path.GetDirectoryName(full) ?? "", isFolder ? name : name + Path.GetExtension(full));
        if (string.Equals(target, full, StringComparison.Ordinal))
            return ("", null);
        if (!string.Equals(target, full, StringComparison.OrdinalIgnoreCase) && isTaken(target))
            return ("同じ名前のファイル・フォルダーがあります", null);
        return (null, target);
    }

    /// <summary>PlanLooseRename で決めた名前に変える。失敗したら理由を返す。</summary>
    public static string? RenameLoose(string full, string target)
    {
        try
        {
            if (Directory.Exists(full))
                HeldFiles.MoveFolder(full, target);
            else
                File.Move(full, target);
            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return ex.Message;
        }
    }

    /// <summary>ルートからの相対パスとして安全か（空・絶対パス・「..」はバックアップ先の外やルートそのものを指すので扱わない）。</summary>
    private static bool IsSafeRelative(string path) =>
        path.Length > 0 && !Path.IsPathRooted(path) && !path.Split('\\', '/').Any(part => part is ".." or "." or "");

    // ---- 作品のファイル操作（右クリックの「名前の変更」「削除」） ----

    /// <summary>
    /// ライブラリの中のフォルダーの名前の変更を確かめる（2026-11-13 ユーザー希望「フォルダの名前を変えれるようにしたい」）。
    /// 変えられないときは理由、変えられるときは新しいフルパス。relativePath はルートからの相対パス。
    /// </summary>
    public (string? Error, string? Target) PlanFolderRename(string rootId, string relativePath, string newName, IReadOnlyList<RootStatus> roots)
    {
        var (error, full) = CheckFolderRename(rootId, relativePath, roots);
        return full is null ? (error, null) : PlanLooseRename(full, newName);
    }

    /// <summary>
    /// フォルダーの名前を変えられるか（新しい名前によらない確かめ）。変えられるならフォルダーのフルパス、変えられないなら理由。
    /// 中の作品を DB から読むので、名前の欄に 1 文字打つたびには呼ばない（2026-11-17。前はそのたびにライブラリ全体を読んでいた）。
    /// </summary>
    public (string? Error, string? FullPath) CheckFolderRename(string rootId, string relativePath, IReadOnlyList<RootStatus> roots)
    {
        if (relativePath.Length == 0)
            return ("登録したフォルダーそのものの名前は、ここでは変えません", null);
        if (roots.FirstOrDefault(r => r.Root.Id == rootId) is not { State: RootState.Online, CurrentPath: { } rootPath })
            return ("ドライブが接続されていません", null);
        var policy = GetFolderPolicies().Resolve(rootId, relativePath);
        if (policy.Handling == FolderHandling.Keep)
            return ($"保管フォルダーの名前は変更しません（{(string.IsNullOrEmpty(policy.HandlingFrom) ? "ルート" : $"「{policy.HandlingFrom}」")}が保管に設定されています）", null);
        if (KeptWorkUnder(rootId, relativePath) is { } kept)
            return ($"中に保管フォルダーの作品があるので変更しません（「{kept.Title}」）", null);
        var full = Path.Combine(rootPath, relativePath);
        if (!Directory.Exists(full))
            return ("フォルダーが見つかりません", null);
        return (null, full);
    }

    /// <summary>
    /// PlanFolderRename で確かめた名前にフォルダーの名前を変え、中の作品（ID・タグ・お気に入りなどは保つ）とフォルダーの設定を新しいパスに付け替える。
    /// 失敗したら理由を返す。
    /// </summary>
    public string? RenameFolder(string rootId, string relativePath, string newName, IReadOnlyList<RootStatus> roots) => ChangingFiles(() =>
    {
        var (error, target) = PlanFolderRename(rootId, relativePath, newName, roots);
        if (target is null)
            return string.IsNullOrEmpty(error) ? null : error;
        if (journal is null)
            return "ファイル操作の記録先が設定されていません";
        var rootPath = roots.First(r => r.Root.Id == rootId).CurrentPath!;
        var full = Path.Combine(rootPath, relativePath);
        var toRelative = Path.GetRelativePath(rootPath, target);
        var works = WorksUnderFolder(rootId, relativePath).ToList();
        var id = Guid.NewGuid().ToString("D");
        var moves = new List<PlannedMove> { new(full, target) };
        journal.Append(new JournalEntry(id, UtcNow(), "folder-rename", "planned", moves));
        if (RenameLoose(full, target) is { } moveError)
        {
            journal.Append(new JournalEntry(id, UtcNow(), "folder-rename", "failed", moves, moveError));
            return moveError;
        }
        journal.Append(new JournalEntry(id, UtcNow(), "folder-rename", "done", moves));
        try
        {
            RelocateFolderWorks(rootId, relativePath, toRelative, works, CreateNameParser());
            // 作者のフォルダー（作者^名前・Dlsite・Booth）ではなくなったら、すぐ下の音声作品が作品と見分けられなくなる
            if (AuthorFolders.NameOf(newName) is null && !AuthorFolders.IsShopFolder(newName))
            {
                foreach (var work in works.Where(w => w.Unit == WorkUnit.Folder && string.Equals(Path.GetDirectoryName(w.SourcePath), relativePath, StringComparison.OrdinalIgnoreCase)))
                    KeepAsOneWork(rootId, rootPath, toRelative + work.SourcePath[relativePath.Length..], work.Unit);
            }
        }
        catch (Exception ex) when (ex is SqliteException or InvalidOperationException)
        {
            return $"名前は変更しましたが、DB の更新に失敗しました（再走査で反映されます）: {ex.Message}";
        }
        return null;
    });

    /// <summary>フォルダーを指している記録（フォルダーの設定・メディアの対象フォルダー・解除した印・完全バックアップの元）を、新しい場所に付け替える。</summary>
    private void RelocateFolderRecords(string rootId, string fromRelative, string toRelative)
    {
        RetryWhileBusy(() => store.RelocateFolderSettings(rootId, fromRelative, toRelative));
        if (store.GetRoots().FirstOrDefault(r => r.Id == rootId) is { } root)
            RetryWhileBusy(() => store.MoveMirrorSources(root.VolumeId, JoinRelative(root.RelativeRoot, fromRelative), JoinRelative(root.RelativeRoot, toRelative)));
    }

    /// <summary>
    /// 登録したフォルダーの中ではないフォルダーの名前を変える。中に登録したフォルダーがあれば、その記録（作品・設定）も新しい場所に付け替える。失敗したら理由を返す。
    /// </summary>
    public string? RenameDiskFolder(string full, string target, IReadOnlyList<RootStatus> roots) => ChangingFiles(() =>
    {
        if (RenameLoose(full, target) is { } error)
            return error;
        if (volumes.TryLocate(target, out var volume, out var toRelative))
            RetryWhileBusy(() => store.MoveMirrorSources(volume.VolumeId, Path.GetRelativePath(volume.MountPath, full), toRelative));
        foreach (var root in roots.Where(r => r.CurrentPath is { } path && CatalogStore.IsUnder(path, full)))
        {
            if (RelinkFolder(root.CurrentPath!, target + root.CurrentPath![full.Length..]).Error is { } wrong)
                return $"名前は変更しましたが、中の「{root.Root.DisplayName}」の記録を付け替えられませんでした（お手入れで選び直せます）: {wrong}";
        }
        return null;
    });

    /// <summary>
    /// 移したフォルダー（ルートからの相対パス）の中の作品（ID・タグ・お気に入りなどは保つ）とフォルダーの設定を、新しい場所に付け替える。
    /// 作品の題名と名前から読んだ値は、新しい場所の名前で読み直す。
    /// </summary>
    private void RelocateFolderWorks(string rootId, string fromRelative, string toRelative, IReadOnlyList<WorkSummary> works, NameParser parser)
    {
        RelocateFolderRecords(rootId, fromRelative, toRelative);
        foreach (var work in works)
        {
            var newSource = string.Equals(work.SourcePath, fromRelative, StringComparison.OrdinalIgnoreCase)
                ? toRelative : toRelative + work.SourcePath[fromRelative.Length..];
            var parsed = ReadName(parser, work, newSource);
            var title = work.Unit == WorkUnit.Group ? FolderFormats.TitleOf(Path.GetFileName(newSource)) : parsed.Title;
            RetryWhileBusy(() => store.RelocateWork(work.Id, [(fromRelative, toRelative)], title, parsed.Facts));
        }
    }

    /// <summary>
    /// ライブラリの外の処理（集めるで前の形に保存した DLsite の作品を新しい形へ移すなど）でフォルダーを移し、移したフォルダーの中の作品
    /// （ID・タグ・お気に入り・続きの位置などは保つ）とフォルダーの設定を新しい場所に付け替える（2026-11-29 ADR 0011。
    /// 走査で入れ直すと、前の作品は見つからないになり、新しい場所は別の作品になる）。
    /// move が移す処理で、movedOf がその結果から移したフォルダーのフルパスの組（移す前・移した先）を読む。MediaShelf 自身の変更として囲むので、
    /// ライブラリの見張りは拾わない。同じルートの中で移したものだけを付け替え（Relinked はルートからの相対パス）、ほかは Others に返す（走査で入れ直す）。
    /// </summary>
    public (T Result, IReadOnlyList<(string RootId, string From, string To)> Relinked, IReadOnlyList<(string From, string To)> Others)
        MoveFoldersAndRelink<T>(Func<T> move, Func<T, IEnumerable<(string From, string To)>> movedOf, IReadOnlyList<RootStatus> roots) =>
        ChangingFiles<(T, IReadOnlyList<(string, string, string)>, IReadOnlyList<(string, string)>)>(() =>
        {
            var result = move();
            var relinked = new List<(string RootId, string From, string To)>();
            var others = new List<(string From, string To)>();
            var parser = CreateNameParser();
            foreach (var (from, to) in movedOf(result))
            {
                if (InSameRoot(roots, from, to) is not { } place)
                {
                    others.Add((from, to));
                    continue;
                }
                try
                {
                    RelocateFolderWorks(place.RootId, place.From, place.To, WorksUnderFolder(place.RootId, place.From), parser);
                    relinked.Add(place);
                }
                catch (Exception ex) when (ex is SqliteException or InvalidOperationException)
                {
                    others.Add((from, to)); // 付け替えられなければ、走査で入れ直す
                }
            }
            return (result, relinked, others);
        });

    /// <summary>2 つのフルパスがどちらも同じつながったルートの中なら、そのルート（入れ子のルートは深いほう）とルートからの相対パス。</summary>
    private static (string RootId, string From, string To)? InSameRoot(IReadOnlyList<RootStatus> roots, string from, string to)
    {
        string fromFull, toFull;
        try
        {
            (fromFull, toFull) = (Path.GetFullPath(from).TrimEnd('\\', '/'), Path.GetFullPath(to).TrimEnd('\\', '/'));
        }
        catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return null;
        }
        foreach (var root in roots.Where(r => r.State == RootState.Online && r.CurrentPath is { Length: > 0 })
                     .Select(r => (r.Root.Id, Path: Path.GetFullPath(r.CurrentPath!).TrimEnd('\\', '/')))
                     .OrderByDescending(r => r.Path.Length))
        {
            if (!fromFull.StartsWith(root.Path + "\\", StringComparison.OrdinalIgnoreCase))
                continue;
            return toFull.StartsWith(root.Path + "\\", StringComparison.OrdinalIgnoreCase)
                ? (root.Id, fromFull[(root.Path.Length + 1)..], toFull[(root.Path.Length + 1)..])
                : null;
        }
        return null;
    }

    /// <summary>
    /// フォルダーの中身を、同じルートの別のフォルダーへまとめる（2026-11-13 アーティストの統合: 「作者^前の名前」の中身を「作者^新しい名前」へ）。
    /// 中のファイル・フォルダーを 1 つずつ移し、中の作品（ID・タグ・お気に入りなどは保つ）とフォルダーの設定を付け替える。
    /// 移す先に同じ名前があるものは移さずに残す（Skipped）。全部移せたら空になった元のフォルダーを消す。
    /// </summary>
    public (string? Error, int Moved, IReadOnlyList<string> Skipped) MergeFolderInto(string rootId, string fromRelative, string intoRelative,
        IReadOnlyList<RootStatus> roots) => ChangingFiles<(string?, int, IReadOnlyList<string>)>(() =>
    {
        if (fromRelative.Length == 0 || intoRelative.Length == 0 || string.Equals(fromRelative, intoRelative, StringComparison.OrdinalIgnoreCase))
            return ("まとめる先が正しくありません", 0, []);
        if (roots.FirstOrDefault(r => r.Root.Id == rootId) is not { State: RootState.Online, CurrentPath: { } rootPath })
            return ("ドライブが接続されていません", 0, []);
        if (journal is null)
            return ("ファイル操作の記録先が設定されていません", 0, []);
        foreach (var path in new[] { fromRelative, intoRelative })
        {
            if (GetFolderPolicies().Resolve(rootId, path).Handling == FolderHandling.Keep)
                return ($"保管フォルダー（{path}）は変更しません", 0, []);
        }
        if (KeptWorkUnder(rootId, fromRelative) is { } kept)
            return ($"中に保管フォルダーの作品があるので変更しません（「{kept.Title}」）", 0, []);
        var from = Path.Combine(rootPath, fromRelative);
        var into = Path.Combine(rootPath, intoRelative);
        if (!Directory.Exists(from))
            return ("フォルダーが見つかりません", 0, []);
        var works = WorksUnderFolder(rootId, fromRelative).ToList();
        var moved = new List<(string From, string To)>();
        var skipped = new List<string>();
        Directory.CreateDirectory(into);
        foreach (var entry in Directory.EnumerateFileSystemEntries(from).ToList())
        {
            var name = Path.GetFileName(entry);
            var target = Path.Combine(into, name);
            if (File.Exists(target) || Directory.Exists(target))
            {
                skipped.Add(name);
                continue;
            }
            var id = Guid.NewGuid().ToString("D");
            var moves = new List<PlannedMove> { new(entry, target) };
            journal.Append(new JournalEntry(id, UtcNow(), "folder-merge", "planned", moves));
            if (RenameLoose(entry, target) is { } error)
            {
                journal.Append(new JournalEntry(id, UtcNow(), "folder-merge", "failed", moves, error));
                skipped.Add($"{name}（{error}）");
                continue;
            }
            journal.Append(new JournalEntry(id, UtcNow(), "folder-merge", "done", moves));
            moved.Add((Path.Combine(fromRelative, name), Path.Combine(intoRelative, name)));
        }
        try
        {
            var parser = CreateNameParser();
            foreach (var (fromPath, toPath) in moved)
                RelocateFolderRecords(rootId, fromPath, toPath);
            foreach (var work in works)
            {
                if (moved.FirstOrDefault(m => string.Equals(work.SourcePath, m.From, StringComparison.OrdinalIgnoreCase)
                        || work.SourcePath.StartsWith(m.From + "\\", StringComparison.OrdinalIgnoreCase)) is not { From: not null } move)
                    continue;
                var newSource = move.To + work.SourcePath[move.From.Length..];
                var parsed = ReadName(parser, work, newSource);
                var title = work.Unit == WorkUnit.Group ? FolderFormats.TitleOf(Path.GetFileName(newSource)) : parsed.Title;
                RetryWhileBusy(() => store.RelocateWork(work.Id, [(move.From, move.To)], title, parsed.Facts));
            }
        }
        catch (Exception ex) when (ex is SqliteException or InvalidOperationException)
        {
            return ($"移しましたが、DB の更新に失敗しました（再走査で反映されます）: {ex.Message}", moved.Count, skipped);
        }
        if (skipped.Count == 0)
        {
            try
            {
                if (!Directory.EnumerateFileSystemEntries(from).Any())
                    Directory.Delete(from);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
            }
        }
        return (null, moved.Count, skipped);
    });

    /// <summary>
    /// フォルダーの中（下の階層も。見つからない作品も）の作品。
    /// 2026-11-17: そのフォルダーの作品だけを読む（前はライブラリ全体を、見つからない作品とそのタグ（約 200 万件）まで読んでから選んでいた）。
    /// </summary>
    private IReadOnlyList<WorkSummary> WorksUnderFolder(string rootId, string relativePath) =>
        store.ListWorkIdsIn(rootId, [relativePath], includeMissing: true) is { Count: > 0 } ids ? ListWorks(ids) : [];

    /// <summary>
    /// フォルダーの中（下の階層も）にある、保管フォルダーの作品（なければ null）。
    /// 作品の場所とフォルダーの設定だけで決め、作品（タグなど）を読むのは見つけた 1 件だけ（前は作品ごとにフォルダーの設定を DB から読み直していた）。
    /// </summary>
    private WorkSummary? KeptWorkUnder(string rootId, string relativePath)
    {
        var policies = GetFolderPolicies();
        var cache = new Dictionary<(string, string), FolderPolicy>();
        foreach (var (id, path) in store.ListWorkPathsIn(rootId, [relativePath], includeMissing: true))
        {
            if (policies.Resolve(rootId, path, cache).Handling == FolderHandling.Keep)
                return ListWorks([id]).FirstOrDefault();
        }
        return null;
    }

    /// <summary>名前の変更を計画する（ファイルはまだ変えない）。プレビューと検証に使う。</summary>
    public RenamePlan PlanRename(WorkSummary work, IReadOnlyList<RootStatus> roots, string newName) =>
        KeptReason(work) is { } kept ? RenamePlan.Invalid(kept)
        : RootPathOf(work, roots) is { } rootPath
            ? WorkFileOperations.PlanRename(rootPath, work.SourcePath, work.Unit, AssetPaths(work), newName)
            : RenamePlan.Invalid("ドライブが接続されていません");

    /// <summary>計画どおりに名前を変え、DB に反映する（作品 ID・手動の値は保つ）。失敗したら理由を返す。</summary>
    public string? Rename(WorkSummary work, RenamePlan plan) => ChangingFiles(() => RenameCore(work, plan));

    private string? RenameCore(WorkSummary work, RenamePlan plan)
    {
        if (journal is null)
            return "ファイル操作の記録先が設定されていません";
        if (KeptReason(work) is { } kept)
            return kept;
        if (WorkFileOperations.ExecuteRename(plan, journal) is { } error)
            return error;
        CarryHashes([.. plan.Moves.Select(m => new PlannedMove(Path.Combine(plan.RootPath, m.From), Path.Combine(plan.RootPath, m.To)))]);
        var parsed = ReadName(CreateNameParser(), work, plan.ToSourcePath);
        var title = work.Unit == WorkUnit.Group ? FolderFormats.TitleOf(Path.GetFileName(plan.ToSourcePath)) : parsed.Title;
        try
        {
            var moves = plan.Moves.Select(m => (m.From, m.To)).ToList();
            RetryWhileBusy(() => store.RelocateWork(work.Id, WithGroupPath(work, moves, plan.ToSourcePath), title, parsed.Facts));
            RetryWhileBusy(() => store.AddNameHistory(work.Id, Path.GetFileName(work.SourcePath), Path.GetFileName(plan.ToSourcePath)));
            KeepAsOneWork(work.RootId, plan.RootPath, plan.ToSourcePath, work.Unit);
        }
        catch (Exception ex) when (ex is SqliteException or InvalidOperationException)
        {
            return $"名前は変更しましたが、DB の更新に失敗しました（再走査で反映されます）: {ex.Message}";
        }
        return null;
    }

    /// <summary>
    /// 名前や場所を変えたフォルダーの作品が、次の走査で中のファイルごとの作品に分かれないようにする。作品かどうかを名前や場所で見分けていたもの
    /// （「RJ…」で始まる・HTML と同じ名前・作者のフォルダーの中 など）は「このフォルダーで 1 作品」を付ける。
    /// まとめ方・形式・音楽フォルダーを決めてある場所では、そちらに従う。
    /// </summary>
    private void KeepAsOneWork(string rootId, string rootPath, string relativePath, WorkUnit unit)
    {
        if (unit != WorkUnit.Folder || GetFolderPolicies().Resolve(rootId, relativePath) is not { Grouping: null, FormatId: null, IsMusic: false }
            || store.GetRoots().FirstOrDefault(r => r.Id == rootId) is not { } root)
            return;
        var read = ReadForScan(new RootStatus(root, RootState.Online, rootPath), [relativePath], null, null, default, isWork: _ => true);
        if (read.Unreadable.Count == 0 && !read.Candidates.Any(c => c.SourcePath.Equals(relativePath, StringComparison.OrdinalIgnoreCase)))
            RetryWhileBusy(() => store.KeepAsOneWork(rootId, relativePath));
    }

    /// <summary>一括命名（§5.16）: 新しい名前（拡張子を除く）を計画して変える。名前の変更と同じ手順。失敗したら理由を返す。</summary>
    public string? ApplyName(WorkSummary work, IReadOnlyList<RootStatus> roots, string newName)
    {
        var plan = PlanRename(work, roots, newName);
        return plan.IsValid ? Rename(work, plan) : plan.Error;
    }

    /// <summary>名前の履歴（新しい順）。</summary>
    public IReadOnlyList<NameHistoryEntry> GetNameHistory(WorkSummary work) => store.GetNameHistory(work.Id);

    /// <summary>覚えている訳（v0.26.0。ローカル AI で訳した結果）。</summary>
    public IReadOnlyDictionary<string, string> GetTranslations() => store.GetTranslations();

    public void SetTranslation(string source, string translated, string engine) => store.SetTranslation(source, translated, engine);

    public int ClearTranslations() => store.ClearTranslations();
}
