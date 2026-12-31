using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace MediaShelf.Collecting;

/// <summary>
/// 即売会のサークルの一覧を読む（2026-12-23 ユーザー希望「どんなイベントにも対応したい」）。主催者ごとに形が違うので、ページの中のデータ（JSON）・表・
/// 「場所、サークル名」と並んだ文字・「サークル名（場所）」の並びの 4 通りで読んでみて、確かなものから選ぶ。表計算やページから写した文字（タブ・カンマ区切り）も読める。
/// </summary>
public static partial class CircleListReader
{
    private sealed record Row(string Place, string Name, string Author, string? X = null, string? Pixiv = null, string? Url = null);

    private sealed record Cell(string Text, IReadOnlyList<string> Links);

    private enum Role { None, Place, Name, Author, X, Pixiv, Url }

    /// <summary>読めたサークル（読めなければ空）。場所がまだ決まっていない一覧では、場所は空。</summary>
    public static List<ComikeCircle> Read(string text)
    {
        var html = Hidden().Replace(Ignored().Replace(text, ""), "");
        List<Row>[] ways = [ReadData(text), ReadTables(html), ReadLines(html), ReadPlaceLast(html)];
        // 場所まで読めたものを先に。上のほうが確かなので、数がほとんど同じなら上のものを使う
        // （場所が最後の列にある表を、文字の並びとして読むと、場所が次のサークルにずれる）
        int Places(List<Row> rows) => rows.Count(r => r.Place.Length > 0);
        var (places, most) = (ways.Max(Places), ways.Max(rows => rows.Count));
        var best = ways.First(rows => places > 0 ? Places(rows) * 10 >= places * 8 : rows.Count * 10 >= most * 8);
        var seen = new HashSet<Row>();
        var used = new Dictionary<string, int>(StringComparer.Ordinal);
        var circles = new List<ComikeCircle>();
        foreach (var row in best)
        {
            if (row.Name.Length == 0 || !seen.Add(row)) continue;
            var key = $"{ComikeCreators.Key(row.Name)}|{ComikeCreators.Key(row.Author)}";
            var nth = used[key] = used.GetValueOrDefault(key) + 1;
            circles.Add(new(IdOf(nth == 1 ? key : $"{key}#{nth}"), 1, ComikeEvent.Whole.Key, row.Place, row.Name, row.Author, "") { X = row.X, Pixiv = row.Pixiv, Url = row.Url });
        }
        return [.. circles.DistinctBy(c => c.Id)];
    }

    /// <summary>名前から決まる番号。一覧を取り直しても、場所が決まっても、同じサークルは同じ番号にする（スマホの画面でも使える 53 ビットまで）。</summary>
    internal static long IdOf(string key)
    {
        var hash = 14695981039346656037UL;
        foreach (var b in Encoding.UTF8.GetBytes(key))
            hash = unchecked((hash ^ b) * 1099511628211UL);
        return (long)(hash >> 11) | 1;
    }

    // ───────────── ページの中のデータ（例大祭など） ─────────────

    private static List<Row> ReadData(string text)
    {
        var best = new List<Row>();
        for (var at = DataStart().Match(text); at.Success; at = at.NextMatch())
        {
            var bytes = Encoding.UTF8.GetBytes(text[at.Index..]);
            var reader = new Utf8JsonReader(bytes, new JsonReaderOptions { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip });
            try
            {
                using var doc = JsonDocument.ParseValue(ref reader);
                var rows = new List<Row>();
                foreach (var item in doc.RootElement.EnumerateArray())
                    if (item.ValueKind == JsonValueKind.Object && RowOf(item) is { } row) rows.Add(row);
                if (rows.Count > best.Count) best = rows;
                if (rows.Count > 0) // 読めた一覧の中を、もう一度読まない
                    at = DataStart().Match(text, at.Index + Encoding.UTF8.GetCharCount(bytes, 0, (int)reader.BytesConsumed) - 1);
            }
            catch (JsonException)
            {
                // サークルの一覧ではない、ただのスクリプト
            }
        }
        return best;
    }

    private static Row? RowOf(JsonElement item)
    {
        var cells = new Dictionary<Role, string>();
        foreach (var field in item.EnumerateObject())
            if (RoleOf(field.Name) is var role && role != Role.None)
                cells.TryAdd(role, Plain(Hidden().Replace(field.Value.ValueKind switch
                {
                    JsonValueKind.String => field.Value.GetString()!,
                    JsonValueKind.Number => field.Value.GetRawText(),
                    _ => "",
                }, "")));
        return cells.ContainsKey(Role.Place) && cells.GetValueOrDefault(Role.Name) is { Length: > 0 } name
            ? new(PlaceOf(cells[Role.Place]), name, cells.GetValueOrDefault(Role.Author, ""),
                XOf(cells.GetValueOrDefault(Role.X)), PixivOf(cells.GetValueOrDefault(Role.Pixiv)), UrlOf(cells.GetValueOrDefault(Role.Url)))
            : null;
    }

    private static Role RoleOf(string header)
    {
        var name = header.Nfkc().Trim();
        return name.Length is 0 or > 20 || Kana().IsMatch(name) ? Role.None
            : PlaceHeader().IsMatch(name) ? Role.Place
            : AuthorHeader().IsMatch(name) ? Role.Author
            : NameHeader().IsMatch(name) ? Role.Name
            : XHeader().IsMatch(name) ? Role.X
            : PixivHeader().IsMatch(name) ? Role.Pixiv
            : UrlHeader().IsMatch(name) ? Role.Url
            : Role.None;
    }

    // ───────────── 表（コミティア・COMIC1 など。写した表も） ─────────────

    private static List<Row> ReadTables(string text)
    {
        var tables = TableStart().IsMatch(text)
            ? TableStart().Split(text).Skip(1).Select(t => (IReadOnlyList<List<Cell>>)[.. Rows().Matches(t).Select(r => Cells().Matches(r.Groups[1].Value).Select(c => CellOf(c.Groups[1].Value)).ToList())]).ToList()
            : [[.. text.Split('\n').Select(line => line.TrimEnd('\r')).Where(line => line.Contains('\t') || line.Contains(','))
                .Select(line => SplitCells(line).Select(c => CellOf(c.Trim())).ToList())]];
        var found = new List<Row>();
        IReadOnlyList<Role> last = [];
        foreach (var table in tables)
        {
            var rows = table.Where(r => r.Count >= 2).ToList();
            var header = rows.FindIndex(r => r.Select(c => RoleOf(c.Text)).Count(role => role != Role.None) >= 2 && r.Any(c => RoleOf(c.Text) == Role.Name));
            var width = rows.Count == 0 ? 0 : rows.GroupBy(r => r.Count).MaxBy(g => g.Count())!.Key;
            var roles = header >= 0 ? rows[header].Select(c => RoleOf(c.Text)).ToList() : last.Count == width && width > 0 ? last : Guess(rows, width);
            if (roles is null || !roles.Contains(Role.Name)) continue;
            if (header >= 0) last = roles;
            // 作者の欄がなく、どの名前も「サークル名（ペンネーム）」なら分ける
            var body = rows.Where((r, i) => i != header && r.Count >= roles.Count - 1).ToList();
            var at = roles.ToList().IndexOf(Role.Name);
            var paired = !roles.Contains(Role.Author) && body.Count > 0 && body.Count(r => at < r.Count && Paired().IsMatch(r[at].Text)) >= body.Count * 0.8;
            foreach (var cells in body)
            {
                string Of(Role role) => roles.ToList().IndexOf(role) is >= 0 and var i && i < cells.Count ? cells[i].Text : "";
                if (cells.Any(c => RoleOf(c.Text) == Role.Name)) continue; // 途中でくり返す見出し
                var (name, author) = (Of(Role.Name), Of(Role.Author));
                if (paired && Paired().Match(name) is { Success: true } m)
                    (name, author) = (m.Groups[1].Value.Trim(), m.Groups[2].Value.Trim());
                var links = cells.SelectMany(c => c.Links).ToList();
                found.Add(new(PlaceOf(Of(Role.Place)), name, author, XOf(Of(Role.X)) ?? links.Select(XOf).FirstOrDefault(x => x is not null),
                    links.Select(PixivOf).FirstOrDefault(p => p is not null) ?? PixivOf(Of(Role.Pixiv)), links.FirstOrDefault(IsHome) ?? UrlOf(Of(Role.Url))));
            }
        }
        return found;
    }

    /// <summary>表計算の 1 行を分ける。「"」で囲んだ中の区切りでは分けず、「""」は「"」にする。</summary>
    private static List<string> SplitCells(string line)
    {
        var separator = line.Contains('\t') ? '\t' : ',';
        var cells = new List<string>();
        var cell = new StringBuilder();
        var quoted = false;
        for (var i = 0; i < line.Length; i++)
        {
            if (line[i] == '"' && (quoted || string.IsNullOrWhiteSpace(cell.ToString())))
            {
                if (quoted && i + 1 < line.Length && line[i + 1] == '"')
                    cell.Append(line[i++]);
                else
                    quoted = !quoted;
            }
            else if (line[i] == separator && !(quoted && line.IndexOf('"', i) > 0))
            {
                cells.Add(cell.ToString());
                cell.Clear();
                quoted = false;
            }
            else
                cell.Append(line[i]);
        }
        cells.Add(cell.ToString());
        return cells;
    }

    /// <summary>見出しのない表: 場所の形の文字が半分より多い列が場所、残りのうち最初の、文字の入っている列が名前。</summary>
    private static List<Role>? Guess(List<List<Cell>> rows, int width)
    {
        var body = rows.Where(r => r.Count == width).ToList();
        if (body.Count < 2) return null;
        var place = Enumerable.Range(0, width).MaxBy(i => body.Count(r => IsPlace(r[i].Text)));
        if (body.Count(r => IsPlace(r[place].Text)) * 2 <= body.Count) return null;
        var name = Enumerable.Range(0, width).FirstOrDefault(i => i != place && body.Count(r => r[i].Text.Length > 0) * 2 > body.Count, -1);
        return name < 0 ? null : [.. Enumerable.Range(0, width).Select(i => i == place ? Role.Place : i == name ? Role.Name : Role.None)];
    }

    private static Cell CellOf(string html) => new(Plain(html), [.. Links().Matches(html).Select(m => WebUtility.HtmlDecode(m.Groups[1].Value))]);

    // ───────────── 文字の並び（M3 など。「場所」の次が「サークル名」） ─────────────

    private static List<Row> ReadLines(string html)
    {
        var lines = Tags().Replace(Links().Replace(html, m => $"\n\u0001{m.Groups[1].Value}\n<"), "\n").Split('\n').Select(l => WebUtility.HtmlDecode(l).Trim()).Where(l => l.Length > 0).ToList();
        var rows = new List<Row>();
        var sided = 0;
        for (var i = 0; i < lines.Count; i++)
        {
            var (place, name) = (lines[i], "");
            if (IsPlace(place))
            {
                var next = lines.FindIndex(i + 1, l => l[0] != '\u0001');
                if (next < 0 || IsPlace(lines[next])) continue;
                name = lines[next];
            }
            else if (PlaceFirst().Match(place.Nfkc()) is { Success: true } first && IsPlace(first.Groups[1].Value))
                (place, name) = (first.Groups[1].Value, first.Groups[2].Value.Trim());
            else continue;
            var end = lines.FindIndex(i + 1, l => l[0] != '\u0001' && (IsPlace(l) || PlaceFirst().IsMatch(l.Nfkc())));
            var links = lines.Skip(i + 1).Take((end < 0 ? Math.Min(lines.Count, i + 12) : end) - i - 1).Where(l => l[0] == '\u0001').Select(l => l[1..]).ToList();
            if (SideAtEnd().IsMatch(place)) sided++;
            rows.Add(new(PlaceOf(place), name, "", links.Select(XOf).FirstOrDefault(x => x is not null), links.Select(PixivOf).FirstOrDefault(p => p is not null), links.FirstOrDefault(IsHome)));
        }
        return sided * 2 > rows.Count ? rows : []; // 「第3」「12」のような、場所ではない文字ばかりを拾わない
    }

    // ───────────── 「サークル名（場所）」の並び（関西コミティアなど。写した文字も） ─────────────

    private static List<Row> ReadPlaceLast(string html)
    {
        var items = ListItems().Matches(html).Select(m => m.Groups[1].Value).ToList();
        var rows = (items.Count > 0 ? items : [.. html.Split('\n')]).Select(CellOf)
            .Select(c => (Cell: c, Match: PlaceLast().Match(c.Text))).Where(c => c.Match.Success && IsPlace(c.Match.Groups[2].Value))
            .Select(c => new Row(PlaceOf(c.Match.Groups[2].Value), c.Match.Groups[1].Value.Trim(' ', '・', '　'), "", c.Cell.Links.Select(XOf).FirstOrDefault(x => x is not null),
                c.Cell.Links.Select(PixivOf).FirstOrDefault(p => p is not null), c.Cell.Links.FirstOrDefault(IsHome))).ToList();
        return rows.Select(r => r.Place).Distinct().Count() * 2 > rows.Count ? rows : []; // 「（第3）」のような、同じ文字ばかりを拾わない
    }

    // ───────────── 部品 ─────────────

    private static bool IsPlace(string text) => text.Length is > 1 and <= 14 && ComikePlace.Parse(PlaceOf(text)) is not null;

    /// <summary>「Ａ-01ａ」「A01 a」→「A01a」。読めない書き方は、そのまま。</summary>
    internal static string PlaceOf(string text)
    {
        var flat = string.Concat(text.Nfkc().Where(c => !char.IsWhiteSpace(c)));
        return ComikePlace.Parse(flat) is { } p ? $"{p.Area}{p.Block}{p.Number:00}{p.Side}" : flat;
    }

    private static string? XOf(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        if (text.Contains('/')) return CreatorAccounts.Parse(text.StartsWith("http", StringComparison.OrdinalIgnoreCase) ? text : "https://" + text) is { Source: Sources.X } a ? a.AccountId : null;
        return XName().Match(text.Trim()) is { Success: true } m ? m.Groups[1].Value : null;
    }

    private static string? PixivOf(string? text) => string.IsNullOrWhiteSpace(text) ? null
        : text.All(char.IsAsciiDigit) ? text.TrimStart('0') is { Length: > 0 } id ? id : null
        : text.Contains("pixiv", StringComparison.OrdinalIgnoreCase) && CreatorAccounts.Parse(text) is { Source: Sources.Pixiv } a ? a.AccountId : null;

    private static string? UrlOf(string? text) => text is not null && IsHome(text) ? text : null;

    /// <summary>サークルのサイト（X と pixiv は別に持つ）。</summary>
    private static bool IsHome(string url) => url.Length <= 500 && Uri.TryCreate(url, UriKind.Absolute, out var u) && u.Scheme is "http" or "https" && XOf(url) is null && PixivOf(url) is null;

    private static string Plain(string html) => Spaces().Replace(WebUtility.HtmlDecode(Tags().Replace(html, " ")), " ").Trim();

    [GeneratedRegex(@"<!--.*?-->|<(script|style|noscript)\b.*?</\1\s*>", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex Ignored();
    [GeneratedRegex("<(\\w+)[^>]*(?:class=['\"][^'\"]*\\b(?:is-)?hidden\\b|display:\\s*none)[^>]*>[^<]*</\\1>", RegexOptions.IgnoreCase)]
    private static partial Regex Hidden();
    [GeneratedRegex(@"\[\s*\{\s*""")]
    private static partial Regex DataStart();
    [GeneratedRegex(@"<table\b", RegexOptions.IgnoreCase)]
    private static partial Regex TableStart();
    [GeneratedRegex(@"<tr\b[^>]*>(.*?)(?=<tr\b|</tr|</table|$)", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex Rows();
    [GeneratedRegex(@"<t[dh]\b[^>]*>(.*?)(?=<t[dh]\b|</t[dh]|$)", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex Cells();
    [GeneratedRegex("<a\\b[^>]*?href=[\"'](https?://[^\"']+)[\"'][^>]*", RegexOptions.IgnoreCase)]
    private static partial Regex Links();
    [GeneratedRegex("<[^>]*>")]
    private static partial Regex Tags();
    [GeneratedRegex(@"\s+")]
    private static partial Regex Spaces();
    [GeneratedRegex(@"^(.+?)\s*[（(]([^（(]*)[）)]$")]
    private static partial Regex Paired();
    [GeneratedRegex(@"^([^\s\d]{1,8}-?\d{1,3}\s?(?:ab|[a-z]))[\s:/、,]+(\S.*)$")]
    private static partial Regex PlaceFirst();
    [GeneratedRegex(@"\d\s?(?:ab|[a-z])$", RegexOptions.IgnoreCase)]
    private static partial Regex SideAtEnd();
    [GeneratedRegex(@"<li\b[^>]*>(.*?)(?=<li\b|</li|</ul|</ol|$)", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex ListItems();
    [GeneratedRegex(@"^(.+?)\s*[（(]\s*([^\s\d（()）]{1,3}[-‐－]?\d{1,3}(?:ab|[a-zａ-ｚ])?)\s*[）)]$")]
    private static partial Regex PlaceLast();
    [GeneratedRegex(@"^@?([A-Za-z0-9_]{1,15})$")]
    private static partial Regex XName();
    [GeneratedRegex(@"かな|カナ|フリガナ|ふりがな|kana|ruby|よみ|読み", RegexOptions.IgnoreCase)]
    private static partial Regex Kana();
    [GeneratedRegex(@"^(?:space(?:\s?no\.?|name)?|place|booth|スペース.*|配置.*|ブース.*|場所|卓番|机番号)$", RegexOptions.IgnoreCase)]
    private static partial Regex PlaceHeader();
    [GeneratedRegex(@"^(?:circle(?:\s?name)?|name|サークル(?:名)?(?:\s?\(.*\))?|出展者(?:名)?|出展名|団体名)$", RegexOptions.IgnoreCase)]
    private static partial Regex NameHeader();
    [GeneratedRegex(@"^(?:pen\s?name|author|writer|ペンネーム|執筆者(?:名)?|作家(?:名)?|作者(?:名)?|代表者?(?:名)?|PN)$", RegexOptions.IgnoreCase)]
    private static partial Regex AuthorHeader();
    [GeneratedRegex(@"^(?:twitter.*|x|x\s?[(/].*|ツイッター|X\(旧Twitter\))$", RegexOptions.IgnoreCase)]
    private static partial Regex XHeader();
    [GeneratedRegex("^pixiv.*$", RegexOptions.IgnoreCase)]
    private static partial Regex PixivHeader();
    [GeneratedRegex(@"^(?:web(?:\s?site)?|url|hp|homepage|サイト|ホームページ|リンク)$", RegexOptions.IgnoreCase)]
    private static partial Regex UrlHeader();
}
