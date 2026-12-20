using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using MediaShelf.App.Services;
using MediaShelf.Organizing;

namespace MediaShelf.Tests;

/// <summary>写真の地図の計算・地名・地図の絵の取り方（外へはつながない）。</summary>
public sealed class MapTests : IDisposable
{
    private readonly TempDirectory _temp = new();

    public void Dispose() => _temp.Dispose();

    [Fact]
    public void Points_AreOnTheMap_WhereTheyShouldBe()
    {
        var center = MapMath.ToMap(0, 0);
        Assert.Equal(0.5, center.X, 6);
        Assert.Equal(0.5, center.Y, 6);
        var (tokyo, osaka) = (MapMath.ToMap(35.68, 139.76), MapMath.ToMap(34.69, 135.50));
        Assert.Equal((909, 403), ((int)(tokyo.X * 1024), (int)(tokyo.Y * 1024))); // 拡大率 10 のタイルの番号
        Assert.True(osaka.X < tokyo.X && osaka.Y > tokyo.Y); // 西は左、南は下
    }

    [Fact]
    public void Near_PhotosAreOneCircle_AndComeApart_WhenCloser()
    {
        MapPoint[] points = [MapMath.ToMap(35.680, 139.760), MapMath.ToMap(35.690, 139.770), MapMath.ToMap(34.69, 135.50)];
        var far = MapMath.Cluster(points, 5);
        Assert.Equal([2, 1], far.Select(c => c.Items.Count));
        Assert.Equal(3, MapMath.Cluster(points, 15).Count);
        Assert.Single(MapMath.Cluster(points, 2));
        Assert.Equal([0, 1, 2], MapMath.Cluster(points, 2).SelectMany(c => c.Items).Order());
    }

    /// <summary>どの拡大率でも、丸どうしは重なりきらず、写真は 1 枚もなくならない。</summary>
    [Fact]
    public void Circles_KeepEveryPhoto_AndStayApart()
    {
        var random = new Random(7);
        MapPoint[] points = [.. Enumerable.Range(0, 3000).Select(_ => MapMath.ToMap(30 + random.NextDouble() * 14, 130 + random.NextDouble() * 14))];
        for (var zoom = MapMath.MinZoom; zoom <= 12; zoom++)
        {
            var clusters = MapMath.Cluster(points, zoom);
            Assert.Equal(points.Length, clusters.SelectMany(c => c.Items).Distinct().Count());
            var world = MapMath.WorldSize(zoom);
            for (var i = 0; i < Math.Min(clusters.Count, 200); i++)
                for (var j = 0; j < i; j++)
                    Assert.False(Math.Abs(clusters[i].X - clusters[j].X) * world < 45 && Math.Abs(clusters[i].Y - clusters[j].Y) * world < 45);
        }
    }

    [Fact]
    public void Fit_ShowsEveryPhoto()
    {
        MapPoint[] points = [MapMath.ToMap(43.06, 141.35), MapMath.ToMap(26.21, 127.68)];
        var (center, zoom) = MapMath.Fit(points, 600, 500);
        Assert.All(points, p => Assert.True(Math.Abs(p.X - center.X) * MapMath.WorldSize(zoom) < 300 && Math.Abs(p.Y - center.Y) * MapMath.WorldSize(zoom) < 250));
        Assert.Equal(15, MapMath.Fit([points[0]], 600, 500).Zoom); // 1 か所だけなら、近くまで
        Assert.Equal(5, MapMath.Fit([], 600, 500).Zoom);
    }

    [Theory]
    [InlineData(35.0116, 135.7681, "京都府 京都市")]
    [InlineData(35.6595, 139.7005, "東京都 渋谷区")]
    [InlineData(43.0621, 141.3544, "北海道 札幌市")]
    [InlineData(26.2124, 127.6809, "沖縄県 那覇市")]
    [InlineData(48.8566, 2.3522, "フランス パリ")]
    public void Places_HaveTheirNames(double latitude, double longitude, string name) =>
        Assert.Equal(name, PlaceNames.Shared.Find(latitude, longitude)?.Text);

    [Fact]
    public void FarFromAnywhere_HasNoName()
    {
        Assert.Null(PlaceNames.Shared.Find(0.5, -160)); // 太平洋の真ん中
        Assert.Null(PlaceNames.Shared.Find(-89, 179.9));
    }

    // ───────────── 地図の絵 ─────────────

    private sealed class Server(Func<HttpRequestMessage, HttpResponseMessage> answer) : HttpMessageHandler
    {
        public List<HttpRequestMessage> Asked { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            lock (Asked)
                Asked.Add(request);
            return Task.FromResult(answer(request));
        }
    }

    private static HttpResponseMessage Tile(byte mark, TimeSpan age)
    {
        var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent([mark]) };
        response.Headers.CacheControl = new CacheControlHeaderValue { MaxAge = age };
        response.Headers.ETag = new EntityTagHeaderValue("\"a\"");
        return response;
    }

    [Fact]
    public async Task Tiles_AreKept_UntilTheyExpire_ThenChecked()
    {
        var now = new DateTimeOffset(2026, 12, 20, 0, 0, 0, TimeSpan.Zero);
        var server = new Server(r => r.Headers.IfNoneMatch.Count > 0 ? new HttpResponseMessage(HttpStatusCode.NotModified) { Headers = { CacheControl = new CacheControlHeaderValue { MaxAge = TimeSpan.FromDays(2) } } } : Tile(1, TimeSpan.FromDays(1)));
        using var tiles = new MapTiles(_temp.Combine("tiles"), server, () => now);
        Assert.Equal([1], await tiles.GetAsync(3, 4, 5, () => true));
        Assert.Equal([1], await tiles.GetAsync(3, 4, 5, () => true));
        var first = Assert.Single(server.Asked); // 2 回目は手元のもの
        Assert.Equal("https://tile.openstreetmap.org/3/4/5.png", first.RequestUri!.ToString());
        Assert.StartsWith("MediaShelf/", first.Headers.UserAgent.ToString());
        Assert.Null(first.Headers.Referrer);
        Assert.True(first.Headers.CacheControl is null);

        now += TimeSpan.FromDays(1.5);
        Assert.Equal([1], await tiles.GetAsync(3, 4, 5, () => true));
        Assert.Equal("\"a\"", server.Asked[1].Headers.IfNoneMatch.Single().ToString());
        now += TimeSpan.FromDays(1);
        Assert.Equal([1], await tiles.GetAsync(3, 4, 5, () => true)); // 変わっていないと言われたので、あと 2 日は手元のもの
        Assert.Equal(2, server.Asked.Count);
    }

    /// <summary>断られたら休み、その間は手元の古いものを出す。画面から出た所は取らない。</summary>
    [Fact]
    public async Task Tiles_Rest_WhenRefused()
    {
        var now = new DateTimeOffset(2026, 12, 20, 0, 0, 0, TimeSpan.Zero);
        var refuse = false;
        var server = new Server(_ => refuse ? new HttpResponseMessage(HttpStatusCode.TooManyRequests) : Tile(2, TimeSpan.FromHours(1)));
        using var tiles = new MapTiles(_temp.Combine("tiles"), server, () => now);
        Assert.Null(await tiles.GetAsync(1, 0, 0, () => false));
        Assert.Empty(server.Asked);
        await tiles.GetAsync(1, 0, 0, () => true);
        (refuse, now) = (true, now.AddHours(2));
        Assert.Equal([2], await tiles.GetAsync(1, 0, 0, () => true));
        Assert.True(tiles.IsResting);
        Assert.Null(await tiles.GetAsync(1, 1, 1, () => true));
        Assert.Equal(2, server.Asked.Count);
        (refuse, now) = (false, now.AddMinutes(6));
        Assert.Equal([2], await tiles.GetAsync(1, 1, 1, () => true));
    }

    [Fact]
    public async Task Tiles_OldOnesGo_WhenThereAreTooMany()
    {
        var folder = _temp.Combine("tiles");
        using var tiles = new MapTiles(folder, new Server(_ => Tile(3, TimeSpan.FromDays(1))));
        for (var i = 0; i < 10; i++)
        {
            await tiles.GetAsync(5, i, 0, () => true);
            File.SetLastWriteTimeUtc(Path.Combine(folder, "5", $"{i}", "0.png"), new DateTime(2026, 1, 1 + i));
        }
        tiles.Trim(most: 10, to: 4); // 1 枚 1 バイト。上限ちょうどなら消さない
        Assert.Equal(10, Directory.GetFiles(folder, "*.png", SearchOption.AllDirectories).Length);
        tiles.Trim(most: 9, to: 4);
        Assert.Equal(["6", "7", "8", "9"], Directory.GetFiles(folder, "*.png", SearchOption.AllDirectories).Select(f => Path.GetFileName(Path.GetDirectoryName(f)!)).Order());
        Assert.Equal(4, Directory.GetFiles(folder, "*.txt", SearchOption.AllDirectories).Length);
    }
}
