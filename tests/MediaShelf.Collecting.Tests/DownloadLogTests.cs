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

    [Fact]
    public void 届いたものは古い順に全部返し_長さは分かっているものだけ付く()
    {
        using var db = new TestDb();
        foreach (var (source, id) in new[] { (Sources.Hitomi, "1"), (Sources.Rule34Video, "2"), (Sources.Pawchive, "3") })
        {
            db.Store.RecordSaved(source, id, null, "作品" + id, $@"C:\{id}.zip");
            db.Store.AddDownloadLog(source, id, "作品" + id, null, $@"C:\{id}.zip");
            db.Clock.Now = db.Clock.Now.AddMinutes(1);
        }
        db.Store.AddDownloadLog(Sources.Rule34Video, null, "番号なし", null, @"C:\b.mp4");

        db.Store.SetItemLength(Sources.Hitomi, "1", null, 28);
        db.Store.SetItemLength(Sources.Rule34Video, "2", 221, null);
        db.Store.SetItemLength(Sources.Rule34Video, "2", 999, null); // 分かっているものは変えない
        db.Store.SetItemLength(Sources.Rule34Video, "ない", 5, null); // 記録のない作品は足さない

        var all = db.Store.GetArrivals();
        Assert.Equal(["作品1", "作品2", "作品3", "番号なし"], all.Select(a => a.Log.Title));
        Assert.Equal([(null, 28), (221, null), (null, null), (null, null)], all.Select(a => (a.DurationSeconds, a.Pages)));
        Assert.Null(db.Store.GetItem(Sources.Rule34Video, "ない"));

        db.Store.ClearDownloadLog();
        Assert.Empty(db.Store.GetArrivals());
        Assert.True(db.Store.GetItem(Sources.Rule34Video, "2")!.Saved);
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

public class YouTubeSkipTests
{
    /// <summary>2026-11-15 ユーザー希望「保存したくない YouTube 動画はスキップできるようにできませんか」。</summary>
    [Fact]
    public void 保存しないにした動画は記録され_戻せる()
    {
        using var db = new TestDb();
        Assert.Empty(db.Store.GetYouTubeSkips());
        db.Store.SetYouTubeSkipped(["aaaaaaaaaaa", "bbbbbbbbbbb"], true);
        db.Store.SetYouTubeSkipped(["aaaaaaaaaaa"], true); // 2 回目も 1 件のまま
        Assert.Equal(["aaaaaaaaaaa", "bbbbbbbbbbb"], db.Store.GetYouTubeSkips().Order());

        db.Store.SetYouTubeSkipped(["aaaaaaaaaaa"], false);
        Assert.Equal(["bbbbbbbbbbb"], db.Store.GetYouTubeSkips());
    }

    /// <summary>2026-11-15 ユーザー希望「動画の時間も保存して各動画のサムネイル右下においてほしい」。</summary>
    [Fact]
    public void 動画の長さを保存し_次の確認で長さが取れなくても消さない()
    {
        using var db = new TestDb();
        db.Store.SetPlaylists([("PL1", "PL1")]);
        db.Store.ApplyPlaylistSnapshot("PL1", [new("aaaaaaaaaaa", "A", 0, "public", 213), new("bbbbbbbbbbb", "B", 1, "public")], new HashSet<string>());
        Assert.Equal([213, null], db.Store.GetYouTubeCandidates(new HashSet<string>()).Select(c => c.DurationSec));

        db.Store.ApplyPlaylistSnapshot("PL1", [new("aaaaaaaaaaa", "A", 0, "public"), new("bbbbbbbbbbb", "B", 1, "public", 45)], new HashSet<string>());
        Assert.Equal([213, 45], db.Store.GetPlaylistVideos("PL1").Select(c => c.DurationSec));
    }

    /// <summary>2026-11-15: 再ダウンロードは、前に保存したフォルダに保存する（同じ名前なら置き換える）。</summary>
    [Fact]
    public void 保存したファイルのパスを引ける()
    {
        using var db = new TestDb();
        Assert.Null(db.Store.GetSavedPath(Sources.YouTube, "aaaaaaaaaaa"));
        db.Store.RecordSaved(Sources.YouTube, "aaaaaaaaaaa", null, "A", @"D:\yt\リスト\A [aaaaaaaaaaa].mp4");
        Assert.Equal(@"D:\yt\リスト\A [aaaaaaaaaaa].mp4", db.Store.GetSavedPath(Sources.YouTube, "aaaaaaaaaaa"));
    }

    [Theory]
    [InlineData(null, "")]
    [InlineData(0, "")]
    [InlineData(45, "0:45")]
    [InlineData(213, "3:33")]
    [InlineData(3723, "1:02:03")]
    public void 長さを表示用にする(int? seconds, string text) => Assert.Equal(text, YouTubeCandidate.FormatDuration(seconds));

    [Fact]
    public void APIの長さを秒にする()
    {
        var into = new Dictionary<string, int>();
        YouTubeClient.ParseDurations("""
            {"items":[{"id":"aaaaaaaaaaa","contentDetails":{"duration":"PT1H2M3S"}},
                      {"id":"bbbbbbbbbbb","contentDetails":{"duration":"P0D"}},
                      {"id":"ccccccccccc","contentDetails":{"duration":"PT45S"}}]}
            """, into);
        Assert.Equal(3723, into["aaaaaaaaaaa"]);
        Assert.False(into.ContainsKey("bbbbbbbbbbb")); // 配信中などは長さなし
        Assert.Equal(45, into["ccccccccccc"]);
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
