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
        OnPropertyChanged(nameof(VisibleAuthorItems));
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

    /// <summary>索引を作ったときのメディアの設定（変わると、作者のフォルダーのメディアの名前も変わる）。</summary>
    private IReadOnlyList<MediaDefinition>? _authorIndexMedia;

    /// <summary>索引と一緒に作った作者のカードの中身（カードの絵の行は画面のスレッドで作る。ApplyAuthorItems）。</summary>
    private IReadOnlyList<AuthorItemSpec> _authorItemSpecs = [];

    /// <summary>今の作品の一覧とメディアの設定の索引がある。</summary>
    private bool HasCurrentAuthorIndex =>
        _authorIndex is not null && ReferenceEquals(_authorIndexSource, _allWorks) && ReferenceEquals(_authorIndexMedia, _media);

    private Dictionary<string, List<AuthorWork>> AuthorIndex()
    {
        if (HasCurrentAuthorIndex)
            return _authorIndex!;
        UiActivity.Mark("AuthorIndex"); // 2026-11-20 フリーズ対策の見張り（画面のスレッドで作者の索引を作る・裏で作っている索引を待つ。#2）
        // 今の作品の索引を裏で作っていれば、できるのを待つ（同じものを画面のスレッドでもう一度作らない。裏の処理は画面のスレッドを使わない）
        var snapshot = IsBuildingCurrentAuthors
            ? _authorsBuilding.Snapshot!.GetAwaiter().GetResult()
            : AuthorsSnapshotOf(_allWorks, _media, _roots);
        UseAuthorIndex(snapshot);
        return snapshot.Index;
    }

    /// <summary>作者のカードの中身（作者のキー・名前・作品数・メディアの名前・カードの絵の作品）。</summary>
    private readonly record struct AuthorItemSpec(string Key, string Name, int Count, IReadOnlyList<string> Labels, WorkSummary Cover);

    /// <summary>まだ登録していない作者の集計（TmpAuthors で、登録した作者を除いて並べる）。</summary>
    private sealed record TmpAuthorTotal(string Key, string Name, int Count, IReadOnlyList<string> Places);

    /// <summary>作品の一覧 1 つから作った作者の索引・メディアの名前・作者のカードの中身・未登録の作者の集計。</summary>
    private sealed record AuthorsSnapshot(IReadOnlyList<WorkSummary> Works, IReadOnlyList<MediaDefinition> Media,
        Dictionary<string, List<AuthorWork>> Index, Dictionary<(string RootId, string Path), string> Labels,
        IReadOnlyList<AuthorItemSpec> Items, IReadOnlyList<TmpAuthorTotal> TmpAuthors);

    /// <summary>
    /// 作品の一覧から作者の索引などを作る（2026-11-20 フリーズ対策 #2: 裏のスレッドで作れるよう、画面の状態は読まない）。
    /// 作者のフォルダー（作者^名前）。なければ、まだ登録していない作者（@tmp\名前。キーは TmpAuthorKey）。
    /// </summary>
    private static AuthorsSnapshot AuthorsSnapshotOf(IReadOnlyList<WorkSummary> works, IReadOnlyList<MediaDefinition> media, IReadOnlyList<RootStatus> roots)
    {
        var labels = new Dictionary<(string RootId, string Path), string>();
        var index = new Dictionary<string, List<AuthorWork>>(StringComparer.Ordinal);
        var tmpAuthors = new Dictionary<string, (string Name, int Count, HashSet<string> Places)>(StringComparer.Ordinal);
        foreach (var work in works)
        {
            string key, label;
            if (AuthorFolders.Find(work.SourcePath) is { } folder)
                (key, label) = (folder.Key, AuthorMediaLabelOf(work.RootId, folder, media, roots, labels));
            else if (TmpAuthorFolder(work.SourcePath) is { } tmp)
            {
                // メディアの名前は @tmp のフォルダーで決める（どのメディアにも入らなければ @tmp の上のフォルダーの名前。例 65_fan）
                folder = tmp;
                key = TmpAuthorKey(tmp.Name);
                var place = tmp.Path[..tmp.Path.LastIndexOf('\\')];
                label = AuthorMediaLabelOf(work.RootId, new AuthorFolder(place, tmp.Name), media, roots, labels);
                // 未登録の作者の集計（名前は最初に見つけた表記）
                var tmpKey = AuthorFolders.Key(tmp.Name);
                if (tmpAuthors.TryGetValue(tmpKey, out var author))
                {
                    author.Places.Add(place);
                    tmpAuthors[tmpKey] = author with { Count = author.Count + 1 };
                }
                else
                    tmpAuthors[tmpKey] = (tmp.Name, 1, new HashSet<string>(StringComparer.OrdinalIgnoreCase) { place });
            }
            else
                continue;
            if (!index.TryGetValue(key, out var list))
                index[key] = list = [];
            list.Add(new AuthorWork(work, label, folder.Path));
        }
        // 作品は作品の一覧の並び（CatalogStore.WorkOrder: フォルダーが先・名前はエクスプローラーと同じ順）のまま（メディアの作品・カードの絵がこの順）。
        // 一覧を頭から読んで足したので並べ直さない（2026-11-20。前はパスの自然順に並べ直していて、ギャラリーの名前順と違った）
        List<AuthorItemSpec> items = [.. index
            .Where(a => !IsTmpAuthorKey(a.Key)) // 未登録の作者（@tmp\名前）は作者別の下の欄に別に出す
            .Select(a => new AuthorItemSpec(a.Key, AuthorFolders.Find(a.Value[0].Work.SourcePath)?.Name ?? a.Key, a.Value.Count,
                [.. a.Value.Select(w => w.Label).Distinct(StringComparer.Ordinal).Order(ExplorerOrder.Instance)], a.Value[0].Work))
            .OrderBy(a => a.Name, ExplorerOrder.Instance)]; // 2026-11-20: 作者の名前・メディアの名前はエクスプローラーと同じ名前の順
        List<TmpAuthorTotal> totals = [.. tmpAuthors.Select(a =>
            new TmpAuthorTotal(a.Key, a.Value.Name, a.Value.Count, [.. a.Value.Places.Order(Comparer<string>.Create(ExplorerOrder.ComparePaths))]))];
        return new AuthorsSnapshot(works, media, index, labels, items, totals);
    }

    /// <summary>作った索引を使う（メディアの名前の覚えも、その索引を作ったときのものに入れ替える）。</summary>
    private void UseAuthorIndex(AuthorsSnapshot snapshot)
    {
        _authorMediaLabels.Clear();
        foreach (var (key, label) in snapshot.Labels)
            _authorMediaLabels[key] = label;
        (_authorIndex, _authorIndexSource, _authorIndexMedia) = (snapshot.Index, snapshot.Works, snapshot.Media);
        _authorItemSpecs = snapshot.Items;
        (_tmpAuthors, _tmpAuthorsSource) = (snapshot.TmpAuthors, snapshot.Works);
    }

    /// <summary>まだ登録していない作者の集計と、それを作ったときの作品の一覧。</summary>
    private IReadOnlyList<TmpAuthorTotal> _tmpAuthors = [];

    private IReadOnlyList<WorkSummary>? _tmpAuthorsSource;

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
                [.. g.Value.Paths.Order(Comparer<string>.Create(ExplorerOrder.ComparePaths))],
                InGallery: !IsTmpAuthorKey(key))) // 未登録の作者（@tmp）はギャラリー（作者別 › 名前）に出ない
            .OrderBy(g => g.Label, ExplorerOrder.Instance)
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
        var registered = registeredNames.Select(AuthorFolders.Key).ToHashSet(StringComparer.Ordinal);
        return [.. TmpAuthorTotals()
            .Where(a => !registered.Contains(a.Key))
            .Select(a => new TmpAuthor(a.Name, a.Count, a.Places))
            .OrderByDescending(a => a.Count).ThenBy(a => a.Name, ExplorerOrder.Instance)];
    }

    /// <summary>
    /// まだ登録していない作者の集計（作者の索引と同じ決め方: 作者^名前のフォルダーの中は、その作者の作品）。2026-11-20 フリーズ対策 #2:
    /// 作者の索引と一緒に（作者別を開いたときは裏で）作って使い回す。前は作者別を読み直すたびに、画面のスレッドで全作品を見ていた。
    /// </summary>
    private IReadOnlyList<TmpAuthorTotal> TmpAuthorTotals()
    {
        if (!ReferenceEquals(_tmpAuthorsSource, _allWorks))
        {
            UiActivity.Mark("TmpAuthors"); // 2026-11-20 フリーズ対策の見張り（#2）
            AuthorIndex(); // 作者の索引と一緒に作る（裏で作っていれば、できるのを待つ）
        }
        return _tmpAuthors;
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
