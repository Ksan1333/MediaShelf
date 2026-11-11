using Microsoft.Data.Sqlite;

namespace MediaShelf.Collecting.Tests;

public class CreatorReviewTests
{
    static AccountRef A(string url) => CreatorAccounts.Parse(url)!;

    static CreatorSummary C(long id, string name, params string[] urls) =>
        new(id, name, null, null, false, [], urls.Select(A).ToList(), 0, 0, DateTimeOffset.UnixEpoch);

    [Fact]
    public void 確認済みの印を付け外しでき_一覧に出る()
    {
        using var db = new TestDb();
        var id = db.Store.SaveCreator(null, new CreatorDraft("作者A", null, null, false, ["AI追加"], []));
        Assert.False(db.Store.GetCreators().Single().Checked);
        db.Store.SetCreatorChecked(id, true);
        Assert.True(db.Store.GetCreators().Single().Checked);
        db.Store.SetCreatorChecked(id, false);
        Assert.False(db.Store.GetCreators().Single().Checked);
    }

    [Fact]
    public void 確認済みの列を足したときは_AIで足した作者以外を確認済みにする()
    {
        using var db = new TestDb();
        db.Store.SaveCreator(null, new CreatorDraft("自分で登録", null, null, false, ["絵師"], []));
        db.Store.SaveCreator(null, new CreatorDraft("AIで登録", null, null, false, ["AI追加"], []));
        var path = Path.Combine(db.Folder, "test.db");
        using (var c = new SqliteConnection($"Data Source={path}"))
        {
            c.Open();
            using var cmd = c.CreateCommand();
            cmd.CommandText = "ALTER TABLE creator DROP COLUMN checked_at";
            cmd.ExecuteNonQuery();
        }
        SqliteConnection.ClearAllPools();
        var store = new Store(path, db.Clock);
        var cs = store.GetCreators();
        Assert.True(cs.Single(c => c.Name == "自分で登録").Checked);
        Assert.False(cs.Single(c => c.Name == "AIで登録").Checked);
    }

    [Fact]
    public void 最近保存した順と登録が新しい順に並べられる()
    {
        var t = new DateTimeOffset(2026, 11, 1, 0, 0, 0, TimeSpan.Zero);
        var list = new[]
        {
            C(1, "い") with { CreatedAt = t, LastSavedAt = t.AddDays(1), SavedCount = 5 },
            C(2, "あ") with { CreatedAt = t.AddDays(2), SavedCount = 1, LastSavedAt = t.AddDays(3) },
            C(3, "う") with { CreatedAt = t.AddDays(1), Favorite = true },
        };
        Assert.Equal([2L, 1, 3], CreatorReview.Sort(list, CreatorSort.RecentlySaved).Select(c => c.Id));
        Assert.Equal([2L, 3, 1], CreatorReview.Sort(list, CreatorSort.Newest).Select(c => c.Id));
        Assert.Equal([1L, 2, 3], CreatorReview.Sort(list, CreatorSort.MostSaved).Select(c => c.Id));
        Assert.Equal([3L, 2, 1], CreatorReview.Sort(list, CreatorSort.Name).Select(c => c.Id)); // お気に入りが先
    }

    [Fact]
    public void 名前やアカウント名が似ている作者を同じ人かもしれない組にする()
    {
        var list = new[]
        {
            C(1, "サンプル作者"),
            C(2, "サンプル作者（サンプル工房）"),     // かっこの前が同じ
            C(3, "ＳａｍｐｌｅＡｒｔｉｓｔ"),
            C(4, "samplears", "https://x.com/sample_one"),
            C(5, "別の作者", "https://sample-one.fanbox.cc/"), // FANBOX と X の名前が同じ
            C(6, "まったく別"),
            C(7, "例"), C(8, "例"),                      // 1文字の名前は比べない
            C(9, "RIM"), C(10, "Shrimp Cake"),             // 3文字の名前は、含むだけでは同じ人にしない
        };
        var g = CreatorReview.SameGroups(list);
        Assert.Equal(g[1], g[2]);
        Assert.Equal(g[4], g[5]);
        Assert.False(g.ContainsKey(6));
        Assert.False(g.ContainsKey(7));
        Assert.False(g.ContainsKey(3));
        Assert.False(g.ContainsKey(9)); // 「sampleartist」は「samplears」を含まない
    }
}
