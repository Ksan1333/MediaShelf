using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace MediaShelf.Collecting;

/// <summary>
/// 行きたさ（コミケラボのお気に入りの △ 余裕があれば・○ 行きたい・◎ 本命）。
/// Extra は、お気に入りに入れていなかったのに買ったサークル（2026-12-31 ユーザー希望「追加で購入したサークルについては登録できるようにしたい」）。自分では選べず、「買えた」を押すと付く。
/// </summary>
public enum ComikePriority { Maybe = 1, Want = 2, Must = 3, Extra = 4 }

/// <summary>サークルの作品・商品 1 つ（pixiv の絵、DLsite・FANZA・メロンブックス・とらのあなの商品）。</summary>
/// <param name="Site">提供元（<see cref="Sources.Pixiv"/>・<see cref="Sources.Dlsite"/>・<see cref="CreatorAccounts.Fanza"/>・<see cref="Comike.Melon"/>・<see cref="Comike.Toranoana"/>）。</param>
/// <param name="Url">開くページ。</param>
/// <param name="Thumbnail">サムネイルの URL。</param>
public sealed record ComikeWork(string Site, string Url, string Thumbnail, bool Adult);

/// <summary>即売会に出るサークル 1 つ（コミケラボの一覧の 1 行。コミケ以外は <see cref="CircleListReader"/> が読んだもの）。</summary>
/// <param name="Id">公式のカタログと同じサークルの番号（コミケ以外は、名前から決まる番号）。</param>
/// <param name="Hall">ホールの名前（<see cref="ComikeEvent.Halls"/> の Key）。</param>
/// <param name="Place">場所（「東ア65ab」「む56b」。まだ決まっていなければ空）。</param>
public sealed record ComikeCircle(long Id, int Day, string Hall, string Place, string Name, string Author, string Genre)
{
    /// <summary>R-18 の頒布物があるサークルか。</summary>
    public bool Adult { get; init; }
    public string? Pixiv { get; init; }
    public string? X { get; init; }
    /// <summary>DLsite のサークルの番号（RG12345）。</summary>
    public string? Dlsite { get; init; }
    /// <summary>FANZA 同人のサークルの番号。</summary>
    public string? Fanza { get; init; }
    /// <summary>そのほかのサイト（主催者の一覧にあったもの）。</summary>
    public string? Url { get; init; }
    /// <summary>描いている原作（「艦隊これくしょん」など。分からなければ空）。</summary>
    public IReadOnlyList<string> Originals { get; init; } = [];
    public IReadOnlyList<ComikeWork> Works { get; init; } = [];
    /// <summary>お品書き・新刊のお知らせの投稿（X）。</summary>
    public IReadOnlyList<string> Menus { get; init; } = [];

    public string PixivUrl => Pixiv is { } id ? $"https://www.pixiv.net/users/{id}" : "";
    public string XUrl => X is { } name ? $"https://x.com/{name}" : "";
    public string DlsiteUrl => Dlsite is { } id ? MediaShelf.Collecting.Dlsite.CircleUrl(id) : "";
    public string FanzaUrl => Fanza is { } id ? $"https://www.dmm.co.jp/dc/doujin/-/list/=/article=maker/id={id}/" : "";
}

/// <summary>場所（「東ア65ab」「む56b」）を読んだもの。</summary>
/// <param name="Area">東・西・南・北（コミケだけ。ほかは空）。</param>
/// <param name="Side">a・b・ab（2 スペース）。書いていない一覧では空。</param>
public sealed record ComikePlace(string Area, string Block, int Number, string Side)
{
    public static ComikePlace? Parse(string? text)
    {
        var m = Comike.PlacePattern().Match(text ?? "");
        if (!m.Success) m = Comike.AnyPlacePattern().Match(text ?? "");
        return m.Success ? new(m.Groups[1].Value, m.Groups[2].Value, int.Parse(m.Groups[3].ValueSpan, CultureInfo.InvariantCulture), m.Groups[4].Value.ToLowerInvariant()) : null;
    }
}

/// <summary>ホール（コミケラボの配置図 1 枚ぶん）。</summary>
public sealed record ComikeHall(string Key, string Name, string Area);

/// <summary>開催 1 回分。コミケのほか、どの即売会も（2026-12-23）。</summary>
/// <param name="Id">C109・COMITIA158 など（フォルダーの名前と、作者に付けるタグにもする）。</param>
/// <param name="Days">1 日目からの日付（分からない回は空）。</param>
public sealed record ComikeEvent(string Id, IReadOnlyList<DateOnly> Days)
{
    /// <summary>ホールに分けない催しの、ただ 1 つのまとまり。</summary>
    public static ComikeHall Whole { get; } = new("all", "会場", "");

    /// <summary>画面に出す名前（空なら Id）。</summary>
    public string Name { get; init; } = "";
    public string? Venue { get; init; }
    /// <summary>公式のページ。</summary>
    public string? Site { get; init; }
    /// <summary>サークルの一覧のページ（取り直すときに読む）。写した文字から入れた回は null。</summary>
    public string? ListUrl { get; init; }
    /// <summary>公式の配置図のページ。</summary>
    public string? MapUrl { get; init; }
    /// <summary>自動で見に行く催し（<see cref="EventSources"/>）。手で足した回は null。</summary>
    public string? Series { get; init; }
    /// <summary>一覧を取った日時（まだ公開されていなければ null）。</summary>
    public DateTimeOffset? ListedAt { get; init; }
    public int CircleCount { get; init; }

    /// <summary>コミケの、サークルのいるホール（<see cref="Comike.AllHalls"/> の Key を「,」でつないだもの）。回ごとに使うホールが違うので、一覧を取ったときに覚える。</summary>
    public string? HallKeys { get; init; }

    [JsonIgnore] public bool IsComike => Comike.IsComike(Id);
    [JsonIgnore] public string Title => Name.Length > 0 ? Name : Id;
    [JsonIgnore] public int DayCount => Days.Count > 0 ? Days.Count : IsComike ? Comike.UsualDays : 1;
    [JsonIgnore] public IReadOnlyList<ComikeHall> Halls => IsComike ? [.. ListedHalls, Comike.Company] : [Whole];
    /// <summary>コミケの、配置図とサークルの一覧のあるホール。</summary>
    [JsonIgnore] public IReadOnlyList<ComikeHall> ListedHalls => HallKeys is { Length: > 0 } keys ? [.. Comike.AllHalls.Where(h => keys.Split(',').Contains(h.Key))] : Comike.Halls;

    /// <summary>開催の途中なら、はじめに見せる日：今日。今日が休みなら、次の開催日。始まる前と終わったあとは null（お気に入りのある日を見せる）。Go は js/comike.js の dayNow。</summary>
    public int? DayFor(DateOnly today) => Days.Count == 0 || today < Days[0] || IsOver(today) ? null : Days.TakeWhile(d => d < today).Count() + 1;

    /// <summary>もう終わった日か（回そのものが終わったあとは、どの日も同じなので false）。</summary>
    public bool IsPast(int day, DateOnly today) => !IsOver(today) && day >= 1 && day <= Days.Count && Days[day - 1] < today;

    public bool IsOver(DateOnly today) => Days.Count > 0 && Days[^1] < today;

    /// <summary>「1日目」。</summary>
    public static string DayName(int day) => $"{day}日目";

    public string? DateText(int day) => day >= 1 && day <= Days.Count
        ? Days[day - 1].ToString("M/d ddd", CultureInfo.GetCultureInfo("ja-JP")) : null;

    /// <summary>「1日目　12/29 火」。1 日だけの催しは、日付だけ（分からなければ空）。</summary>
    public string DayText(int day) => DayCount == 1 ? DateText(1) ?? "" : DateText(day) is { } date ? $"{DayName(day)}　{date}" : DayName(day);

    /// <summary>「2026/12/29〜12/31」「2027/5/5」（分からなければ空）。</summary>
    [JsonIgnore]
    public string DateSpan => Days.Count == 0 ? "" : Days[0].ToString("yyyy/M/d", CultureInfo.InvariantCulture)
        + (Days.Count > 1 ? "〜" + Days[^1].ToString("M/d", CultureInfo.InvariantCulture) : "");
}

/// <summary>
/// コミケモード（2026-12-15 ユーザー希望「コミケモードが欲しいんだ」「https://comicmarket-labo.com/ このサイトを使うのはどうだ？」）の、
/// コミケラボ（非公式。2026-12 にサイトがなくなった）から取ってあるデータの読み方。サークルの一覧・作品・配置図の座標の JSON。
/// サークルカットは載っていないので、公式の Web カタログの画面で利用者が開いたものを保存する。
/// </summary>
public static partial class Comike
{
    public const string Melon = "melonbooks";
    public const string Toranoana = "toranoana";

    /// <summary>同人誌の通販（新刊の表紙が出る）。</summary>
    public static bool IsShop(string site) => site is Melon or Toranoana;

    /// <summary>ホールの全部（並べる順）。数字のないものは、配置図のないブロックを地区ごとにまとめたもの。</summary>
    public static IReadOnlyList<ComikeHall> AllHalls { get; } = [.. new[] { "east123", "east456", "east7", "east78", "east8", "east", "west12", "west34", "west", "south12", "south34", "south" }.Select(HallOf)];

    /// <summary>「東」→「東ホール」のまとまり。</summary>
    public static ComikeHall AreaHall(string area) => HallOf(area switch { "西" => "west", "南" => "south", _ => "east" });

    /// <summary>公式の地図の PDF の名前（「e123」）のホール（知らない形なら null）。</summary>
    public static ComikeHall? HallOfMap(string name) => name.Length > 1 && name[0] switch { 'e' => "east", 'w' => "west", 's' => "south", _ => null } is { } area
        ? AllHalls.FirstOrDefault(h => h.Key == area + name[1..]) : null;

    /// <summary>場所を、一覧と同じ書き方にそろえる（「東ア１２ａ」「東ア-12a」→「東ア12a」。読めなければ null）。</summary>
    public static string? PlaceText(string? place) => ComikePlace.Parse(place?.Nfkc().Trim()) is { } p ? $"{p.Area}{p.Block}{p.Number:00}{p.Side}" : null;

    /// <summary>「east123」→「東1・2・3ホール」。</summary>
    static ComikeHall HallOf(string key)
    {
        var area = key[0] switch { 'e' => "東", 'w' => "西", _ => "南" };
        return new(key, $"{area}{string.Join("・", key.Where(char.IsAsciiDigit))}ホール", area);
    }

    /// <summary>C109 の、配置図のあるホール。</summary>
    public static IReadOnlyList<ComikeHall> Halls { get; } =
    [
        new("east123", "東1・2・3ホール", "東"),
        new("east7", "東7ホール", "東"),
        new("west12", "西1・2ホール", "西"),
        new("south12", "南1・2ホール", "南"),
    ];

    /// <summary>企業ブースのまとまり（配置図のデータはない。<see cref="ComikeCompanies"/>）。</summary>
    public static ComikeHall Company { get; } = new("company", "企業ブース", "");

    /// <summary>開催日がまだ分からない回の、日の数（C109 の 3 日間は、ホールが少ないための例外）。</summary>
    public const int UsualDays = 2;

    /// <summary>はじめから分かっている日付（公式サイトの表記と同じ）。ほかの回は <see cref="EventFinder"/> が公式サイトから読み、event.json に覚える。</summary>
    public static ComikeEvent Event(string id) => new(id, id.ToUpperInvariant() switch
    {
        "C109" => [new(2026, 12, 29), new(2026, 12, 30), new(2026, 12, 31)],
        "C110" => [new(2027, 8, 14), new(2027, 8, 15)],
        _ => [],
    });

    /// <summary>X で、そのサークルのお品書き・新刊の投稿を探すページ（X が分からなければ空）。X は自動の読み取りを断っているので、開くだけ。出ている投稿は、利用者がボタンを押したときに 1 回だけ読む。</summary>
    public static string MenuSearchUrl(string eventId, ComikeCircle circle) => circle.X is not { } name ? ""
        : "https://x.com/search?q=" + Uri.EscapeDataString($"from:{name} (お品書き OR おしながき OR 新刊 OR 頒布 OR {eventId})") + "&f=live";

    /// <summary>そのサークルの pixiv の作品の一覧（分からなければ空）。</summary>
    public static string PixivWorksUrl(ComikeCircle circle) => circle.PixivUrl is { Length: > 0 } url ? url + "/artworks" : "";

    /// <summary>コミックマーケットの回（C109）か。</summary>
    public static bool IsComike(string id) => ComikeId().IsMatch(id);

    /// <summary>「C110」「コミケ110」「コミックマーケット１１０」が、どの回か（ほかの催しなら null）。</summary>
    public static string? EventIn(string name) => EventName().Match(name.Nfkc().Trim()) is { Success: true } m ? "C" + m.Groups[1].Value : null;

    [GeneratedRegex(@"^(?:C|コミケ\s*C?|コミックマーケット\s*C?)\s*(\d{2,3})$", RegexOptions.IgnoreCase)]
    private static partial Regex EventName();

    public static string MarkOf(ComikePriority priority) => priority switch { ComikePriority.Must => "◎", ComikePriority.Want => "○", ComikePriority.Extra => "＋", _ => "△" };

    public static string NameOf(ComikePriority priority) => priority switch { ComikePriority.Must => "本命", ComikePriority.Want => "行きたい", ComikePriority.Extra => "追加で買った", _ => "余裕があれば" };

    /// <summary>自分で選べる印（◎○△）。</summary>
    public static IReadOnlyList<ComikePriority> Marks { get; } = [ComikePriority.Must, ComikePriority.Want, ComikePriority.Maybe];

    public static string SiteName(string site) => site switch
    {
        Melon => "メロンブックス",
        Toranoana => "とらのあな",
        _ => CreatorAccounts.SiteName(site),
    };

    /// <summary>公式の Web カタログのサークルのページ（見るには Circle.ms のログインが要る）。</summary>
    public static string CatalogPage(long id) => IsCatalogId(id) ? $"{CatalogRoot}/Circle/{id}" : "";

    /// <summary>公式カタログの番号か（8 桁）。自分で入れたサークルの番号は、回・日・場所から決めたもので、もっと大きい。</summary>
    public static bool IsCatalogId(long id) => id is > 0 and < 100_000_000;

    public const string CatalogRoot = "https://webcatalog.circle.ms";

    /// <summary>公式の Web カタログのサークルのページなら、そのサークルの番号。</summary>
    public static long? CatalogCircle(string? url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var u) && u.Scheme == "https" && u.Host.Equals("webcatalog.circle.ms", StringComparison.OrdinalIgnoreCase)
        && CatalogPath().Match(u.AbsolutePath) is { Success: true } m && long.TryParse(m.Groups[1].ValueSpan, NumberStyles.None, CultureInfo.InvariantCulture, out var id) ? id : null;

    // ───────────── 取ってあるファイル ─────────────

    /// <summary>その回のデータのファイルの名前。ホールごとの配置図と、ホール・日ごとのサークルの一覧。</summary>
    public static IReadOnlyList<string> DataFiles(ComikeEvent info) =>
    [
        .. info.ListedHalls.Select(h => MapFile(h.Key)),
        .. from day in Enumerable.Range(1, info.DayCount) from h in info.ListedHalls select CirclesFile(h.Key, day),
    ];

    public static string MapFile(string hall) => $"map-{hall}.json";
    public static string CirclesFile(string hall, int day) => $"circles-{hall}-d{day}.json";

    /// <summary>
    /// サークルの一覧を読む。1 行は配列で、0 番号・1 サークル名・2 作者名・3 場所・4 ジャンルの番号・5 印（2：R-18）・6 pixiv の ID・
    /// 7 作品（[提供元, 画像, R-18, リンク]）・8 お品書きの投稿（[投稿の ID, ユーザー名]）・9 X のユーザー名・10 [DLsite の番号, FANZA の番号, …]・
    /// 13 [DLsite の URL, FANZA の URL]・16 原作の番号（配列の添字）。ないところは 0 や空文字。読めない行は飛ばす。
    /// </summary>
    public static List<ComikeCircle> ParseCircles(string json, string hall, int day)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        var genres = Strings(root, "genres");
        var originals = Strings(root, "origins");
        var list = new List<ComikeCircle>();
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("rows", out var rows) || rows.ValueKind != JsonValueKind.Array)
            throw new FormatException("サークルの一覧の形が違います。");
        foreach (var row in rows.EnumerateArray())
        {
            if (row.ValueKind != JsonValueKind.Array || row.GetArrayLength() < 10 || !row[0].TryGetInt64Safe(out var id)) continue;
            var place = Text(row[3]);
            if (place.Length == 0) continue;
            var genre = row[4].TryGetInt64Safe(out var g) && g >= 0 && g < genres.Count ? genres[(int)g] : "";
            var flags = row[5].TryGetInt64Safe(out var f) ? f : 0;
            var stores = Item(row, 10);
            var links = Item(row, 13);
            list.Add(new(id, day, hall, place, Text(row[1]), Text(row[2]), genre)
            {
                Adult = (flags & 2) != 0,
                Pixiv = Digits().IsMatch(Text(row[6])) ? Text(row[6]) : null,
                X = XName().IsMatch(Text(row[9])) ? Text(row[9]) : null,
                Dlsite = CircleNumber(Text(Item(stores, 0))) ?? CircleNumber(Text(Item(links, 0))),
                Fanza = Digits().IsMatch(Text(Item(stores, 1))) ? Text(Item(stores, 1)) : FanzaMaker().Match(Text(Item(links, 1))) is { Success: true } m ? m.Groups[1].Value : null,
                Originals = Elements(Item(row, 16)).Select(o => o.TryGetInt64Safe(out var n) && n >= 0 && n < originals.Count ? originals[(int)n] : "").Where(o => o.Length > 0).ToList(),
                Works = Elements(row[7]).Select(ParseWork).OfType<ComikeWork>().DistinctBy(w => w.Url).ToList(),
                Menus = Elements(Item(row, 8)).Where(x => Digits().IsMatch(Text(Item(x, 0))) && XName().IsMatch(Text(Item(x, 1))))
                    .Select(x => $"https://x.com/{Text(Item(x, 1))}/status/{Text(Item(x, 0))}").ToList(),
            });
        }
        return list;
    }

    static ComikeWork? ParseWork(JsonElement work)
    {
        var (kind, image, link) = (Text(Item(work, 0)), Text(Item(work, 1)), Text(Item(work, 3)));
        var adult = Item(work, 2) is { } a && a.TryGetInt64Safe(out var n) && n != 0;
        if (kind == "p")
        {
            // pixiv は「img/2026/01/02/03/04/05/123_p0」の形（番号のあとに「-英数字 32 字」が付くものと、うごイラの「_p0」のないものもある）。絵の番号から作品のページ、そのままの道からサムネイルを作る
            return PixivImage().Match(image) is { Success: true } m
                ? new(Sources.Pixiv, Pixiv.ArtworkUrl(m.Groups[1].Value), $"https://i.pximg.net/c/360x360_70/img-master/{image}_master1200.jpg", adult) : null;
        }
        var site = kind switch { "dlsite" => Sources.Dlsite, "fanza" => CreatorAccounts.Fanza, "melon" => Melon, "toranoana" => Toranoana, _ => null };
        if (site is null || !IsWeb(link) || !IsWeb(image)) return null;
        return new(site, link, image, adult);
    }

    static bool IsWeb(string url) => Uri.TryCreate(url, UriKind.Absolute, out var u) && u.Scheme is "https" or "http" && url.Length <= 2000;

    static string? CircleNumber(string text) => DlsiteNumber().Match(text) is { Success: true } m ? m.Value.ToUpperInvariant() : null;

    static IReadOnlyList<string> Strings(JsonElement root, string name) =>
        root.ValueKind == JsonValueKind.Object && root.TryGetProperty(name, out var e) && e.ValueKind == JsonValueKind.Array
            ? e.EnumerateArray().Select(Text).ToList() : [];

    static JsonElement Item(JsonElement array, int index) =>
        array.ValueKind == JsonValueKind.Array && index < array.GetArrayLength() ? array[index] : default;

    static IEnumerable<JsonElement> Elements(JsonElement e) => e.ValueKind == JsonValueKind.Array ? e.EnumerateArray() : [];

    /// <summary>文字列（数字はそのまま文字に。「なし」の 0 は空文字）。</summary>
    static string Text(JsonElement e) => e.ValueKind switch
    {
        JsonValueKind.String => (e.GetString() ?? "").Trim(),
        JsonValueKind.Number => e.GetRawText() is "0" ? "" : e.GetRawText(),
        _ => "",
    };

    static bool TryGetInt64Safe(this JsonElement e, out long value)
    {
        value = 0;
        return e.ValueKind == JsonValueKind.Number && e.TryGetInt64(out value);
    }

    // ───────────── お気に入りの PDF ─────────────

    /// <summary>
    /// コミケラボの「お気に入り（配置図つき・PDF 出力）」の中のサークルのページへのリンク（https://comicmarket-labo.com/c109/circle/番号/）から、
    /// 開催の回とサークルの番号を出てきた順に読む。リンクは PDF の中にそのまま入っている（ブラウザの「PDF に保存」の形）。
    /// </summary>
    public static (string? Event, IReadOnlyList<long> Ids) ReadFavoritesPdf(byte[] pdf)
    {
        var text = Encoding.Latin1.GetString(pdf);
        string? eventId = null;
        var ids = new List<long>();
        var seen = new HashSet<long>();
        foreach (Match m in PdfLink().Matches(text))
        {
            eventId ??= m.Groups[1].Value.ToUpperInvariant();
            if (long.TryParse(m.Groups[2].ValueSpan, NumberStyles.None, CultureInfo.InvariantCulture, out var id) && seen.Add(id)) ids.Add(id);
        }
        return (eventId, ids);
    }

    /// <summary>
    /// PDF のページの文字から、行きたさの印（◎○△）を読む。1 件は「#3 ○ 東ア68a …」の並びで、日（「2日目」）はホールの最初のページだけにあるので、次のページへ持ち越す。
    /// ページによっては 1 文字ずつ改行されて出てくるので、空白と改行を取ってから読む。返すのは「日と場所」ごとの印。
    /// </summary>
    public static Dictionary<(int Day, string Place), ComikePriority> ReadPriorities(IEnumerable<string> pages)
    {
        var marks = new Dictionary<(int, string), ComikePriority>();
        var day = 0;
        foreach (var text in pages)
        {
            var page = string.Concat(text.Where(c => !char.IsWhiteSpace(c)));
            if (PdfDay().Match(page) is { Success: true } d) day = int.Parse(d.Groups[1].ValueSpan, CultureInfo.InvariantCulture);
            foreach (Match m in PdfItem().Matches(page))
            {
                var mark = m.Groups[1].Value switch { "◎" => ComikePriority.Must, "△" => ComikePriority.Maybe, _ => ComikePriority.Want };
                var (desk, side) = (m.Groups[2].Value, m.Groups[3].Value);
                marks[(day, desk + side)] = mark;
                // 「a」のあとのサークル名が「b」で始まると「ab」に見える。本当に「ab」なら同じ机に「a」のサークルはいないので、両方に入れておく
                if (side == "ab") marks.TryAdd((day, desk + "a"), mark);
            }
        }
        return marks;
    }

    // ───────────── 作者別のタグ ─────────────

    /// <summary>作者に付ける日のタグ（「C109-1日目」。タグには空白を入れられない）。</summary>
    public static string DayTag(string eventId, int day) => $"{eventId}-{day}日目";

    /// <summary>コミケのジャンルと原作から、作者に付けるジャンルのタグ（分からないジャンルは空）。</summary>
    public static IReadOnlyList<string> GenreTags(ComikeCircle circle)
    {
        var tags = new List<string>();
        foreach (var original in circle.Originals)
            if (TagOfOriginal(original) is { } tag && !tags.Contains(tag)) tags.Add(tag);
        var genre = circle.Genre switch
        {
            "東方Project" => "東方",
            "艦これ" => "艦これ",
            "ガルパン" => "ガルパン",
            "ブルーアーカイブ" => "ブルーアーカイブ",
            "アイドルマスター" => "アイマス",
            "アズールレーン" => "アズレン",
            "ウマ娘" => "ウマ娘",
            "TYPE-MOON" => "Fate",
            "ラブライブ！" => "ラブライブ",
            "ガンダム" => "ガンダム",
            "刀剣乱舞" => "刀剣乱舞",
            "コスプレ" => "コスプレ", // 2026-12-23: コスプレイヤーも作者として登録し、このタグで見分ける
            "VTuber" => tags.Contains("ホロライブ") || tags.Contains("にじさんじ") ? null : "Vtuber",
            "男性向" when tags.Count == 0 => "オリジナル",
            "創作（少年）" or "創作（少女）" or "オリジナル雑貨" => "オリジナル",
            _ when circle.Genre.StartsWith("ゲーム", StringComparison.Ordinal) && tags.Count == 0 => "ゲーム",
            _ when circle.Genre.StartsWith("アニメ", StringComparison.Ordinal) && tags.Count == 0 => "アニメ",
            _ when circle.Genre.StartsWith("FC", StringComparison.Ordinal) && tags.Count == 0 => "漫画の二次創作",
            _ => null,
        };
        // サークルが申し込んだジャンルを先にする
        if (genre is not null)
        {
            tags.Remove(genre);
            tags.Insert(0, genre);
        }
        return tags.Take(3).ToList();
    }

    /// <summary>原作の名前を、作者別で使うタグの言葉にする（前からあるタグの書き方に合わせる）。知らない原作は null。</summary>
    static string? TagOfOriginal(string original) => original switch
    {
        "東方Project" => "東方",
        "艦隊これくしょん" => "艦これ",
        "ガールズ&パンツァー" => "ガルパン",
        "Fate・TYPE-MOON" => "Fate",
        "アズールレーン" => "アズレン",
        "ラブライブ!" => "ラブライブ",
        "勝利の女神:NIKKE" => "NIKKE",
        "ポケットモンスター" => "ポケモン",
        "VOCALOID" or "初音ミク" => "ボカロ",
        "グランブルーファンタジー" => "グラブル",
        "ゼンレスゾーンゼロ" => "ゼンゼロ",
        _ when original.StartsWith("アイドルマスター", StringComparison.Ordinal) || original == "学園アイドルマスター" => "アイマス",
        "ブルーアーカイブ" or "ウマ娘" or "原神" or "ホロライブ" or "にじさんじ" or "プリキュア" or "ガンダム" or "刀剣乱舞" or "アークナイツ" => original,
        _ => null,
    };

    [GeneratedRegex(@"^([東西南北])(\S)(\d{1,2})(ab|a|b)$")]
    internal static partial Regex PlacePattern();

    /// <summary>コミケ以外の場所（「む56b」「A-01a」「アナログ01ab」「展示2」）。東西南北は分けず、ブロックの一部とみなす。</summary>
    [GeneratedRegex(@"^()([^\s\d]{1,8}?)[-‐‑–—－]?(\d{1,3})(ab|[a-z]|)$", RegexOptions.IgnoreCase)]
    internal static partial Regex AnyPlacePattern();

    [GeneratedRegex(@"^C\d{2,3}$", RegexOptions.IgnoreCase)]
    private static partial Regex ComikeId();

    [GeneratedRegex(@"^/circle/(\d+)/?$", RegexOptions.IgnoreCase)]
    private static partial Regex CatalogPath();

    [GeneratedRegex(@"/URI\s*\(https://comicmarket-labo\.com/(c\d+)/circle/(\d+)/?\)", RegexOptions.IgnoreCase)]
    private static partial Regex PdfLink();

    [GeneratedRegex(@"(\d)日目")]
    private static partial Regex PdfDay();

    [GeneratedRegex(@"#\d+([◎○△])([東西南北]\D\d{2})(ab|a|b)")]
    private static partial Regex PdfItem();

    [GeneratedRegex(@"^img/(?:\d+/){6}(\d+)(?:-[0-9a-f]{32})?(?:_p\d+)?$")]
    private static partial Regex PixivImage();

    [GeneratedRegex(@"RG\d+", RegexOptions.IgnoreCase)]
    private static partial Regex DlsiteNumber();

    [GeneratedRegex(@"/article=maker/id=(\d+)")]
    private static partial Regex FanzaMaker();

    [GeneratedRegex(@"^\d+$")]
    private static partial Regex Digits();

    [GeneratedRegex(@"^[A-Za-z0-9_]{1,15}$")]
    private static partial Regex XName();
}
