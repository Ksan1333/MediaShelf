using System.Numerics;
using MediaShelf.App.Services;
using MediaShelf.Core.Catalog;
using MediaShelf.Data;

namespace MediaShelf.App.ViewModels;

// ---- 一覧の一部だけを入れ替える（2026-11-17）----
// ユーザー指摘「MediaShelfが重いので見直してほしい。特にホーム。てか集める機能を集約したのがまずかったのか？」:
// 集めるの保存・走査・名前の変更・フォルダーの名前の変更・タグの変更などのたびに、ライブラリ全体（27 万件）を DB から読み直していた。
// 1 回に 2〜3 秒・約 650 MB を使い、作品の行もすべて作り直すので、ガベージコレクションで画面が最長 1.5 秒ほど止まっていた。
// 変わった作品だけを DB から読んで入れ替える。並びは全体を読み直したときと同じ（タイトルの自然順）で、変わっていない作品の行（選択・サムネイル）はそのまま残る。
// タグとルートごとの作品の数は裏で数える。今の画面の一覧に出ない作品だけが変わったときは、一覧を作り直さない。
// 起動のキャッシュをまだ DB で確かめていないとき、読んでいる間にほかの読み直しがあったとき、ルートの場所・つながりが変わったときは、今までどおり全体を読み直す。
public sealed partial class ShellViewModel
{
    /// <summary>読み直す範囲。</summary>
    private sealed record WorksChange
    {
        /// <summary>読み直すフォルダー（ルートの ID と、ルートからの相対パス。"" はルート全体）。</summary>
        public IReadOnlyList<(string RootId, IReadOnlyCollection<string> Folders)> Folders { get; init; } = [];

        /// <summary>読み直す作品の ID（なくなった作品は一覧から除き、まだ一覧にない作品は入れる）。</summary>
        public IReadOnlyCollection<string> Ids { get; init; } = [];

        /// <summary>今の一覧のうち、読み直す作品（裏のスレッドで選ぶ）。</summary>
        public Func<WorkSummary, bool>? Select { get; init; }

        /// <summary>ルートも読み直す（走査のあと。最後に走査した日時）。ルートの場所・つながり・名前が変わっていたら、全体を読み直す。</summary>
        public bool Roots { get; init; }

        /// <summary>フォルダーの設定も読み直す（フォルダーの名前の変更・設定の変更のあと）。</summary>
        public bool Policies { get; init; }

        /// <summary>作品が変わらなくても、タグの一覧を出し直す（タグの名前の変更・統合・削除・別名）。</summary>
        public bool Tags { get; init; }
    }

    /// <summary>
    /// 入れ替えた結果。Works が null なら作品は変わっていない。Touched は入れ替えた作品の前の内容と今の内容
    /// （行を作り直し、今の画面に出るかを見るのに使う）。Reload なら全体を読み直す。
    /// </summary>
    private sealed record WorksMerged(bool Reload, List<WorkSummary>? Works, List<WorkSummary> Touched, WorkTagIndex? Index,
        IReadOnlyList<TagInfo>? Tags, Dictionary<string, int>? RootCounts, IReadOnlyList<RootStatus>? Roots, FolderPolicyResolver? Policies,
        List<WorkChange> Changes)
    {
        public static readonly WorksMerged ReloadAll = new(true, null, [], null, null, null, null, null, []);
    }

    /// <summary>入れ替えたあと、起動のキャッシュを書くまで待つ時間（その間に次の入れ替えがあれば、それとまとめて書く。書くのに約 0.7 秒・150 MB かかる）。</summary>
    private static readonly TimeSpan MergedCacheDelay = TimeSpan.FromSeconds(30);

    /// <summary>走査したフォルダー（"" はルート全体）の作品を入れ替える。roots なら、ルート（最後に走査した日時など）も読み直す。</summary>
    private Task MergeScannedAsync(IReadOnlyList<(RootStatus Root, IReadOnlyCollection<string> Folders)> scopes, bool roots = false) =>
        MergeAsync(new WorksChange { Folders = [.. scopes.Select(s => (s.Root.Root.Id, s.Folders))], Roots = roots });

    /// <summary>変えた作品だけを読み直して入れ替える（名前の変更・別のルートへの移動など）。</summary>
    private Task MergeWorksAsync(IReadOnlyCollection<string> ids) => MergeAsync(new WorksChange { Ids = ids });

    private async Task MergeAsync(WorksChange change)
    {
        UiActivity.Mark("MergeAsync"); // 2026-11-20 フリーズ対策の見張り（保存・名前の変更などのあとの入れ替え。#2）
        if (IsShowingCachedWorks || _allWorks.Count == 0)
        {
            await ReloadAsync();
            return;
        }
        var before = _allWorks;
        var shownRoots = _roots;
        var version = Interlocked.Increment(ref _worksVersion); // 読んでいる途中の読み直しには、DB が変わったと知らせる（読み直してもらう）
        var merged = await Task.Run(() => Merge(before, shownRoots, change));
        UiActivity.Mark("MergeAsync.Apply"); // 裏で作った結果を画面に出す（ここからは画面のスレッド）
        if (merged.Reload || version != Volatile.Read(ref _worksVersion) || !ReferenceEquals(before, _allWorks) || !ReferenceEquals(shownRoots, _roots))
        {
            await ReloadAsync();
            return;
        }
        if (merged is { Works: null, Roots: null, Policies: null, Tags: null })
            return; // 何も変わっていない
        Interlocked.Increment(ref _worksVersion);
        if (merged.Roots is { } roots)
        {
            _roots = roots;
            RestartRootWatchers(); // 2026-11-22
        }
        if (merged.Policies is { } policies)
        {
            _policies = policies;
            RefreshFolderListRows();
            BuildDestinations();
        }
        if (merged.Roots is not null || merged.Policies is not null)
            ResetDiskTreeIfFoldersChanged(); // 2026-11-22: 新着の整理にした・やめたフォルダー
        if (merged.Works is { } works)
        {
            SetAllWorks(works, merged.Changes); // 2026-11-20 フリーズ対策 #2: タブの件数は、入れ替えた作品の分だけ足し引きする
            RefreshRootRows(merged.RootCounts);
        }
        if (merged.Index is { } index && ReferenceEquals(index.Works, _allWorks))
            Volatile.Write(ref _tagIndex, index);
        if (merged.Tags is { } tags)
        {
            TagItems = MakeTagItems(tags);
            RefreshTagFilters();
            RefreshMediaFilters();
        }
        // 2026-11-20 フリーズ対策 #2: 今の画面の一覧は、入れ替えた作品だけを差し込む・外す（全部を作り直さない）。
        // フォルダーの設定が変わったフォルダー画面・タグの一覧が変わったタグ別は、行を直してから全部を作り直す
        var rebuild = (merged.Policies is not null && IsFolderMode) || (change.Tags && IsTagsPage);
        if (merged.Works is not null || rebuild)
            ApplyWorkChanges(merged.Changes, rebuild);
        if (merged.Works is { } written)
            UpdateWorksCacheLater(written, MergedCacheDelay); // 次の起動のキャッシュにも入れる（続けて変えている間はまとめる）
        PublishLibrary(merged.Works is null ? [] : [.. merged.Touched.Select(w => w.Id)]); // 2026-11-18: タブを分けた窓にも知らせる
    }

    /// <summary>
    /// 入れ替えた作品（前の内容・今の内容）のどれかが、今の画面の一覧に出る（出ていた）か。出ないなら一覧は前と同じ。
    /// ホームは段（お気に入り・続きから・最近使った）に出る作品か。作者別・タグ別・フォルダー画面は全体から作るので、いつも作り直す。
    /// </summary>
    private bool ShowsAnyOf(IReadOnlyList<WorkSummary> touched)
    {
        if (IsHomePage)
        {
            if (_allWorks.Count == 0)
                return true;
            var used = _activity.Select(a => a.WorkId).ToHashSet(StringComparer.Ordinal);
            return touched.Any(w => w.IsFavorite || used.Contains(w.Id));
        }
        if (IsAuthorsPage || IsTagsPage || IsFolderMode)
            return true;
        return SelectedNav?.Filter is not { } filter || touched.Any(filter);
    }

    /// <summary>
    /// 一覧（before）のうち、範囲の作品を DB の今の作品に入れ替えた一覧を作る（裏のスレッドで呼ぶ）。
    /// 中身が同じ作品は前の作品のまま。変わった作品・増えた作品は並びの位置に入れ、範囲からなくなった作品は除く。
    /// </summary>
    private WorksMerged Merge(IReadOnlyList<WorkSummary> before, IReadOnlyList<RootStatus> shownRoots, WorksChange change)
    {
        IReadOnlyList<RootStatus>? roots = null;
        if (change.Roots)
        {
            roots = _library.GetRoots();
            if (!SameRootPlaces(shownRoots, roots))
                return WorksMerged.ReloadAll; // 行（ルートの名前・つながり）とフォルダー画面のツリーも作り直す
        }
        var policies = change.Policies ? _library.GetFolderPolicies() : null;

        var ids = new HashSet<string>(change.Ids, StringComparer.Ordinal);
        if (change.Select is { } select)
        {
            foreach (var work in before)
            {
                if (select(work))
                    ids.Add(work.Id);
            }
        }
        var folders = change.Folders;
        bool InScope(WorkSummary work) => ids.Contains(work.Id)
            || folders.Any(s => s.RootId == work.RootId && s.Folders.Any(f => CatalogStore.IsUnder(work.SourcePath, f)));

        var fresh = new Dictionary<string, WorkSummary>(StringComparer.Ordinal);
        if (folders.Any(s => s.Folders.Any(f => f.Length == 0)))
        {
            // ルート全体を走査したとき: 全体を読み直すときと同じ読み方で読み、範囲の作品だけを使う（20 万件を ID の一覧で引くより速い）
            foreach (var work in _library.ListWorks(includeMissing: false))
            {
                if (InScope(work))
                    fresh[work.Id] = work;
            }
        }
        else
        {
            foreach (var (rootId, list) in folders)
            {
                foreach (var work in _library.ListWorksIn(rootId, list))
                    fresh[work.Id] = work;
            }
            if (ids.Where(id => !fresh.ContainsKey(id)).ToList() is { Count: > 0 } rest)
            {
                foreach (var work in _library.ListWorks(rest, includeMissing: false))
                    fresh[work.Id] = work;
            }
        }

        var next = new List<WorkSummary>(before.Count + fresh.Count);
        var touched = new List<WorkSummary>();
        var insert = new List<WorkSummary>();
        var changes = new List<WorkChange>();
        foreach (var work in before)
        {
            if (fresh.Remove(work.Id, out var now))
            {
                if (SameContent(work, now))
                {
                    next.Add(work); // 同じ（行・サムネイルもそのまま）
                    continue;
                }
                touched.Add(work);
                insert.Add(now); // 名前が変わっていれば並びの位置も変わるので、あとで入れ直す
                changes.Add(new WorkChange(work, now));
            }
            else if (InScope(work))
            {
                touched.Add(work); // 範囲から消えた（見つからない・ごみ箱へ移した・範囲の外へ移った）
                changes.Add(new WorkChange(work, null));
            }
            else
                next.Add(work);
        }
        insert.AddRange(fresh.Values); // 増えた作品
        changes.AddRange(fresh.Values.Select(w => new WorkChange(null, w)));

        List<WorkSummary>? works = null;
        WorkTagIndex? index = null;
        Dictionary<string, int>? counts = null;
        if (touched.Count > 0 || insert.Count > 0)
        {
            touched.AddRange(insert);
            works = InsertInOrder(next, insert);
            index = WorkTagIndex.Build(works);
            counts = CountByRoot(works);
        }
        IReadOnlyList<TagInfo>? tags = null;
        if (works is not null || change.Tags)
        {
            // タグの件数は、出す作品から数える（全体を読み直したときと同じ。画面のスレッドで数えない）
            index ??= Volatile.Read(ref _tagIndex) is { } shown && ReferenceEquals(shown.Works, before) ? shown : WorkTagIndex.Build(before);
            tags = LibraryService.WithCounts(_library.GetTagInfosWithoutCounts(),
                index.Counts.ToDictionary(c => TagNames.Key(c.Name), c => c.Count, StringComparer.Ordinal));
        }
        return new WorksMerged(false, works, touched, index, tags, counts, roots, policies, changes);
    }

    /// <summary>
    /// 作品の中身が同じか（タグ・名前の事実は並びまで同じ）。同じなら前の作品（行・サムネイル）をそのまま使う。
    /// レコードの比べ方を使うので、作品に項目が増えても比べ漏れない（タグと名前の事実の一覧だけは、中身で比べる）。
    /// </summary>
    public static bool SameContent(WorkSummary a, WorkSummary b) =>
        ReferenceEquals(a, b)
        || (a.Tags.SequenceEqual(b.Tags, StringComparer.Ordinal) && a.Facts.SequenceEqual(b.Facts) && a with { Tags = b.Tags, Facts = b.Facts } == b);

    /// <summary>ルートの並び・場所・つながり・名前が同じか（最後に走査した日時は比べない）。違えば、作品の行も作り直すので全体を読み直す。</summary>
    private static bool SameRootPlaces(IReadOnlyList<RootStatus> shown, IReadOnlyList<RootStatus> now) =>
        shown.Count == now.Count && shown.Zip(now).All(p => p.First.Root.Id == p.Second.Root.Id && p.First.State == p.Second.State
            && p.First.CurrentPath == p.Second.CurrentPath && p.First.Root.DisplayName == p.Second.Root.DisplayName);

    /// <summary>
    /// 並び（CatalogStore.WorkOrder）を保ったまま入れる。少しならその位置に入れ、多ければ並べてから合わせる（入れるたびにずらさない）。
    /// 合わせるときは、入れるものが少なければ入れる位置を二分探索で決め（前の位置から先だけを探す）、多ければ頭から順に比べる
    /// （2026-11-20 から名前を Windows の比べ方で比べるので、1 回の比べが前より重い。15 万件を頭から比べると 0.1 秒かかる）。
    /// </summary>
    public static List<WorkSummary> InsertInOrder(List<WorkSummary> sorted, List<WorkSummary> insert)
    {
        if (insert.Count <= 64)
        {
            foreach (var work in insert)
            {
                var at = sorted.BinarySearch(work, CatalogStore.WorkOrder);
                sorted.Insert(at < 0 ? ~at : at, work);
            }
            return sorted;
        }
        WorkOrdering.Sort(insert);
        var merged = new List<WorkSummary>(sorted.Count + insert.Count);
        int i = 0, j = 0;
        if ((long)insert.Count * (64 - BitOperations.LeadingZeroCount((ulong)sorted.Count + 1)) < sorted.Count)
        {
            foreach (var work in insert)
            {
                var at = sorted.BinarySearch(i, sorted.Count - i, work, CatalogStore.WorkOrder);
                var end = at < 0 ? ~at : at;
                while (i < end)
                    merged.Add(sorted[i++]);
                merged.Add(work);
            }
            while (i < sorted.Count)
                merged.Add(sorted[i++]);
            return merged;
        }
        while (i < sorted.Count && j < insert.Count)
            merged.Add(CatalogStore.WorkOrder.Compare(sorted[i], insert[j]) <= 0 ? sorted[i++] : insert[j++]);
        while (i < sorted.Count)
            merged.Add(sorted[i++]);
        while (j < insert.Count)
            merged.Add(insert[j++]);
        return merged;
    }
}
