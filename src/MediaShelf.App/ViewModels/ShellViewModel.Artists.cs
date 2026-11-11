using MediaShelf.App.Services;
using MediaShelf.Core.Catalog;
using MediaShelf.Core.Model;
using MediaShelf.Core.Platform;

namespace MediaShelf.App.ViewModels;

/// <summary>作者の画面の「メディア別」のカード 1 枚: 作者のフォルダーをメディアごとにまとめたもの。</summary>
public sealed record ArtistMediaFolder(string Label, int Count, long Bytes, IReadOnlyList<WorkRow> Covers, IReadOnlyList<string> Paths)
{
    /// <summary>カードの下に出す場所（多ければ「ほか n」）。</summary>
    public string PathText => Paths.Count <= 1 ? Paths.FirstOrDefault() ?? "" : $"{Paths[0]} ほか {Paths.Count - 1}";
}

/// <summary>まだ作者に登録していない作者（保存先の「@tmp\名前」のフォルダー）。</summary>
public sealed record TmpAuthor(string Name, int Count, IReadOnlyList<string> Places)
{
    public string Subtitle => $"{string.Join("・", Places.Take(2))}{(Places.Count > 2 ? " ほか" : "")} · {Count:N0} 件";
}

// ---- アーティストの画面（MediaPick の統合の段階4。2026-11-11）----
// 「作者別」を、MediaPick の作者の画面（一覧と詳細を 1 画面に）に置き換える。画面は Collect/ArtistsPage（集めるの DB・ダウンロードを使う）。
// ここは手元のライブラリの側: 作者のフォルダーのメディアごとのまとめ・@tmp の未登録の作者・作者の作品を開く。
// 集めるを引き継ぐ前（collect.db を持っていない）は、今までの作者のカードの画面を出す。
public sealed partial class ShellViewModel
{
    private bool? _artistsAvailable;

    /// <summary>アーティストの画面を出せる（集めるを引き継いでいる）。</summary>
    public bool ArtistsAvailable
    {
        get
        {
            if (_artistsAvailable is { } known)
                return known;
            try
            {
                _artistsAvailable = _dataDirectory is { Length: > 0 } data && MediaShelf.Collecting.CollectTakeover.IsOwned(data);
            }
            catch (Exception ex) when (ex is System.IO.IOException or UnauthorizedAccessException or Microsoft.Data.Sqlite.SqliteException)
            {
                _artistsAvailable = false;
            }
            return _artistsAvailable.Value;
        }
    }

    /// <summary>集めるを引き継いだとき（アーティストの画面に切り替える）。</summary>
    public void RefreshArtistsAvailable()
    {
        _artistsAvailable = null;
        OnPropertyChanged(nameof(IsArtistsPage));
        OnPropertyChanged(nameof(IsAuthorCardsPage));
    }

    /// <summary>作者別でアーティストの画面を出している。</summary>
    public bool IsArtistsPage => IsAuthorsPage && ArtistsAvailable;

    /// <summary>作者別で、今までの作者のカードを出している（集めるを引き継ぐ前）。</summary>
    public bool IsAuthorCardsPage => IsAuthorsPage && !ArtistsAvailable;

    /// <summary>作者のカード（手元の作者のフォルダー）を作り直したとき。アーティストの画面が読み直す。</summary>
    public event EventHandler? AuthorsRebuilt;

    private void RaiseAuthorsRebuilt() => AuthorsRebuilt?.Invoke(this, EventArgs.Empty);

    /// <summary>作者のフォルダーを、メディアごとにまとめる（作者の画面の「メディア別」）。メディアの名前の順。</summary>
    public IReadOnlyList<ArtistMediaFolder> AuthorMedia(string key)
    {
        var groups = new Dictionary<string, (List<WorkSummary> Works, HashSet<string> Paths)>(StringComparer.Ordinal);
        foreach (var work in _allWorks)
        {
            if (AuthorFolders.Find(work.SourcePath) is not { } folder || folder.Key != key)
                continue;
            var label = AuthorMediaLabel(work.RootId, folder);
            if (!groups.TryGetValue(label, out var group))
                groups[label] = group = ([], new HashSet<string>(StringComparer.OrdinalIgnoreCase));
            group.Works.Add(work);
            group.Paths.Add(folder.Path);
        }
        return groups
            .Select(g => new ArtistMediaFolder(g.Key, g.Value.Works.Count, g.Value.Works.Sum(w => w.SizeBytes),
                [.. g.Value.Works.OrderBy(w => w.SourcePath, NaturalStringComparer.Instance).Take(3).Select(RowFor)],
                [.. g.Value.Paths.Order(NaturalStringComparer.Instance)]))
            .OrderBy(g => g.Label, NaturalStringComparer.Instance)
            .ToList();
    }

    /// <summary>
    /// 作者の 1 つのメディアのフォルダーの作品（アーティストの画面の詳しい欄の中に並べる。2026-11-12 ユーザー希望
    /// 「アーティスト詳細のメディアをダブルクリックしてもアーティスト詳細の枠の中で開かれるような形にしてほしい」）。名前の順。
    /// </summary>
    public IReadOnlyList<WorkRow> AuthorMediaWorks(string key, string label) =>
        [.. _allWorks
            .Where(w => AuthorFolders.Find(w.SourcePath) is { } folder && folder.Key == key && AuthorMediaLabel(w.RootId, folder) == label)
            .OrderBy(w => w.SourcePath, NaturalStringComparer.Instance)
            .Select(RowFor)];

    /// <summary>作品を開く（ダブルクリックと同じ。ビューア・プレイヤー・既定のアプリ）。</summary>
    public Task OpenWorkAsync(WorkRow row) => OpenAsync(row);

    /// <summary>
    /// まだ作者に登録していない作者: 登録フォルダーの中の「@tmp\名前\…」にある作品を、名前ごとにまとめる
    /// （集めるで、登録していない作者の作品を入れるところ。作品の多い順）。登録した作者の名前のものは出さない。
    /// </summary>
    public IReadOnlyList<TmpAuthor> TmpAuthors(IEnumerable<string> registeredNames)
    {
        var registered = registeredNames.Select(AuthorFolders.Key).ToHashSet(StringComparer.Ordinal);
        var authors = new Dictionary<string, (string Name, int Count, HashSet<string> Places)>(StringComparer.Ordinal);
        foreach (var work in _allWorks)
        {
            var path = work.SourcePath;
            var at = path.IndexOf(CollectTmpFolder + "\\", StringComparison.OrdinalIgnoreCase);
            if (at < 0 || (at > 0 && path[at - 1] != '\\'))
                continue;
            var start = at + CollectTmpFolder.Length + 1;
            var end = path.IndexOf('\\', start);
            if (end < 0)
                continue; // @tmp のすぐ下のファイルは、作者が分からない
            var name = path[start..end].Trim();
            var key = AuthorFolders.Key(name);
            if (name.Length == 0 || registered.Contains(key))
                continue;
            var place = path[..(at + CollectTmpFolder.Length)];
            if (authors.TryGetValue(key, out var author))
            {
                author.Places.Add(place);
                authors[key] = author with { Count = author.Count + 1 };
            }
            else
                authors[key] = (name, 1, new HashSet<string>(StringComparer.OrdinalIgnoreCase) { place });
        }
        return authors.Values
            .Select(a => new TmpAuthor(a.Name, a.Count, [.. a.Places.Order(NaturalStringComparer.Instance)]))
            .OrderByDescending(a => a.Count).ThenBy(a => a.Name, NaturalStringComparer.Instance)
            .ToList();
    }

    /// <summary>集めるで、登録していない作者の作品を入れるフォルダー。</summary>
    public const string CollectTmpFolder = "@tmp";

    /// <summary>作者の作品を開く（label があれば、そのメディアのフォルダーの中まで）。</summary>
    public void OpenAuthorMedia(string key, string name, string? label = null)
    {
        OpenAuthorView(key, name);
        if (label is not null && Items.OfType<GroupCard>().Any(c => c.Label == label))
            OpenGroup(label);
    }

    /// <summary>作者のフォルダーをエクスプローラーで開く（メディアのフォルダー 1 つ、なければすべて）。</summary>
    public void RevealAuthorFolders(string key, string name, string? label = null)
    {
        var folders = AuthorFolderList(key)
            .Where(f => label is null || AuthorMediaLabel(f.RootId, new AuthorFolder(f.Path, name)) == label)
            .Take(5).ToList();
        var opened = 0;
        foreach (var (rootId, path) in folders)
        {
            if (_roots.FirstOrDefault(r => r.Root.Id == rootId) is { State: RootState.Online, CurrentPath: { } rootPath }
                && _opener.Open(System.IO.Path.Combine(rootPath, path)) == OpenResult.Opened)
                opened++;
        }
        StatusText = opened > 0 ? $"「{name}」のフォルダーを開きました" : $"「{name}」のフォルダーを開けませんでした（ドライブが接続されていないかもしれません）";
    }

    /// <summary>左の一覧の画面を開く（アーティストの画面と集めるの画面を行き来する）。</summary>
    public void ShowNavPage(string label)
    {
        if (_nav.FirstOrDefault(n => n.Label == label && n.Host is null) is { } nav)
            SelectedNav = nav;
    }

    /// <summary>作者のフォルダーだけを走査し直す。</summary>
    public Task RescanAuthorFoldersAsync(string key, string name) => RescanAuthorAsync(new AuthorItem(key, name, 0, []));
}
