using System.Globalization;
using System.Text.RegularExpressions;

namespace MediaShelf.Collecting;

/// <summary>絞り込みで選べるもの 1 つ。</summary>
/// <param name="Url">選んだときに開く、同じ一覧のページ（いつも 1 ページ目）。</param>
public sealed record SiteChoice(string Value, string Name, string Url);

/// <summary>サイトの一覧の絞り込み 1 つ（並び順・言語など）。</summary>
/// <param name="Value">今開いているページで選ばれているもの。</param>
public sealed record SiteFilter(string Key, string Label, string Value, IReadOnlyList<SiteChoice> Choices)
{
    public SiteChoice Current => Choices.First(c => c.Value == Value);

    /// <summary>はじめの選択（すべて・サイトの並びのまま）から変えているか。</summary>
    public bool IsSet => Value != Choices[0].Value;
}

/// <summary>ページに載っていた、サイト自身の絞り込みのリンク（overlay.js が読む。今は Pawchive の期間だけ）。</summary>
public sealed record SiteOffer(string Value, string Url);

/// <summary>人気の投稿を、前の日・次の日（週・月）へ送るボタン 1 つ。</summary>
/// <param name="Url">開くページ。まだ来ていない日へは送らないので null。</param>
public sealed record SiteStep(string Name, bool IsBack, string? Url);

/// <summary>
/// 作品を並べるサイト（hitomi.la・nhentai・e-hentai・Rule34Video・Pawchive）の一覧の絞り込み（2026-12-30 ユーザー希望）。
/// どれも URL で決まるので、今の URL から選ばれているものを読み、選んだときの URL を作るだけにする。一覧でないページ（作品・ログインなど）では空。
/// </summary>
public static partial class SiteFilters
{
    public const string Sort = "sort", Period = "period", Length = "length", Quality = "quality", Language = "language", Kind = "kind";

    public static IReadOnlyList<SiteFilter> Of(string source, string? url, IReadOnlyList<SiteOffer>? offers = null) =>
        !Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme is not ("https" or "http") ? [] : source switch
        {
            Sources.Hitomi => HitomiList.Read(uri)?.Filters() ?? [],
            Sources.Nhentai => NhentaiList.Read(uri)?.Filters() ?? [],
            Sources.EHentai => EHentaiList.Read(uri)?.Filters() ?? [],
            Sources.Rule34Video => Rule34(uri),
            Sources.Pawchive => Pawchive(uri, offers ?? []),
            _ => [],
        };

    /// <summary>今の値が一覧になければ、そのままの名前で足す（サイトの画面で、ここにないものを選んだとき）。</summary>
    static SiteFilter Make(string key, string label, string value, IEnumerable<(string Value, string Name)> choices, Func<string, string> urlOf)
    {
        var list = choices.Select(c => new SiteChoice(c.Value, c.Name, urlOf(c.Value))).ToList();
        if (list.All(c => c.Value != value))
            list.Add(new(value, value, urlOf(value)));
        return new(key, label, value, list);
    }

    // ───────────── hitomi.la ─────────────

    /// <summary>hitomi.la の作品の言語（一覧の名前の終わり。「-japanese.html」）の、画面に出す名前。</summary>
    public static string LanguageName(string language) => Languages.FirstOrDefault(l => l.Value == language) is { Name: { } name } ? name : language;

    /// <summary>hitomi.la の作者のページの言語（「all」はすべて）。ほかのサイト・ページは null。</summary>
    public static string? LanguageOf(string source, string? url) =>
        source == Sources.Hitomi && Uri.TryCreate(url, UriKind.Absolute, out var uri) ? HitomiList.Read(uri)?.Language : null;

    /// <summary>同じ一覧を、別の言語で開く URL（読めなければそのまま）。</summary>
    public static string WithLanguage(string url, string language) =>
        Of(Sources.Hitomi, url).FirstOrDefault(f => f.Key == Language)?.Choices.FirstOrDefault(c => c.Value == language)?.Url ?? url;

    static readonly (string Value, string Name)[] Languages =
    [
        ("all", "すべての言語"), ("japanese", "日本語"), ("english", "英語"), ("chinese", "中国語"), ("korean", "韓国語"), ("spanish", "スペイン語"), ("french", "フランス語"),
        ("german", "ドイツ語"), ("italian", "イタリア語"), ("portuguese", "ポルトガル語"), ("russian", "ロシア語"), ("polish", "ポーランド語"), ("thai", "タイ語"), ("vietnamese", "ベトナム語"), ("indonesian", "インドネシア語"),
    ];

    /// <summary>並び順（サイトの「Order by」と同じもの）。</summary>
    static readonly (string Value, string Name)[] HitomiSorts =
    [
        ("", "追加の新しい順"), ("published", "公開の新しい順"), ("today", "人気（今日）"), ("week", "人気（今週）"), ("month", "人気（今月）"), ("year", "人気（今年）"), ("random", "ばらばら"),
    ];

    static readonly (string Value, string Name)[] HitomiKinds =
        [("", "すべての種類"), ("doujinshi", "同人誌"), ("manga", "漫画"), ("artistcg", "イラスト集（CG）"), ("gamecg", "ゲーム CG"), ("imageset", "画像集"), ("anime", "アニメ")];

    /// <summary>
    /// hitomi.la の一覧。URL の形はサイトの galleryblock.js・search.js と同じ：「/index-言語」「/popular/week-言語」「/date/published-言語」「/分け方/名前-言語」「/分け方/popular/week/名前-言語」と、
    /// 言葉で探す「/search.html?artist:名前 type:manga language:japanese orderby:popular orderbykey:week」。
    /// </summary>
    /// <param name="Area">分け方（artist・group・series・character・tag・type）。全体と検索は空。</param>
    /// <param name="Words">検索の言葉（言語・種類・並び順のほか）。検索のページでなければ null。</param>
    sealed record HitomiList(string Area, string Name, string Language, string Sort, string Kind, string? Words)
    {
        public static HitomiList? Read(Uri uri)
        {
            if (uri.Host is not ("hitomi.la" or "www.hitomi.la"))
                return null;
            var path = Uri.UnescapeDataString(uri.AbsolutePath);
            if (path == "/")
                return new("", "", "all", "", "", null);
            if (path == "/search.html")
                return ReadSearch(Uri.UnescapeDataString(uri.Query.TrimStart('?')));
            if (HitomiPath().Match(path) is not { Success: true } m)
                return null;
            var (area, sort, name, language) = (m.Groups["area"].Value, m.Groups["sort"].Value, m.Groups["name"].Value, m.Groups["language"].Value);
            if (area.Length == 0 && name.Length > 0 && name != "index") // 「/alltags-a.html」などは作品の一覧ではない
                return null;
            return area == "type" ? new("", "", language, sort, name, null) : new(area, area.Length > 0 ? name : "", language, sort, "", null);
        }

        static HitomiList? ReadSearch(string query)
        {
            var (language, sort, by, kind, words) = ("all", "", "", "", new List<string>());
            foreach (var word in query.Split(' ', StringSplitOptions.RemoveEmptyEntries))
                switch (word.Split(':', 2))
                {
                    case ["language", var value]: language = value; break;
                    case ["type", var value]: kind = value; break;
                    case ["orderby" or "sortby", var value]: by = value; break;
                    case ["orderbykey" or "sortbykey", var value]: sort = value; break;
                    case ["orderbydirection" or "sortbydirection", "random"]: by = "random"; break;
                    default: words.Add(word); break;
                }
            sort = by switch { "random" => "random", "datepublished" => "published", "popular" => sort.Length > 0 ? sort : "year", _ => sort == "published" ? sort : "" };
            return query.Trim().Length == 0 ? null : new("", "", language, sort, kind, string.Join(' ', words));
        }

        public IReadOnlyList<SiteFilter> Filters() =>
        [
            Make(SiteFilters.Sort, "並び順", Sort, HitomiSorts, v => (this with { Sort = v }).Url),
            Make(SiteFilters.Language, "言語", Language, Languages, v => (this with { Language = v }).Url),
            Make(SiteFilters.Kind, "種類", Kind, HitomiKinds, v => (this with { Kind = v }).Url),
        ];

        /// <summary>1 つのページで表せない組（作者と種類など）と「ばらばら」は、検索のページにする。</summary>
        string Url
        {
            get
            {
                if (Words is not null || Sort == "random" || Area.Length > 0 && Kind.Length > 0)
                    return "https://hitomi.la/search.html?" + Uri.EscapeDataString(string.Join(' ', SearchWords().Where(w => w.Length > 0)));
                var (area, name) = Kind.Length > 0 ? ("type", Kind) : (Area, Name);
                var order = Sort.Length == 0 ? "" : $"{(Sort == "published" ? "date" : "popular")}/{Sort}";
                string[] parts = [area, order, area.Length > 0 ? Uri.EscapeDataString(name) : order.Length > 0 ? "" : "index"];
                return $"https://hitomi.la/{string.Join('/', parts.Where(p => p.Length > 0))}-{Language}.html";
            }
        }

        IEnumerable<string> SearchWords()
        {
            var name = Name.Replace(' ', '_');
            yield return Words ?? (Area.Length == 0 ? "" : name.Contains(':') ? name : $"{Area}:{name}");
            yield return Kind.Length > 0 ? $"type:{Kind}" : "";
            yield return Language != "all" ? $"language:{Language}" : "";
            yield return Sort switch { "" => "", "random" => "orderbydirection:random", "published" => "orderby:datepublished", _ => $"orderby:popular orderbykey:{Sort}" };
        }
    }

    [GeneratedRegex(@"^/(?:(?<area>artist|group|series|character|tag|type)/)?(?:(?:popular|date)/(?<sort>[a-z]+)(?:/(?=[^/]+$)|(?=-[a-z]+\.html$)))?(?<name>[^/]*)-(?<language>[a-z]+)\.html$", RegexOptions.IgnoreCase)]
    private static partial Regex HitomiPath();

    // ───────────── nhentai ─────────────

    static readonly (string Value, string Name)[] NhentaiSorts =
        [("", "新しい順"), ("popular-today", "人気（今日）"), ("popular-week", "人気（今週）"), ("popular-month", "人気（今月）"), ("popular", "人気（全期間）")];

    /// <summary>
    /// nhentai の一覧。「/」「/language/言語/」「/分け方/名前/」と、言葉で探す「/search/?q=artist:"名前" language:japanese」。並び順は「?sort=popular-week」。
    /// </summary>
    /// <param name="Area">分け方（artist・group・tag・character・parody・category）。全体と検索は空。</param>
    /// <param name="Words">検索の言葉（言語のほか）。検索のページでなければ null。</param>
    sealed record NhentaiList(string Area, string Name, string Language, string Sort, string? Words)
    {
        const string All = "all", Everything = "*";

        public static NhentaiList? Read(Uri uri)
        {
            if (!MediaShelf.Collecting.Nhentai.IsHost(uri.Host))
                return null;
            var (path, query) = (uri.AbsolutePath, ReadQuery(uri));
            string Value(string name) => query.FirstOrDefault(q => q.Name == name).Value ?? "";
            var sort = Value("sort") is "date" ? "" : Value("sort");
            if (path == "/")
                return new("", "", All, sort, null);
            if (path.TrimEnd('/') == "/search")
            {
                var words = Value("q").Split(' ', StringSplitOptions.RemoveEmptyEntries).ToList();
                var language = words.FirstOrDefault(w => w.StartsWith("language:", StringComparison.Ordinal))?["language:".Length..].Trim('"') ?? All;
                var rest = string.Join(' ', words.Where(w => !w.StartsWith("language:", StringComparison.Ordinal)));
                return words.Count == 0 ? null : new("", "", language, sort, rest is "" or Everything ? null : rest);
            }
            if (NhentaiPath().Match(path) is not { Success: true } m)
                return null;
            var (area, name) = (m.Groups["area"].Value, m.Groups["name"].Value);
            if (sort.Length == 0) sort = m.Groups["sort"].Value;
            return area == "language" ? new("", "", name, sort, null) : new(area, name, All, sort, null);
        }

        public IReadOnlyList<SiteFilter> Filters() =>
        [
            Make(SiteFilters.Sort, "並び順", Sort, NhentaiSorts, v => (this with { Sort = v }).Url),
            Make(SiteFilters.Language, "言語", Language, [(All, "すべての言語"), .. MediaShelf.Collecting.Nhentai.Languages.Select(l => (l.Value, l.Name))], v => (this with { Language = v }).Url),
        ];

        /// <summary>1 つのページで表せない組（作者と言語など）は、検索のページにする。</summary>
        string Url
        {
            get
            {
                var order = Sort.Length > 0 ? "sort=" + Sort : "";
                var page = Words is not null ? null
                    : Area.Length > 0 ? (Language == All ? $"/{Area}/{Name}/" : null)
                    : Language != All ? $"/language/{Language}/" : Sort.Length == 0 ? "/" : null; // 全部の言語の人気の一覧は、検索のページにしかない
                if (page is not null)
                    return MediaShelf.Collecting.Nhentai.Origin + page + (order.Length > 0 ? "?" + order : "");
                string[] words = [Words ?? (Area.Length > 0 ? $"{Area}:\"{Name.Replace('-', ' ')}\"" : ""), Language != All ? $"language:{Language}" : ""];
                var q = string.Join(' ', words.Where(w => w.Length > 0));
                return $"{MediaShelf.Collecting.Nhentai.Origin}/search/?q={Uri.EscapeDataString(q.Length > 0 ? q : Everything)}" + (order.Length > 0 ? "&" + order : "");
            }
        }
    }

    [GeneratedRegex(@"^/(?<area>language|artist|group|tag|character|parody|category)/(?<name>[^/]+)(?:/(?<sort>popular(?:-today|-week|-month)?))?/?$")]
    private static partial Regex NhentaiPath();

    // ───────────── e-hentai ─────────────

    /// <summary>種類。値はサイトの f_cats（出さない種類の合計。0 はすべて）。</summary>
    static readonly (string Value, string Name)[] EHentaiKinds =
        [(EHentai.Savable, "保存できる種類"), ("1021", "同人誌"), ("1019", "漫画"), ("1015", "イラスト集（CG）"), ("1007", "ゲーム CG"), ("991", "画像集"), ("0", "すべての種類")];

    /// <summary>種類のページ（/doujinshi など）と、同じ意味の f_cats。</summary>
    static readonly Dictionary<string, string> EHentaiKindPages = new(StringComparer.Ordinal)
    {
        ["misc"] = "1022", ["doujinshi"] = "1021", ["manga"] = "1019", ["artistcg"] = "1015", ["gamecg"] = "1007", ["imageset"] = "991", ["cosplay"] = "959", ["asianporn"] = "895", ["non-h"] = "767", ["western"] = "511",
    };

    /// <summary>
    /// e-hentai の一覧。「/」と「/popular」（人気）、「/tag/artist:some+name」、言葉で探す「/?f_search=artist:"some name$" language:japanese」。種類は「f_cats=出さない種類の合計」。
    /// 人気の一覧は、サイトが言語では絞れない。
    /// </summary>
    /// <param name="Tag">作家・サークル・タグのページ（「artist:some name」）。検索の言葉がそれだけのときも。なければ空。</param>
    sealed partial record EHentaiList(bool IsPopular, string Tag, string Words, string Language, string Kind)
    {
        const string All = "all";

        public static EHentaiList? Read(Uri uri)
        {
            if (!EHentai.IsHost(uri.Host))
                return null;
            var (path, query) = (uri.AbsolutePath.Trim('/'), ReadQuery(uri));
            string Value(string name) => query.FirstOrDefault(q => q.Name == name).Value ?? "";
            var kind = Value("f_cats") is { Length: > 0 and <= 4 } cats && cats.All(char.IsAsciiDigit) ? cats : "0";
            if (path == "popular")
                return new(true, "", "", All, kind);
            if (path.StartsWith("tag/", StringComparison.Ordinal))
                return new(false, EHentai.NameOf(path["tag/".Length..]), "", All, kind);
            if (EHentaiKindPages.TryGetValue(path, out var only))
                return new(false, "", "", All, only);
            if (path.Length > 0)
                return null;
            var words = Value("f_search").Split(' ', StringSplitOptions.RemoveEmptyEntries).ToList();
            var language = words.FirstOrDefault(IsLanguage)?["language:".Length..].Trim('"', '$') ?? All;
            var rest = string.Join(' ', words.Where(w => !IsLanguage(w)));
            return TagWords().Match(rest) is { Success: true } m ? new(false, m.Groups[1].Value + ":" + m.Groups[2].Value, "", language, kind) : new(false, "", rest, language, kind);
        }

        static bool IsLanguage(string word) => word.StartsWith("language:", StringComparison.Ordinal);

        [GeneratedRegex(@"^([a-z]+):""([^""$]+)\$?""$")]
        private static partial Regex TagWords();

        public IReadOnlyList<SiteFilter> Filters()
        {
            var filters = new List<SiteFilter>();
            if (Tag.Length == 0 && Words.Length == 0)
                filters.Add(Make(SiteFilters.Sort, "並び順", IsPopular ? "popular" : "", [("", "新しい順"), ("popular", "人気")],
                    v => (this with { IsPopular = v.Length > 0, Language = v.Length > 0 ? All : IsPopular ? "japanese" : Language }).Url));
            if (!IsPopular)
                filters.Add(Make(SiteFilters.Language, "言語", Language, Languages, v => (this with { Language = v }).Url));
            var kinds = EHentaiKinds.Any(k => k.Value == Kind) ? EHentaiKinds : [.. EHentaiKinds, (Kind, "サイトで選んだ種類")];
            filters.Add(Make(SiteFilters.Kind, "種類", Kind, kinds, v => (this with { Kind = v }).Url));
            return filters;
        }

        /// <summary>作家などのページは、言語や種類を選ぶと検索のページにする（「全部保存」は作家のページで出る）。</summary>
        string Url
        {
            get
            {
                var cats = Kind == "0" ? "" : "f_cats=" + Kind;
                if (Tag.Length > 0 && Language == All && cats.Length == 0)
                    return $"{EHentai.Origin}/tag/{Uri.EscapeDataString(Tag).Replace("%3A", ":").Replace("%20", "+")}";
                string[] words = [Tag.Split(':', 2) is [var area, var name] ? $"{area}:\"{name}$\"" : Tag, Words, Language == All ? "" : "language:" + Language];
                var search = string.Join(' ', words.Where(w => w.Length > 0));
                string[] parts = [cats, search.Length > 0 ? "f_search=" + Uri.EscapeDataString(search) : ""];
                var query = string.Join('&', parts.Where(p => p.Length > 0));
                return $"{EHentai.Origin}/{(IsPopular ? "popular" : "")}" + (query.Length > 0 ? "?" + query : "");
            }
        }
    }

    // ───────────── Rule34Video ─────────────

    static readonly (string Value, string Name)[] Rule34Sorts =
        [("", "サイトの並び"), ("post_date", "新しい順"), ("video_viewed", "再生の多い順"), ("rating", "評価の高い順"), ("most_favourited", "お気に入りの多い順"), ("most_commented", "コメントの多い順"), ("duration", "長い順")];

    static IReadOnlyList<SiteFilter> Rule34(Uri uri)
    {
        if (uri.Host is not ("rule34video.com" or "www.rule34video.com") || Rule34Path().Match(uri.AbsolutePath) is not { Success: true } m)
            return [];
        var query = ReadQuery(uri);
        string Value(string name) => query.FirstOrDefault(q => q.Name == name).Value ?? "";
        // ページの番号（道の終わりか from）は外し、ほかの条件は残す
        string With(params (string Name, string Value)[] set)
        {
            var kept = query.Where(q => !q.Name.StartsWith("from", StringComparison.Ordinal) && set.All(s => s.Name != q.Name)).Concat(set.Where(s => s.Value.Length > 0)).ToList();
            return "https://rule34video.com" + m.Groups["list"].Value + (kept.Count == 0 ? "" : "?" + string.Join('&', kept.Select(q => $"{Uri.EscapeDataString(q.Name)}={Uri.EscapeDataString(q.Value)}")));
        }
        var length = $"{Value("duration_from")}-{Value("duration_to")}";
        return
        [
            Make(Sort, "並び順", Value("sort_by"), Rule34Sorts, v => With(("sort_by", v))),
            Make(Period, "期間", Value("post_date_from"), [("", "すべての期間"), ("1", "今日"), ("7", "7 日以内"), ("30", "30 日以内"), ("365", "1 年以内")], v => With(("post_date_from", v), ("post_date_to", ""))),
            Make(Length, "長さ", length == "-" ? "" : length, [("", "すべての長さ"), ("-180", "3 分まで"), ("180-600", "3〜10 分"), ("600-1800", "10〜30 分"), ("1800-", "30 分以上")],
                v => With(("duration_from", v.Split('-')[0]), ("duration_to", v.Contains('-') ? v.Split('-')[1] : ""))),
            Make(Quality, "画質", Value("is_hd"), [("", "すべての画質"), ("1", "HD だけ")], v => With(("is_hd", v))),
        ];
    }

    // 作品の並ぶページだけ。「/models/」「/tags/」（人やタグの一覧）と、作品「/video/123/」は入れない。終わりの数字はページの番号（「/search/2024/」の数字は言葉）
    [GeneratedRegex(@"^(?<list>/(?:(?:latest-updates|most-popular|top-rated)/|members/\d+/videos/|(?:search|models|tags|categories|artists)/[^/]+/)?)(?:\d{1,5}/?)?$")]
    private static partial Regex Rule34Path();

    static List<(string Name, string Value)> ReadQuery(Uri uri) =>
        [.. uri.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries).Select(p => p.Split('=', 2)).Select(p => (Uri.UnescapeDataString(p[0]), p.Length > 1 ? Uri.UnescapeDataString(p[1].Replace('+', ' ')) : ""))];

    // ───────────── Pawchive ─────────────

    /// <summary>投稿の一覧（新しい順）と、人気の投稿。投稿者のページは、並び順を変えられないので出さない。</summary>
    static IReadOnlyList<SiteFilter> Pawchive(Uri uri, IReadOnlyList<SiteOffer> offers)
    {
        var path = uri.AbsolutePath.TrimEnd('/');
        if (uri.Host is not ("pawchive.pw" or "www.pawchive.pw") || path is not ("/posts" or "/posts/popular"))
            return [];
        var (value, day) = path == "/posts" ? ("new", null) : PopularOf(uri);
        return [Make(Sort, "並び順", value, [("recent", "人気（最近）"), ("day", "人気（1 日）"), ("week", "人気（1 週間）"), ("month", "人気（1 か月）"), ("new", "新しい順")], v => v switch
        {
            "new" => "https://pawchive.pw/posts",
            "recent" => "https://pawchive.pw/posts/popular",
            // 日付を選んでいれば、同じ日のまま期間だけを替える。選んでいなければ、ページにあるいちばん新しい日
            _ => day is { } d ? Popular(v, d, offers) : offers.Where(o => o.Value == v).MaxBy(o => DayIn(o.Url))?.Url ?? $"{PopularPage}?period={v}",
        })];
    }

    const string PopularPage = "https://pawchive.pw/posts/popular";

    static readonly (string Value, string Name)[] Units = [("day", "日"), ("week", "週"), ("month", "月")];

    static (string Period, DateOnly? Day) PopularOf(Uri uri) =>
        (ReadQuery(uri).FirstOrDefault(q => q.Name == "period").Value is { Length: > 0 } period ? period : "recent", DayIn(uri.AbsoluteUri));

    static DateOnly? DayIn(string url) => Uri.TryCreate(url, UriKind.Absolute, out var uri)
        && DateOnly.TryParseExact(ReadQuery(uri).FirstOrDefault(q => q.Name == "date").Value, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day) ? day : null;

    /// <summary>その日の人気の投稿。ページに同じ日のリンクがあれば、それを使う。</summary>
    static string Popular(string period, DateOnly day, IReadOnlyList<SiteOffer> offers) =>
        offers.FirstOrDefault(o => o.Value == period && DayIn(o.Url) == day)?.Url ?? $"{PopularPage}?date={day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)}&period={period}";

    /// <summary>人気の投稿で、見ている日（URL に日付があるときだけ）。</summary>
    public static DateOnly? DayOf(string source, string? url) => source == Sources.Pawchive && url is not null ? DayIn(url) : null;

    /// <summary>「いつもこの条件で開く」で覚える URL。人気の投稿は、開くたびに同じ日にならないように、日付を外す。</summary>
    public static string StartOf(string source, string url) =>
        DayOf(source, url) is not null && Uri.TryCreate(url, UriKind.Absolute, out var uri) ? $"{PopularPage}?period={PopularOf(uri).Period}" : url;

    /// <summary>
    /// 人気の投稿を、日・週・月ごとに前後へ送るボタン（2026-12-31 ユーザー希望「サイトと同様に前日や前月にいけるように」）。「人気（最近）」では、前の日・前の週・前の月の 3 つ。
    /// 送る先は、ページに同じ期間のリンクがあればその日、なければ見ている日（なければ今日）から数えた日。
    /// </summary>
    /// <param name="today">サイトの今日（UTC）。これより先へは送らない。</param>
    public static IReadOnlyList<SiteStep> Steps(string source, string? url, DateOnly today, IReadOnlyList<SiteOffer>? offers = null)
    {
        if (source != Sources.Pawchive || Of(source, url).FirstOrDefault()?.Value is not { } period || period == "new")
            return [];
        var (at, links) = (DayOf(source, url) ?? today, offers ?? []);
        return period == "recent" ? [.. Units.Select(u => Back(u.Value, u.Name))]
            : Units.FirstOrDefault(u => u.Value == period).Name is { } unit ? [Back(period, unit), Next(unit)] : [];

        SiteStep Back(string period, string unit) => new($"前の{unit}", true, Popular(period, Linked(period).Where(d => Order(period, d) < Order(period, at)).DefaultIfEmpty(Move(period, -1)).Max(), links));

        SiteStep Next(string unit)
        {
            var linked = Linked(period).Where(d => Order(period, d) > Order(period, at)).ToList();
            var next = linked.Count > 0 ? linked.Min() : Move(period, 1);
            return new($"次の{unit}", false, linked.Count > 0 || next <= today ? Popular(period, next, links) : null);
        }

        IEnumerable<DateOnly> Linked(string period) => links.Where(o => o.Value == period).Select(o => DayIn(o.Url)).OfType<DateOnly>();

        // 今の月のリンクが月の 1 日を指していても、前の月と取り違えないように、週（月曜から）・月の番号で比べる
        static int Order(string period, DateOnly day) => period switch { "day" => day.DayNumber, "week" => day.DayNumber / 7, _ => day.Year * 12 + day.Month };

        DateOnly Move(string period, int by) => period switch { "day" => at.AddDays(by), "week" => at.AddDays(7 * by), _ => at.AddMonths(by) };
    }
}
