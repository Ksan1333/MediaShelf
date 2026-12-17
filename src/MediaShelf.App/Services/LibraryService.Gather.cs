using System.IO;
using MediaShelf.Core.Catalog;
using MediaShelf.Core.Model;
using MediaShelf.Data;
using MediaShelf.Organizing;
using Microsoft.Data.Sqlite;

namespace MediaShelf.App.Services;

/// <summary>集める計画の 1 行の状態。</summary>
public enum GatherState
{
    /// <summary>移せる。</summary>
    Ready,

    /// <summary>フォルダーが見つからない（場所を選び直すか、そのままにする）。</summary>
    Missing,

    /// <summary>移せない（Note に理由）。</summary>
    Blocked,
}

/// <summary>置き場所の外にあるメディアのフォルダー 1 つ。From は今のフルパス、To は移す先のフルパス。</summary>
public sealed record GatherItem(string MediaNames, string RootId, string RelativePath, string From, string To, int Works, GatherState State, string Note = "");

/// <summary>集めると決めた 1 つ。NewPlace は、見つからないフォルダーの今ある場所（ファイルは動かさない）。</summary>
public sealed record GatherChoice(GatherItem Item, string? NewPlace = null);

// ---- メディアのフォルダーを 1 か所に集める（2026-12-17 ユーザー決定「今あるファイルも 1 か所に集める」）----
// フォルダーを丸ごと置き場所へ移し（同じドライブの中だけ。中身は書き直さないので一瞬で終わる）、作品の記録（タグ・お気に入り・続きから）・
// フォルダーの設定・メディアの対象フォルダー・バックアップ元の場所を付け替える。見つからないフォルダーは、今ある場所を選び直せる。
public sealed partial class LibraryService
{
    /// <summary>置き場所（home）の外にある、メディアのフォルダーの一覧を作る（ファイルは変えない）。</summary>
    public IReadOnlyList<GatherItem> PlanGather(string home, IReadOnlyList<RootStatus> roots)
    {
        home = Path.TrimEndingDirectorySeparator(Path.GetFullPath(home));
        var media = store.GetMediaDefinitions();
        var policies = GetFolderPolicies();
        var pairs = store.GetMirrorPairs();
        string? PathOf(MediaFolder folder) => roots.FirstOrDefault(r => r.Root.Id == folder.RootId) is { } root
            && (root.CurrentPath ?? (root.Root.LastMountPath is { } mount ? Path.Combine(mount, root.Root.RelativeRoot) : null)) is { } path
                ? Path.TrimEndingDirectorySeparator(Path.Combine(path, folder.RelativePath)) : null;

        var folders = media.SelectMany(m => m.Folders.Select(f => (Media: m, Folder: f, Path: PathOf(f)))).Where(f => f.Path is not null)
            .GroupBy(f => f.Path!, StringComparer.OrdinalIgnoreCase)
            .Where(g => !IsIn(g.Key, home))
            .ToList();
        var items = new List<GatherItem>();
        var taken = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var group in folders.Where(g => !folders.Any(o => o != g && IsIn(g.Key, o.Key))).OrderBy(g => g.Key, StringComparer.OrdinalIgnoreCase))
        {
            var (from, folder) = (group.Key, group.First().Folder);
            var names = string.Join("・", group.Select(g => g.Media.Name).Distinct());
            var works = store.ListWorkPathsIn(folder.RootId, [folder.RelativePath], includeMissing: true).Count();
            var root = roots.First(r => r.Root.Id == folder.RootId);
            GatherItem Item(string to, GatherState state, string note = "") => new(names, folder.RootId, folder.RelativePath, from, to, works, state, note);

            if (root.State == RootState.Offline)
            {
                items.Add(Item("", GatherState.Blocked, "ドライブがつながっていません"));
                continue;
            }
            if (!Directory.Exists(from))
            {
                items.Add(Item("", GatherState.Missing, "フォルダーが見つかりません"));
                continue;
            }
            // そのメディアのフォルダーが置き場所にあればその中に元の名前で、なければ置き場所にメディアの名前で
            var target = group.First().Media;
            var own = target.Folders.Select(PathOf).OfType<string>().FirstOrDefault(p => IsIn(p, home) && Directory.Exists(p));
            var name = own is null ? MediaShelf.Collecting.FileNames.Sanitize(target.Name) : Path.GetFileName(from);
            var to = FreePath(Path.Combine(own ?? home, name.Length > 0 ? name : "メディア"), taken, roots);
            taken.Add(to);
            if (IsIn(home, from))
                items.Add(Item(to, GatherState.Blocked, "置き場所がこのフォルダーの中にあります"));
            else if (!string.Equals(Path.GetPathRoot(from), Path.GetPathRoot(to), StringComparison.OrdinalIgnoreCase))
                items.Add(Item(to, GatherState.Blocked, "別のドライブにあるので移しません（このまま使えます）"));
            else if (policies.Resolve(folder.RootId, folder.RelativePath).Handling == FolderHandling.Keep || KeptWorkUnder(folder.RootId, folder.RelativePath) is not null)
                items.Add(Item(to, GatherState.Blocked, "保管にしたフォルダーなので移しません"));
            else
                items.Add(Item(to, GatherState.Ready, BackupNote(pairs, from, to)));
        }
        return items;
    }

    /// <summary>バックアップの組の外へ出る・別の組に入るときの注意（なければ空）。</summary>
    private string BackupNote(IReadOnlyList<MirrorPair> pairs, string from, string to)
    {
        // 組のバックアップ元がこのフォルダーか中なら、組の場所も付け替えるので何も変わらない
        MirrorPair? Covering(string path) => volumes.TryLocate(Path.GetDirectoryName(path)!, out var volume, out var relative)
            ? pairs.FirstOrDefault(p => p.SourceVolumeId == volume.VolumeId && CatalogStore.IsUnder(relative, p.SourcePath)) : null;
        var (before, after) = (Covering(from), Covering(to));
        return before is null || before.Id == after?.Id ? ""
            : after is null ? "移すと完全バックアップの組から外れます（入れ先をバックアップに入れてください）"
            : "次の完全バックアップで、新しい場所に写し直します（前の場所の控えはバックアップ先から除かれます）";
    }

    /// <summary>ディスクにも記録にもない場所にする（あれば「… (2)」）。空のフォルダーはそのまま使う。</summary>
    private string FreePath(string path, HashSet<string> taken, IReadOnlyList<RootStatus> roots)
    {
        bool Used(string candidate)
        {
            if (taken.Contains(candidate) || File.Exists(candidate) || (Directory.Exists(candidate) && Directory.EnumerateFileSystemEntries(candidate).Any()))
                return true;
            return roots.Where(r => r.CurrentPath is { } p && IsIn(candidate, p)).OrderByDescending(r => r.CurrentPath!.Length).FirstOrDefault() is { } root
                && Path.GetRelativePath(root.CurrentPath!, candidate) is var relative && relative != "."
                && store.ListWorkPathsIn(root.Root.Id, [relative], includeMissing: true).Any();
        }
        var free = path;
        for (var n = 2; Used(free); n++)
            free = $"{path} ({n})";
        return free;
    }

    private static bool IsIn(string path, string folder) =>
        string.Equals(path.TrimEnd('\\'), folder.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase)
        || path.StartsWith(folder.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// フォルダーを丸ごと移し、記録を付け替える（同じドライブの中だけ）。記録を付け替えられなければ、フォルダーを元の場所に戻す。
    /// 戻すときは from と to を入れ替えて呼ぶ。失敗したら理由を返す。
    /// </summary>
    public (string? Error, int Works) MoveFolderTree(string from, string to) => ChangingFiles<(string?, int)>(() =>
    {
        if (journal is null)
            return ("ファイル操作の記録先が設定されていません", 0);
        if (!Directory.Exists(from))
            return ("フォルダーが見つかりません", 0);
        if (!string.Equals(Path.GetPathRoot(from), Path.GetPathRoot(to), StringComparison.OrdinalIgnoreCase))
            return ("別のドライブには移せません", 0);
        if (IsIn(to, from) || IsIn(from, to))
            return ("移す先が、移すフォルダーの中か外側です", 0);
        var id = Guid.NewGuid().ToString("D");
        var moves = new List<PlannedMove> { new(from, to) };
        journal.Append(new JournalEntry(id, UtcNow(), "folder-gather", "planned", moves));
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(to)!);
            if (Directory.Exists(to) && !Directory.EnumerateFileSystemEntries(to).Any())
                Directory.Delete(to); // 先に作ってあった空のフォルダー
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            journal.Append(new JournalEntry(id, UtcNow(), "folder-gather", "failed", moves, ex.Message));
            return (ex.Message, 0);
        }
        if (RenameLoose(from, to) is { } error)
        {
            journal.Append(new JournalEntry(id, UtcNow(), "folder-gather", "failed", moves, error));
            return (error, 0);
        }
        try
        {
            var moved = RelinkTree(from, to);
            journal.Append(new JournalEntry(id, UtcNow(), "folder-gather", "done", moves));
            return (null, moved.Works);
        }
        catch (Exception ex) when (ex is SqliteException or InvalidOperationException)
        {
            var back = RenameLoose(to, from);
            journal.Append(new JournalEntry(id, UtcNow(), "folder-gather", "failed", moves, ex.Message));
            return (back is null ? $"記録を書き換えられなかったので、元の場所に戻しました: {ex.Message}"
                : $"記録を書き換えられず、元の場所にも戻せませんでした（今は {to}）: {ex.Message}", 0);
        }
    });

    /// <summary>見つからないフォルダーの、今ある場所を選び直す（ファイルには触れない）。記録を付け替えられなければ理由を返す。</summary>
    public (string? Error, int Works, int Conflicts) RelinkFolder(string from, string to)
    {
        if (!Directory.Exists(to))
            return ("フォルダーが見つかりません", 0, 0);
        try
        {
            var (works, conflicts) = RelinkTree(from, to);
            return (null, works, conflicts);
        }
        catch (Exception ex) when (ex is SqliteException or InvalidOperationException)
        {
            return (ex.Message, 0, 0);
        }
    }

    /// <summary>from の下の記録を、今ディスクにある to の下へ付け替える。to がまだ登録の外なら登録する。空になった前の登録は外す。</summary>
    private (int Works, int Conflicts) RelinkTree(string from, string to)
    {
        if (RecordPlace(from) is not { } old)
            throw new InvalidOperationException("移す前の場所がライブラリにありません");
        var registered = RegisterFolder(to, addToBuiltinMedia: false);
        if (registered.Root is not { } root)
            throw new InvalidOperationException(registered.Error ?? "移した先を登録できません");
        old = RecordPlace(from) ?? old; // 登録をまとめ直すと、前の場所の登録も変わることがある
        var result = (Works: 0, Conflicts: 0);
        RetryWhileBusy(() => result = store.MoveTree(old.Root.Id, old.Relative, root.Id, registered.RelativePath));
        if (volumes.TryLocate(to, out var volume, out var toOnVolume))
            RetryWhileBusy(() => store.MoveMirrorSources(volume.VolumeId, JoinRelative(old.Root.RelativeRoot, old.Relative), toOnVolume));
        if (old.Root.Id != root.Id && !store.ListWorkPathsIn(old.Root.Id, [""], includeMissing: true).Any()
            && !store.GetFolderSettings().Any(s => s.RootId == old.Root.Id)
            && !store.GetMediaDefinitions().Any(m => m.Folders.Concat(m.ExcludedFolders).Any(f => f.RootId == old.Root.Id)))
            store.RemoveRoot(old.Root.Id);
        return result;
    }

    private static string JoinRelative(string a, string b) => a.Length == 0 ? b : b.Length == 0 ? a : a + "\\" + b;

    /// <summary>フルパスの属する登録と相対パス（登録のフォルダーがディスクになくてもよい）。</summary>
    private (RootRecord Root, string Relative)? RecordPlace(string path)
    {
        // フォルダーがもうない場所でも分かるように、ある親まで上がってからボリュームを調べる
        var existing = path;
        while (!Directory.Exists(existing))
        {
            if (Path.GetDirectoryName(existing) is not { } parent)
                return null;
            existing = parent;
        }
        if (!volumes.TryLocate(existing, out var volume, out _))
            return null;
        var relative = Path.GetRelativePath(volume.MountPath, path);
        var found = store.GetRoots().Where(r => r.VolumeId == volume.VolumeId && CatalogStore.IsUnder(relative, r.RelativeRoot))
            .OrderByDescending(r => r.RelativeRoot.Length).FirstOrDefault();
        return found is null ? null : (found, relative.Length == found.RelativeRoot.Length ? "" : relative[found.RelativeRoot.Length..].TrimStart('\\'));
    }
}
