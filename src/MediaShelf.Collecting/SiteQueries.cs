using System.Text.RegularExpressions;

namespace MediaShelf.Collecting;

/// <summary>サイトで探す条件。どのサイトでも同じ形で持ち、URL にするときに、サイトごとの書き方にする。</summary>
/// <param name="Words">言葉（空でもよい）。</param>
/// <param name="Genres">選んだジャンル（DLsite は番号、ほかは名前）。</param>
public sealed record SiteQuery(string Words, IReadOnlyList<string> Genres)
{
    public static SiteQuery Empty { get; } = new("", []);

    /// <summary>除くもの（pixiv だけ）。</summary>
    public IReadOnlyList<string> Without { get; init; } = [];

    /// <summary>選んだジャンルの、どれか 1 つに当たればよい（false なら、すべて含む）。</summary>
    public bool Any { get; init; }

    /// <summary>1 つだけ選ぶ分け方（BOOTH の商品の種類・Hugging Face の用途）。空ならすべて。</summary>
    public string Kind { get; init; } = "";

    public bool IsEmpty => string.IsNullOrWhiteSpace(Words) && Genres.Count + Without.Count == 0 && Kind.Length == 0;
}

/// <summary>そのサイトの検索で、言葉のほかに選べるもの。</summary>
/// <param name="Label">ジャンルの、そのサイトでの呼び方（「ジャンル」「タグ」）。選べないサイトでは空。</param>
/// <param name="Types">名前を自分で入れる（一覧から選ぶのでなく）。</param>
/// <param name="PicksAny">「どれか」も選べる。</param>
/// <param name="Excludes">除くことができる。</param>
/// <param name="KindLabel">1 つだけ選ぶ分け方の呼び方（なければ空）。</param>
public sealed record SiteSearchShape(string Label, bool Types = false, bool PicksAny = false, bool Excludes = false, string KindLabel = "")
{
    public bool HasGenres => Label.Length > 0;
}

/// <summary>
/// サイトの検索（2027-01-01 ユーザー希望「全てのサイトで文字での検索ができるようにし、ジャンルがあるサイトでは、そのジャンルを複数選択して検索できるように」。
/// docs/design/features/site-search.md）。条件は URL で決まるので、条件から URL を作り、開いているページの URL から条件を読むだけにする。
/// 検索のページを開いているときは、サイトの画面で選んだ並び順などを残し、ページの番号だけを外す。
/// </summary>
public static partial class SiteQueries
{
    /// <summary>「作る › AIのサイト」の提供元（画面の側の CreateSite.Source と同じ値）。</summary>
    public const string Civitai = "kiln-civitai", HuggingFace = "kiln-hf";

    static readonly SiteSearchShape WordsOnly = new("");

    /// <summary>この検索の欄を出すサイトと、選べるもの。</summary>
    static readonly Dictionary<string, SiteSearchShape> Shapes = new(StringComparer.Ordinal)
    {
        [Sources.Dlsite] = new("ジャンル", PicksAny: true),
        [Sources.Booth] = new("タグ", Types: true, KindLabel: "種類"),
        [Sources.Pixiv] = new("タグ", Types: true, PicksAny: true, Excludes: true),
        [Sources.X] = WordsOnly,
        [Sources.Misskey] = WordsOnly,
        [Sources.YouTube] = WordsOnly,
        [Civitai] = new("種類"),
        [HuggingFace] = new("タグ", Types: true, KindLabel: "用途"),
    };

    /// <summary>選べるもの（検索の欄を出さないサイトは null）。</summary>
    public static SiteSearchShape? ShapeOf(string source) => Shapes.GetValueOrDefault(source);

    /// <summary>条件の検索のページ。何も入っていないか、検索の欄を出さないサイトでは null。</summary>
    /// <param name="current">開いているページ（検索のページなら、並び順などを引き継ぐ。Misskey では、そのサーバーで探す）。</param>
    /// <param name="adult">DLsite で、開いているページから売り場が決まらないとき、R-18 の売り場で探す。</param>
    public static string? Url(string source, SiteQuery query, string? current = null, bool adult = false)
    {
        if (query.IsEmpty || !Shapes.ContainsKey(source))
            return null;
        var here = Uri.TryCreate(current, UriKind.Absolute, out var uri) && uri.Scheme is "https" or "http" ? uri : null;
        var words = Spaces().Replace(query.Words.Trim(), " ");
        return source switch
        {
            Sources.Dlsite => DlsiteUrl(query, words, here, adult),
            Sources.Booth => BoothUrl(query, words, here),
            Sources.Pixiv => PixivUrl(query, words, here),
            Sources.X => Join("https://x.com/search", [("q", words)], Kept(XPage(here), "q", "src")),
            Sources.Misskey => Join($"https://{(here is not null && Misskey.IsHost(here.Host) ? here.Host : new Uri(Misskey.Home).Host)}/search", [("q", words)], []),
            Sources.YouTube => Join("https://www.youtube.com/results", [("search_query", words)], Kept(YouTubePage(here), "search_query")),
            Civitai => Join($"https://{(IsCivitai(here) ? here!.Host : "civitai.red")}/search/models", [("query", words), .. query.Genres.Select(g => ("category", g))], Kept(CivitaiPage(here), "query", "category", "page")),
            _ => Join("https://huggingface.co/models", [("search", words), ("other", string.Join(',', query.Genres)), ("pipeline_tag", query.Kind)], Kept(HuggingFacePage(here), "search", "other", "pipeline_tag", "p")),
        };
    }

    /// <summary>開いているページの条件。検索のページでなければ null。</summary>
    public static SiteQuery? Read(string source, string? url)
    {
        if (!Shapes.ContainsKey(source) || !Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme is not ("https" or "http"))
            return null;
        string Of(string name) => Query(uri).FirstOrDefault(q => q.Name == name).Value ?? "";
        IReadOnlyList<string> All(string name) => [.. Query(uri).Where(q => q.Name == name).Select(q => q.Value).Where(v => v.Length > 0).Distinct()];
        return source switch
        {
            Sources.Dlsite => ReadDlsite(uri),
            Sources.Booth => ReadBooth(uri),
            Sources.Pixiv => PixivPath().Match(uri.AbsolutePath) is { Success: true } m && IsPixiv(uri) ? ReadPixiv(Uri.UnescapeDataString(m.Groups["words"].Value)) : null,
            Sources.X => XPage(uri) is null ? null : new(Of("q"), []),
            Sources.Misskey => Misskey.IsHost(uri.Host) && uri.AbsolutePath == "/search" ? new(Of("q"), []) : null,
            Sources.YouTube => YouTubePage(uri) is null ? null : new(Of("search_query"), []),
            Civitai => CivitaiPage(uri) is null ? null : new(Of("query"), All("category")),
            _ => HuggingFacePage(uri) is null ? null
                : new(Of("search"), [.. All("other").SelectMany(v => v.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)).Distinct()]) { Kind = Of("pipeline_tag") },
        };
    }

    // ───────────── DLsite ─────────────

    /// <summary>DLsite の売り場（URL のはじめ）。同人・PC ソフト・スマホゲーム・コミックと、女性向け。</summary>
    static readonly HashSet<string> DlsiteFloors = ["home", "soft", "app", "maniax", "pro", "appx", "books", "comic", "girls", "girls-pro", "girls-drama", "bl", "bl-pro", "bl-drama", "ai", "aix"];

    static readonly HashSet<string> DlsiteAllAges = ["home", "soft", "app", "comic", "ai"];

    /// <summary>探す売り場：開いているページの売り場。DLsite Play など、売り場でないページからは、R-18 も見るかどうかで決める。ほかのサイトでは空。</summary>
    public static string FloorOf(string source, string? current, bool adult) =>
        source != Sources.Dlsite ? "" : (Uri.TryCreate(current, UriKind.Absolute, out var uri) ? DlsiteFloor(uri) : null) ?? (adult ? "maniax" : "home");

    /// <summary>R-18 の売り場か。</summary>
    public static bool IsAdultFloor(string floor) => floor.Length > 0 && !DlsiteAllAges.Contains(floor);

    static string? DlsiteFloor(Uri? uri) =>
        uri is not null && uri.Host is "www.dlsite.com" or "dlsite.com" && uri.AbsolutePath.Split('/', 3) is [_, var floor, ..] && DlsiteFloors.Contains(floor) ? floor : null;

    /// <summary>
    /// DLsite の検索は、「/売り場/fsr/=/名前/値/名前/値/…」と並べる。空白は「+」（<see cref="Dlsite.SearchWords"/>）。
    /// ジャンルは「genre_and_or/and/genre[0]/056/genre[1]/442」（番号）。
    /// </summary>
    static string DlsiteUrl(SiteQuery query, string words, Uri? here, bool adult)
    {
        var parts = new List<(string Name, string Value)>();
        if (words.Length > 0)
            parts.Add(("keyword", words));
        if (query.Genres.Count > 0)
            parts.AddRange([("genre_and_or", query.Any ? "or" : "and"), .. query.Genres.Select((g, i) => ($"genre[{i}]", g))]);
        // 並び順・作品の形・言語などは、今の検索から引き継ぐ（ジャンルの名前と番号は、上で作り直したので外す）
        var kept = (here is null ? null : DlsiteParts(here))?.Where(p => p.Name is not ("language" or "keyword" or "genre_and_or" or "page") && !p.Name.StartsWith("genre[", StringComparison.Ordinal) && !p.Name.StartsWith("genre_name[", StringComparison.Ordinal)) ?? [];
        return $"{Dlsite.Origin}/{FloorOf(Sources.Dlsite, here?.AbsoluteUri, adult)}/fsr/=/language/jp/" + string.Concat(parts.Concat(kept).Select(p => $"{Uri.EscapeDataString(p.Name)}/{Dlsite.SearchWords(p.Value)}/"));
    }

    static SiteQuery? ReadDlsite(Uri uri)
    {
        if (DlsiteFloor(uri) is null)
            return null;
        if (DlsiteGenrePath().Match(uri.AbsolutePath) is { Success: true } one) // 作品のページのジャンルを押したときの一覧
            return new("", [one.Groups[1].Value]);
        if (DlsiteParts(uri) is not { } parts)
            return null;
        string Of(string name) => parts.FirstOrDefault(p => p.Name == name).Value ?? "";
        return new(Of("keyword"), [.. parts.Where(p => p.Name.StartsWith("genre[", StringComparison.Ordinal) && p.Value.Length > 0).Select(p => p.Value).Distinct()]) { Any = Of("genre_and_or") == "or" };
    }

    /// <summary>検索のページの「名前/値」の並び（検索のページでなければ null）。</summary>
    static List<(string Name, string Value)>? DlsiteParts(Uri uri)
    {
        if (DlsitePath().Match(uri.AbsolutePath) is not { Success: true } m)
            return null;
        var words = m.Groups[1].Value.Split('/').Select(w => Uri.UnescapeDataString(w.Replace('+', ' '))).ToList();
        return [.. Enumerable.Range(0, words.Count / 2).Select(i => (words[i * 2], words[i * 2 + 1])).Where(p => p.Item1.Length > 0)];
    }

    [GeneratedRegex(@"^/[a-z-]+/fsr/=/(.+)$")]
    private static partial Regex DlsitePath();
    [GeneratedRegex(@"^/[a-z-]+/works/genre/=/genre/(\d+)(?:/|$)")]
    private static partial Regex DlsiteGenrePath();

    // ───────────── BOOTH ─────────────

    /// <summary>「/ja/search/言葉」「/ja/browse/種類?q=言葉」「/ja/items」（タグだけ）。タグは「tags[]=A&amp;tags[]=B」で、すべて含むものになる。</summary>
    static string BoothUrl(SiteQuery query, string words, Uri? here)
    {
        var page = here is not null && here.Host == "booth.pm" && BoothPath().Match(here.AbsolutePath) is { Success: true } m ? m : null;
        var root = $"https://booth.pm/{(page?.Groups["language"] is { Success: true } language ? language.Value : "ja")}/";
        var tags = query.Genres.Select(g => ("tags[]", g));
        var kept = Kept(page is null ? null : here, "q", "tags[]", "page");
        return query.Kind.Length > 0 ? Join($"{root}browse/{Uri.EscapeDataString(query.Kind)}", [("q", words), .. tags], kept)
            : words.Length > 0 ? Join($"{root}search/{Uri.EscapeDataString(words)}", [.. tags], kept)
            : Join($"{root}items", [.. tags], kept);
    }

    static SiteQuery? ReadBooth(Uri uri)
    {
        if (uri.Host != "booth.pm" || BoothPath().Match(uri.AbsolutePath) is not { Success: true } m)
            return null;
        var query = Query(uri);
        var words = m.Groups["words"].Success ? Uri.UnescapeDataString(m.Groups["words"].Value) : query.FirstOrDefault(q => q.Name == "q").Value ?? "";
        return new(words, [.. query.Where(q => q.Name == "tags[]" && q.Value.Length > 0).Select(q => q.Value).Distinct()]) { Kind = Uri.UnescapeDataString(m.Groups["kind"].Value) };
    }

    [GeneratedRegex(@"^/(?:(?<language>[a-z]{2}(?:-[a-z]{2})?)/)?(?:search/(?<words>[^/]+)|browse/(?<kind>[^/]+)|items)/?$")]
    private static partial Regex BoothPath();

    // ───────────── pixiv ─────────────

    static bool IsPixiv(Uri? uri) => uri is not null && uri.Host is "www.pixiv.net" or "pixiv.net";

    /// <summary>pixiv は、言葉もタグも 1 つの文に並べる：「猫 雨」はすべて含む、「(猫 OR 犬)」はどれか、「-漫画」は除く。</summary>
    static string PixivUrl(SiteQuery query, string words, Uri? here)
    {
        var page = IsPixiv(here) && PixivPath().Match(here!.AbsolutePath) is { Success: true } m ? m : null;
        var tags = query.Any && query.Genres.Count > 1 ? $"({string.Join(" OR ", query.Genres)})" : string.Join(' ', query.Genres);
        var all = string.Join(' ', new[] { words, tags, string.Join(' ', query.Without.Select(w => "-" + w)) }.Where(t => t.Length > 0));
        return Join($"https://www.pixiv.net/tags/{Uri.EscapeDataString(all)}/{(page?.Groups["kind"] is { Success: true } kind ? kind.Value : "artworks")}", [], Kept(page is null ? null : here, "p"));
    }

    /// <summary>言葉とタグは見分けられないので、並べたものは言葉として読む（画面は、自分で開いた条件なら、選んだ形のまま出す）。</summary>
    static SiteQuery ReadPixiv(string text)
    {
        var any = PixivAny().Match(text);
        var tags = any.Success ? any.Groups[1].Value.Split(" OR ", StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries) : [];
        var rest = (any.Success ? text.Remove(any.Index, any.Length) : text).Split(' ', StringSplitOptions.RemoveEmptyEntries);
        return new(string.Join(' ', rest.Where(w => !IsMinus(w))), [.. tags.Distinct()]) { Any = tags.Length > 1, Without = [.. rest.Where(IsMinus).Select(w => w[1..]).Distinct()] };

        static bool IsMinus(string word) => word.Length > 1 && word[0] == '-';
    }

    [GeneratedRegex(@"^/(?:[a-z]{2}/)?tags/(?<words>[^/]+)(?:/(?<kind>artworks|illustrations|manga|novels))?/?$")]
    private static partial Regex PixivPath();
    [GeneratedRegex(@"(?<!\S)\(([^()]*(?:\([^()]*\)[^()]*)* OR [^()]*(?:\([^()]*\)[^()]*)*)\)(?!\S)")]
    private static partial Regex PixivAny();

    // ───────────── ほか ─────────────

    static Uri? XPage(Uri? uri) => uri is not null && uri.Host is "x.com" or "twitter.com" && uri.AbsolutePath == "/search" ? uri : null;

    static Uri? YouTubePage(Uri? uri) => uri is not null && uri.Host is "www.youtube.com" or "youtube.com" && uri.AbsolutePath == "/results" ? uri : null;

    static bool IsCivitai(Uri? uri) => uri is not null && uri.Host is "civitai.red" or "civitai.com" or "civitai.green";

    static Uri? CivitaiPage(Uri? uri) => IsCivitai(uri) && uri!.AbsolutePath == "/search/models" ? uri : null;

    static Uri? HuggingFacePage(Uri? uri) => uri is not null && uri.Host == "huggingface.co" && uri.AbsolutePath == "/models" ? uri : null;

    // ───────────── 部品 ─────────────

    /// <summary>今の検索のページから引き継ぐもの（作り直すものを除く）。</summary>
    static IEnumerable<(string Name, string Value)> Kept(Uri? page, params string[] made) => page is null ? [] : Query(page).Where(q => !made.Contains(q.Name));

    static string Join(string address, IEnumerable<(string Name, string Value)> made, IEnumerable<(string Name, string Value)> kept)
    {
        var all = made.Where(q => q.Value.Length > 0).Concat(kept).Select(q => $"{Uri.EscapeDataString(q.Name)}={Uri.EscapeDataString(q.Value)}").ToList();
        return all.Count == 0 ? address : $"{address}?{string.Join('&', all)}";
    }

    static List<(string Name, string Value)> Query(Uri uri) =>
        [.. uri.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries).Select(p => p.Split('=', 2)).Select(p => (Uri.UnescapeDataString(p[0]), p.Length > 1 ? Uri.UnescapeDataString(p[1].Replace('+', ' ')) : ""))];

    [GeneratedRegex(@"\s+")]
    private static partial Regex Spaces();
}
