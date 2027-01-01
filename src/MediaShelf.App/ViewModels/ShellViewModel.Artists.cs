using MediaShelf.App.Collect;
using MediaShelf.App.Collect.Creators;
using MediaShelf.App.Services;
using MediaShelf.Collecting;
using MediaShelf.Core.Catalog;
using MediaShelf.Core.Model;
using MediaShelf.Core.Platform;

namespace MediaShelf.App.ViewModels;

/// <summary>作者の作品を、メディアごとに数えたもの（「画像 118」）。</summary>
public sealed record AuthorMediaCount(string Label, int Count);

// ---- 作者別の画面（MediaPick の統合の段階4。2026-11-11。2026-12-16 に作者の棚へ作り直し）----
// 画面は Collect/ArtistsPage（集めるの DB・ダウンロードを使う）。ここは手元のライブラリの側: 作者ごとの作品の索引・@tmp の未登録の作者。
// 1 人の作者の作品を並べる画面は ShellViewModel.AuthorPage.cs。集めるを引き継ぐ前（collect.db を持っていない）は、今までの作者のカードの画面を出す。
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
        OnPropertyChanged(nameof(ShowAuthorParts)); // 作者のページを見ているとき
        RaiseSidebarTree();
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

    /// <summary>作者の作品 1 件（作者の索引の中身）。IsShared は、FolderPath が作者のフォルダーではなく、作品の置いてある所のとき。</summary>
    private readonly record struct AuthorWork(WorkSummary Work, string Label, string FolderPath, bool IsShared = false);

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
        _authorIndex is not null && ReferenceEquals(_authorIndexSource, _allWorks) && ReferenceEquals(_authorIndexMedia, _media) && ReferenceEquals(_authorIndexRegistered, _registered);

    /// <summary>登録した作者（作者のフォルダーに入っていない作品をつなぐ）と、索引・作者のカードを作ったときのもの。</summary>
    private RegisteredAuthors _registered = RegisteredAuthors.None, _authorIndexRegistered = RegisteredAuthors.None, _authorItemsRegistered = RegisteredAuthors.None;

    /// <summary>登録した作者の名前・別名義・サークル名が変わっていれば、作者の索引を作り直す（画面のスレッドで呼ぶ）。</summary>
    internal void UseRegisteredAuthors(IReadOnlyList<CreatorSummary> creators)
    {
        UseHitomiCreators(creators);
        _registeredRead = true;
        var next = RegisteredAuthors.Of(creators);
        if (next.IsSameAs(_registered))
            return;
        var wasBuilt = _authorIndex is not null || IsBuildingAuthors;
        _registered = next;
        TagAuthorsSoon();
        if (wasBuilt && BuildAuthors())
            RaiseAuthorsRebuilt();
    }

    /// <summary>作者の記録が使えるようになったら、裏で読んでおく（作者別を開いたときに、索引を 2 回作らないように）。</summary>
    async partial void OnCreatorsChanged(CreatorDesk? value)
    {
        if (value?.Store is not { } store)
            return;
        var before = _registered;
        try
        {
            var creators = SynchronizationContext.Current is System.Windows.Threading.DispatcherSynchronizationContext ? await Task.Run(store.GetCreators) : store.GetCreators();
            if (ReferenceEquals(before, _registered)) // 読んでいるあいだに作者別が新しいものを入れていれば、それを使う
                UseRegisteredAuthors(creators);
        }
        catch (System.Data.Common.DbException ex)
        {
            CrashLog.Write($"登録した作者を読めなかった: {ex.Message}"); // 作者別を開いたときに読み直す
        }
    }

    private Dictionary<string, List<AuthorWork>> AuthorIndex()
    {
        if (HasCurrentAuthorIndex)
            return _authorIndex!;
        UiActivity.Mark("AuthorIndex"); // 2026-11-20 フリーズ対策の見張り（画面のスレッドで作者の索引を作る・裏で作っている索引を待つ。#2）
        // 今の作品の索引を裏で作っていれば、できるのを待つ（同じものを画面のスレッドでもう一度作らない。裏の処理は画面のスレッドを使わない）
        var snapshot = IsBuildingCurrentAuthors
            ? _authorsBuilding.Snapshot!.GetAwaiter().GetResult()
            : AuthorsSnapshotOf(_allWorks, _media, _roots, _registered);
        UseAuthorIndex(snapshot);
        return snapshot.Index;
    }

    /// <summary>作者のカードの中身（作者のキー・名前・作品数・メディアごとの件数・カードの絵の作品・容量・最後に届いた日）。</summary>
    private sealed record AuthorItemSpec(string Key, string Name, int Count, IReadOnlyList<AuthorMediaCount> Media, IReadOnlyList<WorkSummary> Covers,
        long Bytes, DateTime LastArrived)
    {
        /// <summary>カードの絵の数。</summary>
        private const int CoverCount = 3;

        public static AuthorItemSpec Of(string key, string name, IReadOnlyList<AuthorWork> works)
        {
            // 絵は新しいものから（作者のページの「新しい順」と同じ）。絵のない作品（ゲーム・表紙のない音声など）は、絵のある作品が 1 つもないときだけ、その種類の印を 1 つ
            static bool HasPicture(WorkSummary w) => w.ThumbnailMode is ThumbnailMode.Image or ThumbnailMode.ZipFirstImage
                || w.ThumbnailMode == ThumbnailMode.Shell && w.Kind is MediaKind.Video or MediaKind.Manga or MediaKind.Image;
            List<WorkSummary> pictured = [.. works.Select(w => w.Work).Where(HasPicture)];
            var newest = ByPostDate(pictured.Count > 0 ? pictured : works.Select(w => w.Work), w => (w, WorkRow.SortDateOf(w)), newestFirst: true);
            return new AuthorItemSpec(key, name, works.Count, CountMedia(works), [.. newest.Take(pictured.Count > 0 ? CoverCount : 1)], works.Sum(w => w.Work.SizeBytes), works.Max(w => ArrivedAt(w.Work)));
        }

        /// <summary>メディアごとの件数（多い順）。</summary>
        public static IReadOnlyList<AuthorMediaCount> CountMedia(IEnumerable<AuthorWork> works) =>
            [.. works.CountBy(w => w.Label).Select(m => new AuthorMediaCount(m.Key, m.Value)).OrderByDescending(m => m.Count).ThenBy(m => m.Label, ExplorerOrder.Instance)];

        /// <summary>届いた日（UTC）: ファイルの更新日時と、ライブラリに入った日時の早いほう（まとめて登録した前からのものは、ファイルの日時になる）。</summary>
        public static DateTime ArrivedAt(WorkSummary work) => work.ModifiedAt is { } modified && (modified < work.CreatedAt || work.CreatedAt == default) ? modified : work.CreatedAt;
    }

    /// <summary>作者の作品なら、作者のキー・名前と作品（メディアの名前つき）。作品に付けた作者が何人もいれば、その人数分。</summary>
    private static IReadOnlyList<(string Key, string Name, AuthorWork Work)> AuthorWorksOf(WorkSummary work, IReadOnlyList<MediaDefinition> media, IReadOnlyList<RootStatus> roots,
        RegisteredAuthors registered, Dictionary<(string RootId, string Path), string> labels)
    {
        if (AuthorsOf(work, registered) is { Count: > 0 } authors)
            return [.. authors.Select(a => (a.Key, a.Name, new AuthorWork(work, AuthorMediaLabelOf(work.RootId, a, media, roots, labels), a.Path, a.IsShared)))];
        if (TmpAuthorFolder(work.SourcePath) is not { } tmp)
            return [];
        // メディアの名前は @tmp のフォルダーで決める（どのメディアにも入らなければ @tmp の上のフォルダーの名前。例 65_fan）
        var place = new AuthorFolder(tmp.Path[..tmp.Path.LastIndexOf('\\')], tmp.Name);
        return [(TmpAuthorKey(tmp.Name), tmp.Name, new AuthorWork(work, AuthorMediaLabelOf(work.RootId, place, media, roots, labels), tmp.Path))];
    }

    /// <summary>
    /// 作品の作者。作者のタグがあれば、その人（ADR 0032）。なければ、作者のフォルダー（作者^名前など）→ 登録した作者と、作品に付けた作者（フォルダーは、その作品のある所）。
    /// 「@tmp\名前」の中で、タグもその名前だけなら、まだ整理していない作者として扱う（空を返す）。
    /// </summary>
    private static IReadOnlyList<AuthorFolder> AuthorsOf(WorkSummary work, RegisteredAuthors registered)
    {
        var folder = AuthorFolders.Find(work.SourcePath);
        var tmp = folder is null ? TmpAuthorFolder(work.SourcePath) : null;
        if (AuthorTags.In(work.Tags) is { Count: > 0 } tagged)
            return tmp is not null && tagged.All(t => AuthorFolders.Key(t) == tmp.Key) ? [] : registered.TaggedAuthorsOf(work, tagged, folder);
        return folder is not null ? [folder] : tmp is null ? registered.AuthorsOf(work) : [];
    }

    /// <summary>作品の一覧 1 つから作った作者の索引・作者のカードの中身・未登録の作者のカードの中身。</summary>
    private sealed record AuthorsSnapshot(IReadOnlyList<WorkSummary> Works, IReadOnlyList<MediaDefinition> Media, RegisteredAuthors Registered,
        Dictionary<string, List<AuthorWork>> Index, IReadOnlyList<AuthorItemSpec> Items, IReadOnlyList<AuthorItemSpec> TmpAuthors);

    /// <summary>
    /// 作品の一覧から作者の索引などを作る（2026-11-20 フリーズ対策 #2: 裏のスレッドで作れるよう、画面の状態は読まない）。
    /// 作者のフォルダー（作者^名前）か、作品に付けた作者。なければ、まだ登録していない作者（@tmp\名前。キーは TmpAuthorKey）。
    /// 2026-12-16: 同じ名前なら 1 人とみなし、@tmp に残っている作品も作者のフォルダーの作品と一緒にする（登録した直後や、あとから届いたものが分かれて見えないように）。
    /// </summary>
    private static AuthorsSnapshot AuthorsSnapshotOf(IReadOnlyList<WorkSummary> works, IReadOnlyList<MediaDefinition> media, IReadOnlyList<RootStatus> roots, RegisteredAuthors registered)
    {
        var labels = new Dictionary<(string RootId, string Path), string>();
        var index = new Dictionary<string, List<AuthorWork>>(StringComparer.Ordinal);
        var names = new Dictionary<string, string>(StringComparer.Ordinal); // 作者の名前（最初に見つけた表記）
        foreach (var work in works)
        {
            foreach (var (key, name, found) in AuthorWorksOf(work, media, roots, registered, labels))
            {
                if (!index.TryGetValue(key, out var list))
                {
                    index[key] = list = [];
                    names[key] = name;
                }
                list.Add(found);
            }
        }
        // 作品は作品の一覧の並び（CatalogStore.WorkOrder: フォルダーが先・名前はエクスプローラーと同じ順）のまま（作者のページの名前順・カードの絵がこの順）。
        // 一覧を頭から読んで足したので並べ直さない（2026-11-20。前はパスの自然順に並べ直していて、ギャラリーの名前順と違った）
        foreach (var tmpKey in index.Keys.Where(IsTmpAuthorKey).ToList())
        {
            if (!index.TryGetValue(FolderAuthorKey(tmpKey), out var same))
                continue;
            same.AddRange(index[tmpKey]);
            same.Sort((a, b) => MediaShelf.Data.CatalogStore.WorkOrder.Compare(a.Work, b.Work));
            index.Remove(tmpKey);
        }
        List<AuthorItemSpec> items = [.. index
            .Where(a => !IsTmpAuthorKey(a.Key)) // 未登録の作者（@tmp\名前）は作者別の「未登録」に別に出す
            .Select(a => AuthorItemSpec.Of(a.Key, names[a.Key], a.Value))
            .OrderBy(a => a.Name, ExplorerOrder.Instance)]; // 2026-11-20: 作者の名前はエクスプローラーと同じ名前の順
        List<AuthorItemSpec> tmpAuthors = [.. index.Where(a => IsTmpAuthorKey(a.Key)).Select(a => AuthorItemSpec.Of(a.Key, names[a.Key], a.Value))];
        return new AuthorsSnapshot(works, media, registered, index, items, tmpAuthors);
    }

    /// <summary>作った索引を使う。</summary>
    private void UseAuthorIndex(AuthorsSnapshot snapshot)
    {
        (_authorIndex, _authorIndexSource, _authorIndexMedia, _authorIndexRegistered) = (snapshot.Index, snapshot.Works, snapshot.Media, snapshot.Registered);
        _authorItemSpecs = snapshot.Items;
        (_tmpAuthors, _tmpAuthorsSource) = (snapshot.TmpAuthors, snapshot.Works);
    }

    /// <summary>まだ登録していない作者のカードの中身と、それを作ったときの作品の一覧。</summary>
    private IReadOnlyList<AuthorItemSpec> _tmpAuthors = [];

    private IReadOnlyList<WorkSummary>? _tmpAuthorsSource;

    /// <summary>
    /// まだ作者に登録していない作者: 登録フォルダーの中の「@tmp\名前\…」にある作品を、名前ごとにまとめる
    /// （集めるで、登録していない作者の作品を入れるところ。作品の多い順）。登録した作者の名前のものは出さない。キーは <see cref="TmpAuthorKey"/>。
    /// </summary>
    public IReadOnlyList<AuthorItem> TmpAuthors(IEnumerable<string> registeredNames)
    {
        var registered = registeredNames.Select(TmpAuthorKey).ToHashSet(StringComparer.Ordinal);
        return [.. TmpAuthorTotals()
            .Where(a => !registered.Contains(a.Key))
            .OrderByDescending(a => a.Count).ThenBy(a => a.Name, ExplorerOrder.Instance)
            .Select(AuthorItemOf)];
    }

    /// <summary>
    /// まだ登録していない作者の集計（作者の索引と同じ決め方: 作者^名前のフォルダーの中は、その作者の作品）。2026-11-20 フリーズ対策 #2:
    /// 作者の索引と一緒に（作者別を開いたときは裏で）作って使い回す。前は作者別を読み直すたびに、画面のスレッドで全作品を見ていた。
    /// </summary>
    private IReadOnlyList<AuthorItemSpec> TmpAuthorTotals()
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

    internal const string TmpAuthorPrefix = "@tmp:";

    /// <summary>まだ登録していない作者（@tmp\名前）の作品を、作者の索引で引くキー（作者^名前のキーとは分ける）。</summary>
    public static string TmpAuthorKey(string name) => TmpAuthorPrefix + AuthorFolders.Key(name);

    /// <summary>キーが、まだ登録していない作者（@tmp\名前）のものか。</summary>
    public static bool IsTmpAuthorKey(string key) => key.StartsWith(TmpAuthorPrefix, StringComparison.Ordinal);

    /// <summary>まだ登録していない作者のキーと同じ名前の、作者のフォルダーのキー（作者のフォルダーのキーならそのまま）。</summary>
    public static string FolderAuthorKey(string key) => IsTmpAuthorKey(key) ? key[TmpAuthorPrefix.Length..] : key;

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

    /// <summary>作者のフォルダーをフォルダー画面のタブで開く（label があれば、そのメディアのフォルダーだけ。多くても 5 つまで）。</summary>
    public void RevealAuthorFolders(string key, string name, string? label = null)
    {
        var paths = OnlineFolderPaths(WorksOfAuthor(FolderAuthorKey(key)).Where(w => label is null || w.Label == label)
            .Select(w => (w.Work.RootId, w.FolderPath)).Distinct().Take(5));
        ShowFolders(paths, name);
    }

    /// <summary>つながっているルートのフォルダーの絶対パス（フォルダーを開くときに使う。問い合わせない）。</summary>
    private List<string> OnlineFolderPaths(IEnumerable<(string RootId, string Path)> folders) =>
        [.. folders.Select(f => _roots.FirstOrDefault(r => r.Root.Id == f.RootId) is { State: RootState.Online, CurrentPath: { } rootPath }
            ? System.IO.Path.Combine(rootPath, f.Path) : null).OfType<string>()];

    /// <summary>左の一覧の画面を開く（アーティストの画面と集めるの画面を行き来する）。</summary>
    public void ShowNavPage(string label)
    {
        if (_nav.FirstOrDefault(n => n.Label == label && n.Host is null) is { } nav)
            GoToNav(nav);
    }

    /// <summary>作者のフォルダーだけを走査し直す。</summary>
    public Task RescanAuthorFoldersAsync(string key, string name) => RescanAuthorAsync(new AuthorItem(key, name, 0, []));
}
