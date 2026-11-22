using MediaShelf.App.Services;
using MediaShelf.Core.Catalog;
using MediaShelf.Core.Model;
using MediaShelf.Data;

namespace MediaShelf.App.ViewModels;

/// <summary>
/// v0.62.0（2026-11-04 ユーザー決定）: 「登録したフォルダー」を画面に出さない。メディアの対象フォルダー・受信箱・R18 で
/// 登録の外のフォルダーを足すと、裏で登録して走査する（前は状態欄に知らせるだけで何もしなかった）。
/// - 違うメディアで重なるフォルダーは、別のメディアのまま作品・タグ・お気に入りを共有する（中の登録を上の登録にまとめ直す）。
/// - 同じメディアで重なるフォルダーは、上のフォルダーにまとめる。
/// - どのメディア・受信箱・R18 にも使われなくなった登録は、確かめてから外す（記録が消えるので自動では外さない）。
/// </summary>
public partial class ShellViewModel
{
    /// <summary>メディアの編集画面で選んだ、まだ登録していないフォルダーの印（RootId の頭。「決める」で登録する）。</summary>
    internal const string PendingRootPrefix = "pending:";

    internal static bool IsPendingFolder(MediaFolder folder) => folder.RootId.StartsWith(PendingRootPrefix, StringComparison.Ordinal);

    /// <summary>登録の外のフォルダーを登録する。中の登録をまとめ直したら、走査し直しの印を移す。失敗は状態欄に出して null。</summary>
    private async Task<RegisterFolderResult?> RegisterFolderAsync(string path, bool addToBuiltinMedia)
    {
        var result = await Task.Run(() => _library.RegisterFolder(path, addToBuiltinMedia));
        if (result.Error is { } error || result.Root is null)
        {
            StatusText = result.Error ?? "フォルダーを足せませんでした";
            return null;
        }
        var moved = result.Merged.Count(m => _pendingRescans.Remove(m.ChildRootId));
        if (moved > 0)
            SaveSettings();
        // v0.63.1: まとめ直した・新しく登録したら、メディアの対象フォルダー（DB では新しい登録を指す）を読み直す。
        // 読み直さないと、覚えている対象フォルダーが消えた登録を指したままになり、次に保存すると対象フォルダーが外れていた
        if (result.IsNew || result.Merged.Count > 0)
            ReloadMedia();
        return result;
    }

    /// <summary>新しく登録したフォルダーだけを走査する。</summary>
    private async Task ScanRootsAsync(IEnumerable<string> rootIds)
    {
        if (IsScanning)
            return;
        _scanOnly = [.. rootIds];
        if (_scanOnly.Count == 0)
        {
            _scanOnly = null;
            return;
        }
        await ScanAllCommand.ExecuteAsync(null);
    }

    /// <summary>
    /// メディアの対象フォルダーを登録に合わせる: まだ登録していないフォルダーを登録し（短いパスから。上のフォルダーが先）、
    /// まとめ直した登録を指すフォルダーを新しい登録の中の場所に直し、同じメディアで重なるフォルダーを上にまとめる。
    /// newRoots に新しく登録したものを足す。失敗したら null。
    /// </summary>
    private async Task<IReadOnlyList<MediaFolder>?> ResolveMediaFoldersAsync(IReadOnlyList<MediaFolder> folders, List<RegisterFolderResult> newRoots)
    {
        var merges = new Dictionary<string, RootMerge>();
        var parents = new Dictionary<string, string>(); // 中の登録 → 上の登録
        var pending = new Dictionary<MediaFolder, MediaFolder>();
        foreach (var folder in folders.Where(IsPendingFolder).OrderBy(f => f.RootId.Length))
        {
            var path = folder.RootId[PendingRootPrefix.Length..];
            if (await RegisterFolderAsync(path, addToBuiltinMedia: false) is not { Root: { } root } result)
                return null;
            pending[folder] = new MediaFolder(root.Id, result.RelativePath);
            foreach (var merge in result.Merged)
            {
                merges[merge.ChildRootId] = merge;
                parents[merge.ChildRootId] = root.Id;
            }
            if (result.IsNew)
                newRoots.Add(result);
        }
        MediaFolder Map(MediaFolder folder)
        {
            for (var guard = 0; guard < 16 && merges.TryGetValue(folder.RootId, out var merge); guard++)
                folder = new MediaFolder(parents[folder.RootId], JoinPath(merge.Prefix, folder.RelativePath));
            return folder;
        }
        return NormalizeMediaFolders(folders.Select(f => Map(pending.GetValueOrDefault(f, f))));
    }

    private static string JoinPath(string prefix, string path) =>
        prefix.Length == 0 ? path : path.Length == 0 ? prefix : prefix + "\\" + path;

    /// <summary>同じメディアの対象フォルダーで、ほかのフォルダーの中にあるもの・同じものを除く（上のフォルダーにまとめる）。</summary>
    public static IReadOnlyList<MediaFolder> NormalizeMediaFolders(IEnumerable<MediaFolder> folders)
    {
        var list = folders.DistinctBy(f => (f.RootId, CatalogStore.PathKey(f.RelativePath))).ToList();
        return list.Where(f => !list.Any(g => !ReferenceEquals(f, g) && g.RootId == f.RootId && IsUnderFolder(f.RelativePath, g.RelativePath))).ToList();
    }

    private static bool IsUnderFolder(string path, string parent)
    {
        var key = CatalogStore.PathKey(path);
        var parentKey = CatalogStore.PathKey(parent);
        return key != parentKey && (parentKey.Length == 0 || key.StartsWith(parentKey + "\\", StringComparison.Ordinal));
    }

    /// <summary>
    /// 走査する登録か（隠していないメディアの対象フォルダーか、新着の整理にしたフォルダーがある）。R18 にするためだけに裏で登録したフォルダーは偽
    /// （2026-11-22 ユーザー指摘「年齢区分でR18にしてるだけのフォルダが走査対象になってたり登録フォルダになってたりと変」）。
    /// </summary>
    private bool IsScanTargetRoot(string rootId) =>
        _media.Any(m => !m.Hidden && m.Folders.Any(f => f.RootId == rootId))
        || _policies.All.Any(s => s.RootId == rootId && s.Handling == FolderHandling.Inbox);

    /// <summary>
    /// どのメディアにも対象フォルダーがない（メディアを使う前の登録）。このときは、これまでどおりルート全体を走査する（LibraryService.ScanScope と同じ）。
    /// </summary>
    private bool HasNoScanScope => !_media.Any(m => !m.Hidden && m.Folders.Count > 0);

    /// <summary>
    /// ルートの中のフォルダーが走査する範囲と重なるか（走査するフォルダーの中か、中に走査するフォルダーがある）。フォルダー画面の再走査のボタンを出すかに使う
    /// （2026-11-22: R18 にしただけのフォルダーなど、走査しても何も読まない場所では出さない）。
    /// </summary>
    private bool OverlapsScanScope(string rootId, string relativePath)
    {
        if (HasNoScanScope)
            return true;
        var starts = _media.Where(m => !m.Hidden).SelectMany(m => m.Folders).Where(f => f.RootId == rootId).Select(f => f.RelativePath)
            .Concat(_policies.All.Where(s => s.RootId == rootId && s.Handling == FolderHandling.Inbox).Select(s => s.RelativePath))
            .ToList();
        if (starts.Count > 0)
            starts.Add(FolderPolicyResolver.TempFolderName); // ルートのすぐ下の @tmp
        return starts.Any(s => CatalogStore.IsUnder(relativePath, s) || CatalogStore.IsUnder(s, relativePath));
    }

    /// <summary>
    /// 「登録したフォルダー」（フォルダー画面の左のツリー。2026-11-22 から）: 隠していないメディアの対象フォルダーと、新着の整理にしたフォルダーの、
    /// つながっているもの（ほかのフォルダーの中にあるものは外側にまとめる。フルパス・エクスプローラーと同じ名前の順）。
    /// 前は裏の登録（ルート）をそのまま出していて、R18 にしただけのフォルダーも「登録したフォルダー」に並んでいた。
    /// </summary>
    private List<string> RegisteredFolderPaths()
    {
        var online = _roots.Where(r => r is { State: RootState.Online, CurrentPath: not null }).ToDictionary(r => r.Root.Id, r => r.CurrentPath!, StringComparer.Ordinal);
        var paths = _media.Where(m => !m.Hidden).SelectMany(m => m.Folders)
            .Concat(_policies.All.Where(s => s.Handling == FolderHandling.Inbox).Select(s => new MediaFolder(s.RootId, s.RelativePath)))
            .Where(f => online.ContainsKey(f.RootId))
            .Select(f => System.IO.Path.TrimEndingDirectorySeparator(f.RelativePath.Trim('\\', '/') is { Length: > 0 } relative
                ? System.IO.Path.Combine(online[f.RootId], relative) : online[f.RootId]))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        return [.. paths.Where(p => !paths.Any(o => !ReferenceEquals(o, p) && p.StartsWith(o.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase)))
            .Order(Comparer<string>.Create(ExplorerOrder.ComparePaths))];
    }

    /// <summary>登録が、どのメディアの対象フォルダー・受信箱・R18 のフォルダーにも使われていないか。</summary>
    private bool IsRootUnused(string rootId) =>
        !_media.Any(m => m.Folders.Any(f => f.RootId == rootId))
        && !_policies.All.Any(s => s.RootId == rootId && (s.Handling == FolderHandling.Inbox || s.AgeRating == AgeRating.R18));

    /// <summary>
    /// 使われなくなった登録ごとに、記録も消して外すか確かめる（外さなければそのまま残す）。
    /// 2026-11-22: 作品もフォルダーの設定もない登録（R18 にするためだけに裏で登録したフォルダーの R18 をやめたときなど）は、消える記録がないので聞かずに外す。
    /// </summary>
    private async Task OfferRemoveUnusedRootsAsync(IEnumerable<string> candidates)
    {
        foreach (var id in candidates.Distinct().ToList())
        {
            if (!IsRootUnused(id) || Roots.FirstOrDefault(r => r.Id == id) is not { } root)
                continue;
            if (root.WorkCount == 0 && !_policies.All.Any(s => s.RootId == id))
            {
                var status = StatusText;
                await Task.Run(() => _library.RemoveRoot(id));
                if (_pendingRescans.Remove(id) | _recentDestinations.RemoveAll(r => r.RootId == id) > 0)
                    SaveSettings();
                await ReloadAsync();
                StatusText = status;
                continue;
            }
            var message = StatusText;
            if (!await ConfirmAndRemoveRootAsync(root, $"「{root.Name}」は、どのメディアにも使われなくなりました。記録も消して外しますか？", "記録も消して外す"))
                StatusText = message;
        }
    }
}
