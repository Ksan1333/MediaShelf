using System.IO;
using MediaShelf.Collecting;
using Microsoft.Data.Sqlite;

namespace MediaShelf.App.Services;

/// <summary>
/// 集めるで保存した音声作品のうち、確かめるまで新着の整理に出すもの（2026-11-29 ユーザー回答「音声に関しては1で」:
/// 「集めるで保存した音声作品を、確かめるまで新着の整理に出す。ファイルは保存先に置いたまま」。ADR 0013）。
/// DLsite・ASMR Online・BOOTH は @tmp を通さずに音声の保存先へ直接保存するので、新着の整理のフォルダーでは見分けられない。
/// 保存の記録（collect.db の asset）の保存先で見分ける（DB の形は変えない）。
/// 出すのは <see cref="Since"/> から保存したものだけ（それより前の、集めるを引き継いだ 2026-11-11〜13 にまとめて保存した分は出さない）。
/// </summary>
public sealed class SavedForReview
{
    /// <summary>これより後に保存し終えたものを出す（日本時間の 2026-11-28 0 時。新着の整理に出ないと気づいた保存の日）。</summary>
    public static readonly DateTimeOffset Since = new(2026, 11, 28, 0, 0, 0, TimeSpan.FromHours(9));

    /// <summary>新着の整理に出す保存元（音声を保存先へ直接保存するサイト。ASMR Online の保存は DLsite の作品としても覚えている）。</summary>
    public static readonly IReadOnlyList<string> SiteSources = [Sources.Dlsite, Sources.AsmrOne, Sources.Booth];

    public static readonly SavedForReview Empty = new(new Dictionary<string, HashSet<string>>(StringComparer.Ordinal));

    /// <summary>ルートの ID → 保存したフォルダー（ルートからの相対パス。大文字小文字を区別しない）。</summary>
    private readonly Dictionary<string, HashSet<string>> _folders;

    private SavedForReview(Dictionary<string, HashSet<string>> folders) => _folders = folders;

    /// <summary>保存したフォルダーの数（登録フォルダーの中のものだけ）。</summary>
    public int Count => _folders.Values.Sum(f => f.Count);

    /// <summary>
    /// 保存したフォルダー（フルパス）を、登録フォルダーのルートと相対パスにする。つながっていないルート・登録の外・ルートそのものは除く
    /// （<see cref="ViewModels.ShellViewModel.SavedFolderScopes"/> と同じく、入れ子のルートは深いほうのもの）。
    /// </summary>
    public static SavedForReview FromPaths(IEnumerable<string> paths, IEnumerable<RootStatus> roots)
    {
        var online = roots.Where(r => r.State == RootState.Online && r.CurrentPath is not null)
            .Select(r => (r.Root.Id, Path: Path.GetFullPath(r.CurrentPath!).TrimEnd('\\', '/')))
            .OrderByDescending(r => r.Path.Length)
            .ToList();
        var folders = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        foreach (var path in paths)
        {
            string full;
            try
            {
                full = Path.GetFullPath(path).TrimEnd('\\', '/');
            }
            catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException)
            {
                continue;
            }
            foreach (var (id, rootPath) in online)
            {
                if (!full.StartsWith(rootPath + "\\", StringComparison.OrdinalIgnoreCase))
                    continue;
                if (!folders.TryGetValue(id, out var set))
                    folders[id] = set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                set.Add(full[(rootPath.Length + 1)..]);
                break;
            }
        }
        return new(folders);
    }

    /// <summary>作品（ルートと、ルートからの相対パス）が、保存したフォルダーそのものか、その中にあるか。</summary>
    public bool Covers(string rootId, string sourcePath)
    {
        if (!_folders.TryGetValue(rootId, out var set))
            return false;
        for (var path = sourcePath.TrimEnd('\\'); path.Length > 0; path = Path.GetDirectoryName(path) ?? "")
        {
            if (set.Contains(path))
                return true;
        }
        return false;
    }

    /// <summary>
    /// collect.db（データのフォルダーの中）から、<see cref="SiteSources"/> で <see cref="Since"/> から保存したものの保存先を読む。
    /// 集めるを引き継いでいない（collect.db を MediaShelf が持っていない）なら空。読めなければ null（前に読んだものを使う）。
    /// </summary>
    public static IReadOnlyList<string>? ReadSavedPaths(string? dataDirectory)
    {
        if (dataDirectory is null)
            return [];
        try
        {
            if (!CollectTakeover.IsOwned(dataDirectory))
                return [];
            return new Store(Path.Combine(dataDirectory, CollectImport.FileName)).GetSavedPathsSince(SiteSources, Since);
        }
        catch (Exception e) when (e is SqliteException or IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            return null;
        }
    }
}
