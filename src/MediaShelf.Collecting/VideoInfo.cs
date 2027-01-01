using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace MediaShelf.Collecting;

/// <summary>品番のある動画に入れた、作品のページの情報（docs/design/features/av-info.md）。</summary>
/// <param name="Code">品番（「ABC-123」）。</param>
/// <param name="Date">発売日（yyyy-MM-dd）。</param>
public sealed record VideoInfo(string Code, DateTimeOffset At, string? Title, IReadOnlyList<string>? Performers, string? Maker, string? Series, IReadOnlyList<string>? Genres, string? Date)
{
    public static VideoInfo From(string code, VideoPage page, DateTimeOffset at) => new(code, at, page.Title, page.Performers, page.Maker, page.Series, page.Genres, page.Date);

    /// <summary>作品に付けるタグ。</summary>
    public IReadOnlyList<string> Tags =>
    [
        .. (Performers ?? []).Select(p => "出演:" + p), .. Maker is { } maker ? ["メーカー:" + maker] : Array.Empty<string>(),
        .. Series is { } series ? ["シリーズ:" + series] : Array.Empty<string>(), .. (Genres ?? []).Select(g => "ジャンル:" + g),
    ];
}

/// <summary>覚えておくファイル（データのフォルダーの video-info.json）。</summary>
public sealed class VideoInfoStore(string path) : InfoStore<VideoInfo>(path, "Videos", i => i.Code);

/// <summary>開いているページから読めた、作品の情報。</summary>
/// <param name="Codes">ページに書いてある品番（店の中の番号のこともある）。</param>
public sealed record VideoPage(string? Title, IReadOnlyList<string> Codes, IReadOnlyList<string> Performers, string? Maker, string? Series, IReadOnlyList<string> Genres, string? Date)
{
    /// <summary>この品番の作品のページか（ページに品番がなければ null）。</summary>
    public bool? IsFor(string code) => Codes.Count == 0 ? null : Codes.Any(c => VideoPages.IsSameCode(code, c));
}

/// <summary>品番のある動画の、作品のページ。持ち主が開いたページの中だけを読む（ほかのページは開かない・裏では聞かない）。</summary>
public static partial class VideoPages
{
    public const int MaxPeople = 30, MaxGenres = 40;
    private const int MaxLength = 60, MaxTitle = 200;

    /// <summary>品番の検索のページ（FANZA）。</summary>
    public static string SearchUrl(string code) => $"https://www.dmm.co.jp/search/=/searchstr={Uri.EscapeDataString(code)}/";

    /// <summary>項目の名前（「出演者」など）の隣の値を集めるスクリプト。答えは {title, items: [{name, values}]}。</summary>
    public const string Script = """
        (() => {
          const names = '出演者|出演女優|女優|出演|メーカー名?|シリーズ名?|ジャンル|品番|メーカー品番|配信品番|商品発売日|発売日|配信開始日';
          const alone = new RegExp('^(' + names + ')[ ]?[:：]?$'), lead = new RegExp('^(' + names + ')[ ]?[:：][ ]?([^]+)$');
          const text = el => (el.innerText || '').replace(/[ \t\u00a0\u3000]+/g, ' ').trim();
          const split = s => s.split(/[、,\n／]/);
          const valuesOf = el => {
            const links = [...el.querySelectorAll('a')].map(text).filter(t => t);
            return links.length ? links : split(text(el));
          };
          const items = [];
          for (const el of document.querySelectorAll('th,td,dt,dd,div,span,p,li,b,strong,h2,h3,h4')) {
            if (items.length >= 40) break;
            if (el.childElementCount > 60 || (el.textContent || '').length > 1500 || !el.getClientRects().length) continue;
            const own = text(el);
            let m = alone.exec(own);
            if (m) {
              if (el.parentElement && text(el.parentElement) === own) continue; // 外側の 1 つだけを見る
              const values = [];
              let next = el.nextElementSibling;
              if (next && el.tagName === 'DT') for (; next && next.tagName === 'DD'; next = next.nextElementSibling) values.push(...valuesOf(next));
              else if (next && next.tagName === 'A') for (; next; next = next.nextElementSibling) { if (next.tagName === 'A') values.push(text(next)); }
              else if (next) values.push(...valuesOf(next));
              items.push({ name: m[1], values: values.slice(0, 60) });
            } else if ((m = lead.exec(own)) && !el.querySelector('th,td,dt,dd,div,p,li')) {
              const links = [...el.querySelectorAll('a')].map(text).filter(t => t);
              items.push({ name: m[1], values: (links.length ? links : split(m[2])).slice(0, 60) });
            }
          }
          const heading = [...document.querySelectorAll('h1')].map(text).find(t => t) || '';
          const og = document.querySelector('meta[property="og:title"]')?.content?.trim() || '';
          return { title: heading && (!og || og.includes(heading)) ? heading : og || heading, items };
        })()
        """;

    /// <summary>ページから読んだもの。作品のページでなければ（品番も発売日もなければ。検索の結果など）null。</summary>
    public static VideoPage? Parse(string? json)
    {
        if (string.IsNullOrEmpty(json))
            return null;
        List<(string Name, IReadOnlyList<string> Values)> items;
        string? title;
        try
        {
            using var page = JsonDocument.Parse(json);
            if (page.RootElement.ValueKind != JsonValueKind.Object || !page.RootElement.TryGetProperty("items", out var list) || list.ValueKind != JsonValueKind.Array)
                return null;
            title = page.RootElement.TryGetProperty("title", out var t) && t.ValueKind == JsonValueKind.String ? t.GetString() : null;
            items = [.. list.EnumerateArray().Select(i => (i.GetProperty("name").GetString() ?? "", (IReadOnlyList<string>)[.. i.GetProperty("values").EnumerateArray().Select(v => Clean(v.GetString())).OfType<string>()]))];
        }
        catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException)
        {
            return null;
        }

        IReadOnlyList<string> Of(params string[] names) => [.. names.SelectMany(n => items.Where(i => i.Name == n)).SelectMany(i => i.Values).Distinct(StringComparer.OrdinalIgnoreCase)];
        var codes = Of("品番", "メーカー品番", "配信品番");
        var date = Of("商品発売日", "発売日", "配信開始日").Select(DayIn).FirstOrDefault(d => d is not null);
        if (codes.Count == 0 && date is null)
            return null;
        return new(TitleIn(title), codes, [.. Of("出演者", "出演女優", "女優", "出演").Take(MaxPeople)], Of("メーカー", "メーカー名").FirstOrDefault(), Of("シリーズ", "シリーズ名").FirstOrDefault(),
            [.. Of("ジャンル").Where(g => !Format().IsMatch(g)).Take(MaxGenres)], date);
    }

    /// <summary>同じ品番か。店の中の番号（「118abc00123」「h_1234abc00123」）とも比べる。</summary>
    public static bool IsSameCode(string a, string b) => PartsOf(a) is { } one && PartsOf(b) is { } two && one == two;

    private static (string Head, int Number)? PartsOf(string code) =>
        CodeParts().Match(code) is { Success: true } m ? (m.Groups[1].Value.ToUpperInvariant(), int.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture)) : null;

    /// <summary>値の前後の空白を取り、「:」は全角にする（タグでは種類の区切り）。値でないもの（「----」「すべて表示」など）は null。</summary>
    private static string? Clean(string? value) =>
        value?.Replace(':', '：').Trim() is { Length: > 0 and <= MaxLength } text && !NotValue().IsMatch(text) ? text : null;

    private static string? DayIn(string text) =>
        Day().Match(text) is { Success: true } m && DateOnly.TryParseExact($"{m.Groups[1].Value}-{int.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture):00}-{int.Parse(m.Groups[3].Value, CultureInfo.InvariantCulture):00}", "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day)
            ? day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) : null;

    /// <summary>題名。うしろの店の名前は外す。</summary>
    private static string? TitleIn(string? title)
    {
        var text = ShopName().Replace((title ?? "").ReplaceLineEndings(" "), "").Trim();
        return text.Length is > 0 and <= MaxTitle ? text : null;
    }

    [GeneratedRegex(@"([A-Za-z]{2,6})[-_]?0*(\d{1,5})(?!\d)")]
    private static partial Regex CodeParts();

    [GeneratedRegex(@"(\d{4})[/\-年.](\d{1,2})[/\-月.](\d{1,2})")]
    private static partial Regex Day();

    [GeneratedRegex(@"^[-－―ー─]+$|^(?:▼|▶|＞|>)|(?:すべて|全て|もっと)(?:を)?(?:見る|表示)|^(?:なし|不明)$")]
    private static partial Regex NotValue();

    /// <summary>中身ではなく、画質と売り方だけのもの。</summary>
    [GeneratedRegex(@"^(?:4K|8K|(?:フル)?ハイビジョン|(?:FHD|HD)(?:[（(].*[）)])?|独占配信|配信専用|サンプル動画)$", RegexOptions.IgnoreCase)]
    private static partial Regex Format();

    [GeneratedRegex(@"(?:\s*[-|｜－–]\s*[^-|｜－–]*(?:アダルト|通販|エロ動画)[^-|｜－–]*)?\s*[-|｜－–]\s*[^-|｜－–]*(?:FANZA|DMM|MGS)[^|｜]*$", RegexOptions.IgnoreCase)]
    private static partial Regex ShopName();
}
