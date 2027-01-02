using System.IO;
using System.IO.Compression;
using MediaShelf.App;
using MediaShelf.App.Diagnostics;
using MediaShelf.App.Remote;
using MediaShelf.App.Services;
using MediaShelf.App.ViewModels;
using MediaShelf.Core.Catalog;
using MediaShelf.Core.Features;
using MediaShelf.Data;
using MediaShelf.Platform;
using MediaShelf.Remote.Shelf;
using MediaShelf.Scanning;

namespace MediaShelf.Tests;

/// <summary>スマホで読んだ・見た所が、PC の続きから・開いたままの画面に出る。</summary>
public sealed class PhoneProgressTests : IDisposable
{
    private readonly TempDirectory _temp = new();
    private LibraryShelf? _shelf;

    public void Dispose()
    {
        _shelf?.Dispose();
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        _temp.Dispose();
    }

    private (LibraryService Library, ShellViewModel Shell, LibraryShelf Phone) Demo(Action<string>? prepare = null)
    {
        var volumes = new FakeVolumeCatalog();
        volumes.Set("vol-e", _temp.Combine("E"));
        var database = new CatalogDatabase(_temp.Combine("data", "library.db"));
        database.Migrate();
        var library = new LibraryService(new CatalogStore(database), volumes, new DirectoryWalker(new ZipInspector()));
        var root = DemoLibrary.Create(_temp.Combine("E"));
        prepare?.Invoke(root);
        library.AddRoot(root);
        library.ScanRoot(library.GetRoots().Single());
        var shell = TestShell.Flat(new ShellViewModel(library, new ShellFileOpener(_ => null), new WpfDialogService(),
            settings: new ViewSettingsStore(_temp.Combine("data", "settings.json")), players: new PlaybackTests.FakeFactory()));
        shell.Reload();
        TestShell.ShowAllMedia(shell);
        _shelf = new LibraryShelf(library, database, AppComposition.CreateThumbnails(_temp.Combine("data")), _temp.Combine("cache"));
        return (library, shell, _shelf);
    }

    private static WorkRow Row(ShellViewModel shell, string title) => shell.Works.First(w => w.Title.Contains(title, StringComparison.Ordinal));

    [Theory]
    [InlineData("close")]
    [InlineData("tab")]
    [InlineData("close-tab")]
    public async Task ABookLeftOpen_DoesNotEraseWhatWasReadOnThePhone(string how)
    {
        var (library, shell, phone) = Demo();
        var row = Row(shell, "架空のまんが 第1巻");
        await shell.OpenCommand.ExecuteAsync(row);
        await shell.WhenProgressSaved();
        Thread.Sleep(20);
        phone.SaveProgress(row.Work.Id, new ShelfProgress(2, true, DateTimeOffset.UtcNow));
        Thread.Sleep(20);

        var tab = shell.ActiveTab;
        if (how == "close")
            shell.CloseViewerCommand.Execute(null);
        else
            shell.NewTabCommand.Execute(null);
        if (how == "close-tab")
            shell.CloseTabCommand.Execute(tab);
        await shell.WhenProgressSaved();

        Assert.Equal(2, library.GetProgress(row.Work)!.Page);
        Assert.True(phone.AllProgress()[row.Work.Id].Finished); // 読み終えた印も残る
    }

    private static DateTimeOffset Later()
    {
        Thread.Sleep(20); // 記録の時刻はミリ秒まで
        return DateTimeOffset.UtcNow;
    }

    [Fact]
    public async Task AnOpenBook_MovesToThePageReadOnThePhone_AndIsNotWrittenAgain()
    {
        var (library, shell, phone) = Demo();
        phone.ProgressSaved = id => shell.FollowPhoneAsync(id).Wait();
        var row = Row(shell, "架空のまんが 第1巻");
        await shell.OpenCommand.ExecuteAsync(row);
        var viewer = Assert.IsType<ViewerViewModel>(shell.Viewer);
        await shell.WhenProgressSaved();

        phone.SaveProgress(Row(shell, "架空のまんが 第2巻").Work.Id, new ShelfProgress(1, false, Later())); // ほかの本
        Assert.Equal(0, viewer.CurrentPage);

        phone.SaveProgress(row.Work.Id, new ShelfProgress(2, true, Later()));
        Assert.True(viewer.Shows(2)); // 見開きなら 2-3 ページの組
        Assert.Contains("スマホで読んだ 3 ページ目に合わせました", shell.StatusText);
        await shell.WhenProgressSaved();
        Assert.True(phone.AllProgress()[row.Work.Id].Finished); // 合わせただけでは、読み終えた印を消さない

        Later();
        viewer.Previous(); // ここで読んだら、ここのページが新しい
        await shell.WhenProgressSaved();
        Assert.Equal((0, 0), (viewer.CurrentPage, library.GetProgress(row.Work)!.Page));
        await shell.FollowPhoneAsync(row.Work.Id);
        Assert.Equal(0, viewer.CurrentPage);
    }

    [Fact]
    public async Task ABookInAnotherTab_IsMovedWhenItsTabComesBack()
    {
        var (_, shell, phone) = Demo();
        var row = Row(shell, "架空のまんが 第1巻");
        await shell.OpenCommand.ExecuteAsync(row);
        var viewer = Assert.IsType<ViewerViewModel>(shell.Viewer);
        var tab = shell.ActiveTab;
        shell.NewTabCommand.Execute(null);
        await shell.WhenProgressSaved();
        phone.SaveProgress(row.Work.Id, new ShelfProgress(2, false, Later()));

        shell.ActiveTab = tab;
        Assert.Same(viewer, shell.Viewer);
        for (var i = 0; i < 200 && !viewer.Shows(2); i++)
            await Task.Delay(20);
        Assert.True(viewer.Shows(2));
    }

    /// <summary>巻ごとの zip を入れたフォルダー（1 巻 2 ページ・2 巻 3 ページ）。</summary>
    private static void VolumeFolder(string root)
    {
        var folder = Path.Combine(root, "30_manga", "架空作者 (架空サークル)", "架空の長い本");
        Directory.CreateDirectory(folder);
        foreach (var (name, pages) in new[] { ("第1巻.zip", 2), ("第2巻.zip", 3) })
        {
            using var zip = ZipFile.Open(Path.Combine(folder, name), ZipArchiveMode.Create);
            for (var i = 1; i <= pages; i++)
                using (var page = zip.CreateEntry($"{i}.jpg", CompressionLevel.NoCompression).Open())
                    page.Write([0xFF, 0xD8, 0xFF, (byte)i]);
        }
        File.WriteAllText(Path.Combine(folder, MediaShelf.Core.Model.VolumeFolder.MarkerName), "MediaShelf\n");
    }

    [Fact]
    public async Task AVolumeOfABundle_FollowsIntoTheNextVolume_AndOpensAsTheSameWorkOnThePhone()
    {
        var (library, shell, phone) = Demo(VolumeFolder);
        var row = Row(shell, "架空の長い本");
        Assert.True(LibraryService.IsVolumeFolder(row.Work));
        var second = Path.Combine(library.FullPathOf(row.Work, library.GetRoots())!, "第2巻.zip");
        Assert.Null(phone.WorkOf(second));
        Assert.Equal((row.Work.Id, 2), phone.VolumeOf(second)); // 2 巻の 1 ページ目
        Assert.Null(phone.VolumeOf(library.FullPathOf(Row(shell, "架空のまんが 第1巻").Work, library.GetRoots())!));

        await shell.OpenCommand.ExecuteAsync(row);
        Assert.Equal(0, Assert.IsType<ViewerViewModel>(shell.Viewer).BookPage);
        phone.SaveProgress(row.Work.Id, new ShelfProgress(3, false, Later()));
        await shell.FollowPhoneAsync(row.Work.Id);
        var viewer = Assert.IsType<ViewerViewModel>(shell.Viewer);
        Assert.Equal((2, 1, 3), (viewer.PageOffset, viewer.CurrentPage, viewer.BookPage));
        Assert.Equal((row.Work.Id, 3), phone.VolumeOf(second)); // 読みかけのページから

        var read = library.GetProgress(row.Work)!.UpdatedAt;
        shell.CloseViewerCommand.Execute(null);
        await shell.WhenProgressSaved();
        Assert.Equal((3, read), (library.GetProgress(row.Work)!.Page, library.GetProgress(row.Work)!.UpdatedAt));
    }

    private static string FileOf(LibraryService library, WorkRow row, string inside = "") =>
        Path.Combine(library.FullPathOf(row.Work, library.GetRoots())!, inside);

    [Fact]
    public async Task APausedVideo_MovesToWhereThePhoneStopped_ButAPlayingOneDoesNot()
    {
        var (library, shell, phone) = Demo();
        var row = Row(shell, "架空アニメ - 01");
        var path = library.FullPathOf(row.Work, library.GetRoots())!;
        await shell.OpenCommand.ExecuteAsync(row);
        var player = Assert.IsType<PlayerViewModel>(shell.Player);
        var media = Assert.IsType<PlaybackTests.FakePlayer>(PlayerOf(player));
        media.Loaded();
        media.SetPosition(10);

        Assert.True(phone.SavePlayback(path, new ShelfPlayback(40_000, Later()), finished: false));
        await shell.FollowPhoneAsync(row.Work.Id);
        Assert.Equal(10, player.Position); // 流している間は、動かさない

        media.SetPosition(12, paused: true); // 止めた所が新しい
        await shell.WhenProgressSaved();
        await shell.FollowPhoneAsync(row.Work.Id);
        Assert.Equal(12, player.Position);

        phone.SavePlayback(path, new ShelfPlayback(45_000, Later()), finished: false);
        await shell.FollowPhoneAsync(row.Work.Id);
        Assert.Equal((45, true), (player.Position, player.IsPaused));
        Assert.Contains("スマホで見た所（0:45）に合わせました", shell.StatusText);

        phone.SavePlayback(path, new ShelfPlayback(50_000, Later()), finished: false); // 知らせが届かなくても
        Later();
        shell.ClosePlayerCommand.Execute(null);
        await shell.WhenProgressSaved();
        Assert.Equal(50_000, library.GetProgress(row.Work)!.PositionMs);
    }

    private static object PlayerOf(PlayerViewModel player) =>
        typeof(PlayerViewModel).GetField("_player", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.GetValue(player)!;

    [Fact]
    public void ThePhone_KeepsWhereATrackWasLeft_InTheSamePlaceAsThePc()
    {
        var (library, shell, phone) = Demo();
        var told = new List<string>();
        phone.ProgressSaved = told.Add;
        var audio = Row(shell, "架空の音声作品");
        var (first, second) = (FileOf(library, audio, @"mp3\01 はじまり.mp3"), FileOf(library, audio, @"mp3\02 おわり.mp3"));
        Assert.Null(phone.PlaybackOf(second));

        var at = Later();
        Assert.True(phone.SavePlayback(second, new ShelfPlayback(61_000, at), finished: false));
        Assert.Equal((1, 61_000L), (library.GetProgress(audio.Work)!.Page, library.GetProgress(audio.Work)!.PositionMs));
        Assert.Equal(61_000, phone.PlaybackOf(second)!.PositionMs);
        Assert.Null(phone.PlaybackOf(first)); // PC が覚えるのは、最後に聴いた曲だけ
        Assert.True(phone.SavePlayback(second, new ShelfPlayback(5_000, at.AddMinutes(-1)), finished: false)); // 古い記録は書かない
        Assert.Equal(61_000, phone.PlaybackOf(second)!.PositionMs);
        Assert.Equal([audio.Work.Id], told);

        phone.SavePlayback(first, new ShelfPlayback(0, Later()), finished: true); // 1 曲目が終わった → 2 曲目の頭から
        Assert.Equal((1, 0L), (library.GetProgress(audio.Work)!.Page, library.GetProgress(audio.Work)!.PositionMs));
        phone.SavePlayback(second, new ShelfPlayback(0, Later()), finished: true); // 最後の曲 → 最初から
        Assert.Equal((0, 0L), (library.GetProgress(audio.Work)!.Page, library.GetProgress(audio.Work)!.PositionMs));

        Assert.False(phone.SavePlayback(FileOf(library, audio, @"wav\01 はじまり.wav"), new ShelfPlayback(1_000, Later()), finished: false)); // PC が流す並びにない
        Assert.False(phone.SavePlayback(_temp.Combine("E", "作品ではない.mp4"), new ShelfPlayback(1_000, Later()), finished: false));
    }

    [Fact]
    public void AFileOfAWork_IsFoundByItsId_OnlyInsideTheWork()
    {
        var (library, shell, phone) = Demo();
        var (audio, video) = (Row(shell, "架空の音声作品"), Row(shell, "架空アニメ - 01"));
        Assert.Equal(FileOf(library, audio, @"mp3\02 おわり.mp3"), Path.GetFullPath(phone.FileOfWork(audio.Work.Id, "mp3/02 おわり.mp3")!));
        Assert.Equal(library.FullPathOf(video.Work, library.GetRoots()), Path.GetFullPath(phone.FileOfWork(video.Work.Id, "")!));
        Assert.Null(phone.FileOfWork(audio.Work.Id, "../単体"));
        Assert.Null(phone.FileOfWork(audio.Work.Id, "ない.mp3"));
        Assert.Null(phone.FileOfWork("ない作品", ""));

        library.SetWorkAgeRating(video.Work, MediaShelf.Core.Model.AgeRating.R18);
        phone.HideR18 = () => true;
        Assert.Null(phone.FileOfWork(video.Work.Id, ""));
    }

    [Fact]
    public void VideosWatchedOnThePhone_AreKeptInTheRecords()
    {
        var (library, shell, phone) = Demo();
        phone.KeepsRecords = () => true;
        var path = library.FullPathOf(Row(shell, "架空アニメ - 01").Work, library.GetRoots())!;
        phone.Watched(path);
        Thread.Sleep(1100);
        phone.Watched(path);
        phone.Dispose();
        _shelf = null;
        using var connection = new CatalogDatabase(_temp.Combine("data", "library.db")).Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT kind || ' ' || phone FROM view_events;";
        Assert.Equal("Watch 1", command.ExecuteScalar());
    }

    [Fact]
    public async Task ContinueReading_ShowsTheNewPage_WithoutReopeningTheScreen()
    {
        var (library, shell, phone) = Demo();
        shell.SetFeature(Feature.Recommend, true);
        shell.RecommendSettle = TimeSpan.FromMilliseconds(50);
        var work = Row(shell, "架空のまんが 第1巻").Work;
        library.SaveProgress(work, 0, null);
        shell.SelectedNav = shell.NavItems.First(n => n.IsHome);
        shell.SelectedNav = shell.NavItems.First(n => n.IsRecommend);
        await shell.RecommendLoading;

        phone.SaveProgress(work.Id, new ShelfProgress(1, false, Later()));
        await shell.FollowPhoneAsync(work.Id);
        await shell.RecommendLoading;
        var tile = shell.Recommendations.Single(r => r.Key == ShellViewModel.ContinueShelf).Tiles.Single(t => t.Row!.Work.Id == work.Id);
        Assert.Equal("2 / 3", tile.Badge);
    }
}
