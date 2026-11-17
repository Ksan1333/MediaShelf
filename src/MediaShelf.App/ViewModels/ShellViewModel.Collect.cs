using System.IO;
using MediaShelf.App.Services;
using MediaShelf.Core.Catalog;
using MediaShelf.Data;

namespace MediaShelf.App.ViewModels;

// ---- 集める（MediaPick の統合の段階3。2026-11-11）----
// 保存が終わった作品を、再走査を待たずにライブラリへ入れる。保存したファイル（かフォルダー）の入っているフォルダーだけを走査する
// （メディアの再走査と同じく、登録フォルダーのほかの場所は読まない）。保存が続くときは少し待ってまとめて読む。
public sealed partial class ShellViewModel
{
    /// <summary>左の一覧の「集める」の見出し。</summary>
    public const string CollectSection = "集める";

    /// <summary>集めるの画面（サイト・ダウンロード）を開いている。</summary>
    public bool IsCollectPage => SelectedNav?.IsCollect == true;

    /// <summary>集めるの画面のどれを開いているか（「サイト」「ダウンロード」。ほかの画面なら null）。</summary>
    public string? CollectPageName => IsCollectPage ? SelectedNav!.Label : null;

    /// <summary>まだライブラリに入れていない、保存したファイル・フォルダー。</summary>
    private readonly HashSet<string> _savedPending = new(StringComparer.OrdinalIgnoreCase);

    private Task? _savedIntake;

    /// <summary>保存が続くとき、まとめて読むまで待つ時間。</summary>
    public TimeSpan SavedIntakeDelay { get; set; } = TimeSpan.FromSeconds(3);

    /// <summary>
    /// 保存したファイル・フォルダーをライブラリへ入れる（集めるのダウンロードが終わったときに呼ぶ）。
    /// 登録フォルダーの外に保存したものは入れない（入れる先がない）。
    /// </summary>
    public Task TakeInSavedAsync(IEnumerable<string> paths)
    {
        lock (_savedPending)
        {
            foreach (var path in paths)
            {
                if (!string.IsNullOrWhiteSpace(path))
                    _savedPending.Add(path);
            }
            if (_savedPending.Count == 0)
                return Task.CompletedTask;
            return _savedIntake ??= RunSavedIntakeAsync();
        }
    }

    /// <summary>今まとめて読んでいるもの（テスト用）。</summary>
    public Task WhenSavedTakenIn() => _savedIntake ?? Task.CompletedTask;

    private async Task RunSavedIntakeAsync()
    {
        while (true)
        {
            await Task.Delay(SavedIntakeDelay);
            // 走査中なら、終わってから読む（同じルートを 2 つ同時に書かない）
            while (IsScanning)
                await Task.Delay(SavedIntakeDelay);
            List<string> paths;
            lock (_savedPending)
            {
                paths = [.. _savedPending];
                _savedPending.Clear();
                if (paths.Count == 0)
                {
                    _savedIntake = null;
                    return;
                }
            }
            var roots = await Task.Run(_library.GetRoots);
            var scopes = SavedFolderScopes(roots, paths);
            if (scopes.Count == 0)
                continue;
            await Task.Run(() =>
            {
                foreach (var (root, folders) in scopes)
                    _library.ScanFolders(root, folders);
            });
            await MergeScannedAsync(scopes);
        }
    }

    /// <summary>
    /// 走査したフォルダーの作品だけを DB から読んで、一覧に入れ替える（2026-11-17 ユーザー指摘「MediaShelfが重いので見直してほしい。特にホーム。てか集める機能を集約したのがまずかったのか？」）。
    /// 前は保存が終わるたびにライブラリ全体（27 万件）を読み直していて、1 回に 2〜4 秒・約 650 MB を使い、ガベージコレクションで画面が最長 1.5 秒止まっていた。
    /// 続けて保存している間（10 分に 100 件を超える日もある）は、それがほとんど休みなく繰り返されていた。
    /// 変わった作品だけを入れ替え、並びは全体を読み直したときと同じ（タイトルの自然順）にする。変わっていない作品の行（選択・サムネイル）はそのまま残る。
    /// タグとルートごとの作品の数は裏で数える。今の画面の一覧に出ない作品だけが変わったときは、一覧を作り直さない
    /// （画像の一覧を見ているときに漫画を保存した、など。ホームは段の作品が変わったときだけ作り直し、上の数は数え直す）。
    /// 起動のキャッシュ（書くのに約 0.7 秒・150 MB かかる）は、保存が続く間は書き直さず、落ち着いてからまとめて書く。
    /// 起動のキャッシュをまだ DB で確かめていないときや、読んでいる間にほかの読み直しがあったときは、今までどおり全体を読み直す。
    /// </summary>
    private async Task MergeScannedAsync(IReadOnlyList<(RootStatus Root, IReadOnlyCollection<string> Folders)> scopes)
    {
        if (IsShowingCachedWorks || _allWorks.Count == 0)
        {
            await ReloadAsync();
            return;
        }
        var before = _allWorks;
        var version = Interlocked.Increment(ref _worksVersion); // 読んでいる途中の読み直しには、DB が変わったと知らせる（読み直してもらう）
        var merged = await Task.Run(() => MergeScanned(before, scopes));
        if (version != Volatile.Read(ref _worksVersion) || !ReferenceEquals(before, _allWorks))
        {
            await ReloadAsync();
            return;
        }
        if (merged is null)
            return; // 変わった作品はない
        Interlocked.Increment(ref _worksVersion);
        _allWorks = merged.Works;
        Volatile.Write(ref _tagIndex, merged.Index);
        foreach (var work in merged.Touched)
            _rowCache.Remove(work.Id);
        RaisePageTabs(); // タブの件数
        RefreshRootRows(merged.RootCounts);
        TagItems = MakeTagItems(merged.Tags);
        RefreshTagFilters();
        RefreshMediaFilters();
        if (ShowsAnyOf(merged.Touched))
            ApplyFilter();
        else if (IsHomePage)
            StartHomeStats(); // 段はそのまま。上の数（作品・新着の整理など）だけ数え直す
        UpdateWorksCacheLater(merged.Works, SavedCacheDelay); // 次の起動のキャッシュにも入れる（保存が続く間はまとめる）
    }

    /// <summary>保存のあと、起動のキャッシュを書くまで待つ時間（その間に次の保存があれば、それとまとめて書く）。</summary>
    private static readonly TimeSpan SavedCacheDelay = TimeSpan.FromSeconds(30);

    /// <summary>
    /// 入れ替えた作品（前の内容・今の内容）のどれかが、今の画面の一覧に出る（出ていた）か。出ないなら一覧は前と同じ。
    /// ホームは段（お気に入り・続きから・最近使った）に出る作品か。作者別・タグ別・フォルダー画面は全体から作るので、いつも作り直す。
    /// </summary>
    private bool ShowsAnyOf(IReadOnlyList<WorkSummary> touched)
    {
        if (IsHomePage)
            return _allWorks.Count == 0 || touched.Any(w => w.IsFavorite || _activity.Any(a => a.WorkId == w.Id));
        if (IsAuthorsPage || IsTagsPage || IsFolderMode)
            return true;
        return SelectedNav?.Filter is not { } filter || touched.Any(filter);
    }

    /// <summary>走査したフォルダーの作品を入れ替えた一覧と、裏で数えたもの（タグの件数・ルートごとの作品の数）。</summary>
    private sealed record ScannedMerge(List<WorkSummary> Works, List<WorkSummary> Touched, WorkTagIndex Index,
        IReadOnlyList<TagInfo> Tags, Dictionary<string, int> RootCounts);

    /// <summary>
    /// 一覧（before）のうち、走査したフォルダーの作品を DB の今の作品に入れ替えた一覧を作る（裏のスレッドで呼ぶ）。
    /// 中身が同じ作品は前の作品のまま。変わった作品・増えた作品は並びの位置に入れ、なくなった作品は除く。変わった作品がなければ null。
    /// Touched は入れ替えた作品の前の内容と今の内容（行を作り直し、今の画面に出るかを見るのに使う）。
    /// </summary>
    private ScannedMerge? MergeScanned(IReadOnlyList<WorkSummary> before, IReadOnlyList<(RootStatus Root, IReadOnlyCollection<string> Folders)> scopes)
    {
        var fresh = new Dictionary<string, WorkSummary>(StringComparer.Ordinal);
        foreach (var (root, folders) in scopes)
        {
            foreach (var work in _library.ListWorksIn(root.Root.Id, folders))
                fresh[work.Id] = work;
        }
        bool InScope(WorkSummary work) =>
            scopes.Any(s => s.Root.Root.Id == work.RootId && s.Folders.Any(f => CatalogStore.IsUnder(work.SourcePath, f)));

        var next = new List<WorkSummary>(before.Count + fresh.Count);
        var touched = new List<WorkSummary>();
        var insert = new List<WorkSummary>();
        foreach (var work in before)
        {
            if (fresh.Remove(work.Id, out var now))
            {
                if (WorksCache.Serialize([work]).AsSpan().SequenceEqual(WorksCache.Serialize([now])))
                {
                    next.Add(work); // 同じ（行・サムネイルもそのまま）
                    continue;
                }
                touched.Add(work);
                insert.Add(now); // 名前が変わっていれば並びの位置も変わるので、あとで入れ直す
            }
            else if (InScope(work))
                touched.Add(work); // 走査したフォルダーから消えた（見つからない・範囲の外）
            else
                next.Add(work);
        }
        insert.AddRange(fresh.Values); // 増えた作品
        if (touched.Count == 0 && insert.Count == 0)
            return null;
        touched.AddRange(insert);
        foreach (var work in insert)
        {
            var at = next.BinarySearch(work, CatalogStore.WorkOrder);
            next.Insert(at < 0 ? ~at : at, work);
        }
        var index = WorkTagIndex.Build(next);
        // タグの件数は、出す作品から数える（全体を読み直したときと同じ。CountTags を画面のスレッドでしない）
        var tags = LibraryService.WithCounts(_library.GetTagInfosWithoutCounts(),
            index.Counts.ToDictionary(c => TagNames.Key(c.Name), c => c.Count, StringComparer.Ordinal));
        return new ScannedMerge(next, touched, index, tags, CountByRoot(next));
    }

    /// <summary>
    /// 保存したもの（ファイルかフォルダー）を、どのルートのどのフォルダーを読めばよいかにまとめる。
    /// ファイルはその入っているフォルダー、フォルダーはその親（作品のフォルダーが 1 作品として読まれるように）。登録フォルダーの外は除く。
    /// </summary>
    public static List<(RootStatus Root, IReadOnlyCollection<string> Folders)> SavedFolderScopes(IEnumerable<RootStatus> roots, IEnumerable<string> paths)
    {
        var online = roots.Where(r => r.State == RootState.Online && r.CurrentPath is not null)
            .Select(r => (Root: r, Path: Path.GetFullPath(r.CurrentPath!).TrimEnd('\\', '/')))
            .OrderByDescending(r => r.Path.Length) // 入れ子のルートは深いほうを先に
            .ToList();
        var result = new Dictionary<string, (RootStatus Root, HashSet<string> Folders)>(StringComparer.Ordinal);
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
            var folder = Path.GetDirectoryName(full);
            if (folder is null)
                continue;
            foreach (var (root, rootPath) in online)
            {
                if (!string.Equals(folder, rootPath, StringComparison.OrdinalIgnoreCase)
                    && !folder.StartsWith(rootPath + "\\", StringComparison.OrdinalIgnoreCase))
                    continue;
                var relative = folder.Length == rootPath.Length ? "" : folder[(rootPath.Length + 1)..];
                if (!result.TryGetValue(root.Root.Id, out var entry))
                    result[root.Root.Id] = entry = (root, new HashSet<string>(StringComparer.OrdinalIgnoreCase));
                entry.Folders.Add(relative);
                break;
            }
        }
        return [.. result.Values.Select(e => (e.Root, (IReadOnlyCollection<string>)[.. e.Folders]))];
    }
}
