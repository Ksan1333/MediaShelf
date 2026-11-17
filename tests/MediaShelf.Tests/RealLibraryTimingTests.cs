using System.Diagnostics;
using System.IO;
using MediaShelf.App.Services;
using MediaShelf.App.ViewModels;
using MediaShelf.Core.Platform;
using Xunit.Abstractions;

namespace MediaShelf.Tests;

/// <summary>環境変数 MEDIASHELF_REAL_DATA（library.db と settings.json の写しがあるフォルダー）があるときだけ動く。</summary>
public sealed class RealDataFactAttribute : FactAttribute
{
    public RealDataFactAttribute()
    {
        if (RealLibraryTimingTests.DataDirectory is null)
            Skip = "MEDIASHELF_REAL_DATA を設定したときだけ動く（自分のライブラリの写しで時間を測る）";
    }
}

/// <summary>
/// v1.14.1（2026-11-11 ユーザー指摘「ライブラリを開いたときとかも重い」）: 自分のライブラリの写しで、起動時の読み込みと画面の切り替えの時間を測る。
/// 写しのフォルダーの中身は変えてよい（テストのたびに写し直す前提）。結果は出力にだけ書く（目安で失敗にしない）。
/// </summary>
public sealed class RealLibraryTimingTests(ITestOutputHelper output)
{
    public static string? DataDirectory =>
        Environment.GetEnvironmentVariable("MEDIASHELF_REAL_DATA") is { Length: > 0 } dir && Directory.Exists(dir) ? dir : null;

    private T Measure<T>(string label, Func<T> action)
    {
        var watch = Stopwatch.StartNew();
        var result = action();
        output.WriteLine($"{label}: {watch.ElapsedMilliseconds:N0} ms");
        return result;
    }

    private void Measure(string label, Action action) => Measure(label, () => { action(); return 0; });

    private async Task MeasureAsync(string label, Func<Task> action)
    {
        var watch = Stopwatch.StartNew();
        await action();
        output.WriteLine($"{label}: {watch.ElapsedMilliseconds:N0} ms");
    }

    [RealDataFact]
    public void OpenLibrary_Timings() => UiThread.Run(async () =>
    {
        var dir = DataDirectory!;
        var library = Measure("DB を開く（移行の確認）", () => AppComposition.CreateLibrary(dir));
        Measure("GetRoots", library.GetRoots);
        var store = new MediaShelf.Data.CatalogStore(new MediaShelf.Data.CatalogDatabase(Path.Combine(dir, "library.db")));
        var raw = Measure("  store.ListWorks（並べ替え込み）", () => store.ListWorks());
        var shuffled = raw.OrderBy(_ => Random.Shared.Next()).ToList();
        Measure("  タイトルの自然順の並べ替えだけ", () => shuffled.Sort((a, b) => MediaShelf.Core.Model.NaturalStringComparer.Instance.Compare(a.Title, b.Title)));
        var policies = library.GetFolderPolicies();
        Measure("  フォルダーの扱いを付ける", () => raw.Select(w => w with { Policy = policies.Resolve(w.RootId, w.SourcePath) }).ToList());
        var shown = Measure("  store.ListWorks（見つからない作品を除く）", () => store.ListWorks(includeMissing: false));
        output.WriteLine($"    {shown.Count:N0} 件");
        Measure("  タグの索引を作る", () => WorkTagIndex.Build(shown));
        var someIds = shown.Take(3).Select(w => w.Id).ToList();
        Measure("  3 作品だけ読み直す（お気に入り・タグを変えたあと）", () => store.ListWorks(someIds));
        Measure("  自動のタグを決める", () => shown.Count(w => MediaShelf.App.Services.AutoTags.For(w).Count > 0));
        var works = Measure("ListWorks", () => library.ListWorks());
        output.WriteLine($"  作品 {works.Count:N0} 件・メモリ {GC.GetTotalMemory(true) / 1048576:N0} MB");
        Measure("GetFolderPolicies", library.GetFolderPolicies);
        Measure("GetTagInfos", library.GetTagInfos);
        Measure("GetFolderFormats", library.GetFolderFormats);

        var shell = Measure("ShellViewModel を作る", () => new ShellViewModel(library, new NullOpener(), new NullDialogs(),
            settings: new ViewSettingsStore(Path.Combine(dir, "settings.json")), dataDirectory: dir));
        await MeasureAsync("RefreshTitlesOnceAsync", shell.RefreshTitlesOnceAsync);
        await MeasureAsync("ReloadAsync（読む＋一覧を作る）", shell.ReloadAsync);
        Measure("Reload（同期。DB の読み込みも同じスレッドで）", shell.Reload);
        output.WriteLine($"  メモリ {GC.GetTotalMemory(true) / 1048576:N0} MB");

        var view = new MediaShelf.App.Views.ShellView { DataContext = shell };
        void Layout()
        {
            view.Measure(new System.Windows.Size(1280, 800));
            view.Arrange(new System.Windows.Rect(0, 0, 1280, 800));
            view.UpdateLayout();
        }
        Measure("最初の並べ（ホーム）", Layout);
        foreach (var nav in shell.NavItems.Where(n => n.IsMedia).Select(n => n.Label).Distinct().ToList())
        {
            Measure($"左の一覧「{nav}」（中の処理）", () => shell.SelectedNav = shell.NavItems.First(n => n.Label == nav));
            Measure($"左の一覧「{nav}」（並べ）", Layout);
            output.WriteLine($"    件数 {shell.Works.Count:N0}・項目 {shell.Items.Count:N0}");
        }
        Measure("ホームへ戻る", () => shell.SelectedNav = shell.NavItems.First(n => n.IsHome));
        Measure("ホーム（並べ）", Layout);
        await MeasureAsync("ResumePendingRescansAsync", shell.ResumePendingRescansAsync);
        await MeasureAsync("ApplyAutoTagsAsync", shell.ApplyAutoTagsAsync);
    });

    /// <summary>
    /// 操作のあいだに画面のスレッドが止まった時間を測る（1 ms ごとの合図が、いちばん長く届かなかった間と、遅れの合計）。
    /// 合図の間隔は Windows のタイマーの細かさ（約 16 ms）より短くならないので、16 ms までは止まっていないとみなす。
    /// settle: 終わったあとも続けて見る時間（裏で続く処理（起動のキャッシュの書き直しなど）の確保とガベージコレクションも数える）。Ms は操作そのものの時間。
    /// </summary>
    private async Task<(long Ms, double MaxStallMs, double StallSumMs, long AllocatedMb, int Gen2)> WatchUi(Func<Task> action, TimeSpan settle = default)
    {
        var watch = Stopwatch.StartNew();
        double last = 0, max = 0, sum = 0;
        var timer = new System.Windows.Threading.DispatcherTimer(System.Windows.Threading.DispatcherPriority.Input) { Interval = TimeSpan.FromMilliseconds(1) };
        timer.Tick += (_, _) =>
        {
            var now = watch.Elapsed.TotalMilliseconds;
            var gap = now - last;
            last = now;
            max = Math.Max(max, gap);
            if (gap > 16)
                sum += gap - 16;
        };
        var allocated = GC.GetTotalAllocatedBytes();
        var gen2 = GC.CollectionCount(2);
        timer.Start();
        await action();
        // 終わったあとに画面のスレッドへ回された処理（一覧の作り直しなど）も数える
        await System.Windows.Threading.Dispatcher.Yield(System.Windows.Threading.DispatcherPriority.ApplicationIdle);
        var ms = watch.ElapsedMilliseconds;
        if (settle > TimeSpan.Zero)
            await Task.Delay(settle);
        timer.Stop();
        var tail = watch.Elapsed.TotalMilliseconds - last;
        max = Math.Max(max, tail);
        return (ms, max, sum, (GC.GetTotalAllocatedBytes() - allocated) / 1048576, GC.CollectionCount(2) - gen2);
    }

    private async Task ReportUi(string label, Func<Task> action, TimeSpan settle = default)
    {
        var (ms, max, sum, mb, gen2) = await WatchUi(action, settle);
        var after = settle > TimeSpan.Zero ? $"（終わってから {settle.TotalSeconds:0} 秒の裏の処理も含む）" : "";
        output.WriteLine($"{label}: 全体 {ms:N0} ms・画面が止まった最長 {max:N0} ms・止まった合計 {sum:N0} ms・確保 {mb:N0} MB・gen2 GC {gen2} 回{after}");
    }

    /// <summary>
    /// 2026-11-17 ユーザー指摘「MediaShelf が重い。特にホーム。集める機能を集約したのがまずかったのか？」:
    /// ホームを開いたまま、集めるの保存のあとと同じ読み直し（ReloadAsync）をしたときに、画面のスレッドがどれだけ止まるかを測る。
    /// </summary>
    [RealDataFact]
    public void HomeReload_UiStall() => UiThread.Run(async () =>
    {
        var dir = DataDirectory!;
        var library = AppComposition.CreateLibrary(dir);
        var shell = new ShellViewModel(library, new NullOpener(), new NullDialogs(),
            settings: new ViewSettingsStore(Path.Combine(dir, "settings.json")), dataDirectory: dir);
        shell.ShowHome();
        var view = new MediaShelf.App.Views.ShellView { DataContext = shell };
        async Task Layout()
        {
            view.Measure(new System.Windows.Size(1280, 800));
            view.Arrange(new System.Windows.Rect(0, 0, 1280, 800));
            view.UpdateLayout();
            await shell.WhenHomeLoaded();
        }
        await ReportUi("起動: キャッシュから出す（ホーム）", async () => { await shell.ShowCachedLibraryAsync(); await Layout(); });
        await ReportUi("起動: DB から読み直す（ホーム）", async () => { await shell.ReloadAsync(); await Layout(); });
        for (var i = 1; i <= 3; i++)
            await ReportUi($"保存のあとの読み直し {i} 回目（ホーム）", async () => { await shell.ReloadAsync(); await Layout(); });
        Measure("ホームの記録（ListActivity）", () => library.ListActivity());
        shell.SelectedNav = shell.NavItems.First(n => n.Label == "画像");
        await Layout();
        await ReportUi("保存のあとの読み直し（画像の一覧）", async () => { await shell.ReloadAsync(); await Layout(); });
        await ReportUi("ホームへ戻る（読み直したあと）", async () => { shell.SelectedNav = shell.NavItems.First(n => n.IsHome); await Layout(); });
        shell.SelectedNav = shell.NavItems.First(n => n.Label == "画像");
        await Layout();
        await ReportUi("ホームへ戻る（読み直しなし）", async () => { shell.SelectedNav = shell.NavItems.First(n => n.IsHome); await Layout(); });
    });

    /// <summary>
    /// 2026-11-17: 集めるの保存のあと、保存したフォルダーの作品だけを一覧に入れ替える（全体を読み直さない）ときの、画面のスレッドの止まり方を測る。
    /// ディスクは読まない。走査の代わりに、写しの DB でいちばん新しい作品を「見つからない」にして読み込み、戻してから入れ替える（保存で 1 件増えたのと同じ）。
    /// </summary>
    [RealDataFact]
    public void SavedIntakeMerge_UiStall() => UiThread.Run(async () =>
    {
        var dir = DataDirectory!;
        var library = AppComposition.CreateLibrary(dir);
        var work = library.ListWorks(includeMissing: false).MaxBy(w => w.UpdatedAt)!;
        var database = new MediaShelf.Data.CatalogDatabase(Path.Combine(dir, "library.db"));
        void SetPresent(bool present)
        {
            using var connection = database.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "UPDATE works SET availability = $availability WHERE id = $id;";
            command.Parameters.AddWithValue("$availability", present ? "online" : "missing");
            command.Parameters.AddWithValue("$id", work.Id);
            command.ExecuteNonQuery();
        }
        SetPresent(false); // まだ保存していない
        try
        {
            var shell = new ShellViewModel(library, new NullOpener(), new NullDialogs(),
                settings: new ViewSettingsStore(Path.Combine(dir, "settings.json")), dataDirectory: dir);
            shell.ShowHome();
            var view = new MediaShelf.App.Views.ShellView { DataContext = shell };
            async Task Layout()
            {
                view.Measure(new System.Windows.Size(1280, 800));
                view.Arrange(new System.Windows.Rect(0, 0, 1280, 800));
                view.UpdateLayout();
                await shell.WhenHomeLoaded();
            }
            await shell.ReloadAsync();
            await Layout();

            var root = library.GetRoots().Single(r => r.Root.Id == work.RootId);
            List<(RootStatus Root, IReadOnlyCollection<string> Folders)> scopes = [(root, [Path.GetDirectoryName(work.SourcePath) ?? ""])];
            var images = shell.NavItems.First(n => n.Label == "画像");
            output.WriteLine($"増やす作品: {work.Kind}・画像の一覧に{(images.Filter?.Invoke(work) == true ? "出る" : "出ない")}・入れ替えるフォルダーの作品 {library.ListWorksIn(root.Root.Id, scopes[0].Folders).Count:N0} 件");
            var merge = typeof(ShellViewModel).GetMethod("MergeScannedAsync", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
            Task Merge() => (Task)merge.Invoke(shell, [scopes, false])!;
            async Task Added()
            {
                SetPresent(true);
                await Merge();
                await Layout();
            }
            async Task Removed() // 次に測るために、増やした作品を消しておく（測らない）
            {
                SetPresent(false);
                await Merge();
                await Layout();
            }
            var settle = TimeSpan.FromSeconds(8);
            await ReportUi("前のやり方: 全体を読み直す（ホーム）", async () => { await shell.ReloadAsync(); await Layout(); }, settle);
            await ReportUi("保存のあとの入れ替え: 変わった作品なし（ホーム）", async () => { await Merge(); await Layout(); }, settle);
            for (var i = 1; i <= 3; i++)
            {
                await ReportUi($"保存のあとの入れ替え: 1 件増えた {i} 回目（ホーム）", Added, settle);
                await Removed();
            }
            shell.SelectedNav = images;
            await Layout();
            await ReportUi("前のやり方: 全体を読み直す（画像の一覧）", async () => { await shell.ReloadAsync(); await Layout(); }, settle);
            await ReportUi("保存のあとの入れ替え: 1 件増えた（画像の一覧）", Added, settle);
            Assert.Contains(shell.Works, r => r.Work.Id == work.Id || images.Filter?.Invoke(work) != true);
        }
        finally
        {
            SetPresent(true); // 写しを元に戻す
        }
    });

    /// <summary>
    /// 2026-11-17 ユーザー指摘「MediaShelfが重いので見直してほしい。特にホーム。」: 名前の変更・フォルダーの設定・再走査・タグの変更のあとも、
    /// 全体を読み直さずに変わった作品だけを入れ替えるようにした。前のやり方（全体を読み直す）と、画面のスレッドの止まり方を比べる。
    /// ディスクの作品は読まない・変えない（名前の変更は、写しの DB のタイトルだけを変えて戻す）。
    /// </summary>
    [RealDataFact]
    public void PartialRefresh_UiStall() => UiThread.Run(async () =>
    {
        var dir = DataDirectory!;
        var library = AppComposition.CreateLibrary(dir);
        var all = library.ListWorks(includeMissing: false);
        var roots = library.GetRoots();
        var work = all.MaxBy(w => w.UpdatedAt)!;
        var database = new MediaShelf.Data.CatalogDatabase(Path.Combine(dir, "library.db"));
        void SetTitle(string title)
        {
            using var connection = database.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "UPDATE works SET title = $title WHERE id = $id;";
            command.Parameters.AddWithValue("$title", title);
            command.Parameters.AddWithValue("$id", work.Id);
            command.ExecuteNonQuery();
        }
        var shell = new ShellViewModel(library, new NullOpener(), new NullDialogs(),
            settings: new ViewSettingsStore(Path.Combine(dir, "settings.json")), dataDirectory: dir);
        shell.ShowHome();
        var view = new MediaShelf.App.Views.ShellView { DataContext = shell };
        async Task Layout()
        {
            view.Measure(new System.Windows.Size(1280, 800));
            view.Arrange(new System.Windows.Rect(0, 0, 1280, 800));
            view.UpdateLayout();
            await shell.WhenHomeLoaded();
        }
        await shell.ReloadAsync();
        await Layout();

        const System.Reflection.BindingFlags NonPublic = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
        Task Call(string name, params object[] args) => (Task)typeof(ShellViewModel).GetMethod(name, NonPublic)!.Invoke(shell, args)!;
        Task MergeWork() => Call("MergeWorksAsync", (IReadOnlyCollection<string>)[work.Id]);
        Task MergeFolder(string rootId, string folder) // フォルダーの設定を変えたあとと同じ
        {
            var type = typeof(ShellViewModel).GetNestedType("WorksChange", System.Reflection.BindingFlags.NonPublic)!;
            var change = Activator.CreateInstance(type)!;
            type.GetProperty("Folders")!.SetValue(change, new List<(string, IReadOnlyCollection<string>)> { (rootId, [folder]) });
            type.GetProperty("Policies")!.SetValue(change, true);
            return Call("MergeAsync", change);
        }
        Task MergeRoots(IEnumerable<RootStatus> scanned) => // 再走査のあとと同じ（変わった作品なし）
            Call("MergeScannedAsync", (IReadOnlyList<(RootStatus, IReadOnlyCollection<string>)>)[.. scanned.Select(r => (r, (IReadOnlyCollection<string>)[""]))], true);
        async Task Renamed() // 名前の変更のあとと同じ（並ぶ場所も変わる）
        {
            SetTitle("あ" + work.Title);
            await MergeWork();
            await Layout();
        }
        async Task Restored()
        {
            SetTitle(work.Title);
            await MergeWork();
            await Layout();
        }

        // 作品の場所（SourcePath）はルートからの相対パス
        int CountIn(string rootId, string relative) => all.Count(w => w.RootId == rootId && MediaShelf.Data.CatalogStore.IsUnder(w.SourcePath, relative));
        var top = all.Where(w => w.SourcePath.Contains(Path.DirectorySeparatorChar)).GroupBy(w => (w.RootId, Folder: w.SourcePath.Split(Path.DirectorySeparatorChar)[0])).MaxBy(g => g.Count())!.Key;
        var near = (work.RootId, Folder: Path.GetDirectoryName(work.SourcePath) ?? "");
        var biggest = roots.MaxBy(r => all.Count(w => w.RootId == r.Root.Id))!;
        var tag = library.GetTagInfos().MaxBy(t => t.Count)!;
        output.WriteLine($"作品 {all.Count:N0} 件・ルート {roots.Count} 個（いちばん大きいルート {all.Count(w => w.RootId == biggest.Root.Id):N0} 件）・作品のいちばん多い最上段のフォルダー {CountIn(top.RootId, top.Folder):N0} 件・いちばん新しい作品のフォルダー {CountIn(near.RootId, near.Folder):N0} 件・いちばん多いタグ {tag.Count:N0} 件");

        var settle = TimeSpan.FromSeconds(8);
        try
        {
            await ReportUi("前のやり方: 全体を読み直す（ホーム）", async () => { await shell.ReloadAsync(); await Layout(); }, settle);
            await ReportUi("名前の変更のあと: その作品だけ入れ替える（ホーム）", Renamed, settle);
            await Restored();
            await ReportUi($"フォルダーの設定のあと: 作品のフォルダー（{CountIn(near.RootId, near.Folder):N0} 件）を入れ替える（ホーム）", async () => { await MergeFolder(near.RootId, near.Folder); await Layout(); }, settle);
            await ReportUi($"フォルダーの設定のあと: 最上段のフォルダー（{CountIn(top.RootId, top.Folder):N0} 件）を入れ替える（ホーム）", async () => { await MergeFolder(top.RootId, top.Folder); await Layout(); }, settle);
            await ReportUi("タグの名前の変更のあと: そのタグの作品を入れ替える（ホーム）", async () => { await Call("MergeTaggedAsync", tag); await Layout(); }, settle);
            await ReportUi("再走査のあと: いちばん大きいルートを入れ替える（ホーム）", async () => { await MergeRoots([biggest]); await Layout(); }, settle);
            await ReportUi("再走査のあと: 全部のルートを入れ替える（ホーム）", async () => { await MergeRoots(roots); await Layout(); }, settle);
            shell.SelectedNav = shell.NavItems.First(n => n.Label == "画像");
            await Layout();
            await ReportUi("前のやり方: 全体を読み直す（画像の一覧）", async () => { await shell.ReloadAsync(); await Layout(); }, settle);
            await ReportUi("名前の変更のあと: その作品だけ入れ替える（画像の一覧）", Renamed, settle);
            await Restored();
        }
        finally
        {
            SetTitle(work.Title); // 写しを元に戻す
        }

        // 走査の前に、登録してある作品の ID を集める（「登録した作品に AI のタグを付ける」を入れたとき）
        Measure("走査の前の作品の ID（前: 全作品をタグごと読む）", () => library.ListWorks().Select(w => w.Id).ToHashSet().Count);
        Measure("走査の前の作品の ID（今: ID だけ読む）", () => library.ListWorkIds().Count);
        // フォルダーの名前の変更の前の確かめ（「残す」の作品がないか）
        foreach (var (rootId, relative) in new[] { near, top })
        {
            var count = CountIn(rootId, relative);
            Measure($"フォルダー（{count:N0} 件）の名前の変更の確かめ（前: 全作品を読む）", () => library.ListWorks().Count(w => w.RootId == rootId && MediaShelf.Data.CatalogStore.IsUnder(w.SourcePath, relative)));
            Measure($"フォルダー（{count:N0} 件）の名前の変更の確かめ（今: そのフォルダーの作品の場所だけ読む）", () => library.CheckFolderRename(rootId, relative, roots).Error ?? "変えられる");
        }
    });

    /// <summary>作品一覧の読み込み（ListWorks）の問い合わせごとの時間。</summary>
    [RealDataFact]
    public void ListWorks_QueryTimings()
    {
        var database = new MediaShelf.Data.CatalogDatabase(Path.Combine(DataDirectory!, "library.db"));
        using var connection = database.Open();
        int Read(string sql, bool strings = true)
        {
            using var command = connection.CreateCommand();
            command.CommandText = sql;
            using var reader = command.ExecuteReader();
            var n = 0;
            while (reader.Read())
            {
                for (var i = 0; i < reader.FieldCount; i++)
                    _ = reader.IsDBNull(i) ? null : strings ? reader.GetValue(i) : null;
                n++;
            }
            return n;
        }
        Measure("works の列だけ", () => Read("SELECT w.id, w.root_id, w.source_path, w.unit, w.kind, w.title, w.age_rating, w.needs_review, w.detect_reason, w.availability, w.size_bytes, w.updated_at, w.thumb_path, w.thumb_mode, w.created_at, w.modified_at, w.favorite, w.reviewed_at, w.main_ext FROM works w JOIN library_roots r ON r.id = w.root_id WHERE r.enabled = 1;"));
        Measure("field_locks", () => Read("SELECT EXISTS (SELECT 1 FROM field_locks l WHERE l.work_id = w.id AND l.field = 'age_rating') FROM works w;"));
        Measure("name_history", () => Read("SELECT (SELECT h.old_name FROM name_history h WHERE h.work_id = w.id ORDER BY h.id DESC LIMIT 1) FROM works w;"));
        Measure("play_time", () => Read("SELECT (SELECT p.total_ms FROM play_time p WHERE p.work_id = w.id) FROM works w;"));
        Measure("ai_tags の有無", () => Read("SELECT EXISTS (SELECT 1 FROM ai_tags a JOIN tags t ON t.name_key = a.tag_key JOIN work_tags wt ON wt.tag_id = t.id AND wt.work_id = a.work_id WHERE a.work_id = w.id AND a.added = 1) FROM works w;"));
        Measure("タグ（名前順）", () => Read("SELECT wt.work_id, t.name FROM work_tags wt JOIN tags t ON t.id = wt.tag_id ORDER BY t.name;"));
        Measure("タグ（並べない）", () => Read("SELECT wt.work_id, t.name FROM work_tags wt JOIN tags t ON t.id = wt.tag_id;"));
        Measure("facts", () => Read("SELECT work_id, field, value, pattern FROM work_facts ORDER BY rowid;"));
        var store = new MediaShelf.Data.CatalogStore(database);
        Measure("store.ListWorks 全体", () => store.ListWorks().Count);
    }

    private sealed class NullOpener : IFileOpener
    {
        public OpenResult Open(string fullPath) => OpenResult.Opened;

        public OpenResult Reveal(string fullPath) => OpenResult.Opened;
    }

    private sealed class NullDialogs : IDialogService
    {
        public string? PickFolder(string title) => null;

        public string? PromptRename(string heading, string currentName, string? extension, Func<string, RenamePreview> preview) => null;

        public bool Confirm(string heading, string message, IReadOnlyList<string> details, string confirmText) => false;
    }
}
