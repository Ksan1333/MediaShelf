using System.Collections.Specialized;
using System.IO;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using MediaShelf.App.Diagnostics;
using MediaShelf.App.Services;
using MediaShelf.App.ViewModels;
using MediaShelf.Core.Catalog;
using MediaShelf.Core.Model;
using MediaShelf.Core.Platform;
using MediaShelf.Data;
using MediaShelf.Scanning;
using Microsoft.Data.Sqlite;

namespace MediaShelf.Tests;

/// <summary>
/// 2026-11-19 起動時・待機中の重さを減らした: DB の変更の印、自動のタグの当て直しを変わった作品だけにする、サムネイルを持つ数の上限など。
/// </summary>
public sealed class StartupLoadTests : IDisposable
{
    private readonly TempDirectory _temp = new();

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        _temp.Dispose();
    }

    private static void Sql(CatalogDatabase database, string sql)
    {
        using var connection = database.Open();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }

    /// <summary>作品の一覧が読む表のどれに書いても印が消える。読むだけ・印を受け取り直すだけでは消えない（DB を書かない）。</summary>
    [Fact]
    public void WorksToken_SurvivesReads_AndIsClearedByAnyWriteToTheListedTables()
    {
        var database = new CatalogDatabase(_temp.Combine("data", "library.db"));
        database.Migrate();
        var store = new CatalogStore(database);
        var rootId = store.AddRoot(new VolumeInfo("vol-1", 1, "TEST", @"X:\"), "lib", "lib").Id;
        store.ApplyScan(rootId, [new WorkCandidate("a.mp4", WorkUnit.File, MediaKind.Video, "a", "動画ファイル", false,
            [new CandidateAsset("a.mp4", 100, new DateTime(2024, 1, 1, 0, 0, 0, DateTimeKind.Utc), AssetRole.Video, 0)])], [], DateTime.UtcNow);
        var workId = store.ListWorks().Single().Id;

        Assert.Null(database.GetWorksToken()); // 初めは印がない（キャッシュを信じない）
        var token = database.BeginWorksSnapshot();
        Assert.NotNull(token);
        Assert.Equal(token, database.BeginWorksSnapshot()); // 書き込みがなければ同じ印（書かない）
        store.ListWorks();
        store.GetTagInfos();
        Assert.Equal(token, database.GetWorksToken());
        database.Migrate(); // 開き直しても消えない
        Assert.Equal(token, database.GetWorksToken());

        // 一覧が読む表ごとに、書いたら消える
        var now = "2026-01-01T00:00:00.0000000Z";
        string[] writes =
        [
            $"UPDATE works SET favorite = 1 WHERE id = '{workId}';",
            $"INSERT INTO work_facts (work_id, field, value, pattern) VALUES ('{workId}', 'author', '架空作家', 'manual');",
            $"INSERT INTO tags (id, name, name_key, created_at) VALUES ('t1', '架空のタグ', '架空のタグ', '{now}');",
            $"INSERT INTO work_tags (work_id, tag_id, added_at) VALUES ('{workId}', 't1', '{now}');",
            $"INSERT INTO field_locks (work_id, field) VALUES ('{workId}', 'age_rating');",
            $"INSERT INTO play_time (work_id, total_ms, sessions, updated_at) VALUES ('{workId}', 1, 1, '{now}');",
            $"DELETE FROM work_tags WHERE work_id = '{workId}';",
            $"UPDATE library_roots SET enabled = 0 WHERE id = '{rootId}';",
        ];
        foreach (var sql in writes)
        {
            var before = database.BeginWorksSnapshot();
            Assert.NotNull(before);
            Sql(database, sql);
            Assert.Null(database.GetWorksToken());
            Assert.NotEqual(before, database.BeginWorksSnapshot()); // 新しい印
        }

        // 一覧が読まない表（読んだページなど）に書いても消えない
        var kept = database.BeginWorksSnapshot();
        Sql(database, $"INSERT OR REPLACE INTO work_progress (work_id, page, position_ms, updated_at) VALUES ('{workId}', 1, 0, '{now}');");
        Assert.Equal(kept, database.GetWorksToken());
    }

    /// <summary>トリガーが消えていたら（表を作り直す移行など）、開いたときに作り直し、印も消す。</summary>
    [Fact]
    public void MissingTrigger_IsRecreated_AndTheTokenIsCleared()
    {
        var database = new CatalogDatabase(_temp.Combine("data", "library.db"));
        database.Migrate();
        Assert.NotNull(database.BeginWorksSnapshot());
        Sql(database, $"DROP TRIGGER \"{CatalogDatabase.WorksChangeTriggerPrefix}works_update\";");
        database.Migrate();
        Assert.Null(database.GetWorksToken());
        using var connection = database.Open();
        using var command = connection.CreateCommand();
        command.CommandText = $"SELECT COUNT(*) FROM sqlite_master WHERE type = 'trigger' AND name LIKE 'ms_works_changed_%';";
        Assert.Equal(CatalogDatabase.WorksTrackedTables.Length * 3L, (long)command.ExecuteScalar()!);
    }

    /// <summary>起動したときの自動のタグは、前に当てたあと変わった作品・新しい作品にだけ当てる。規則の記録がなければ全部に当てる。</summary>
    [Fact]
    public void StartupAutoTags_OnlyTouchChangedWorks() => UiThread.Run(async () =>
    {
        var volumes = new FakeVolumeCatalog();
        volumes.Set("vol-e", _temp.Combine("E"));
        var database = new CatalogDatabase(_temp.Combine("data", "library.db"));
        database.Migrate();
        var library = new LibraryService(new CatalogStore(database), volumes, new DirectoryWalker(new ZipInspector()));
        library.AddRoot(DemoLibrary.Create(_temp.Combine("E")));
        library.ScanRoot(library.GetRoots().Single()); // 自動のタグは切ってある
        var data = _temp.Combine("data");

        ShellViewModel Shell()
        {
            var shell = new ShellViewModel(library, new NullOpener(), new Dialogs(), dataDirectory: data);
            TestShell.Flat(shell);
            shell.AutoTagging = true;
            return shell;
        }

        var first = Shell();
        await first.ReloadAsync();
        await first.ApplyAutoTagsAsync();
        Assert.True(File.Exists(Path.Combine(data, AutoTagState.FileName)));
        var tagged = library.ListWorks().Sum(w => w.Tags.Count);
        Assert.True(tagged > 10);

        // 自動で付けた覚えとタグを消す: 全部に当て直せばまた付くが、作品は変わっていないので当てない
        Sql(database, "DELETE FROM auto_tags; DELETE FROM work_tags;");
        var second = Shell();
        await second.ReloadAsync();
        await second.ApplyAutoTagsAsync();
        Assert.Equal(0, library.ListWorks().Sum(w => w.Tags.Count));

        // 記録がなければ（規則が変わったのと同じ）全部に当てる
        File.Delete(Path.Combine(data, AutoTagState.FileName));
        var third = Shell();
        await third.ReloadAsync();
        await third.ApplyAutoTagsAsync();
        Assert.Equal(tagged, library.ListWorks().Sum(w => w.Tags.Count));
    });

    [Fact]
    public void AutoTagFingerprint_ChangesWithTheValuesTheRulesRead()
    {
        var work = new WorkSummary("id", "root", @"作者^架空\【架空】本.zip", WorkUnit.File, MediaKind.Manga, "本", AgeRating.Unrated, false, null,
            Availability.Online, 1, DateTime.UnixEpoch) { Facts = [new NameFact("author", "架空", "P2")] };
        var print = AutoTagState.Fingerprint(work);
        Assert.Equal(print, AutoTagState.Fingerprint(work with { IsFavorite = true, SizeBytes = 99 })); // 規則が読まない値
        Assert.NotEqual(print, AutoTagState.Fingerprint(work with { Title = "本 第2巻" }));
        Assert.NotEqual(print, AutoTagState.Fingerprint(work with { SourcePath = @"別\【架空】本.zip" }));
        Assert.NotEqual(print, AutoTagState.Fingerprint(work with { Facts = [new NameFact("author", "別の架空", "P2")] }));
        Assert.NotEqual(print, AutoTagState.Fingerprint(work with { Unit = WorkUnit.Folder }));
    }

    /// <summary>読み込んだサムネイルは上限の数だけ持ち、古いものは手放す。手放した行は、また読まれたら読み直しを頼む。</summary>
    [Fact]
    public void ThumbnailBudget_ReleasesTheOldest() => StaRunner.Run(() =>
    {
        var budget = new ThumbnailBudget(3);
        var requested = new List<WorkRow>();
        var rows = Enumerable.Range(0, 5).Select(i => new WorkRow(
            new WorkSummary($"id{i}", "root", $"{i}.jpg", WorkUnit.File, MediaKind.Image, $"{i}", AgeRating.Unrated, false, null, Availability.Online, 1, DateTime.UnixEpoch),
            "root", RootState.Online, requested.Add, budget)).ToList();
        var image = BitmapSource.Create(1, 1, 96, 96, PixelFormats.Bgra32, null, new byte[4], 4);
        image.Freeze();

        rows[0].SetThumbnail(image);
        rows[1].SetThumbnail(image);
        rows[2].SetThumbnail(image);
        Assert.Same(image, rows[0].Thumbnail); // 0 を使った（いちばん新しくなる）
        rows[3].SetThumbnail(image);
        rows[4].SetThumbnail(image);

        Assert.Equal(3, budget.Count);
        Assert.False(rows[1].HasThumbnail); // 古い 1・2 を手放した
        Assert.False(rows[2].HasThumbnail);
        Assert.True(rows[0].HasThumbnail);
        Assert.Empty(requested);
        Assert.Null(rows[1].Thumbnail); // また出たら読み直しを頼む
        Assert.Equal([rows[1]], requested);
        return 0;
    });

    /// <summary>
    /// 流れる進み具合のバー・回る輪は、見えている間だけ動かす（隠れたら止め、また見えたら動かす）。
    /// 見えない窓（WS_VISIBLE なし）に置いて、アニメーションが付いているかで確かめる。
    /// </summary>
    [Fact]
    public void ForeverAnimations_RunOnlyWhileVisible() => StaRunner.Run(() =>
    {
        System.Runtime.CompilerServices.RuntimeHelpers.RunClassConstructor(typeof(System.Windows.Application).TypeHandle);
        var theme = new System.Windows.ResourceDictionary { Source = new Uri("pack://application:,,,/MediaShelf;component/Themes/Theme.xaml") };
        var collect = new System.Windows.ResourceDictionary { Source = new Uri("pack://application:,,,/MediaShelf;component/Collect/Ui/CollectTheme.xaml") };
        var bar = new System.Windows.Controls.ProgressBar { Style = (System.Windows.Style)theme["ThinProgressBar"], IsIndeterminate = true, Width = 200 };
        var ring = new MediaShelf.App.Collect.Ui.ProgressRing { Width = 16, Height = 16 };
        var panel = new System.Windows.Controls.StackPanel();
        panel.Children.Add(bar);
        panel.Children.Add(ring);
        var root = new System.Windows.Controls.Grid { Width = 300, Height = 100 };
        root.Resources.MergedDictionaries.Add(collect);
        root.Children.Add(panel);
        var window = new System.Windows.Interop.HwndSource(new System.Windows.Interop.HwndSourceParameters("MediaShelf.Tests") { Width = 300, Height = 100, WindowStyle = unchecked((int)0x80000000) }) { RootVisual = root };
        try
        {
            static void Pump()
            {
                var frame = new System.Windows.Threading.DispatcherFrame();
                System.Windows.Threading.Dispatcher.CurrentDispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Background, () => frame.Continue = false);
                System.Windows.Threading.Dispatcher.PushFrame(frame);
            }
            root.UpdateLayout();
            Pump();
            var flow = (System.Windows.Media.TranslateTransform)bar.Template.FindName("FlowShift", bar);
            var spin = (System.Windows.Media.RotateTransform)ring.Template.FindName("Spin", ring);
            Assert.True(bar.IsVisible);
            Assert.True(flow.HasAnimatedProperties);
            Assert.True(spin.HasAnimatedProperties);

            panel.Visibility = System.Windows.Visibility.Collapsed; // ほかのタブに移ったなど
            Pump();
            Assert.False(bar.IsVisible);
            Assert.False(flow.HasAnimatedProperties);
            Assert.False(spin.HasAnimatedProperties);

            panel.Visibility = System.Windows.Visibility.Visible;
            Pump();
            Assert.True(flow.HasAnimatedProperties);
            Assert.True(spin.HasAnimatedProperties);

            bar.IsIndeterminate = false; // 進み具合が分かったら流さない
            Pump();
            Assert.False(flow.HasAnimatedProperties);
        }
        finally
        {
            window.Dispose();
        }
        return 0;
    });

    /// <summary>タグの一覧はまとめて入れ替え、知らせは 1 回。</summary>
    [Fact]
    public void BulkCollection_ReplacesWithOneNotification()
    {
        var list = new BulkObservableCollection<int>([1, 2]);
        var events = new List<NotifyCollectionChangedAction>();
        list.CollectionChanged += (_, e) => events.Add(e.Action);
        list.ReplaceAll(Enumerable.Range(0, 10_000));
        Assert.Equal(10_000, list.Count);
        Assert.Equal([NotifyCollectionChangedAction.Reset], events);
    }

    private sealed class NullOpener : IFileOpener
    {
        public OpenResult Open(string fullPath) => OpenResult.Opened;

        public OpenResult Reveal(string fullPath) => OpenResult.Opened;
    }

    private sealed class Dialogs : IDialogService
    {
        public string? PickFolder(string title) => null;

        public string? PromptRename(string heading, string currentName, string? extension, Func<string, RenamePreview> preview) => null;

        public bool Confirm(string heading, string message, IReadOnlyList<string> details, string confirmText) => true;
    }
}

/// <summary>
/// 自分のライブラリの写し（MEDIASHELF_REAL_DATA）で、起動の重さを測る（2026-11-19）。写しの DB・キャッシュは書き換わる。結果は出力にだけ書く。
/// </summary>
public sealed class StartupLoadTimingTests(Xunit.Abstractions.ITestOutputHelper output)
{
    private static string Memory()
    {
        using var process = System.Diagnostics.Process.GetCurrentProcess();
        return $"GC {GC.GetTotalMemory(true) / 1048576:N0} MB・プライベート {process.PrivateMemorySize64 / 1048576:N0} MB・ワーキングセット {process.WorkingSet64 / 1048576:N0} MB";
    }

    private async Task<long> TimeAsync(string label, Func<Task> action)
    {
        var watch = System.Diagnostics.Stopwatch.StartNew();
        await action();
        output.WriteLine($"{label}: {watch.ElapsedMilliseconds:N0} ms（{Memory()}）");
        return watch.ElapsedMilliseconds;
    }

    [RealDataFact]
    public void Startup_Timings() => UiThread.Run(async () =>
    {
        var dir = RealLibraryTimingTests.DataDirectory!;
        var library = AppComposition.CreateLibrary(dir);
        var store = new CatalogStore(new CatalogDatabase(Path.Combine(dir, "library.db")));

        // DB をメモリに写す大きさ: 2GB と 256MB で、作品の一覧の読み出しの速さを比べる（交互に 2 回ずつ。2026-11-19 は 256MB が 3 倍遅く、2GB のままにした）
        var previous = CatalogDatabase.MmapSize;
        try
        {
            foreach (var size in new long[] { 2147418112, 256L * 1024 * 1024, 2147418112, 256L * 1024 * 1024 })
            {
                CatalogDatabase.MmapSize = size;
                await TimeAsync($"ListWorks（見つからないを除く）mmap {size / 1048576:N0} MB", () => Task.Run(() => store.ListWorks(includeMissing: false)));
            }
        }
        finally
        {
            CatalogDatabase.MmapSize = previous;
        }

        ShellViewModel Shell()
        {
            var shell = new ShellViewModel(library, new NullOpener(), new Dialogs(),
                settings: new ViewSettingsStore(Path.Combine(dir, "settings.json")), dataDirectory: dir);
            shell.AutoTagging = true;
            return shell;
        }

        output.WriteLine($"始め: {Memory()}");
        // 1 回目: 前の形のキャッシュ（印なし）→ DB から全部読み、印付きのキャッシュを書く
        var first = Shell();
        await TimeAsync("1 回目 キャッシュを出す", first.ShowCachedLibraryAsync);
        await TimeAsync("1 回目 DB と比べる（全部読む）", first.ReloadAsync);
        await TimeAsync("1 回目 自動のタグ（記録なし: 全部に当てる）", first.ApplyAutoTagsAsync);
        for (var i = 0; i < 100 && WorksCache.ReadFile(dir)?.Token is null; i++)
            await Task.Delay(100);
        output.WriteLine($"  全部読んだ回数 {first.FullLoadCount}・キャッシュの印 {(WorksCache.ReadFile(dir)?.Token is null ? "なし" : "あり")}");
        first = null;

        // 2 回目: 何も書いていない → DB を読み直さない・自動のタグは変わった作品だけ
        var second = Shell();
        await TimeAsync("2 回目 キャッシュを出す", second.ShowCachedLibraryAsync);
        await TimeAsync("2 回目 DB と比べる（印を見るだけ）", second.ReloadAsync);
        await TimeAsync("2 回目 自動のタグ（変わった作品だけ）", second.ApplyAutoTagsAsync);
        output.WriteLine($"  全部読んだ回数 {second.FullLoadCount}");
        GC.KeepAlive(second);
    });

    private sealed class NullOpener : IFileOpener
    {
        public OpenResult Open(string fullPath) => OpenResult.Opened;

        public OpenResult Reveal(string fullPath) => OpenResult.Opened;
    }

    private sealed class Dialogs : IDialogService
    {
        public string? PickFolder(string title) => null;

        public string? PromptRename(string heading, string currentName, string? extension, Func<string, RenamePreview> preview) => null;

        public bool Confirm(string heading, string message, IReadOnlyList<string> details, string confirmText) => true;
    }
}
