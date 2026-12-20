using System.Globalization;
using System.IO;
using System.Net.Http;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using MediaShelf.App.Diagnostics;
using MediaShelf.App.Services;
using MediaShelf.App.ViewModels;
using MediaShelf.App.Views;
using MediaShelf.Core.Features;
using MediaShelf.Data;
using MediaShelf.Organizing;
using MediaShelf.Platform;
using MediaShelf.Reading;
using MediaShelf.Remote.Files;
using MediaShelf.Scanning;

namespace MediaShelf.Tests;

/// <summary>写真の地図の画面と、おすすめの写真の段。名前と場所はすべて作りもの。</summary>
[Collection(ViewCollection.Name)]
public sealed class PhotoMapPageTests : IDisposable
{
    private static readonly DateTime Now = new(2026, 12, 20, 3, 0, 0, DateTimeKind.Utc);

    private readonly TempDirectory _temp = new();
    private readonly LibraryService _library;
    private readonly FakeDialogs _dialogs = new();
    private readonly string _root;

    public PhotoMapPageTests()
    {
        var database = new CatalogDatabase(_temp.Combine("data", "library.db"));
        database.Migrate();
        var volumes = new FakeVolumeCatalog();
        volumes.Set("vol-e", _temp.Combine("E"));
        _root = DemoLibrary.Create(_temp.Combine("E"));
        _library = new LibraryService(new CatalogStore(database), volumes, new DirectoryWalker(new ZipInspector()))
        {
            UtcNow = () => Now,
            // 名前の「撮 2025-12-19 35.01 135.77」を、カメラの記録の代わりに読む（場所は、なければ付かない）
            PhotoReader = path => Path.GetFileNameWithoutExtension(path).Split(' ') is ["撮", var day, .. var rest]
                ? new(true, DateTime.Parse(day, CultureInfo.InvariantCulture).AddHours(10), rest is [var lat, var lon, ..] ? new GeoPoint(double.Parse(lat, CultureInfo.InvariantCulture), double.Parse(lon, CultureInfo.InvariantCulture)) : null) : default,
        };
        Add("撮 2024-07-12 35.01 135.77 a", "撮 2024-07-13 35.02 135.76 b", "撮 2025-12-19 43.06 141.35 c", "撮 2026-11-02 26.21 127.68 d", "撮 2026-11-03");
        _library.AddRoot(_root);
        Scan();
    }

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        _temp.Dispose();
    }

    private void Add(params IEnumerable<string> names)
    {
        foreach (var name in names)
        {
            var path = Path.Combine(_root, "60_picture", "旅", name + ".jpg");
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, name);
        }
    }

    private void Scan()
    {
        _library.ScanRoot(_library.GetRoots().Single());
        _library.ReadPhotos(_library.FindUnreadPhotos());
    }

    private async Task<ShellViewModel> OpenMap(bool map = true)
    {
        var shell = new ShellViewModel(_library, new ShellFileOpener(_ => null), _dialogs);
        shell.SetFeature(Feature.Collections, true);
        shell.SetFeature(Feature.PhotoMap, map);
        shell.Reload();
        shell.SelectedNav = shell.NavItems.First(n => n.IsPhotoMap);
        await shell.PhotoMapLoading;
        return shell;
    }

    private static string[] Shown(ShellViewModel shell) => [.. shell.PhotoRangeRows.SelectMany(r => r.Rows).Select(r => r.Title.Split(' ')[^1])];

    [Fact]
    public async Task Places_AreListed_WhenTheMapIsOff()
    {
        var shell = await OpenMap(map: false);
        Assert.Equal(["流れ", "場所"], shell.PageTabs.Select(t => t.Text));
        Assert.Equal(ShellViewModel.PhotosLabel, shell.SidebarNav?.Label);
        Assert.Equal("場所のある写真 4 枚（場所のないもの 1 枚は出しません）", shell.PhotoMapText);
        Assert.Equal([("京都府", 2), ("沖縄県", 1), ("北海道", 1)], shell.PhotoAreas.Select(a => (a.Name, a.Count)).OrderByDescending(a => a.Count).ThenByDescending(a => a.Name, StringComparer.Ordinal));
        Assert.Equal(["d", "c", "b", "a"], Shown(shell));

        shell.ShowPhotoPlaceCommand.Execute(shell.PhotoAreas.Single(a => a.Name == "京都府").Places.Single());
        Assert.Equal(("京都府 京都市", "2 枚・2024年"), (shell.PhotoRangeTitle, shell.PhotoRangeText));
        Assert.Equal(["b", "a"], Shown(shell));

        Assert.True(shell.SetFeature(Feature.PhotoMap, true));
        Assert.Equal(["流れ", "地図"], shell.PageTabs.Select(t => t.Text));
    }

    [Fact]
    public async Task Period_NarrowsTheMap_AndTheMonthNeedsAYear()
    {
        var shell = await OpenMap();
        Assert.Equal(["すべての年", "2026年", "2025年", "2024年"], shell.PhotoMapYears);
        Assert.False(shell.CanPickPhotoMonth);
        shell.PhotoMapYear = "2024年";
        Assert.Equal(2, shell.PhotoMapPoints.Count);
        shell.PhotoMapMonth = "8月";
        Assert.Empty(shell.PhotoMapPoints);
        Assert.Equal("ありません", shell.PhotoRangeText);
        Assert.False(shell.CanCollectRange);
        shell.PhotoMapYear = "すべての年";
        Assert.Equal("すべての月", shell.PhotoMapMonth);
        Assert.Equal(4, shell.PhotoMapPoints.Count);
    }

    /// <summary>見えている範囲・押した丸の写真が右に出て、コレクションにできる。鍵を付けたら、地図にも出ない。</summary>
    [Fact]
    public void Map_ShowsTheRange_AndMakesACollection() => UiThread.Run(async () =>
    {
        var shell = await OpenMap();
        var page = new PhotoMapPage { DataContext = shell };
        UiThread.Layout(page, 1000, 600);
        var map = (PhotoMapView)page.FindName("Map");
        Assert.Null(map.Tiles); // テストでは外へ取りに行かない
        Assert.Equal(4, map.InRange().Count); // 初めは、すべて入る所
        Assert.Equal(4, Shown(shell).Length);
        Assert.Equal(3, map.Clusters.Count);

        map.Pick(map.Clusters[0]);
        Assert.Equal(("京都府 京都市", "b,a"), (shell.PhotoRangeTitle, string.Join(",", Shown(shell))));
        map.Pick(null);
        Assert.Equal(4, Shown(shell).Length);

        var zoom = map.Zoom;
        UiThread.Layout(page, 2200, 1600);
        Assert.True(map.Zoom > zoom); // 自分で動かすまでは、画面の大きさに合わせ直す

        map.GoTo(MapMath.ToMap(43.06, 141.35), 10);
        map.ZoomBy(+1);
        Assert.Equal(["c"], Shown(shell));
        Assert.Equal("北海道 札幌市", shell.PhotoRangeTitle);

        _dialogs.Text = "架空の北";
        await shell.CollectRangeCommand.ExecuteAsync(null);
        var made = Assert.Single(_library.ListCollections());
        Assert.Equal(("架空の北", 1), (made.Name, made.Count));
        _library.LockCollection(made.Id, "1234");
        shell.Reload();
        await shell.PhotoMapLoading;
        Assert.Equal(3, shell.PhotoMapPoints.Count);
        Assert.Equal(11, map.Zoom); // 読み直しても、見ていた所のまま
    });

    /// <summary>届いた絵が、地図の升目に並ぶ（絵は作りもの。外へはつながない）。見えている所の絵だけを頼む。</summary>
    [Fact]
    public void Map_DrawsTheTiles_ThatAreOnTheScreen() => UiThread.Run(async () =>
    {
        var server = new TileServer();
        using var tiles = new MapTiles(_temp.Combine("tiles"), server);
        var shell = await OpenMap();
        var page = new PhotoMapPage { DataContext = shell };
        ((PhotoMapView)page.FindName("Map")).Tiles = tiles;
        var host = new Border { Child = page, Background = (Brush)page.FindResource("BgBrush") };
        UiThread.Layout(host, 1000, 600);
        SnapshotRenderer.Render(host, 1000, 600, 1);
        var map = (PhotoMapView)page.FindName("Map");
        for (var i = 0; i < 1500 && (map.TileCount == 0 || map.TileCount < server.Asked.Count); i++)
            await Task.Delay(10); // 全部の絵が届くまで
        Assert.InRange(server.Asked.Count, 4, 20); // 600×500 ほどの地図に、256 の絵
        Assert.Single(server.Asked.Select(p => p.Split('/')[1]).Distinct()); // ほかの拡大率は頼まない
        var picture = SnapshotRenderer.Render(host, 1000, 600, 1);
        if (Environment.GetEnvironmentVariable("MEDIASHELF_TEST_SHOTS") is { Length: > 0 } folder)
        {
            var encoder = new PngBitmapEncoder { Frames = { BitmapFrame.Create(picture) } };
            using var file = File.Create(Path.Combine(folder, "map-tiles.png"));
            encoder.Save(file);
        }
    });

    /// <summary>番号を書いた絵を返す。</summary>
    private sealed class TileServer : HttpMessageHandler
    {
        public List<string> Asked { get; } = [];
        public int Sent;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsolutePath;
            lock (Asked)
                Asked.Add(path);
            var parts = path.Trim('/').Split('/', '.');
            using var bitmap = new SkiaSharp.SKBitmap(256, 256);
            using (var canvas = new SkiaSharp.SKCanvas(bitmap))
            using (var paint = new SkiaSharp.SKPaint { Color = new(0xB0, 0xC8, 0xD8) })
            {
                canvas.Clear((int.Parse(parts[1]) + int.Parse(parts[2])) % 2 == 0 ? new SkiaSharp.SKColor(0xF2, 0xEF, 0xE9) : new SkiaSharp.SKColor(0xDD, 0xE8, 0xD2));
                canvas.DrawLine(0, 0, 256, 256, paint);
            }
            using var data = bitmap.Encode(SkiaSharp.SKEncodedImageFormat.Png, 100);
            Interlocked.Increment(ref Sent);
            return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK) { Content = new ByteArrayContent(data.ToArray()) });
        }
    }

    [Fact]
    public async Task Recommend_HasThisDay_AndOffersTrips()
    {
        Add(Enumerable.Range(0, 22).Select(i => $"撮 2025-03-{(i < 10 ? 21 : 22)} 34.69 135.50 旅{i:00}"));
        Scan();
        var shell = new ShellViewModel(_library, new ShellFileOpener(_ => null), _dialogs);
        foreach (var feature in (Feature[])[Feature.Recommend, Feature.Photos, Feature.Collections])
            shell.SetFeature(feature, true);
        shell.Reload(); // メディアは隠したまま（写真の流れと同じく、写真の段は出る）
        shell.SelectedNav = shell.NavItems.First(n => n.IsRecommend);
        await shell.RecommendLoading;
        var memories = shell.Recommendations.First();
        Assert.Equal(("1年前の今日", "2025年"), (memories.Title, Assert.Single(memories.Tiles).Badge));
        var trip = Assert.Single(shell.Recommendations.Single(r => r.Key == ShellViewModel.TripsShelf).Tiles);
        Assert.Equal(("2025年3月 大阪市", "2025年3月\n大阪市 22 枚"), (trip.Name, trip.Badge));

        // 「これを出さない」は、まとまりの写真を全部。Ctrl+Z で、また提案する
        await shell.HideRecommendedCommand.ExecuteAsync(trip);
        await shell.RecommendLoading;
        Assert.DoesNotContain(shell.Recommendations, r => r.Key == ShellViewModel.TripsShelf);
        await shell.UndoCommand.ExecuteAsync(null);
        await shell.RecommendLoading;
        Assert.Contains(shell.Recommendations, r => r.Key == ShellViewModel.TripsShelf);

        _dialogs.Text = null; // 「キャンセル」なら、そのまま
        await shell.OpenRecommendedCommand.ExecuteAsync(trip);
        Assert.Empty(_library.ListCollections());
        _dialogs.Text = "架空の旅";
        await shell.OpenRecommendedCommand.ExecuteAsync(trip);
        await shell.RecommendLoading;
        Assert.Equal(22, Assert.Single(_library.ListCollections()).Count);
        Assert.DoesNotContain(shell.Recommendations, r => r.Key == ShellViewModel.TripsShelf); // もう提案しない

        // 市町村が分かれているまとまりは、都道府県の名前
        Add(Enumerable.Range(0, 20).Select(i => $"撮 2025-05-02 {(i % 2 == 0 ? "26.21 127.68" : "26.33 127.80")} 島{i:00}"));
        Scan();
        shell.Reload();
        await shell.RecommendLoading;
        Assert.Equal("2025年5月 沖縄県", Assert.Single(shell.Recommendations.Single(r => r.Key == ShellViewModel.TripsShelf).Tiles).Name);

        shell.SetFeature(Feature.Photos, false);
        shell.SelectedNav = shell.NavItems.First(n => n.IsHome);
        shell.SelectedNav = shell.NavItems.First(n => n.IsRecommend);
        await shell.RecommendLoading;
        Assert.DoesNotContain(shell.Recommendations, r => r.Key == ShellViewModel.MemoriesShelf);
    }

    private sealed class FakeDialogs : IDialogService
    {
        public string? Text { get; set; }
        public string? PickFolder(string title) => null;
        public bool Confirm(string heading, string message, IReadOnlyList<string> details, string confirmText) => true;
        public string? PromptRename(string heading, string currentName, string? extension, Func<string, RenamePreview> preview) => null;
        public string? PromptText(string heading, string message, string initial, string confirmText, IReadOnlyList<string> suggestions, Func<string, string?> validate) => Text;
    }
}
