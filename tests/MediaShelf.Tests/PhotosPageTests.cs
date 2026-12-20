using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media.Imaging;
using MediaShelf.App.Diagnostics;
using MediaShelf.App.Services;
using MediaShelf.App.ViewModels;
using MediaShelf.App.Views;
using MediaShelf.Core.Catalog;
using MediaShelf.Core.Features;
using MediaShelf.Core.Model;
using MediaShelf.Data;
using MediaShelf.Organizing;
using MediaShelf.Platform;
using MediaShelf.Remote.Files;
using MediaShelf.Scanning;

namespace MediaShelf.Tests;

/// <summary>写真の流れ（docs/design/features/photos-timeline-map.md）。名前はすべて架空。</summary>
[Collection(ViewCollection.Name)]
public sealed class PhotosPageTests : IDisposable
{
    private static readonly DateTime Now = new(2026, 12, 20, 3, 0, 0, DateTimeKind.Utc);

    private readonly TempDirectory _temp = new();
    private readonly LibraryService _library;
    private readonly FakeDialogs _dialogs = new();
    private readonly string _root;
    private int _reads;

    public PhotosPageTests()
    {
        var database = new CatalogDatabase(_temp.Combine("data", "library.db"));
        database.Migrate();
        var volumes = new FakeVolumeCatalog();
        volumes.Set("vol-e", _temp.Combine("E"));
        _root = DemoLibrary.Create(_temp.Combine("E"));
        _library = new LibraryService(new CatalogStore(database), volumes, new DirectoryWalker(new ZipInspector()))
        {
            UtcNow = () => Now,
            // 名前の「撮 2025-12-19」を、カメラの記録の代わりに読む
            PhotoReader = path =>
            {
                Interlocked.Increment(ref _reads);
                return Path.GetFileNameWithoutExtension(path).Split(' ') is ["撮", var day, ..] ? new(true, DateTime.Parse(day).AddHours(10), null) : default;
            },
        };
        Add(@"旅\撮 2024-07-12 a.jpg", @"旅\撮 2024-07-13 b.jpg", @"旅\撮 2025-12-19 c.jpg", @"旅\撮 2026-11-02 d.jpg", @"旅\架空の絵.jpg",
            @"旅\撮 2026-11-03 Screenshot.jpg", @"作者^架空の人\撮 2026-11-04 e.jpg", @"別\架空のスキャン.jpg");
        _library.AddRoot(_root);
        _library.ScanRoot(_library.GetRoots().Single());
        Read();
    }

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        _temp.Dispose();
    }

    private void Add(params string[] names)
    {
        foreach (var (name, i) in names.Select((n, i) => (n, i)))
            DemoLibrary.AddImage(_root, Path.Combine("60_picture", name), 64, 48, 500 + i);
    }

    private int Read()
    {
        var due = _library.FindUnreadPhotos();
        _library.ReadPhotos(due);
        return due.Count;
    }

    private static string[] Names(IEnumerable<WorkSummary> works) => [.. works.Select(w => Path.GetFileNameWithoutExtension(w.SourcePath).Split(' ')[^1])];

    private string[] Found(PhotoFolders? folders = null) => Names(_library.FindPhotos(_library.ListWorks(), folders ?? PhotoFolders.None).Select(p => p.Work));

    private async Task<ShellViewModel> OpenPhotos()
    {
        var shell = TestShell.Flat(new ShellViewModel(_library, new ShellFileOpener(_ => null), _dialogs, settings: new ViewSettingsStore(_temp.Combine("data", "settings.json"))));
        shell.SetFeature(Feature.Photos, true);
        shell.SetFeature(Feature.Collections, true);
        shell.Reload();
        shell.SelectedNav = shell.NavItems.First(n => n.IsPhotos);
        await shell.PhotosLoading;
        return shell;
    }

    [Fact]
    public void OnlyPhotosTakenWithACamera_NewestFirst_AndNothingIsReadTwice()
    {
        Assert.Equal(["d", "c", "b", "a"], Found());
        var reads = _reads;
        Assert.Equal(0, Read());
        Assert.Equal(reads, _reads);
    }

    [Fact]
    public void Phone_GetsThisDayInPastYears_ButNotWhatItMustNotSee()
    {
        Add(@"旅\撮 2023-12-21 f.jpg", @"旅\撮 2023-12-25 g.jpg");
        _library.ScanRoot(_library.GetRoots().Single());
        Read();
        var image = _library.GetMediaDefinitions().First(m => m.OpenAs == MediaShelf.Core.Model.MediaKind.Image && m.IsBuiltin && m.BuiltinKey != BuiltinMedia.Fan);
        _library.SaveMediaDefinition(image.Id, image.Name, image.Icon, image.OpenAs, image.Extensions, [new(_library.GetRoots().Single().Root.Id, "60_picture")], null);
        _library.UpdateMediaDefinition(image.Id, image.Name, image.Icon, hidden: false);
        var database = new CatalogDatabase(_temp.Combine("data", "library.db"));
        PhotoFolders? folders = PhotoFolders.None;
        MediaShelf.App.Remote.LibraryShelf Shelf() => new(_library, database, AppComposition.CreateThumbnails(_temp.Combine("data")), _temp.Combine("cache")) { Photos = () => folders };

        using var shelf = Shelf();
        var memories = shelf.Memories()!;
        Assert.Equal("1年前・3年前の今日", memories.Title);
        Assert.Equal([2025, 2023], memories.Items.Select(m => m.TakenAt.Year));
        Assert.All(memories.Items, m => Assert.True(File.Exists(m.Path)));
        Assert.NotNull(shelf.MemoryCover(memories.Items[0].Id));
        Assert.Null(shelf.MemoryCover(_library.ListWorks().First(w => w.SourcePath.EndsWith("a.jpg")).Id)); // 出していないものの絵は渡さない

        // 鍵付きのコレクションに入れると、覚えている間でもすぐ外れる
        var secret = _library.CreateCollection("架空の鍵付き");
        _library.AddToCollection(secret, [memories.Items[0].Id]);
        _library.LockCollection(secret, "1234");
        Assert.Equal("3年前の今日", shelf.Memories()!.Title);
        Assert.Equal([2023], shelf.Memories()!.Items.Select(m => m.TakenAt.Year));
        Assert.Null(shelf.MemoryCover(memories.Items[0].Id));

        folders = null; // 「写真の流れ」を切った
        Assert.Null(shelf.Memories());
        folders = new([], [Path.Combine(_root, "60_picture", "旅")]);
        Assert.Null(shelf.Memories());

        // 隠したメディアのものは出さない
        folders = PhotoFolders.None;
        foreach (var media in _library.GetMediaDefinitions())
            _library.UpdateMediaDefinition(media.Id, media.Name, media.Icon, hidden: true);
        using var hidden = Shelf();
        Assert.Null(hidden.Memories());
    }

    [Fact]
    public void ChosenFolders_AddPicturesWithoutARecord_OrLeaveThemOut()
    {
        var picture = Path.Combine(_root, "60_picture");
        Assert.Contains("架空のスキャン", Found(new([Path.Combine(picture, "別")], [])));
        Assert.Empty(Found(new([], [Path.Combine(picture, "旅")])));
    }

    [Fact]
    public async Task Page_IsSplitByMonth_AndShowsThisDayInPastYears()
    {
        var shell = await OpenPhotos();
        Assert.Equal(["d", "c", "b", "a"], Names(shell.Works.Select(r => r.Work)));
        Assert.Equal(["2026年11月", "2025年12月", "2024年7月"], shell.Rows.OfType<GroupHeaderRow>().Select(h => h.Label));
        Assert.Equal("写真と動画 4 枚", shell.PhotosText);
        Assert.Equal(3, shell.RailOfItems().Marks.Count); // 右端の列も、撮った月ごと
        var memories = Assert.IsType<PhotoMemoriesRow>(shell.Rows.First());
        Assert.Equal(("1年前の今日", "c"), (memories.Title, Names(memories.Rows.Select(r => r.Work)).Single()));

        shell.HideMemoriesCommand.Execute(null);
        Assert.Empty(shell.Rows.OfType<PhotoMemoriesRow>());
        shell.SelectedNav = shell.NavItems.First(n => n.IsHome);
        shell.SelectedNav = shell.NavItems.First(n => n.IsPhotos);
        await shell.PhotosLoading;
        Assert.Empty(shell.Rows.OfType<PhotoMemoriesRow>());
        Assert.True(shell.IsSquareWall);
        shell.SelectedNav = shell.NavItems.First(n => n.Label == ShellViewModel.MediaHubLabel);
        Assert.False(shell.IsSquareWall); // 並べ方は、ほかの画面へ持ち出さない
    }

    [Fact]
    public async Task AMonth_BecomesACollection_AndLockedPhotosAreNotShown()
    {
        var shell = await OpenPhotos();
        _dialogs.Text = "架空の旅";
        await shell.CollectMonthCommand.ExecuteAsync("2024年7月");
        var made = Assert.Single(_library.ListCollections());
        Assert.Equal(("架空の旅", 2), (made.Name, made.Count));

        _library.LockCollection(made.Id, "1234");
        shell.Reload();
        await shell.PhotosLoading;
        Assert.Equal(["d", "c"], Names(shell.Works.Select(r => r.Work)));
    }

    [Theory]
    [InlineData("2025-12-20", 1)]
    [InlineData("2023-12-17", 3)]
    [InlineData("2023-12-16", 0)]
    [InlineData("2026-12-20", 0)]
    [InlineData("2026-01-05", 0)]
    public void YearsAgo_IsWithinThreeDays(string taken, int years) => Assert.Equal(years, PhotoDays.YearsAgo(DateOnly.Parse(taken), new(2026, 12, 20)));

    [Fact]
    public void YearsAgo_CrossesNewYear()
    {
        Assert.Equal(1, PhotoDays.YearsAgo(new(2025, 12, 30), new(2027, 1, 1)));
        Assert.Equal(1, PhotoDays.YearsAgo(new(2026, 1, 2), new(2026, 12, 31)));
        Assert.Equal(0, PhotoDays.YearsAgo(new(2026, 12, 31), new(2027, 1, 1)));
    }

    [Fact]
    public void Trips_AreRunsOfDaysWithManyPhotos()
    {
        IEnumerable<DateOnly> Day(int day, int count) => Enumerable.Repeat(new DateOnly(2026, 7, 1).AddDays(day), count);
        Assert.Equal([new PhotoTrip(new(2026, 7, 11), new(2026, 7, 12), 40), new(new(2026, 7, 2), new(2026, 7, 2), 20)],
            PhotoDays.Trips([.. Day(1, 20), .. Day(5, 19), .. Day(10, 10), .. Day(11, 30)]));
        Assert.Empty(PhotoDays.Trips(Enumerable.Range(0, 20).SelectMany(d => Day(d, 10)))); // 毎日撮っている
    }

    /// <summary>正方形に並び、右端に撮った月の列が出る。</summary>
    [Fact]
    public void View_IsASquareWall_WithTheMonthRail() => UiThread.Run(async () =>
    {
        var shell = await OpenPhotos();
        var view = new ShellView { DataContext = shell };
        for (var i = 0; i < 3; i++)
        {
            UiThread.Layout(view, 1280, 800);
            view.List.UpdateDateRail();
        }
        UiThread.Layout(view, 1280, 800);
        Assert.Equal(Visibility.Visible, ((DayRail)view.FindPart("GalleryRail")!).Visibility);
        var panel = RailScroll.Find<MasonryPanel>((ItemsControl)view.FindPart("MasonryList")!)!;
        var place = panel.PlaceOf(shell.MasonryItems.FindIndex(i => i is WorkRow));
        Assert.Equal(place.Width, place.Height);
        if (Environment.GetEnvironmentVariable("MEDIASHELF_TEST_SHOTS") is { Length: > 0 } folder)
        {
            var encoder = new PngBitmapEncoder { Frames = { BitmapFrame.Create(SnapshotRenderer.Render(view, 1280, 800, 1)) } };
            using var file = File.Create(Path.Combine(folder, "photos-rail.png"));
            encoder.Save(file);
        }
    });

    private sealed class FakeDialogs : IDialogService
    {
        public string? Text { get; set; }
        public string? PickFolder(string title) => null;
        public bool Confirm(string heading, string message, IReadOnlyList<string> details, string confirmText) => true;
        public string? PromptRename(string heading, string currentName, string? extension, Func<string, RenamePreview> preview) => null;
        public string? PromptText(string heading, string message, string initial, string confirmText, IReadOnlyList<string> suggestions, Func<string, string?> validate) => Text;
    }
}
