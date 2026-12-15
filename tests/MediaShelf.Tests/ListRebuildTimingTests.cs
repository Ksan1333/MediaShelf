using System.Diagnostics;
using System.IO;
using System.Windows.Threading;
using MediaShelf.App.Services;
using MediaShelf.App.ViewModels;
using MediaShelf.Core.Catalog;
using MediaShelf.Core.Model;
using MediaShelf.Core.Platform;
using MediaShelf.Data;
using MediaShelf.Scanning;
using Xunit.Abstractions;

namespace MediaShelf.Tests;

/// <summary>環境変数 MEDIASHELF_LIST_TIMING（作品数。例 150000）があるときだけ動く。</summary>
public sealed class ListTimingFactAttribute : FactAttribute
{
    public ListTimingFactAttribute()
    {
        if (ListRebuildTimingTests.WorkCount <= 0)
            Skip = "MEDIASHELF_LIST_TIMING を設定したときだけ動く（例: MEDIASHELF_LIST_TIMING=150000）";
    }
}

/// <summary>
/// 一覧の作り直しで画面のスレッドが止まる時間（2026-11-20 フリーズ対策 #2）。架空の作品を DB に直接入れて（ファイルは新着の整理の分だけ作る）、
/// 使っている人と同じ表示（メディアは「親フォルダーごと・フォルダーにまとめる」、画像は「フォルダーごと」）で、画面を移る・並べ替える・保存する・
/// 新着の整理で移すときに、画面のスレッドがいちばん長く止まった時間を測る。結果は出力に書く（MEDIASHELF_LIST_TIMING_REPORT があればそのファイルにも）。
/// </summary>
[Collection(ViewCollection.Name)]
public sealed class ListRebuildTimingTests(ITestOutputHelper output) : IDisposable
{
    public static int WorkCount =>
        int.TryParse(Environment.GetEnvironmentVariable("MEDIASHELF_LIST_TIMING"), out var n) ? n : 0;

    /// <summary>新着の整理に置く作品の数（ファイルも作る）。</summary>
    private const int InboxCount = 300;

    private readonly TempDirectory _temp = new();
    private readonly List<string> _report = [];

    public void Dispose()
    {
        var reportPath = Environment.GetEnvironmentVariable("MEDIASHELF_LIST_TIMING_REPORT");
        if (reportPath is { Length: > 0 })
            File.WriteAllLines(reportPath, _report);
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools(); // collect.db を閉じてから消す
        _temp.Dispose();
    }

    private void Note(string text)
    {
        _report.Add(text);
        output.WriteLine(text);
    }

    [ListTimingFact]
    public void LargeLibrary_ListRebuildsDoNotStopTheScreenLong() => UiThread.Run(async () =>
    {
        var root = _temp.Combine("E", "lib");
        var at = new DateTime(2024, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        foreach (var folder in new[] { "05_inbox", "10_video", "30_manga", "40_voice", "60_picture" })
            Directory.CreateDirectory(Path.Combine(root, folder));
        for (var i = 0; i < InboxCount; i++)
        {
            var file = Path.Combine(root, InboxPath(i));
            File.WriteAllBytes(file, [0x4D]);
            File.SetLastWriteTimeUtc(file, at.AddMinutes(i));
        }
        var volumes = new FakeVolumeCatalog();
        volumes.Set("vol-x", _temp.Combine("E"));
        var database = new CatalogDatabase(_temp.Combine("data", "library.db"));
        database.Migrate();
        var store = new CatalogStore(database);
        var library = new LibraryService(store, volumes, new DirectoryWalker(new ZipInspector()), new FakeRecycleBin(),
            new MediaShelf.Organizing.OperationJournal(_temp.Combine("data", "journal", "operations.jsonl")));
        var rootId = library.AddRoot(root).Root!.Id;
        var watch = Stopwatch.StartNew();
        store.ApplyScan(rootId, Candidates(WorkCount, at), [], DateTime.UtcNow);
        Note($"作品 {WorkCount:N0} 件を DB に入れた（{watch.ElapsedMilliseconds:N0} ms、{Environment.ProcessorCount} スレッド、{DateTime.Now:yyyy-MM-dd HH:mm}）");
        library.SetFolderSetting(new FolderSetting(rootId, "05_inbox", FolderHandling.Inbox, null));
        library.AddMediaDefinition("仕分け先", "tv", MediaKind.Video, ["mp4"], [new MediaFolder(rootId, "10_video")], null);

        // 集めるを引き継いだ状態（作者別はアーティストの画面）。登録した作者は、手元の作者のフォルダーの 300 人と同じ名前
        var collect = new MediaShelf.Collecting.Store(Path.Combine(_temp.Combine("data"), MediaShelf.Collecting.CollectImport.FileName));
        MediaShelf.Collecting.CollectImport.MarkOwned(collect);
        for (var i = 0; i < 300; i++)
            collect.SaveCreator(null, new MediaShelf.Collecting.CreatorDraft($"架空の作家{i:D3}", null, null, i % 7 == 0, [], []));
        var shell = new ShellViewModel(library, new NullOpener(), new NullDialogs(), dataDirectory: _temp.Combine("data"));
        watch.Restart();
        shell.Reload();
        Note($"読み込み（参考）: {watch.ElapsedMilliseconds:N0} ms（一覧 {shell.Works.Count:N0} 件）");
        Note("左の一覧: " + string.Join("・", shell.NavItems.Select(n => n.Label)));

        // 本物の画面をつなぐ（画面には出さず、レイアウトだけ行う）。バインディングがプロパティを読み直す分も測るため。
        // Application があると、進み具合（ThrottledProgress）が本物と同じく画面のスレッドに渡される（ないと報告したスレッドで渡し、画面に触れて落ちる）
        if (System.Windows.Application.Current is null)
            _ = new System.Windows.Application { ShutdownMode = System.Windows.ShutdownMode.OnExplicitShutdown };
        var view = new MediaShelf.App.Views.ShellView { DataContext = shell };
        var size = new System.Windows.Size(1600, 1000);
        void Layout()
        {
            view.Measure(size);
            view.Arrange(new System.Windows.Rect(size));
            view.UpdateLayout();
        }
        watch.Restart();
        Layout();
        Note($"画面のレイアウト（参考）: {watch.ElapsedMilliseconds:N0} ms");

        // MEDIASHELF_LIST_TIMING_GETTERS=1 なら、知らせたプロパティを読むのにかかった時間も書く（どこで止まるかを探す用。この分だけ遅くなる）
        var getters = new Dictionary<string, double>(StringComparer.Ordinal);
        if (Environment.GetEnvironmentVariable("MEDIASHELF_LIST_TIMING_GETTERS") == "1")
        {
            shell.PropertyChanged += (_, e) =>
            {
                if (e.PropertyName is not { } name || typeof(ShellViewModel).GetProperty(name) is not { } property)
                    return;
                var start = Stopwatch.GetTimestamp();
                property.GetValue(shell);
                getters[name] = getters.GetValueOrDefault(name) + Stopwatch.GetElapsedTime(start).TotalMilliseconds;
            };
        }

        using var meter = new UiBlockMeter(Dispatcher.CurrentDispatcher);
        async Task Step(string label, Func<Task> action)
        {
            GC.Collect();
            await Task.Delay(50);
            getters.Clear();
            meter.TakeMax();
            var paused = GC.GetTotalPauseDuration();
            var gen2 = GC.CollectionCount(2);
            var total = Stopwatch.StartNew();
            await action();
            var layout = Stopwatch.StartNew();
            await Dispatcher.CurrentDispatcher.InvokeAsync(Layout, DispatcherPriority.Render); // 画面のスレッドの別の処理としてレイアウトする（本物と同じ）
            layout.Stop();
            await Task.Delay(150); // あとから画面のスレッドに来る処理も含める
            var max = meter.TakeMax();
            Note($"{label}: 画面の止まり 最長 {max.TotalMilliseconds:N0} ms（全体 {total.ElapsedMilliseconds - 150:N0} ms、うちレイアウト {layout.ElapsedMilliseconds:N0} ms。"
                + $"GC で止めた時間 {(GC.GetTotalPauseDuration() - paused).TotalMilliseconds:N0} ms・第 2 世代 {GC.CollectionCount(2) - gen2} 回）");
            if (getters.Count > 0)
                Note("    読むのに時間がかかったプロパティ: " + string.Join("、", getters.OrderByDescending(g => g.Value).Take(4).Select(g => $"{g.Key} {g.Value:N0} ms")));
        }
        Task Sync(Action action) { action(); return Task.CompletedTask; }

        var video = shell.NavItems.First(n => n.Label == "動画");
        await Step("動画を開く", () => Sync(() => shell.SelectedNav = video));
        await Step("動画: 親フォルダーごと・フォルダーにまとめる", () => Sync(() =>
        {
            shell.GroupBy = GroupBy.TopFolder;
            shell.GroupDisplay = GroupDisplay.Folders;
        }));
        Note($"  動画の一覧: 作品 {shell.Works.Count:N0}・カード {shell.Items.Count:N0}");
        if (Environment.GetEnvironmentVariable("MEDIASHELF_LIST_TIMING_PHASES") == "1")
            MeasurePhases(shell);
        await Step("動画: 容量順にする", () => Sync(() => shell.SetSortByCommand.Execute(SortBy.Size)));
        await Step("動画: 名前順に戻す", () => Sync(() => shell.SetSortByCommand.Execute(SortBy.Name)));
        await Step("動画: 検索「架空の動画 0001」", () => Sync(() => shell.SearchText = "架空の動画 0001"));
        await Step("動画: 検索を消す", () => Sync(() => shell.SearchText = ""));
        var first = shell.Works[0];
        await Step("動画: お気に入りにする（保存して一覧に出す）", () => shell.ToggleFavoriteCommand.ExecuteAsync(first));
        await Step("動画: お気に入りを外す", () => shell.ToggleFavoriteCommand.ExecuteAsync(shell.Works.First(w => w.Work.Id == first.Work.Id)));

        var image = shell.NavItems.First(n => n.Label == "画像");
        await Step("画像を開く", () => Sync(() => shell.SelectedNav = image));
        await Step("画像: フォルダーごと・フォルダーにまとめる", () => Sync(() =>
        {
            shell.GroupBy = GroupBy.Folder;
            shell.GroupDisplay = GroupDisplay.Folders;
        }));
        Note($"  画像の一覧: 作品 {shell.Works.Count:N0}・カード {shell.Items.Count:N0}");

        var all = shell.NavItems.First(n => n.Label == "メディア別");
        await Step("メディア別を開く", () => Sync(() => shell.SelectedNav = all));
        // 15 万件の画面で保存する（仕様書 11.7 #2 の完了の条件: 画面の止まりが 50 ms 未満）
        var hubWork = shell.Works[0];
        WorkRow Hub() => shell.Works.First(w => w.Work.Id == hubWork.Work.Id);
        await Step("メディア別（メディアのカード）: お気に入りにする", () => shell.ToggleFavoriteCommand.ExecuteAsync(hubWork));
        await Step("メディア別: カードをやめて全部を並べる", () => Sync(() => shell.MediaHubShowsCards = false));
        Note($"  メディア別の一覧: 作品 {shell.Works.Count:N0}・項目 {shell.Items.Count:N0}");
        await Step("メディア別（全部）: お気に入りを外す", () => shell.ToggleFavoriteCommand.ExecuteAsync(Hub()));
        await Step("メディア別（全部）: お気に入りにする", () => shell.ToggleFavoriteCommand.ExecuteAsync(Hub()));
        await Step("メディア別（全部）: 容量順にする", () => Sync(() => shell.SetSortByCommand.Execute(SortBy.Size)));
        await Step("メディア別（全部・容量順）: お気に入りを外す", () => shell.ToggleFavoriteCommand.ExecuteAsync(Hub()));
        shell.SetSortByCommand.Execute(SortBy.Name);
        shell.MediaHubShowsCards = true;

        var inbox = shell.NavItems.First(n => n.IsInbox);
        await Step("新着の整理を開く", () => Sync(() => shell.SelectedNav = inbox));
        Note($"  新着の整理: 作品 {shell.Works.Count:N0}・カード {shell.Items.Count:N0}");
        var destination = shell.Destinations.Single(d => d.Header.StartsWith("仕分け先", StringComparison.Ordinal));
        for (var i = 0; i < 3; i++)
        {
            // ファイルを作ってある新着の作品を移す（@tmp の作品は DB にだけあって移せず、移せないと全部を読み直すため）
            shell.SelectedItem = shell.Works.First(w => w.Work.SourcePath.StartsWith("05_inbox", StringComparison.Ordinal));
            await Step($"新着の整理: 1 件を入れる先へ移す（{i + 1} 回目）", () => shell.MoveToCommand.ExecuteAsync(destination));
        }

        // 作者別（仕様書 11.7 #2: 作者の索引・未登録の作者は裏で作り、集めるの作者は裏で読む）。画面には出していないので、
        // 本物が画面に出たとき（IsVisibleChanged）・作り直したとき（AuthorsRebuilt）に行う裏の読み直しを、ここで呼んで待つ
        var authorsNav = shell.NavItems.Single(n => n.IsAuthors);
        MediaShelf.App.Collect.ArtistsPage? artists = null; // 作者別を開くと作られる
        Task ArtistsReload() => (Task)typeof(MediaShelf.App.Collect.ArtistsPage)
            .GetMethod("ReloadInBackgroundAsync", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.Invoke(artists, null)!;
        await Step("作者別を開く（索引を裏で作り、集めるの作者を裏で読んで一覧を作る）", async () =>
        {
            shell.SelectedNav = authorsNav;
            artists = (MediaShelf.App.Collect.ArtistsPage)((System.Windows.Controls.ContentControl)view.FindName("ArtistsHost")).Content;
            await ArtistsReload();
        });
        Note($"  作者別: 作者 {artists!.Rows.Count:N0} 人（手元の作者のフォルダー {shell.AuthorItems.Count:N0}・未登録 {shell.TmpAuthors([]).Count:N0}）");
        var authorKey = shell.AuthorItems[0].Key;
        var authorWork = shell.AuthorMediaWorks(authorKey, shell.AuthorMedia(authorKey)[0].Label)[0];
        await Step("作者別: 作者の作品をお気に入りにする（保存して索引を作り直す）", async () =>
        {
            await shell.ToggleFavoriteCommand.ExecuteAsync(authorWork);
            await ArtistsReload();
        });
        await Step("作者別: 一覧を読み直す（作品は前と同じ）", ArtistsReload);
    });

    /// <summary>一覧を作る処理の部品ごとの時間（どこが重いかを探す用。非公開の部品をリフレクションで呼ぶ。各 3 回の平均）。</summary>
    private void MeasurePhases(ShellViewModel shell)
    {
        const System.Reflection.BindingFlags flags = System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance;
        var type = typeof(ShellViewModel);
        object? Field(string name) => type.GetField(name, flags)!.GetValue(shell);
        object? Call(string name, params object?[] args) => type.GetMethod(name, flags, args.Select(a => a!.GetType()).ToArray())
            is { } method ? method.Invoke(shell, args) : type.GetMethod(name, flags)!.Invoke(shell, args);
        void Time(string label, Action action)
        {
            action();
            var watch = Stopwatch.StartNew();
            for (var i = 0; i < 3; i++)
                action();
            Note($"    部品 {label}: {watch.Elapsed.TotalMilliseconds / 3:N1} ms");
        }
        var all = (IReadOnlyList<WorkSummary>)Field("_allWorks")!;
        var filter = shell.SelectedNav!.Filter!;
        var filtered = (List<WorkRow>)Field("_filtered")!;
        Time("ApplyFilter（全体）", () => Call("ApplyFilter"));
        Time($"左の一覧の絞り込み（{all.Count:N0} 件を見る）", () => _ = all.Count(filter));
        Time("行を引く（RowFor）", () => { foreach (var work in all) if (filter(work)) Call("RowFor", work); });
        Time($"並べ替え（{filtered.Count:N0} 件）", () => Call("Sort", (IEnumerable<WorkRow>)filtered));
        Time("グループ分け（ApplyGrouping）", () => Call("ApplyGrouping"));
        Time("グループの知らせ（RaiseGroupState）", () => Call("RaiseGroupState"));
        Time("タブの件数（RaisePageTabs → PageTabs を読む）", () => { Call("RaisePageTabs"); _ = shell.PageTabs; _ = shell.SidebarNav; });
    }

    private static string InboxPath(int i) => $@"05_inbox\架空の新着 {i:D4}.mp4";

    /// <summary>
    /// 架空の作品（動画 40%・まんが 20%・音声 15%・画像 25%。新着の整理に InboxCount 件）。名前はすべて架空。
    /// </summary>
    private static List<WorkCandidate> Candidates(int count, DateTime at)
    {
        var list = new List<WorkCandidate>(count);
        WorkCandidate Make(string path, WorkUnit unit, MediaKind kind, AssetRole role, string asset, int i) =>
            new(path, unit, kind, Path.GetFileNameWithoutExtension(path), "架空", false,
                [new CandidateAsset(asset, 1_000 + i % 9_000 * 1_000L, at.AddMinutes(i), role, 0)]);
        for (var i = 0; i < InboxCount; i++)
            list.Add(Make(InboxPath(i), WorkUnit.File, MediaKind.Video, AssetRole.Video, InboxPath(i), i));
        for (var i = 0; list.Count < count; i++)
        {
            switch (i % 20)
            {
                case < 8:
                {
                    var path = $@"10_video\架空の分類{i % 40:D2}\架空の作者{i % 600:D3}\架空の動画 {i:D6}.mp4";
                    list.Add(Make(path, WorkUnit.File, MediaKind.Video, AssetRole.Video, path, i));
                    break;
                }
                case < 12:
                {
                    var path = $@"30_manga\作者^架空の作家{i % 800:D3}\架空のまんが {i:D6}.zip"; // 作者別の作者（作者^名前のフォルダー）
                    list.Add(Make(path, WorkUnit.File, MediaKind.Manga, AssetRole.BookArchive, path, i));
                    break;
                }
                case < 15:
                {
                    var path = $@"40_voice\RJ{i:D8} 架空の音声作品";
                    list.Add(Make(path, WorkUnit.Folder, MediaKind.Audio, AssetRole.AudioTrack, path + @"\01 架空のトラック.mp3", i));
                    break;
                }
                default:
                {
                    var path = i % 10 == 5
                        ? $@"60_picture\@tmp\架空の投稿者{i % 50:D2}\IMG_{i:D6}.jpg" // 作者別の未登録の作者（@tmp\名前）
                        : $@"60_picture\{2015 + i % 10}\{i % 12 + 1:D2}\IMG_{i:D6}.jpg";
                    list.Add(Make(path, WorkUnit.File, MediaKind.Image, AssetRole.Image, path, i));
                    break;
                }
            }
        }
        return list;
    }

    /// <summary>
    /// 画面のスレッドがいちばん長く止まった時間を測る（別のスレッドから 2 ミリ秒ごとに画面のスレッドへ空の処理を送り、届くまでの時間を見る。
    /// 見張り（UiStallMonitor）と同じ考え方）。
    /// </summary>
    private sealed class UiBlockMeter : IDisposable
    {
        private readonly Dispatcher _dispatcher;
        private readonly Thread _thread;
        private volatile bool _stop;
        private long _maxTicks;

        public UiBlockMeter(Dispatcher dispatcher)
        {
            _dispatcher = dispatcher;
            _thread = new Thread(Run) { IsBackground = true, Name = "UiBlockMeter" };
            _thread.Start();
        }

        public TimeSpan TakeMax() => new(Interlocked.Exchange(ref _maxTicks, 0));

        private void Run()
        {
            while (!_stop)
            {
                var start = Stopwatch.GetTimestamp();
                var ping = _dispatcher.InvokeAsync(static () => { }, DispatcherPriority.Send);
                while (ping.Status is DispatcherOperationStatus.Pending or DispatcherOperationStatus.Executing && !_stop)
                    ping.Wait(TimeSpan.FromMilliseconds(50));
                if (_stop)
                    return;
                var took = Stopwatch.GetElapsedTime(start).Ticks;
                long seen;
                while (took > (seen = Interlocked.Read(ref _maxTicks)) && Interlocked.CompareExchange(ref _maxTicks, took, seen) != seen)
                {
                }
                Thread.Sleep(2);
            }
        }

        public void Dispose()
        {
            _stop = true;
            _thread.Join(TimeSpan.FromSeconds(1));
        }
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
