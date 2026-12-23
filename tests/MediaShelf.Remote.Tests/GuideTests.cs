using System.Net;

namespace MediaShelf.Remote.Tests;

/// <summary>コミケのお役立ち情報の API（2026-12-23）。中身は架空。</summary>
internal static class GuideTests
{
    private static async Task<(Env Env, string Dev)> StartAsync(bool guide = true)
    {
        var e = await Env.StartAsync((env, o) => Env.With(o, guide: guide ? new DevGuide(Path.Combine(env.Data.Path, "guide")) : null));
        return (e, Env.Dev(await e.PairDevice()));
    }

    [Test]
    public static async Task IndexPagesAndPictures_AreGivenToPairedDevicesOnly()
    {
        var (e, dev) = await StartAsync();
        await using var _ = e;
        foreach (var path in new[] { "/api/guide", "/api/guide/pages/comiket", "/api/guide/pictures/" + DevGuide.PictureName })
            Check.Eq((await e.Get("anon", path)).Status, HttpStatusCode.Unauthorized, path);

        var index = await e.Get(dev, "/api/guide");
        Check.Eq(index.Status, HttpStatusCode.OK, index.Text);
        var entry = index.Json()["pages"]!.AsArray()[1]!;
        Check.Eq((string)entry["label"]!, "入場チケット");

        var page = await e.Get(dev, $"/api/guide/pages/{entry["slug"]}?v={entry["version"]}");
        Check.Eq((string)page.Json()["title"]!, "入場チケットの種類と買い方");
        Check.True(page.Header("Cache-Control")!.Contains("immutable"), "版が付いていれば、変わるまで読み直さない");
        Check.Eq((await e.Get(dev, "/api/guide/pages/comiket", ("If-None-Match", (await e.Get(dev, "/api/guide/pages/comiket")).Header("ETag")!))).Status, HttpStatusCode.NotModified);

        var picture = await e.Get(dev, "/api/guide/pictures/" + DevGuide.PictureName);
        Check.Eq(picture.Status, HttpStatusCode.OK, picture.Text);
        Check.True(picture.Header("Content-Type")!.StartsWith("image/", StringComparison.Ordinal), "絵として渡す");
    }

    [Test]
    public static async Task UnknownNames_AreNotFound()
    {
        var (e, dev) = await StartAsync();
        await using var _ = e;
        foreach (var path in new[] { "/api/guide/pages/nothing", "/api/guide/pages/..%2Fguide", "/api/guide/pictures/abc", "/api/guide/pictures/..%2F..%2Fcollect.db" })
            Check.Eq((await e.Get(dev, path)).Status, HttpStatusCode.NotFound, path);
    }

    [Test]
    public static async Task WithoutAGuide_SaysHowToGetIt()
    {
        var (e, dev) = await StartAsync(guide: false);
        await using var _ = e;
        var r = await e.Get(dev, "/api/guide");
        Check.Eq(r.Status, HttpStatusCode.NotFound);
        Check.Eq((string)r.Json()["error"]!, "guide_unavailable");
        Check.True(((string)r.Json()["message"]!).Contains("読み直す"), r.Text);
    }
}
