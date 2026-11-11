namespace MediaShelf.Collecting.Tests;

public class SortingAndDateTests
{
    const string R34 = Sources.Rule34Video;
    const string Hitomi = Sources.Hitomi;

    [Fact]
    public void 公式順位付きの取込は元順位を保持する()
    {
        using var db = new TestDb();
        var ranked = new[] { 3, 1, 2 }.Select((rank, n) => new CandidateInput
            { Source = R34, ExternalId = (100 + n).ToString(), OriginalRank = rank }).ToList();
        db.Store.Import(ranked, rankContext: "Top rated 2026-11-05");
        db.Store.Import([TestDb.Candidate(R34, 200)]); // 順位なし
        var b = db.Store.OpenBatch(new ReviewQuery(R34, ReviewFilter.Unreviewed, SortKey.OriginalRank));
        Assert.Equal(["101", "102", "100", "200"], b.Items.Select(i => i.ExternalId));
        Assert.Equal("Top rated 2026-11-05", b.Items[0].RankContext);
        Assert.Null(b.Items[3].OriginalRank);
    }

    [Fact]
    public void 欠損値は0扱いせず末尾に並ぶ()
    {
        using var db = new TestDb();
        db.Store.Import([TestDb.Candidate(R34, 1, views: null), TestDb.Candidate(R34, 2, views: 0), TestDb.Candidate(R34, 3, views: 10)]);
        var b = db.Store.OpenBatch(new ReviewQuery(R34, ReviewFilter.Unreviewed, SortKey.MostViewed));
        Assert.Equal(["3", "2", "1"], b.Items.Select(i => i.ExternalId));
        Assert.Null(b.Items[2].Views);
    }

    [Fact]
    public void ランダム順は同じシードなら同じ順で固定される()
    {
        using var db = new TestDb();
        db.Store.Import(Enumerable.Range(1, 40).Select(i => TestDb.Candidate(R34, i)));
        var q = new ReviewQuery(R34, ReviewFilter.Unreviewed, SortKey.Random, 40) { Seed = 42 };
        var a = db.Store.OpenBatch(q).Items.Select(i => i.ExternalId).ToList();
        var b = db.Store.OpenBatch(q).Items.Select(i => i.ExternalId).ToList();
        var other = db.Store.OpenBatch(q with { Seed = 7 }).Items.Select(i => i.ExternalId).ToList();
        Assert.Equal(a, b);
        Assert.NotEqual(a, other);
    }

    [Fact]
    public void 日本時間の日付境界と日時不明を分ける_未選択は取得しない()
    {
        using var db = new TestDb();
        var csv = """
            url,added_at
            https://hitomi.la/galleries/1.html,2026-11-05T23:59:59+09:00
            https://hitomi.la/galleries/2.html,2026-11-06T00:00:00+09:00
            https://hitomi.la/galleries/3.html,
            https://hitomi.la/galleries/4.html,2026-11-05T15:00:00Z
            https://hitomi.la/galleries/5.html,2026-11-05 10:00
            """;
        var parsed = CandidateParser.ParseCsv(csv);
        Assert.Empty(parsed.Errors);
        db.Store.Import(parsed.Items);

        string[] Ids(ReviewQuery q) => db.Store.OpenBatch(q).Items.Select(i => i.ExternalId).Order().ToArray();
        var q = new ReviewQuery(Hitomi, ReviewFilter.Unreviewed, SortKey.Newest);
        Assert.Equal(["1"], Ids(q with { Day = new DateOnly(2026, 11, 5) }));
        Assert.Equal(["2", "4"], Ids(q with { Day = new DateOnly(2026, 11, 6) }));
        Assert.Equal(["3", "5"], Ids(q with { UnknownDateOnly = true }));
        var day = db.Store.OpenBatch(q with { Day = new DateOnly(2026, 11, 5) });
        Assert.Equal(2, day.UnknownDateCount);
        Assert.Equal("2026-11-05 10:00", db.Store.GetItem(Hitomi, "5")!.AddedAtRaw); // 時差のない値は変換しない

        db.Store.Confirm(day.Id, []);
        Assert.Equal(0, db.Count(Hitomi, ReviewFilter.ManualPending));
    }
}
