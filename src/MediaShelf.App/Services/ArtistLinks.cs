using MediaShelf.Collecting;
using MediaShelf.Core.Catalog;
using MediaShelf.Core.Model;

namespace MediaShelf.App.Services;

/// <summary>
/// アーティスト 1 人分: MediaPick から取り込んだ作者（<see cref="Creator"/>）と、ライブラリの「作者^名前」のフォルダーの名前（<see cref="FolderName"/>）。
/// どちらか片方だけのこともある（MediaPick だけに登録した作者・MediaPick を通さず手で分けた作者）。
/// </summary>
public sealed record Artist(string Key, string Name, CreatorSummary? Creator, string? FolderName);

/// <summary>
/// 作者をつなぐ（統合の段階2。2026-11-11）。MediaPick の作者と、ライブラリの「作者^名前」のフォルダーを、
/// 名前が同じなら同じ人とみなす（<see cref="AuthorFolders.Key"/>: 全角半角・大文字小文字・空白の違いは同じ）。
/// MediaPick は保存するとき作者の名前をファイル名に使えるように直す（<see cref="CreatorFolders.Name"/>）ので、直したあとの名前でも比べる。
/// </summary>
public static class ArtistLinks
{
    /// <summary>作者とフォルダーの名前を 1 つの一覧にまとめる（名前順）。</summary>
    public static List<Artist> Merge(IEnumerable<CreatorSummary> creators, IEnumerable<string> folderNames)
    {
        var folders = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var name in folderNames)
            folders.TryAdd(AuthorFolders.Key(name), name);

        var artists = new List<Artist>();
        var used = new HashSet<string>(StringComparer.Ordinal);
        foreach (var creator in creators)
        {
            var key = AuthorFolders.Key(creator.Name);
            var folderKey = folders.ContainsKey(key) ? key : AuthorFolders.Key(CreatorFolders.Name(creator.Name));
            if (folders.TryGetValue(folderKey, out var folder) && used.Add(folderKey))
                artists.Add(new Artist(folderKey, creator.Name, creator, folder));
            else
                artists.Add(new Artist(key, creator.Name, creator, null));
        }
        foreach (var (key, name) in folders)
        {
            if (!used.Contains(key))
                artists.Add(new Artist(key, name, null, name));
        }
        return artists.OrderBy(a => a.Name, NaturalStringComparer.Instance).ToList();
    }
}
