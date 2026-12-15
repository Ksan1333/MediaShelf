using System.Net;

namespace MediaShelf.Collecting.Tests;

/// <summary>コミケの配置図と、データの置き場所（2026-12-15）。配置図・サークルは架空。</summary>
public class ComikeFilesTests
{
    const string Map = """
        {"vb":[10,20,1000,800],"S":20,"L":28,"area":"東",
         "c":[[100,100,20,60,"ア",1,1,-1,0,""],[130,100,60,20,"ア",2,0,1,1,"3"]],
         "lab":[[90,90,52,"ア"]],"dk":[[[0,0],[10,0],[10,10]],[[[20,20],[30,20],[30,30]],[[22,22],[24,22],[24,24]]]],"gy":[],
         "ln":[[2.5,[[1,2],[3,4]]]],"wc":[[500,400,"f"]]}
        """;

    [Fact]
    public void 配置図を読む()
    {
        var map = ComikeMap.Parse(Map);
        Assert.Equal(new(10, 20, 1000, 800), map.View);
        Assert.Equal(2, map.Desks.Count);
        Assert.Equal("ア", map.Labels.Single().Text);
        Assert.Equal([1, 2], map.Buildings.Select(b => b.Count)); // 輪が 1 つの建物と、穴のある建物
        Assert.Equal(2.5, map.Lines.Single().Width);
        Assert.Equal("f", map.Toilets.Single().Text);
        Assert.Throws<FormatException>(() => ComikeMap.Parse("{}"));
    }

    [Fact]
    public void 場所から机の四角を探す_aとbは半分_向きと使わない日に従う()
    {
        var map = ComikeMap.Parse(Map);
        MapRect? At(string place, int day) => map.Find(ComikePlace.Parse(place)!, day);
        // 上下に並び、b が上
        Assert.Equal(new MapRect(100, 130, 20, 30), At("東ア01a", 1));
        Assert.Equal(new MapRect(100, 100, 20, 30), At("東ア01b", 1));
        Assert.Equal(new MapRect(100, 100, 20, 60), At("東ア01ab", 1));
        // 左右に並び、a が左。3 日目は置かない
        Assert.Equal(new MapRect(130, 100, 30, 20), At("東ア02a", 2));
        Assert.Equal(new MapRect(160, 100, 30, 20), At("東ア02b", 2));
        Assert.Null(At("東ア02a", 3));
        Assert.Null(At("東イ01a", 1));
    }

    sealed class Site(Func<string, (HttpStatusCode, string)> answer) : HttpMessageHandler
    {
        public List<string> Urls { get; } = [];
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Urls.Add(request.RequestUri!.ToString());
            var (code, body) = answer(request.RequestUri.AbsolutePath);
            return Task.FromResult(new HttpResponseMessage(code) { Content = new StringContent(body) });
        }
    }

    static string Circles(string place, int id) => $$"""{"genres":["東方Project"],"origins":[],"rows":[[{{id}},"架空の店","","{{place}}",0,0,0,[],0,0]]}""";

    static (HttpStatusCode, string) Answer(string path) => path.Contains("/maps/") ? (HttpStatusCode.OK, Map)
        : (HttpStatusCode.OK, Circles("東ア01a", Math.Abs(path.GetHashCode()) % 100_000 + 1));

    [Fact]
    public async Task コミケラボから1回だけ取って置いておく()
    {
        using var db = new TestDb();
        var site = new Site(Answer);
        var files = new ComikeFiles(Path.Combine(db.Folder, "comike"), "C109", site);
        Assert.False(files.HasData);
        Assert.Null(files.FetchedAt);
        Assert.Null(files.LoadMap("east123"));
        Assert.Empty(files.LoadCircles());

        await files.FetchAsync(refresh: false, null, CancellationToken.None);

        Assert.True(files.HasData);
        Assert.NotNull(files.FetchedAt);
        Assert.Equal(4 + 12, site.Urls.Count); // 配置図 4 枚と、3 日 × 4 ホールの一覧
        Assert.All(site.Urls, u => Assert.StartsWith("https://comicmarket-labo.com/data/", u));
        Assert.Equal(2, files.LoadMap("east123")!.Desks.Count);
        Assert.Equal(12, files.LoadCircles().Count);
        Assert.Equal([1, 1, 1, 1, 2, 2, 2, 2, 3, 3, 3, 3], files.LoadCircles().Select(c => c.Day));

        // 2 回目は取りに行かない。取り直すときだけ全部
        await files.FetchAsync(refresh: false, null, CancellationToken.None);
        Assert.Equal(16, site.Urls.Count);
        await files.FetchAsync(refresh: true, null, CancellationToken.None);
        Assert.Equal(32, site.Urls.Count);
    }

    [Fact]
    public async Task 取り直しに失敗しても前のファイルを残す()
    {
        using var db = new TestDb();
        var root = Path.Combine(db.Folder, "comike");
        await new ComikeFiles(root, "C109", new Site(Answer)).FetchAsync(false, null, CancellationToken.None);

        await Assert.ThrowsAsync<FormatException>(() => new ComikeFiles(root, "C109", new Site(_ => (HttpStatusCode.OK, "<html>"))).FetchAsync(true, null, CancellationToken.None));
        await Assert.ThrowsAsync<HttpRequestException>(() => new ComikeFiles(root, "C109", new Site(_ => (HttpStatusCode.NotFound, ""))).FetchAsync(true, null, CancellationToken.None));

        var files = new ComikeFiles(root, "C109");
        Assert.True(files.HasData);
        Assert.Equal(2, files.LoadMap("east123")!.Desks.Count);
        Assert.Equal(12, files.LoadCircles().Count);
    }
}
