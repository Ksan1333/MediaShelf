using System.Net;
using System.Text.Json.Nodes;
using MediaShelf.Remote.Shelf;

namespace MediaShelf.Remote.Tests;

/// <summary>動画・音声の続きから（/api/playback）。</summary>
public static class PlaybackTests
{
    private static async Task<(Env Env, string Dev, long Root, DevShelf Shelf)> StartAsync()
    {
        var dir = new TempDir();
        var shelf = DevShelf.Create(dir.Path, draw: false);
        var e = await Env.StartAsync((_, o) => Env.With(o, shelf: shelf));
        var (root, token) = await e.Setup(writable: false);
        foreach (var name in new[] { "島.mp4", "作品ではない.mp4" })
            File.WriteAllBytes(e.Root.Combine(name), [1]);
        return (e, Env.Dev(token), root, shelf);
    }

    [Test]
    public static async Task ThePlaceIsSharedWithThePc()
    {
        var (e, dev, root, shelf) = await StartAsync();
        await using var _ = e;
        var url = $"/api/playback?root={root}&path={Env.Enc("島.mp4")}";
        var none = (await e.Get(dev, url)).Json();
        Check.Eq((none["position"], none["ago"]), (null, null));

        // 端末の時計が 1 時間進んでいても、送った時刻との差で直す
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        const long Hour = 3_600_000;
        JsonObject Body(long position, long ago, string path = "島.mp4") => new() { ["root"] = root, ["path"] = path, ["position"] = position, ["clientTime"] = now + Hour - ago, ["sentAt"] = now + Hour };
        var r = await e.Send(dev, "PUT", "/api/playback", Body(61_000, 120_000));
        Check.Eq(r.Status, HttpStatusCode.OK, r.Text);
        Check.Eq((bool?)r.Json()["known"], true);
        var kept = (await e.Get(dev, url)).Json();
        Check.Eq((long?)kept["position"], 61_000);
        Check.True(Math.Abs((long)kept["ago"]! - 120_000) < 10_000, $"{kept["ago"]}");

        await e.Send(dev, "PUT", "/api/playback", Body(5_000, 500_000));
        Check.Eq((long?)(await e.Get(dev, url)).Json()["position"], 61_000, "古い記録では上書きしない");
        var done = Body(70_000, 0);
        done["finished"] = true;
        await e.Send(dev, "PUT", "/api/playback", done);
        Check.Eq((long?)(await e.Get(dev, url)).Json()["position"], 0);
        Check.Eq((bool?)(await e.Send(dev, "PUT", "/api/playback", Body(1_000, 0, "作品ではない.mp4"))).Json()["known"], false);
    }

    [Test]
    public static async Task AFileCanBeNamedByItsWork_AndNothingElseIsReached()
    {
        var (e, dev, root, shelf) = await StartAsync();
        await using var _ = e;
        shelf.WorkFiles["w1/話/1.mp4"] = e.Root.Combine("島.mp4");
        var r = await e.Send(dev, "PUT", "/api/playback", new JsonObject { ["work"] = "w1", ["path"] = "話/1.mp4", ["position"] = 9_000 });
        Check.Eq((r.Status, shelf.Played["島.mp4"].PositionMs), (HttpStatusCode.OK, 9_000L), r.Text);
        Check.Eq((long?)(await e.Get(dev, $"/api/playback?work=w1&path={Env.Enc("話/1.mp4")}")).Json()["position"], 9_000);

        Check.Eq((await e.Get(dev, "/api/playback?work=w1&path=x.mp4")).Status, HttpStatusCode.NotFound);
        Check.Eq((await e.Get(dev, "/api/playback?path=x.mp4")).Status, HttpStatusCode.BadRequest);
        Check.Eq((await e.Get(dev, $"/api/playback?root={root + 1}&path={Env.Enc("島.mp4")}")).Status, HttpStatusCode.NotFound);
        Check.Eq((await e.Get(dev, $"/api/playback?root={root}&path=..%2Fx.mp4")).Status is HttpStatusCode.OK, false);
        Check.Eq((await e.Send(dev, "PUT", "/api/playback", new JsonObject { ["root"] = root, ["path"] = "島.mp4" })).Status, HttpStatusCode.BadRequest);
        Check.Eq((await e.Get("anon", $"/api/playback?root={root}&path={Env.Enc("島.mp4")}")).Status, HttpStatusCode.Unauthorized);
    }

    /// <summary>まだページを数えていない本（ページ数が 0）は、端末の言うページのまま残す（前は 0 ページ目になっていた）。</summary>
    [Test]
    public static async Task ABookWhosePagesAreNotCountedYet_KeepsItsPage()
    {
        var (e, _, _, shelf) = await StartAsync();
        await using var __ = e;
        var service = new ShelfService(shelf);
        var unread = shelf.Works()[0] with { Pages = 0 };
        var saved = service.SaveProgress(unread, 120, null, null, null, DateTimeOffset.UtcNow.AddMinutes(1));
        Check.Eq((saved.Page, saved.Finished), (120, false));
        Check.Eq(service.SaveProgress(unread with { Pages = 50 }, 120, null, null, null, DateTimeOffset.UtcNow.AddMinutes(2)).Page, 49);
    }
}
