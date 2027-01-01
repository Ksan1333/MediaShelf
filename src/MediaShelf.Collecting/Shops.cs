using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace MediaShelf.Collecting;

/// <summary>店で売っている品。</summary>
/// <param name="Id">店の中の番号（RJ01234567 など）。</param>
/// <param name="Price">値段（「1,309 円」。書いていなければ null）。</param>
public sealed record ShopItem(string Shop, string Id, string Title, string Url, string? Picture = null, string? Price = null, bool Adult = false);

/// <summary>店の中のサークル（作者の店の候補）。</summary>
/// <param name="Sample">そのサークルの品の題名（合っているか確かめるため）。</param>
/// <param name="Count">見つかった品の数。</param>
/// <param name="IsSameName">サークルか作家の名前が、探した名前と同じ。</param>
public sealed record ShopCircle(string Shop, string Name, string Url, string Sample, int Count, bool IsSameName);

/// <summary>サークルと、探した名前のうち同じだったもの（<see cref="CreatorSiteSearch.Key"/> の形）。</summary>
/// <param name="HasPeople">品に作家の名前が書いてある。</param>
internal sealed record ShopCandidate(ShopCircle Circle, IReadOnlySet<string> AsCircle, IReadOnlySet<string> AsPerson, bool HasPeople);

/// <summary>読むページ。</summary>
/// <param name="Adult">成人向けも見る読み方（利用者が「18 歳以上」の設定をオンにしたとき）。</param>
public sealed record ShopPage(string Shop, string Url, bool Adult = false)
{
    /// <summary>前に読んだ品を覚える名前（成人向けも見る読み方に変えたら、はじめから覚え直す）。</summary>
    public string Key => Adult ? Url + "#18" : Url;

    /// <summary>年齢の確認に「はい」と答えたときに、店のページが置く印（ほかの店は URL で答える）。</summary>
    public string? Cookie => !Adult ? null : Shop switch { Shops.Booth => "adult=t", Shops.Toranoana => "adflg=0", _ => null };
}

/// <summary>
/// 作者の新作を見る店（2026-12-23 ユーザー希望「登録している作者の新しいアイテムが出たら通知する」。BOOTH・DLsite・メロンブックス・とらのあな）。
/// 作者に登録した URL から店を見分け、サークルのページと検索結果のページから、品とサークルを読む。通信はしない。
/// </summary>
public static partial class Shops
{
    public const string Booth = "booth", Dlsite = Sources.Dlsite, Melonbooks = "melonbooks", Toranoana = "toranoana";

    public static readonly IReadOnlyList<string> All = [Booth, Dlsite, Melonbooks, Toranoana];

    public static string NameOf(string shop) => shop switch { Booth => "BOOTH", Dlsite => "DLsite", Melonbooks => "メロンブックス", Toranoana => "とらのあな", _ => shop };

    /// <summary>続けて読むときに空ける時間（DLsite は robots.txt の Crawl-delay のとおり）。</summary>
    public static TimeSpan GapOf(string shop) => TimeSpan.FromSeconds(shop == Dlsite ? 10 : 5);

    /// <summary>作者に登録した URL の店と、その中のサークル（店でなければ null）。</summary>
    public static (string Shop, string Circle)? Find(string? url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var u) || u.Scheme is not ("https" or "http"))
            return null;
        var host = u.Host.ToLowerInvariant();
        if (BoothShop(u) is { } name)
            return (Booth, name);
        if (host is "www.dlsite.com" or "dlsite.com")
            return CreatorAccounts.Parse(url) is { Source: Sources.Dlsite } account ? (Dlsite, account.AccountId) : null;
        if (host is "www.melonbooks.co.jp" or "melonbooks.co.jp")
            return MelonCircle().Match(u.PathAndQuery) is { Success: true } m ? (Melonbooks, m.Groups[1].Value) : null;
        if (host == "ecs.toranoana.jp")
            return ToraCircle().Match(u.AbsolutePath) is { Success: true } t ? (Toranoana, t.Groups[1].Value) : null;
        return null;
    }

    /// <summary>
    /// BOOTH の店（〇〇.booth.pm）の〇〇。店でなければ null。
    /// <see cref="Find"/> は DLsite の URL を <see cref="CreatorAccounts.Parse"/> に聞くので、Parse からは Find でなくこちらを呼ぶ（互いに呼び続けて落ちる）。
    /// </summary>
    internal static string? BoothShop(Uri u) =>
        u.Host.ToLowerInvariant() is var host && host.EndsWith(".booth.pm", StringComparison.Ordinal)
            && host[..^".booth.pm".Length] is { Length: > 0 } name && !NotShops.Contains(name) && !name.Contains('.') ? name : null;

    /// <summary>booth.pm の下の、店ではないもの。</summary>
    private static readonly HashSet<string> NotShops = ["www", "accounts", "asset", "manage", "s", "s2", "s6", "api"];

    /// <summary>サークルの品が並ぶページ。店でなければ空。</summary>
    /// <param name="adult">成人向けの品も見る（年齢を確かめるページを通る。利用者が 18 歳以上だと答えたときだけ）。</param>
    public static IReadOnlyList<ShopPage> PagesOf(string? url, bool adult)
    {
        if (Find(url) is not var (shop, circle))
            return [];
        return shop switch
        {
            Booth => [new(shop, $"https://{circle}.booth.pm/items", adult)],
            Dlsite => [.. DlsiteFloors(adult).Select(f => new ShopPage(shop, circle.StartsWith("creater/", StringComparison.Ordinal)
                ? $"{Collecting.Dlsite.Origin}/{f}/fsr/=/keyword_creater/{Collecting.Dlsite.SearchPhrase(circle["creater/".Length..])}/order/release_d/"
                : $"{Collecting.Dlsite.Origin}/{f}/circle/profile/=/maker_id/{circle}.html", adult))],
            Melonbooks => [new(shop, $"https://www.melonbooks.co.jp/circle/index.php?circle_id={circle}{(adult ? MelonYes : "")}", adult)],
            _ => [.. ToraFloors(adult).Select(f => new ShopPage(shop, $"https://ecs.toranoana.jp/{f}/ec/cot/circle/{circle}/all/", adult))],
        };
    }

    /// <summary>作者の名前で探すページ。</summary>
    public static IReadOnlyList<ShopPage> SearchPages(string name, bool adult)
    {
        name = name.Trim();
        if (name.Length == 0)
            return [];
        var q = Uri.EscapeDataString(name);
        return
        [
            new(Booth, $"https://booth.pm/ja/search/{q}{(adult ? "?adult=include" : "")}", adult),
            .. DlsiteFloors(adult).Select(f => new ShopPage(Dlsite, $"{Collecting.Dlsite.Origin}/{f}/fsr/=/keyword/{Collecting.Dlsite.SearchPhrase(name)}/", adult)),
            .. new[] { "circle", "author" }.Select(by => new ShopPage(Melonbooks,
                $"https://www.melonbooks.co.jp/search/search.php?mode=search&search_disp=&category_id=0&text_type={by}&name={q}{(adult ? MelonYes : "")}", adult)),
            .. ToraFloors(adult).Select(f => new ShopPage(Toranoana, $"https://ecs.toranoana.jp/{f}/ec/app/catalog/list/?searchWord={q}", adult)),
        ];
    }

    /// <summary>利用者が自分で開く、同人誌の通販の検索のページ（年齢の確認は、開いた先で利用者が答える）。Go は js/comike-data.js の mailLinks。</summary>
    public static IReadOnlyList<(string Name, string Url)> MailSearches(string circle, bool adult) => Uri.EscapeDataString(circle.Trim()) is not { Length: > 0 } q ? [] :
    [
        ("BOOTH", $"https://booth.pm/ja/search/{q}{(adult ? "?adult=include" : "")}"),
        ("メロンブックス", $"https://www.melonbooks.co.jp/search/search.php?mode=search&search_disp=&category_id=0&text_type=circle&name={q}"),
        ("とらのあな", $"https://ecs.toranoana.jp/{(adult ? "tora_r" : "tora")}/ec/app/catalog/list/?searchWord={q}"),
    ];

    /// <summary>「店で探す」の店（メニューの順）。</summary>
    public static readonly IReadOnlyList<string> WorkShops = [Dlsite, Booth, Melonbooks, Toranoana];

    /// <summary>利用者が自分で開く、作品の題名の検索のページ（年齢の確認は、開いた先で利用者が答える）。</summary>
    /// <param name="dlsiteId">DLsite の作品番号（分かっていれば、作品のページ）。</param>
    public static string WorkSearch(string shop, string title, bool adult, string? dlsiteId = null) => Uri.EscapeDataString(title.Trim()) is var q && shop switch
    {
        Dlsite => dlsiteId is not null ? Collecting.Dlsite.WorkUrl(dlsiteId) : $"{Collecting.Dlsite.Origin}/{(adult ? "maniax" : "home")}/fsr/=/language/jp/keyword/{Collecting.Dlsite.SearchWords(title)}/",
        Booth => $"https://booth.pm/ja/search/{q}{(adult ? "?adult=include" : "")}",
        Melonbooks => $"https://www.melonbooks.co.jp/search/search.php?mode=search&search_disp=&category_id=0&text_type=title&name={q}",
        Toranoana => $"https://ecs.toranoana.jp/{(adult ? "tora_r" : "tora")}/ec/app/catalog/list/?searchWord={q}",
        _ => null,
    } is { } url ? url : throw new ArgumentOutOfRangeException(nameof(shop));

    /// <summary>メロンブックスの年齢の確認の「表示する」のリンクと同じもの。</summary>
    private const string MelonYes = "&adult_view=1&nrdp=1";

    /// <summary>品の代わりに、年齢の確認が出たページか。</summary>
    public static bool AsksAge(ShopPage page, string html) => page.Shop switch
    {
        Booth => html.Contains("js-approve-adult", StringComparison.Ordinal),
        Melonbooks => html.Contains("<h2>年齢認証</h2>", StringComparison.Ordinal),
        _ => false,
    };

    private static string[] DlsiteFloors(bool adult) => adult ? ["home", "maniax"] : ["home"];

    private static string[] ToraFloors(bool adult) => adult ? ["tora", "tora_r"] : ["tora"];

    /// <summary>ページに並ぶ品（同じ品は 1 つ）。</summary>
    public static IReadOnlyList<ShopItem> ItemsOn(ShopPage page, string html) => [.. RowsOn(page, html).Select(r => r.Item).DistinctBy(i => i.Id)];

    /// <summary>DLsite の検索結果のページの作品（題名とサークルと作家）。</summary>
    public static IReadOnlyList<DlsiteCandidate> DlsiteWorksOn(string html) =>
        [.. RowsOn(new(Dlsite, ""), html).Select(r => new DlsiteCandidate(r.Item.Id, r.Item.Title, r.Circle.Length > 0 ? r.Circle : null, r.People.Count > 0 ? r.People : null)).DistinctBy(c => c.Id)];

    /// <summary>検索結果のページに出てくるサークル（名前が同じもの、品の多いものの順）。</summary>
    public static IReadOnlyList<ShopCircle> CirclesOn(IReadOnlyCollection<string> names, IEnumerable<(ShopPage Page, string Html)> pages) =>
        [.. CandidatesOn(names, pages).Select(c => c.Circle)];

    /// <summary>サークルごとに、どの名前がサークル名・作家名と同じだったかを付ける。</summary>
    internal static IReadOnlyList<ShopCandidate> CandidatesOn(IReadOnlyCollection<string> names, IEnumerable<(ShopPage Page, string Html)> pages)
    {
        var keys = names.Select(CreatorSiteSearch.Key).Where(k => k.Length > 0).ToHashSet(StringComparer.Ordinal);
        return [.. pages.SelectMany(p => RowsOn(p.Page, p.Html)).Where(r => r.CircleUrl is not null && Find(r.CircleUrl) is not null)
            .GroupBy(r => Find(r.CircleUrl)!.Value)
            .Select(g =>
            {
                var circle = g.Select(r => CreatorSiteSearch.Key(r.Circle)).Where(keys.Contains).ToHashSet(StringComparer.Ordinal);
                var people = g.SelectMany(r => r.People).Select(CreatorSiteSearch.Key).ToHashSet(StringComparer.Ordinal);
                var first = g.First();
                return new ShopCandidate(new(g.Key.Shop, first.Circle, first.CircleUrl!, first.Item.Title, g.Select(r => r.Item.Id).Distinct().Count(), circle.Count > 0 || people.Overlaps(keys)),
                    circle, people.Where(keys.Contains).ToHashSet(StringComparer.Ordinal), people.Count > 0);
            })
            .OrderByDescending(c => c.Circle.IsSameName).ThenByDescending(c => c.Circle.Count)];
    }

    /// <summary>サークルのページの品のうち、その作家のものの割合（作家の名前が書いていない品は数えない。どれにも書いていなければ 0）。</summary>
    internal static double ShareOf(IReadOnlySet<string> people, IEnumerable<(ShopPage Page, string Html)> pages)
    {
        var rows = pages.SelectMany(p => RowsOn(p.Page, p.Html)).Where(r => r.People.Count > 0).ToList();
        return rows.Count == 0 ? 0 : (double)rows.Count(r => r.People.Any(a => people.Contains(CreatorSiteSearch.Key(a)))) / rows.Count;
    }

    // ---- ページの読み取り ----

    private sealed record Row(ShopItem Item, string Circle = "", string? CircleUrl = null, IReadOnlyList<string>? Names = null)
    {
        public IReadOnlyList<string> People => Names ?? [];
    }

    private static IEnumerable<Row> RowsOn(ShopPage page, string html) => page.Shop switch
    {
        Booth => BoothRows(html),
        Dlsite => Pieces(html, DlsiteStart()).Select(DlsiteRow).OfType<Row>(),
        Melonbooks => Pieces(html, MelonStart()).Select(MelonRow).OfType<Row>(),
        Toranoana => Pieces(html, ToraStart()).Select(ToraRow).OfType<Row>(),
        _ => [],
    };

    /// <summary>品の始まりごとに切り分ける（最初の品より前は捨てる）。</summary>
    private static IEnumerable<string> Pieces(string html, Regex start)
    {
        var at = start.Matches(html).Select(m => m.Index).ToList();
        for (var i = 0; i < at.Count; i++)
            yield return html[at[i]..(i + 1 < at.Count ? at[i + 1] : Math.Min(html.Length, at[i] + 20_000))];
    }

    private static IEnumerable<Row> BoothRows(string html)
    {
        // 店のページ: 品ごとの JSON が属性に入っている
        foreach (Match m in BoothData().Matches(html))
        {
            Row? row = null;
            try
            {
                using var json = JsonDocument.Parse(WebUtility.HtmlDecode(m.Groups[1].Value));
                var o = json.RootElement;
                if (o.TryGetProperty("id", out var id) && o.TryGetProperty("name", out var name) && name.GetString() is { Length: > 0 } title
                    && !(o.TryGetProperty("is_placeholder", out var empty) && empty.ValueKind == JsonValueKind.True))
                {
                    var picture = o.TryGetProperty("thumbnail_image_urls", out var pictures) && pictures.ValueKind == JsonValueKind.Array ? pictures.EnumerateArray().FirstOrDefault().ToString() : null;
                    row = new(new(Booth, id.ToString(), title, $"https://booth.pm/ja/items/{id}", Picture(picture),
                        o.TryGetProperty("price", out var price) ? Yen(price.ToString()) : null, o.TryGetProperty("is_adult", out var adult) && adult.ValueKind == JsonValueKind.True));
                }
            }
            catch (JsonException)
            {
                // 形が変わった品は読まない
            }
            if (row is not null)
                yield return row;
        }
        // 検索結果のページ
        foreach (var piece in Pieces(html, BoothStart()))
        {
            if (Text(BoothId().Match(piece)) is not { } id || Text(BoothName().Match(piece)) is not { } title)
                continue;
            var shop = BoothShop().Match(piece);
            yield return new(new(Booth, id, title, $"https://booth.pm/ja/items/{id}", Picture(Text(BoothPicture().Match(piece))), Yen(Text(BoothPrice().Match(piece)))),
                Text(shop, 2) ?? "", Text(shop));
        }
    }

    private static Row? DlsiteRow(string piece)
    {
        if (Text(DlsiteId().Match(piece)) is not { } id || DlsiteTitle().Match(piece) is not { Success: true } link || Text(link, 2) is not { } title)
            return null;
        var url = Text(link)!;
        var maker = DlsiteMaker().Match(piece);
        return new(new(Dlsite, id, title, url, Picture(Text(DlsitePicture().Match(piece))), Yen(Text(DlsitePrice().Match(piece))), !url.Contains("/home/", StringComparison.Ordinal)),
            Text(maker, 2) ?? "", Text(maker), [.. DlsitePerson().Matches(piece).Select(m => Text(m)).OfType<string>()]);
    }

    private static Row? MelonRow(string piece)
    {
        var link = MelonStart().Match(piece);
        if (Text(link) is not { } id || Text(link, 2) is not { } title)
            return null;
        var circle = MelonCircleLink().Match(piece);
        return new(new(Melonbooks, id, title, $"https://www.melonbooks.co.jp/detail/detail.php?product_id={id}", Picture(Text(LazyPicture().Match(piece))),
                Yen(Text(MelonPrice().Match(piece))), AdultWord().IsMatch(piece)),
            Text(circle, 2) ?? "", Text(circle) is { } number ? $"https://www.melonbooks.co.jp/circle/index.php?circle_id={number}" : null,
            [.. MelonPerson().Matches(piece).Select(m => Text(m)).OfType<string>()]);
    }

    private static Row? ToraRow(string piece)
    {
        var link = ToraTitle().Match(piece);
        if (Text(link, 2) is not { } id || Text(link, 3) is not { } title)
            return null;
        var circle = ToraCircleLink().Match(piece);
        return new(new(Toranoana, id, title, "https://ecs.toranoana.jp" + Text(link), Picture(Text(LazyPicture().Match(piece))),
                Yen(Text(ToraPrice().Match(piece))), Text(link)!.StartsWith("/tora_r/", StringComparison.Ordinal)),
            Text(circle, 2) ?? "", Text(circle) is { } path ? "https://ecs.toranoana.jp" + path : null, [.. ToraPerson().Matches(piece).Select(m => Text(m)).OfType<string>()]);
    }

    private static string? Text(Match m, int group = 1) =>
        m.Success && m.Groups[group].Success && WebUtility.HtmlDecode(m.Groups[group].Value).Trim() is { Length: > 0 } text ? text : null;

    /// <summary>「¥ 3,700」「1,309」→「3,700 円」。</summary>
    private static string? Yen(string? text) =>
        text is not null && Number().Match(text) is { Success: true } m && int.TryParse(m.Value.Replace(",", "", StringComparison.Ordinal), out var yen) ? $"{yen:N0} 円" : null;

    /// <summary>絵の URL（「//」で始まるものは https にする。http・https のほかは読まない）。</summary>
    private static string? Picture(string? url)
    {
        if (string.IsNullOrEmpty(url))
            return null;
        if (url.StartsWith("//", StringComparison.Ordinal))
            url = "https:" + url;
        return Uri.TryCreate(url, UriKind.Absolute, out var u) && u.Scheme == "https" ? u.AbsoluteUri : null;
    }

    [GeneratedRegex(@"^/circle/(?:index\.php)?\?(?:[^#]*&)?circle_id=(\d+)", RegexOptions.IgnoreCase)]
    private static partial Regex MelonCircle();
    [GeneratedRegex(@"^/tora(?:_r)?/ec/cot/circle/([A-Za-z0-9]+)(?:/|$)")]
    private static partial Regex ToraCircle();
    [GeneratedRegex(@"\d[\d,]*")]
    private static partial Regex Number();
    [GeneratedRegex(@"成年|成人|R-?18|18禁", RegexOptions.IgnoreCase)]
    private static partial Regex AdultWord();
    [GeneratedRegex("data-src=\"([^\"]+)\"")]
    private static partial Regex LazyPicture();

    [GeneratedRegex("data-item=\"(\\{[^\"]*\\})\"")]
    private static partial Regex BoothData();
    [GeneratedRegex("<li\\s+class=\"item-card[^>]*data-product-id=\"")]
    private static partial Regex BoothStart();
    [GeneratedRegex("data-product-id=\"(\\d+)\"")]
    private static partial Regex BoothId();
    [GeneratedRegex("data-product-name=\"([^\"]+)\"")]
    private static partial Regex BoothName();
    [GeneratedRegex("data-product-price=\"(\\d+)\"")]
    private static partial Regex BoothPrice();
    [GeneratedRegex("data-original=\"([^\"]+)\"")]
    private static partial Regex BoothPicture();
    [GeneratedRegex("href=\"(https://[a-z0-9-]+\\.booth\\.pm/)\"[^>]*>\\s*<div[^>]*>\\s*<img\\s+alt=\"([^\"]*)\"")]
    private static partial Regex BoothShop();

    [GeneratedRegex("<li\\s+data-component=\"search-result-item\"")]
    private static partial Regex DlsiteStart();
    [GeneratedRegex("data-list_item_product_id=\"([A-Z]{2}\\d+)\"")]
    private static partial Regex DlsiteId();
    [GeneratedRegex("search-result-title-link\"\\s+href=\"([^\"]+)\"\\s+title=\"([^\"]+)\"")]
    private static partial Regex DlsiteTitle();
    [GeneratedRegex(@"'(//img\.dlsite\.jp/[^']+\.jpg)'")]
    private static partial Regex DlsitePicture();
    [GeneratedRegex("class=\"work_price_base\">([\\d,]+)<")]
    private static partial Regex DlsitePrice();
    [GeneratedRegex("class=\"maker_name\"[^>]*>\\s*<a\\s+href=\"([^\"]+)\"[^>]*>([^<]+)<")]
    private static partial Regex DlsiteMaker();
    [GeneratedRegex("/keyword_creater/[^\"]*\"[^>]*>([^<]+)<")]
    private static partial Regex DlsitePerson();

    [GeneratedRegex("<a\\s+href=\"/detail/detail\\.php\\?product_id=(\\d+)\"\\s+title=\"([^\"]+)\"")]
    private static partial Regex MelonStart();
    [GeneratedRegex("/circle/index\\.php\\?circle_id=(\\d+)\"[^>]*>([^<]+)<")]
    private static partial Regex MelonCircleLink();
    [GeneratedRegex("text_type=author&(?:amp;)?name=[^\"]*\"[^>]*>([^<]+)<")]
    private static partial Regex MelonPerson();
    [GeneratedRegex("class=\"item-price\">([^<]+)<")]
    private static partial Regex MelonPrice();

    [GeneratedRegex("<li\\s+class=\"product-list-item")]
    private static partial Regex ToraStart();
    [GeneratedRegex("class=\"product-list-title\">\\s*<a\\s+href=\"(/tora(?:_r)?/ec/item/(\\d+)/)\"[^>]*>([^<]+)<")]
    private static partial Regex ToraTitle();
    [GeneratedRegex("href=\"(/tora(?:_r)?/ec/cot/circle/[A-Za-z0-9]+/all/)\"[^>]*>\\s*<span>([^<]+)<")]
    private static partial Regex ToraCircleLink();
    [GeneratedRegex("name=\"product-list-actor\"[^>]*>\\s*<span>([^<]+)<")]
    private static partial Regex ToraPerson();
    [GeneratedRegex("class=\"product-list-price\">\\s*<span[^>]*>([\\d,]+)<")]
    private static partial Regex ToraPrice();
}
