namespace MediaShelf.Collecting.Tests;

/// <summary>設計書§5 受入条件：ページの確定。</summary>
public class ReviewTests
{
    const string R34 = Sources.Rule34Video;
    const string Hitomi = Sources.Hitomi;

    [Fact]
    public void 二十四件中三件を確定_直前に届いた新着は未確認のまま()
    {
        using var db = new TestDb();
        db.Store.Import(Enumerable.Range(1, 24).Select(i => TestDb.Candidate(R34, i)));
        var batch = db.Store.OpenBatch(new ReviewQuery(R34, ReviewFilter.Unreviewed, SortKey.Newest, 24));
        Assert.Equal(24, batch.Items.Count);

        db.Clock.Now = db.Clock.Now.AddMinutes(1);
        db.Store.Import([TestDb.Candidate(R34, 999)]); // 確定直前に新着1件

        var picked = batch.Items.Take(3).Select(i => i.ExternalId).ToList();
        var result = db.Store.Confirm(batch.Id, picked);

        Assert.Equal(24, result.Reviewed);
        Assert.Equal(3, result.Manual + result.Queued);
        var rest = db.Store.OpenBatch(new ReviewQuery(R34, ReviewFilter.Unreviewed, SortKey.Newest));
        Assert.Equal(["999"], rest.Items.Select(i => i.ExternalId));
        Assert.Equal(24, db.Count(R34, ReviewFilter.Reviewed));
        Assert.Equal(3, db.Count(R34, ReviewFilter.ManualPending));
    }

    [Fact]
    public void 全件見送り後に再取込しても未確認に戻らず_未保存から個別に選べる()
    {
        using var db = new TestDb();
        db.Store.Import(Enumerable.Range(1, 24).Select(i => TestDb.Candidate(Hitomi, i)));
        var batch = db.Store.OpenBatch(new ReviewQuery(Hitomi, ReviewFilter.Unreviewed, SortKey.Newest));
        var skipped = db.Store.Confirm(batch.Id, []);
        Assert.Equal(0, skipped.Manual + skipped.Queued);

        db.Clock.Now = db.Clock.Now.AddDays(1); // 翌日の再同期（メタデータ更新）
        var re = db.Store.Import(Enumerable.Range(1, 24).Select(i => TestDb.Candidate(Hitomi, i, $"改題{i}")));
        Assert.Equal(new ImportResult(0, 24), re);

        Assert.Equal(0, db.Count(Hitomi, ReviewFilter.Unreviewed));
        var unsaved = db.Store.OpenBatch(new ReviewQuery(Hitomi, ReviewFilter.Unsaved, SortKey.Title, 50));
        Assert.Equal(24, unsaved.TotalMatching);
        Assert.All(unsaved.Items, i => Assert.StartsWith("改題", i.Title));

        db.Store.Confirm(unsaved.Id, [unsaved.Items[0].ExternalId]);
        Assert.Equal(1, db.Count(Hitomi, ReviewFilter.ManualPending));
        Assert.Equal(23, db.Count(Hitomi, ReviewFilter.Unsaved));
    }

    [Fact]
    public void 同じページの二重確定は拒否し_保存ジョブも重複しない()
    {
        using var db = new TestDb();
        db.Store.Import(Enumerable.Range(1, 3).Select(i => TestDb.Candidate(Hitomi, i)));
        var batch = db.Store.OpenBatch(new ReviewQuery(Hitomi, ReviewFilter.Unreviewed, SortKey.Newest));
        db.Store.Confirm(batch.Id, ["1"]);
        Assert.Throws<BatchAlreadyConfirmedException>(() => db.Store.Confirm(batch.Id, ["1"]));

        // 確認済みから同じ作品をもう一度選んでも、有効なジョブは1件のまま
        var again = db.Store.OpenBatch(new ReviewQuery(Hitomi, ReviewFilter.Reviewed, SortKey.Newest));
        var r = db.Store.Confirm(again.Id, ["1"]);
        Assert.Equal(1, r.AlreadyQueuedOrSaved);
        Assert.Equal(1, db.Count(Hitomi, ReviewFilter.ManualPending));
    }

    [Fact]
    public void 表示していない作品は確定できない()
    {
        using var db = new TestDb();
        db.Store.Import(Enumerable.Range(1, 30).Select(i => TestDb.Candidate(R34, i)));
        var batch = db.Store.OpenBatch(new ReviewQuery(R34, ReviewFilter.Unreviewed, SortKey.Newest, 10));
        var outside = Enumerable.Range(1, 30).Select(i => i.ToString()).Except(batch.Items.Select(i => i.ExternalId)).First();
        Assert.Throws<ArgumentException>(() => db.Store.Confirm(batch.Id, [outside]));
        Assert.Equal(30, db.Count(R34, ReviewFilter.Unreviewed)); // ロールバックされている
    }

    [Fact]
    public void 自動保存が無効な提供元では手動保存待ちになる()
    {
        using var db = new TestDb();
        db.Store.Import([TestDb.Candidate(R34, 1), TestDb.Candidate(Hitomi, 2)]);
        foreach (var source in new[] { R34, Hitomi })
        {
            Assert.False(Sources.IsAutoSaveEnabled(source));
            var b = db.Store.OpenBatch(new ReviewQuery(source, ReviewFilter.Unreviewed, SortKey.Newest));
            var r = db.Store.Confirm(b.Id, b.Items.Select(i => i.ExternalId).ToList());
            Assert.Equal((1, 0), (r.Manual, r.Queued));
            Assert.Equal(JobState.Manual, db.Store.GetItem(source, b.Items[0].ExternalId)!.Job);
        }
    }

    [Fact]
    public void 手動保存の完了で保存済みになり未保存から外れる()
    {
        using var db = new TestDb();
        db.Store.Import([TestDb.Candidate(R34, 1), TestDb.Candidate(Hitomi, 2)]);
        foreach (var (source, id) in new[] { (R34, "1"), (Hitomi, "2") })
        {
            var b = db.Store.OpenBatch(new ReviewQuery(source, ReviewFilter.Unreviewed, SortKey.Newest));
            db.Store.Confirm(b.Id, [id]);
            Assert.Equal(1, db.Store.MarkSaved(source, [id]));
            var item = db.Store.GetItem(source, id)!;
            Assert.Null(item.Job);
            Assert.True(item.Saved);
            Assert.Equal(0, db.Count(source, ReviewFilter.Unsaved));
        }
    }

    [Fact]
    public void サイト上で表示した作品をまとめて確認済みにし_ダウンロード完了を記録する()
    {
        using var db = new TestDb();
        db.Store.MarkReviewed(R34, [("1", "https://rule34video.com/video/1/a/", "A"), ("2", null, null)]);
        db.Store.RecordSaved(R34, "3", "https://rule34video.com/video/3/c/", "C", @"D:\v\C [rule34video-3].mp4");

        var states = db.Store.GetStates(R34, ["1", "2", "3", "999"]);
        Assert.Equal(new ItemState(true, false, null), states["1"]);
        Assert.Equal(new ItemState(true, true, null), states["3"]);
        Assert.False(states.ContainsKey("999"));
        Assert.Equal("A", db.Store.GetItem(R34, "1")!.Title);
    }

    [Fact]
    public void 再取込はメタデータだけを更新し空の値で消さない()
    {
        using var db = new TestDb();
        db.Store.Import([TestDb.Candidate(R34, 1, "元タイトル", views: 100)]);
        db.Store.MarkReviewed(R34, "1");
        db.Store.Import([new CandidateInput { Source = R34, ExternalId = "1", Rating = 90 }]);
        var item = db.Store.GetItem(R34, "1")!;
        Assert.Equal("元タイトル", item.Title);
        Assert.Equal(100, item.Views);
        Assert.Equal(90, item.Rating);
        Assert.NotNull(item.ReviewedAt);
    }
}
