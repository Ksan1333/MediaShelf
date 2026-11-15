namespace MediaShelf.Collecting.Tests;

public class DownloadLogTests
{
    [Fact]
    public void 完了履歴は新しい順に残り_消しても保存済みの記録は残る()
    {
        using var db = new TestDb();
        db.Store.RecordSaved(Sources.Hitomi, "1", null, "A", @"C:\a.zip");
        db.Store.AddDownloadLog(Sources.Hitomi, "1", "A", "https://hitomi.la/galleries/1.html", @"C:\a.zip");
        db.Clock.Now = db.Clock.Now.AddMinutes(1);
        var second = db.Store.AddDownloadLog(Sources.Rule34Video, null, "B", null, @"C:\b.mp4");

        var log = db.Store.GetDownloadLog();
        Assert.Equal(["B", "A"], log.Select(e => e.Title));
        Assert.Null(log[0].ExternalId);
        Assert.Equal(second, log[0].Id);

        db.Store.DeleteDownloadLog(log.Select(e => e.Id));
        Assert.Empty(db.Store.GetDownloadLog());
        Assert.True(db.Store.GetItem(Sources.Hitomi, "1")!.Saved);
    }
}

public class UnavailableTests
{
    [Fact]
    public void 取得できなかった作品は別に記録され_保存済みにはならない()
    {
        using var db = new TestDb();
        db.Store.RecordUnavailable(Sources.YouTube, "aaaaaaaaaaa", "曲", "https://www.youtube.com/watch?v=aaaaaaaaaaa", "BGM", "権利者のブロック");
        db.Clock.Now = db.Clock.Now.AddMinutes(1);
        db.Store.RecordUnavailable(Sources.YouTube, "bbbbbbbbbbb", null, "u", null, "削除");
        db.Clock.Now = db.Clock.Now.AddMinutes(1);
        db.Store.RecordUnavailable(Sources.YouTube, "aaaaaaaaaaa", null, "https://www.youtube.com/watch?v=aaaaaaaaaaa", null, "地域制限");

        var list = db.Store.GetUnavailable();
        Assert.Equal(["aaaaaaaaaaa", "bbbbbbbbbbb"], list.Select(e => e.ExternalId));
        Assert.Equal(("曲", "BGM", "地域制限"), (list[0].Title, list[0].Folder, list[0].Error)); // 分からない値で上書きしない
        Assert.Null(db.Store.GetItem(Sources.YouTube, "aaaaaaaaaaa"));

        db.Store.RemoveUnavailable(Sources.YouTube, "aaaaaaaaaaa");
        Assert.Equal(["bbbbbbbbbbb"], db.Store.GetUnavailable().Select(e => e.ExternalId));
    }
}

public class DownloadQueueTests
{
    [Fact]
    public void 保存待ちは古い順に残り_重複せず_完了で消える()
    {
        using var db = new TestDb();
        db.Store.AddQueued(Sources.Hitomi, "1", "https://hitomi.la/galleries/1.html", "A");
        db.Clock.Now = db.Clock.Now.AddMinutes(1);
        db.Store.AddQueued(Sources.Rule34Video, "2", "https://rule34video.com/video/2/", "B");
        db.Store.AddQueued(Sources.Hitomi, "1", "https://hitomi.la/galleries/1.html", "A again");

        Assert.Equal(["1", "2"], db.Store.GetQueued().Select(q => q.ExternalId));
        Assert.Equal("A", db.Store.GetQueued()[0].Title);

        db.Store.RemoveQueued(Sources.Hitomi, "1");
        Assert.Equal(["2"], db.Store.GetQueued().Select(q => q.ExternalId));
    }

    /// <summary>2026-11-14 ユーザー希望「ソフトを再起動するとエラーの投稿が消えてしまうのやめてほしい」。</summary>
    [Fact]
    public void エラーの作品は理由つきで残り_並べ直すとエラーの印が消える()
    {
        using var db = new TestDb();
        db.Store.AddQueued(Sources.Pawchive, "1", "https://example.invalid/1", "A");
        db.Clock.Now = db.Clock.Now.AddMinutes(1);
        db.Store.AddQueued(Sources.Pawchive, "2", "https://example.invalid/2", "B");
        db.Store.RecordQueuedFailure(Sources.Pawchive, "1", "https://example.invalid/1", "A", null, "見つかりませんでした。");
        db.Store.RecordQueuedFailure(Sources.Pawchive, "3", "https://example.invalid/3", null, null, "時間内に応答がありませんでした。");

        var queued = db.Store.GetQueued();
        Assert.Equal(["1", "2", "3"], queued.Select(q => q.ExternalId));
        Assert.Equal("見つかりませんでした。", queued[0].Error);
        Assert.NotNull(queued[0].FailedAt);
        Assert.Null(queued[1].Error);
        Assert.Equal("時間内に応答がありませんでした。", queued[2].Error);

        db.Store.AddQueued(Sources.Pawchive, "1", "https://example.invalid/1", "A");
        queued = db.Store.GetQueued();
        Assert.Equal("1", queued[0].ExternalId); // 並び順は保つ
        Assert.Null(queued[0].Error);
        Assert.Null(queued[0].FailedAt);
    }

    /// <summary>2026-11-15: 保存済みの動画の再ダウンロード・音声だけの保存は、再起動しても同じしかたで続ける。</summary>
    [Fact]
    public void 保存のしかたは再起動しても残り_並べ直すと新しいしかたになる()
    {
        using var db = new TestDb();
        db.Store.AddQueued(Sources.YouTube, "aaaaaaaaaaa", "https://www.youtube.com/watch?v=aaaaaaaaaaa", null, null,
            DownloadOptions.Redownload | DownloadOptions.AudioOnly);
        db.Store.AddQueued(Sources.YouTube, "bbbbbbbbbbb", "https://www.youtube.com/watch?v=bbbbbbbbbbb", null);
        Assert.Equal([DownloadOptions.Redownload | DownloadOptions.AudioOnly, DownloadOptions.None], db.Store.GetQueued().Select(q => q.Options));

        db.Store.RecordQueuedFailure(Sources.YouTube, "aaaaaaaaaaa", "https://www.youtube.com/watch?v=aaaaaaaaaaa", null, null, "失敗", DownloadOptions.AudioOnly);
        Assert.Equal(DownloadOptions.AudioOnly, db.Store.GetQueued()[0].Options);
        db.Store.AddQueued(Sources.YouTube, "aaaaaaaaaaa", "https://www.youtube.com/watch?v=aaaaaaaaaaa", null);
        Assert.Equal(DownloadOptions.None, db.Store.GetQueued()[0].Options);
    }
}

public class EditionTests
{
    [Fact]
    public void 日本語版の保存に回した翻訳版は_回した先の作品番号を引ける()
    {
        // 2026-11-12 ユーザー報告「ASMROnlineで保存しても網掛がかからないし、保存済みともならない」
        using var db = new TestDb();
        db.Store.RecordEdition(Sources.AsmrOne, "RJ01000002", "RJ01000001");
        db.Store.RecordEdition(Sources.AsmrOne, "RJ01000002", "RJ01000003"); // 記録し直せば新しいほう

        var editions = db.Store.GetEditions(Sources.AsmrOne, ["RJ01000002", "RJ01000009", "RJ01000002"]);
        Assert.Equal("RJ01000003", Assert.Single(editions).Value);
        Assert.Empty(db.Store.GetEditions(Sources.Dlsite, ["RJ01000002"]));
    }

    [Fact]
    public void 日本語版から_回してきた翻訳版を引ける()
    {
        // 2026-11-13 ユーザー指示「買っていれば DLsite、なければ保存しない。失敗でそのことが分かるメッセージを残して」
        using var db = new TestDb();
        db.Store.RecordEdition(Sources.AsmrOne, "RJ01000002", "RJ01000001");

        Assert.Equal("RJ01000002", db.Store.FindEditionFrom(Sources.AsmrOne, "RJ01000001"));
        Assert.Null(db.Store.FindEditionFrom(Sources.AsmrOne, "RJ01000009"));
        Assert.Null(db.Store.FindEditionFrom(Sources.Dlsite, "RJ01000001"));
    }
}
