using MediaShelf.Remote.Shelf;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;

namespace MediaShelf.Remote.Api;

/// <summary>コミケのお役立ち情報：/api/guide/...。会場では電波が弱いので、端末は目次・ページ・絵を保存して使う（版 v を付ければ、変わるまで読み直さない）。</summary>
internal static class GuideApi
{
    /// <summary>絵を縮める大きさ。会場の地図の細かい字が読めるように、大きめに渡す。</summary>
    private const int PicturePx = 2400;

    public static void Map(WebApplication app, RemoteState st)
    {
        void Route(string path, Func<HttpContext, IEventGuide, Task<IResult>> h) => app.MapGet(path, async (HttpContext ctx) =>
        {
            Endpoints.Caller(st, ctx);
            return await h(ctx, st.Options.EventGuide ?? throw Unavailable());
        });

        Route("/api/guide", (ctx, g) => Task.FromResult(ComikeApi.Bytes(ctx, g.Index() ?? throw Unavailable(), "private, no-cache")));
        Route("/api/guide/pages/{slug}", (ctx, g) => Task.FromResult(ComikeApi.Kept(ctx, g.Page((string)ctx.Request.RouteValues["slug"]!) ?? throw ApiError.NotFound("そのページはありません"))));
        Route("/api/guide/pictures/{name}", async (ctx, g) =>
        {
            var file = g.PictureFile((string)ctx.Request.RouteValues["name"]!) ?? throw ApiError.NotFound("絵がありません");
            // 保存した名前からは種類が分からない（.img）ので、中身に合う名前で置いてから縮める
            var src = ShelfApi.Materialize(st, $"guide|{file}|{File.GetLastWriteTimeUtc(file).Ticks}", await File.ReadAllBytesAsync(file, ctx.RequestAborted));
            return await ShelfApi.Resized(st, ctx, src, PicturePx, Media.Thumbs.DefaultQuality, "private, max-age=31536000, immutable");
        });
    }

    private static ApiError Unavailable() => new(404, "guide_unavailable", "PC にお役立ち情報がまだありません（PC の「イベント › お役立ち情報」の「読み直す」で入ります）");
}
