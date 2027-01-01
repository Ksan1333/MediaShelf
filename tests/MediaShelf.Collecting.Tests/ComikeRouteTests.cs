namespace MediaShelf.Collecting.Tests;

/// <summary>回る順（Go の web/js/comike-route.js と同じ図・同じ答え。変えるときは tools/go-mock/check.mjs も直す）。</summary>
public class ComikeRouteTests
{
    /// <summary>架空の図：4 つの島（机 2 列 × 8 台。4 台目のあとに短い切れ目）と、真ん中の壁。</summary>
    static readonly ComikeMap Map = new(new(0, 0, 1000, 700), 20,
        [.. from b in Enumerable.Range(0, 4) from n in Enumerable.Range(0, 16)
            select new ComikeDesk(new(150 + b * 200 + (n > 7 ? 20 : 0), 100 + n % 8 * 56 + (n % 8 > 3 ? 30 : 0), 20, 56), "ABCD"[b].ToString(), n + 1, true, false, false, "")],
        [], [[[new(500, 0), new(530, 0), new(530, 420), new(500, 420)]]], [], [], []);

    static MapRect At(int block, int number) => Map.Desks[block * 16 + number - 1].Rect;

    static readonly ComikeStop[] Stops =
        [new(1, At(0, 2), 2), new(2, At(3, 10), 3), new(3, At(1, 12), 1), new(4, At(0, 15), 3), new(5, At(2, 5), 2), new(6, At(1, 3), 1), new(7, At(3, 1), 2)];

    /// <summary>並べ方だけを決めて並べる。</summary>
    static IReadOnlyList<ComikeLeg> Route(ComikeStop[] stops, MapRect? from = null, long? first = null, bool mustFirst = true) =>
        ComikeRoute.Plan(Map, 1, stops, new() { From = from, First = first, Order = mustFirst ? ComikeRouteOrder.MustFirst : ComikeRouteOrder.Near }).Legs;

    static string Show(IReadOnlyList<ComikeLeg> legs) => string.Join(' ', legs.Select(l => $"{l.Id}:{(l.Meters is { } m ? m : "-")}:{l.Path.Count}"));

    [Fact]
    public void Route_GoesAlongTheAisles_FromNearToFar()
    {
        var legs = Route(Stops, mustFirst: false);
        Assert.Equal("2:-:0 7:5:4 5:17:4 3:10:5 6:13:4 4:13:3 1:17:4", Show(legs));
        Assert.Equal([new(795, 185), new(795, 95), new(745, 95), new(745, 125)], legs[1].Path);
        // 線は、机の上と壁を通らない
        Assert.All(legs.SelectMany(l => l.Path.Zip(l.Path.Skip(1))), s =>
            Assert.DoesNotContain(Map.Desks.Select(d => d.Rect).Append(new(500, 0, 30, 420)), r =>
                Math.Max(s.First.X, s.Second.X) > r.X && Math.Min(s.First.X, s.Second.X) < r.X + r.Width && Math.Max(s.First.Y, s.Second.Y) > r.Y && Math.Min(s.First.Y, s.Second.Y) < r.Y + r.Height));
    }

    [Fact]
    public void Route_TakesTheFavoritesFirst_AndGoesOnFromWhereYouAre()
    {
        Assert.Equal("2:-:0 4:35:5 1:17:4 6:14:5 3:13:4 5:10:4 7:17:5", Show(Route(Stops)));
        Assert.Equal("5:9:4 3:10:5 6:13:4 4:13:3 1:17:4 7:30:5 2:5:4", Show(Route(Stops, At(2, 16), mustFirst: false)));
        Assert.Equal("1:29:4 4:17:4 6:13:3 3:13:4 5:10:4 7:17:5 2:5:4", Show(Route(Stops, At(2, 16), first: 1, mustFirst: false)));
    }

    static string Show(ComikeRouteOptions options)
    {
        var r = ComikeRoute.Plan(Map, 1, Stops, options);
        return $"{Show(r.Legs)} > {(r.Goal?.Meters is { } goal ? goal : "-")} = {r.Meters} {r.MustMeters}";
    }

    [Fact]
    public void Route_StartsAndEndsWhereYouChose_AndTellsHowFar()
    {
        MapRect door = new(60, 650, 0, 0), exit = new(960, 60, 0, 0);
        Assert.Equal("2:-:0 7:5:4 5:17:4 3:10:5 6:13:4 4:13:3 1:17:4 > - = 75 58", Show(new ComikeRouteOptions { Order = ComikeRouteOrder.Near })); // ◎は 4 までで終わる
        Assert.Equal("4:9:3 2:35:4 7:5:4 5:17:4 3:10:5 6:13:4 1:14:4 > - = 103 44", Show(new ComikeRouteOptions { From = door }));
        Assert.Equal("4:9:3 1:17:4 6:14:5 3:13:4 5:10:4 7:17:5 2:5:4 > 9 = 94 85", Show(new ComikeRouteOptions { From = door, Goal = exit, Order = ComikeRouteOrder.Near }));
    }

    [Fact]
    public void Route_GoesByMark_AndMayTakeTheWideAisles()
    {
        Assert.Equal("2:-:0 4:35:5 1:17:4 5:28:6 7:17:5 6:25:4 3:13:4 > - = 135 35", Show(new ComikeRouteOptions { Order = ComikeRouteOrder.ByMark }));
        Assert.Equal("4:9:3 1:17:4 6:14:5 3:13:4 5:10:4 7:17:5 2:5:4 > - = 85 85", Show(new ComikeRouteOptions { From = new(60, 650, 0, 0), Order = ComikeRouteOrder.Near, Wide = true }));
    }

    [Fact]
    public void Route_FollowsYourOwnOrder_AndPutsNewPlacesWhereTheyAreNear()
    {
        Assert.Equal("2:-:0 7:5:4 5:17:4 3:10:5 6:13:4 1:14:4 4:17:4 > - = 76 76", Show(new ComikeRouteOptions { Manual = [7, 1, 99, 4] })); // 99 は、もうない
        Assert.Equal("2:21:4 7:5:4 5:17:4 3:10:5 6:13:4 1:14:4 4:17:4 > 9 = 106 97", Show(new ComikeRouteOptions { Manual = [7, 1, 4], From = At(2, 16), Goal = new(60, 650, 0, 0) }));
    }

    [Fact]
    public void Route_IsEmptyWithoutPlaces_AndOnePlaceHasNoLine()
    {
        Assert.Empty(Route([]));
        Assert.Equal("3:-:0", Show(Route([Stops[2]])));
        Assert.Equal("3:0:2", Show(Route([Stops[2]], At(1, 12))));
    }

    [Theory]
    [InlineData("wide", "1", true)]
    [InlineData("must", "3", true)]
    [InlineData("must", "2", false)]
    [InlineData("start:1:e1", "60,650.5", true)]
    [InlineData("goal:2:east123", "-3.25,0", true)]
    [InlineData("start:1:e1", "60", false)]
    [InlineData("start:1:e1", "60,650,7", false)]
    [InlineData("order:1:e1", "7 1 4", true)]
    [InlineData("order:1:e1", "7  1", false)]
    [InlineData("first:1:e1", "7 1", false)]
    [InlineData("halls:1", "east123 west12", true)]
    [InlineData("halls:1", "東 西", false)]
    [InlineData("twice:1", "1", true)]
    [InlineData("twice:1", "0", false)]
    [InlineData("way:east123:west12", "連絡ブリッジを渡る", true)]
    [InlineData("way:east123:west12", "1 行目\n2 行目", false)]
    [InlineData("way:east123", "片方だけ", false)]
    public void Plan_ChecksWhatComesFromThePhone(string key, string value, bool ok) => Assert.Equal(ok, ComikePlan.IsValid(key, value));

    [Fact]
    public void Plan_AcceptsOnlyKnownNames()
    {
        Assert.True(ComikePlan.IsValid("first:2:east123", "18000001") && ComikePlan.IsValid("first:2:east123", "") && ComikePlan.IsValid("must", "0") && ComikePlan.IsValid("must", ""));
        Assert.False(ComikePlan.IsValid("first:2:east123", "多め") || ComikePlan.IsValid("first:2:east123", new string('1', 17)) || ComikePlan.IsValid("other", "1") || ComikePlan.IsValid("must\n", "0") || ComikePlan.IsValid("must", "1")
            || ComikePlan.IsValid("budget:1", "40000") || ComikePlan.IsValid("items", "水")); // なくした「準備」（前の版のスマホから届くことがある）
        using var db = new TestDb();
        db.Store.SetComikePlan("C109", "first:1:e1", "18000001");
        db.Store.SetComikePlan("C109", "first:1:e1", "18000002");
        db.Store.SetComikePlan("C109", "must", "0");
        db.Store.SetComikePlan("C109", "must", " ");
        Assert.Equal([new("first:1:e1", "18000002")], db.Store.GetComikePlan("C109")); // 空なら行ごと消す
        Assert.Empty(db.Store.GetComikePlan("C110"));
    }
}
