using System.IO;
using MediaShelf.App;
using MediaShelf.App.Diagnostics;
using MediaShelf.App.Remote;
using MediaShelf.App.Services;
using MediaShelf.App.ViewModels;
using MediaShelf.Core.Catalog;
using MediaShelf.Core.Features;
using MediaShelf.Data;
using MediaShelf.Platform;
using MediaShelf.Playback;
using MediaShelf.Remote.Shelf;
using MediaShelf.Scanning;

namespace MediaShelf.Tests;

/// <summary>見た記録を書く（docs/design/features/stats.md）。</summary>
public sealed class RecordsTests : IDisposable
{
    private readonly TempDirectory _temp = new();
    private DateTime _now = new(2026, 12, 19, 10, 0, 0, DateTimeKind.Utc);

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        _temp.Dispose();
    }

    private sealed class Players : IMediaPlayerFactory
    {
        public PlaybackTests.FakePlayer? Last { get; private set; }

        public IMediaPlayer Create(PlayerOptions options) => Last = new() { Volume = options.Volume };
    }

    private CatalogDatabase Database()
    {
        var database = new CatalogDatabase(_temp.Combine("data", "library.db"));
        database.Migrate();
        return database;
    }

    private (LibraryService Library, ShellViewModel Shell, Players Players) Demo(bool records = true)
    {
        var volumes = new FakeVolumeCatalog();
        volumes.Set("vol-e", _temp.Combine("E"));
        var library = new LibraryService(new CatalogStore(Database()), volumes, new DirectoryWalker(new ZipInspector()));
        library.AddRoot(DemoLibrary.Create(_temp.Combine("E")));
        library.ScanRoot(library.GetRoots().Single());
        var players = new Players();
        var shell = TestShell.Flat(new ShellViewModel(library, new ShellFileOpener(_ => null), new WpfDialogService(),
            settings: new ViewSettingsStore(_temp.Combine("data", "settings.json")), players: players));
        shell.SetFeature(Feature.Records, records);
        shell.RecordNow = () => _now;
        shell.Reload();
        TestShell.ShowAllMedia(shell);
        return (library, shell, players);
    }

    private static WorkRow Row(ShellViewModel shell, string title) => shell.Works.First(w => w.Title.Contains(title, StringComparison.Ordinal));

    private void Pass(double seconds) => _now += TimeSpan.FromSeconds(seconds);

    /// <summary>書かれた記録（種類・秒・ページ・最後まで・スマホ）。</summary>
    private List<(string Kind, long Seconds, long Pages, bool Finished, bool Phone)> Written()
    {
        using var connection = new CatalogDatabase(_temp.Combine("data", "library.db")).Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT kind, seconds, pages, finished, phone FROM view_events ORDER BY id;";
        using var reader = command.ExecuteReader();
        var list = new List<(string, long, long, bool, bool)>();
        while (reader.Read())
            list.Add((reader.GetString(0), reader.GetInt64(1), reader.GetInt64(2), reader.GetBoolean(3), reader.GetBoolean(4)));
        return list;
    }

    [Fact]
    public async Task Book_CountsReading_ButNotTheTimeAway()
    {
        var (_, shell, _) = Demo();
        await shell.OpenCommand.ExecuteAsync(Row(shell, "架空のまんが 第1巻"));
        Assert.True(shell.IsViewerOpen);
        shell.Viewer!.IsSpread = false;
        Pass(20);
        shell.Viewer.Next();
        Pass(6 * 60); // 席を外した
        shell.Viewer.Next();
        Pass(10);
        shell.CloseViewerCommand.Execute(null);
        shell.StopPlaybackForExit();
        Assert.Equal([("Read", 30, 3, true, false)], Written());
    }

    [Fact]
    public async Task Book_ClosedHalfway_IsNotFinished()
    {
        var (_, shell, _) = Demo();
        await shell.OpenCommand.ExecuteAsync(Row(shell, "架空のまんが 第1巻"));
        shell.Viewer!.IsSpread = false;
        Pass(12);
        shell.StopPlaybackForExit(); // 開いたまま終わっても残る
        var one = Assert.Single(Written());
        Assert.Equal((12L, false), (one.Seconds, one.Finished));
    }

    [Fact]
    public async Task Video_CountsOnlyWhilePlaying()
    {
        var (_, shell, players) = Demo();
        await shell.OpenCommand.ExecuteAsync(Row(shell, "架空アニメ - 01"));
        var player = players.Last!;
        player.Loaded();
        player.SetPosition(1);
        for (var i = 2; i <= 11; i++)
        {
            Pass(1);
            player.SetPosition(i);
        }
        player.SetPosition(11, paused: true);
        Pass(60);
        player.SetPosition(11, paused: false); // 止めていた間は数えない
        Pass(5);
        player.SetPosition(16);
        Pass(3600); // スリープ
        player.SetPosition(17);
        shell.ClosePlayerCommand.Execute(null);
        shell.StopPlaybackForExit();
        var one = Assert.Single(Written());
        Assert.Equal(("Watch", 15L), (one.Kind, one.Seconds));
    }

    [Fact]
    public async Task SwitchedOff_WritesNothing_AndClearRemovesWhatWasKept()
    {
        var (library, shell, _) = Demo(records: false);
        await shell.OpenCommand.ExecuteAsync(Row(shell, "架空のまんが 第1巻"));
        Pass(30);
        shell.CloseViewerCommand.Execute(null);
        shell.StopPlaybackForExit();
        Assert.Empty(Written());

        library.AddViewEvent(new(Row(shell, "架空のまんが 第1巻").Work.Id, _now, 10, ViewKind.Read));
        await shell.LoadRecordsTextAsync();
        Assert.Equal("1 件", shell.RecordsText);
        library.ClearViewEvents();
        await shell.LoadRecordsTextAsync();
        Assert.Equal("まだありません", shell.RecordsText);
        Assert.False(shell.ClearRecordsCommand.CanExecute(null));
    }

    [Fact]
    public void NewFeature_IsAnnouncedOnce_ToExistingUsers()
    {
        var path = _temp.Combine("old", "settings.json");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, "{}");
        ShellViewModel Open() => new(new LibraryService(new CatalogStore(Database()), new FakeVolumeCatalog(), new DirectoryWalker(new ZipInspector())),
            new ShellFileOpener(_ => null), new WpfDialogService(), settings: new ViewSettingsStore(path));
        var shell = Open();
        Assert.False(shell.IsFeatureOn(Feature.Records)); // 足した機能は切で始まる
        shell.AnnounceNewFeatures();
        var notice = Assert.Single(shell.Running.Items);
        Assert.Equal((string.Join("・", FeatureFlags.All.Where(f => !f.OnForExisting).Select(f => f.Name)), true), (notice.Detail, notice.IsNotice));
        notice.Open!.Execute(null);
        Assert.Equal((true, "機能"), (shell.IsSettingsPage, shell.SettingsSection));
        Assert.Empty(shell.Running.Items);
        ViewSettingsStore.Flush();
        var again = Open();
        again.AnnounceNewFeatures();
        Assert.Empty(again.Running.Items);
    }

    [Fact]
    public void Phone_KeepsWhatWasReadNow_ButNotWhatWasSyncedLater()
    {
        var volumes = new FakeVolumeCatalog();
        volumes.Set("vol-e", _temp.Combine("E"));
        var database = Database();
        var library = new LibraryService(new CatalogStore(database), volumes, new DirectoryWalker(new ZipInspector()));
        library.AddRoot(DemoLibrary.Create(_temp.Combine("E")));
        library.ScanRoot(library.GetRoots().Single());
        var id = library.ListWorks().First(w => w.Title.Contains("架空のまんが 第1巻", StringComparison.Ordinal)).Id;
        using (var shelf = new LibraryShelf(library, database, AppComposition.CreateThumbnails(_temp.Combine("data")), _temp.Combine("cache")) { KeepsRecords = () => true })
        {
            shelf.SaveProgress(id, new ShelfProgress(0, false, DateTimeOffset.UtcNow.AddHours(-3))); // 端末に保存して読んだ分
            shelf.SaveProgress(id, new ShelfProgress(1, false, DateTimeOffset.UtcNow));
            Thread.Sleep(1100);
            shelf.SaveProgress(id, new ShelfProgress(2, true, DateTimeOffset.UtcNow));
        }
        var one = Assert.Single(Written());
        Assert.Equal(("Read", 2L, true, true), (one.Kind, one.Pages, one.Finished, one.Phone));
    }
}
