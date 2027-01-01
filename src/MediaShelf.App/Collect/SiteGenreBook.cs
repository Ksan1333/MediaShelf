using System.IO;
using MediaShelf.Collecting;

namespace MediaShelf.App.Collect;

/// <summary>
/// サイトのジャンルの一覧（<see cref="SiteGenres"/>）。控えがあれば先に出し、古ければ店のページを 1 回だけ読み直す。
/// 店のページは、作者の新作と同じ <see cref="ShopReader"/> で読む（店ごとの間隔を合わせる）。
/// </summary>
internal sealed class SiteGenreBook(string collectFolder, Func<ShopReader?> reader, Func<bool> adult)
{
    readonly SiteGenres kept = new(Path.Combine(collectFolder, "cache"));

    /// <summary>R-18 の売り場も見てよいか（「R-18 の店・品も見る」）。</summary>
    public bool IsAdult => adult();

    /// <summary>控えにある一覧（なければ空）。</summary>
    public Task<IReadOnlyList<SiteGenre>> KnownAsync(string source, string floor) => Task.Run(() => kept.Load(source, floor));

    /// <summary>古ければ店のページを読み直して、新しい一覧を返す。読まなくてよいとき・読めないときは null。</summary>
    public async Task<IReadOnlyList<SiteGenre>?> ReadAsync(string source, string floor, CancellationToken ct)
    {
        if (SiteGenres.PageOf(source, floor) is not { } page || !await Task.Run(() => kept.IsOld(source, floor), ct) || reader() is not { } shop
            || await shop.ReadAsync(page, ct) is not { Length: > 0 } html)
            return null;
        return await Task.Run(() =>
        {
            var genres = SiteGenres.Read(source, html);
            return kept.Save(source, floor, genres) ? genres : null;
        }, ct);
    }
}
