namespace MediaShelf.Collecting;

/// <summary>お役立ち情報のページと絵を読む所（アプリの中のブラウザー）。</summary>
public interface IGuideWeb
{
    /// <exception cref="FormatException">読めないわけ。</exception>
    /// <exception cref="HttpRequestException">つながらない。</exception>
    Task<string> PageAsync(Uri url, CancellationToken ct);

    /// <summary>絵を 1 枚。取れなければ null。</summary>
    Task<byte[]?> PictureAsync(Uri url, CancellationToken ct);
}

/// <summary>
/// コミケのお役立ち情報（入場・日程・企業ブース・持ち物など）を、秋葉原ベースキャンプの特集から読む（2026-12-23 ユーザー希望「全てのページを記録してくれ」）。
/// 特集の案内にあるページを順に読み、本文と絵をこの PC に残す。このサイトは、裏からの読み取りを自動アクセスの検査で止めているので、
/// 利用者が「読み直す」を押したときだけ、画面に出したブラウザーで読む（<see cref="IGuideWeb"/>）。
/// </summary>
public sealed class EventGuideFinder(EventGuideFiles files, IGuideWeb web, Func<DateTimeOffset>? now = null)
{
    public const string SiteName = "秋葉原ベースキャンプ", HubUrl = "https://akihabara-bc.jp/comiket/";

    /// <summary>特集の案内には載っていない、前の回のガイドと読みもの。</summary>
    private static readonly (string Path, string Label)[] Older =
        [("/comiket-2025-summer-beginner-guide/", "夏コミの暑さ対策"), ("/comiket-participation-akihabara-circle/", "秋葉原の同人誌"), ("/vr-comiket/", "VRコミケの呼び方")];

    /// <summary>1 回に読むページの数の上限（案内の作りが変わって、関係ないページまで拾ったとき）。</summary>
    private const int Most = 30;

    private readonly Func<DateTimeOffset> _now = now ?? (() => DateTimeOffset.Now);

    /// <summary>読むページの並び。案内が読めないときは、前に読んだページ。</summary>
    public static IReadOnlyList<(Uri Url, string Label, bool IsOld)> PagesOf(string hubHtml, GuideIndex before)
    {
        var hub = new Uri(HubUrl);
        var listed = EventGuideReader.Pages(hubHtml, hub).Select(p => (p.Url, p.Label, IsOld: false)).ToList();
        if (listed.Count == 0) listed = [.. before.Pages.Where(p => !p.IsOld).Select(p => (new Uri(p.Url), p.Label, false)).DefaultIfEmpty((hub, "総合ガイド", false))];
        return [.. listed.Concat(Older.Select(o => (Url: new Uri(hub, o.Path), o.Label, IsOld: true))).DistinctBy(p => p.Url).Take(Most)];
    }

    /// <summary>すべてのページを読む。読めなかったページは、前に読んだものを残す。途中でやめたら、何も変えない。</summary>
    /// <param name="progress">読んだページの数と、全部の数（1 ページごとに知らせる）。</param>
    public async Task<GuideIndex> ReadAsync(IProgress<(int Done, int Total)>? progress, CancellationToken ct)
    {
        var before = files.Load();
        var hub = new Uri(HubUrl);
        string first;
        try { first = await web.PageAsync(hub, ct); }
        catch (Exception e) when (IsFailure(e, ct))
        {
            var failed = before with { TriedAt = _now(), Error = e is FormatException ? e.Message : "つながりませんでした。" };
            files.Save(failed);
            return failed;
        }

        var pages = PagesOf(first, before);
        var (read, pictures, missed) = (new List<(GuideEntry Entry, GuidePage? New)>(), new List<string>(), new List<string>());
        var done = 0;
        foreach (var (url, label, isOld) in pages)
        {
            progress?.Report((done++, pages.Count));
            GuidePage? page = null;
            try
            {
                page = EventGuideReader.Read(url == hub ? first : await web.PageAsync(url, ct), url);
                if (page.Blocks.Count == 0) page = null;
            }
            catch (Exception e) when (IsFailure(e, ct)) { }
            if (page is not null)
                read.Add((new(page.Slug, page.Url, label, page.Title, isOld, page.Updated, ""), page));
            else
            {
                missed.Add(label);
                if (before.Pages.FirstOrDefault(p => p.Slug == EventGuideReader.SlugOf(url)) is { } kept && (page = files.LoadPage(kept.Slug)) is not null) read.Add((kept, null));
            }
            if (page is not null) pictures.AddRange(PicturesOf(page.Blocks));
        }
        progress?.Report((pages.Count, pages.Count));
        ct.ThrowIfCancellationRequested();
        List<GuideEntry> entries = [.. read.Select(r => r.New is { } page ? r.Entry with { Version = files.SavePage(page) } : r.Entry)];
        var index = new GuideIndex([.. entries], missed.Count == 0 ? _now() : before.CheckedAt, _now(), missed.Count == 0 ? "" : $"{string.Join("・", missed)}を読めませんでした。");
        files.Save(index);
        foreach (var url in pictures.Distinct())
            if (files.PicturePath(EventGuideFiles.PictureName(url)) is { } path && !File.Exists(path) && Uri.TryCreate(url, UriKind.Absolute, out var at) && await web.PictureAsync(at, ct) is { } bytes)
                EventGuideFiles.Write(path, bytes);
        if (missed.Count == 0) files.DropOld(entries.Select(e => e.Slug), pictures);
        return index;
    }

    private static bool IsFailure(Exception e, CancellationToken ct) => e is HttpRequestException or FormatException or InvalidOperationException or TimeoutException || e is TaskCanceledException && !ct.IsCancellationRequested;

    /// <summary>本文に出てくる絵の URL。</summary>
    public static IEnumerable<string> PicturesOf(IEnumerable<GuideBlock> blocks) => blocks.SelectMany(b => PicturesOf(b.Blocks ?? []).Concat(b.Image is { } url ? [url] : []));
}
