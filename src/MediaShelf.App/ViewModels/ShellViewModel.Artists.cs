using MediaShelf.App.Services;
using MediaShelf.Core.Catalog;
using MediaShelf.Core.Model;
using MediaShelf.Core.Platform;

namespace MediaShelf.App.ViewModels;

/// <summary>作者の画面の「メディア別」のカード 1 枚: 作者のフォルダーをメディアごとにまとめたもの。</summary>
public sealed record ArtistMediaFolder(string Label, int Count, long Bytes, IReadOnlyList<WorkRow> Covers, IReadOnlyList<string> Paths, bool InGallery = true)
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
        NotifyBackgroundMenu();
    }

    /// <summary>アーティストの画面の人数（題名の横に出す。2026-11-13 ほかの画面と同じ位置に）。</summary>
    [CommunityToolkit.Mvvm.ComponentModel.ObservableProperty]
    public partial string ArtistsCountText { get; set; } = "";

    /// <summary>作者別でアーティストの画面を出している。</summary>
    public bool IsArtistsPage => IsAuthorsPage && ArtistsAvailable;

    /// <summary>作者別で、今までの作者のカードを出している（集めるを引き継ぐ前）。</summary>
    public bool IsAuthorCardsPage => IsAuthorsPage && !ArtistsAvailable;

    /// <summary>作者のカード（手元の作者のフォルダー）を作り直したとき。アーティストの画面が読み直す。</summary>
    public event EventHandler? AuthorsRebuilt;

    private void RaiseAuthorsRebuilt() => AuthorsRebuilt?.Invoke(this, EventArgs.Empty);

    /// <summary>作者の作品 1 件（作者の索引の中身）。</summary>
    private readonly record struct AuthorWork(WorkSummary Work, string Label, string FolderPath);

    /// <summary>
    /// 作者の名前（キー）→ その作者の作品。作品を読み直すまで使い回す
    /// （2026-11-12 ユーザー指摘「作者別でアーティストをタップするとかなり動作が重くなる」: 選ぶたびに全作品（20 万件超）を調べていた）。
    /// </summary>
    private Dictionary<string, List<AuthorWork>>? _authorIndex;

    /// <summary>索引を作ったときの作品の一覧（作品を読み直す・差し替えると別の一覧になる）。</summary>
    private IReadOnlyList<WorkSummary>? _authorIndexSource;

    private Dictionary<string, List<AuthorWork>> AuthorIndex()
    {
        if (_authorIndex is { } index && ReferenceEquals(_authorIndexSource, _allWorks))
            return index;
        index = new Dictionary<string, List<AuthorWork>>(StringComparer.Ordinal);
        foreach (var work in _allWorks)
        {
            // 作者のフォルダー（作者^名前）。なければ、まだ登録していない作者（@tmp\名前。キーは TmpAuthorKey）
            string key, label;
            if (AuthorFolders.Find(work.SourcePath) is { } folder)
                (key, label) = (folder.Key, AuthorMediaLabel(work.RootId, folder));
            else if (TmpAuthorFolder(work.SourcePath) is { } tmp)
            {
                // メディアの名前は @tmp のフォルダーで決める（どのメディアにも入らなければ @tmp の上のフォルダーの名前。例 65_fan）
                folder = tmp;
                key = TmpAuthorKey(tmp.Name);
                label = AuthorMediaLabel(work.RootId, new AuthorFolder(tmp.Path[..tmp.Path.LastIndexOf('\\')], tmp.Name));
            }
            else
                continue;
            if (!index.TryGetValue(key, out var list))
                index[key] = list = [];
            list.Add(new AuthorWork(work, label, folder.Path));
        }
        // 作品は名前（パス）の順にしておく（メディアの作品・カードの絵がこの順）
        foreach (var list in index.Values)
            list.Sort((a, b) => NaturalStringComparer.Instance.Compare(a.Work.SourcePath, b.Work.SourcePath));
        (_authorIndex, _authorIndexSource) = (index, _allWorks);
        return index;
    }

    /// <summary>作者のフォルダーを、メディアごとにまとめる（作者の画面の「メディア別」）。メディアの名前の順。</summary>
    public IReadOnlyList<ArtistMediaFolder> AuthorMedia(string key)
    {
        var groups = new Dictionary<string, (List<WorkSummary> Works, HashSet<string> Paths)>(StringComparer.Ordinal);
        foreach (var (work, label, path) in AuthorIndex().GetValueOrDefault(key) ?? [])
        {
            if (!groups.TryGetValue(label, out var group))
                groups[label] = group = ([], new HashSet<string>(StringComparer.OrdinalIgnoreCase));
            group.Works.Add(work);
            group.Paths.Add(path);
        }
        return groups
            .Select(g => new ArtistMediaFolder(g.Key, g.Value.Works.Count, g.Value.Works.Sum(w => w.SizeBytes),
                [.. g.Value.Works.Take(3).Select(RowFor)],
                [.. g.Value.Paths.Order(NaturalStringComparer.Instance)],
                InGallery: !IsTmpAuthorKey(key))) // 未登録の作者（@tmp）はギャラリー（作者別 › 名前）に出ない
            .OrderBy(g => g.Label, NaturalStringComparer.Instance)
            .ToList();
    }

    /// <summary>
    /// 作者の 1 つのメディアのフォルダーの作品（アーティストの画面の詳しい欄の中に並べる。2026-11-12 ユーザー希望
    /// 「アーティスト詳細のメディアをダブルクリックしてもアーティスト詳細の枠の中で開かれるような形にしてほしい」）。名前の順。
    /// </summary>
    public IReadOnlyList<WorkRow> AuthorMediaWorks(string key, string label) =>
        [.. (AuthorIndex().GetValueOrDefault(key) ?? []).Where(w => w.Label == label).Select(w => RowFor(w.Work))];

    /// <summary>
    /// 作品を開く（ダブルクリックと同じ。ビューア・プレイヤー・既定のアプリ）。
    /// list を渡したら、ビューアの左の一覧と前後の作品はその並び（見ていた一覧と同じ順）にする
    /// （2026-11-12 ユーザー指摘「ギャラリーとビュワー一覧の並びが違う」: 作者別の欄から開くと、裏の画面の一覧を使っていた）。
    /// </summary>
    public async Task OpenWorkAsync(WorkRow row, IReadOnlyList<WorkRow>? list = null, string label = "")
    {
        if (list is null || !list.Contains(row))
        {
            await OpenAsync(row);
            return;
        }
        // 開く処理は、開く作品が入っている絞った一覧をそのまま使う（KeptViewerList）
        (_viewerList, _viewerListLabel) = (list, label);
        await OpenAsync(row);
        if (ActionWork?.Work.Id == row.Work.Id)
            UpdateViewerItems();
        else if (Viewer is null && !IsVideoOpen && !CanPlay(row.Work))
            (_viewerList, _viewerListLabel) = (null, ""); // ビューアで開かなかった（既定のアプリ・ゲーム）
    }

    /// <summary>
    /// まだ作者に登録していない作者: 登録フォルダーの中の「@tmp\名前\…」にある作品を、名前ごとにまとめる
    /// （集めるで、登録していない作者の作品を入れるところ。作品の多い順）。登録した作者の名前のものは出さない。
    /// </summary>
    public IReadOnlyList<TmpAuthor> TmpAuthors(IEnumerable<string> registeredNames)
    {
        UiActivity.Mark("TmpAuthors"); // 2026-11-20 フリーズ対策の見張り（全作品を見る。#2）
        var registered = registeredNames.Select(AuthorFolders.Key).ToHashSet(StringComparer.Ordinal);
        var authors = new Dictionary<string, (string Name, int Count, HashSet<string> Places)>(StringComparer.Ordinal);
        foreach (var work in _allWorks)
        {
            // 作者の索引（AuthorIndex）と同じ決め方: 作者^名前のフォルダーの中は、その作者の作品
            if (AuthorFolders.Find(work.SourcePath) is not null || TmpAuthorFolder(work.SourcePath) is not { } folder)
                continue;
            var name = folder.Name;
            var key = AuthorFolders.Key(name);
            if (registered.Contains(key))
                continue;
            var place = folder.Path[..folder.Path.LastIndexOf('\\')];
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

    /// <summary>まだ登録していない作者（@tmp\名前）の作品を、作者の索引で引くキー（作者^名前のキーとは分ける）。</summary>
    public static string TmpAuthorKey(string name) => "@tmp:" + AuthorFolders.Key(name);

    /// <summary>キーが、まだ登録していない作者（@tmp\名前）のものか。</summary>
    public static bool IsTmpAuthorKey(string key) => key.StartsWith("@tmp:", StringComparison.Ordinal);

    /// <summary>
    /// 作品のパス（ルートからの相対パス）が「…\@tmp\名前\…」なら、その「…\@tmp\名前」のフォルダーと名前。
    /// @tmp のすぐ下のファイルは作者が分からないので null。
    /// </summary>
    public static AuthorFolder? TmpAuthorFolder(string path)
    {
        var at = path.IndexOf(CollectTmpFolder + "\\", StringComparison.OrdinalIgnoreCase);
        if (at < 0 || (at > 0 && path[at - 1] != '\\'))
            return null;
        var start = at + CollectTmpFolder.Length + 1;
        var end = path.IndexOf('\\', start);
        if (end < 0)
            return null;
        var name = path[start..end].Trim();
        return name.Length == 0 ? null : new AuthorFolder(path[..end], name);
    }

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
        var paths = OnlineFolderPaths(folders);
        // 2026-11-20 フリーズ対策 #3: 確かめと起動は裏で
        OpenInBackground(() => paths.Count(p => _opener.Open(p) == OpenResult.Opened),
            opened => opened > 0 ? $"「{name}」のフォルダーを開きました" : $"「{name}」のフォルダーを開けませんでした（ドライブが接続されていないかもしれません）");
    }

    /// <summary>つながっているルートのフォルダーの絶対パス（フォルダーを開くときに使う。問い合わせない）。</summary>
    private List<string> OnlineFolderPaths(IEnumerable<(string RootId, string Path)> folders) =>
        [.. folders.Select(f => _roots.FirstOrDefault(r => r.Root.Id == f.RootId) is { State: RootState.Online, CurrentPath: { } rootPath }
            ? System.IO.Path.Combine(rootPath, f.Path) : null).OfType<string>()];

    /// <summary>左の一覧の画面を開く（アーティストの画面と集めるの画面を行き来する）。</summary>
    public void ShowNavPage(string label)
    {
        if (_nav.FirstOrDefault(n => n.Label == label && n.Host is null) is { } nav)
            SelectedNav = nav;
    }

    /// <summary>作者のフォルダーだけを走査し直す。</summary>
    public Task RescanAuthorFoldersAsync(string key, string name) => RescanAuthorAsync(new AuthorItem(key, name, 0, []));
}
