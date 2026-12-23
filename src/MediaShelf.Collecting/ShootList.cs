using System.Globalization;
using System.Net;
using System.Text.RegularExpressions;

namespace MediaShelf.Collecting;

/// <summary>撮影会・コスプレイベントの日程 1 つ。</summary>
/// <param name="Title">出る人か、催しの名前。</param>
/// <param name="Url">予約・詳しい案内のページ（主催者のページ）。</param>
/// <param name="Area">都道府県（場所から読めたときだけ）。</param>
public sealed record ShootEntry(DateOnly Date, string Title, string Url, string Place = "", string Area = "");

/// <summary>
/// 主催者のスケジュールのページから、日程を読む（2026-12-23 ユーザー決定「主催者のページを登録」）。主催者ごとに形が違うので、日付を手がかりに、
/// 同じリンクの中の文字 → 日付だけのリンクなら、その前の名前 → リンクのない日付なら、すぐあとの文字、の順に名前を探す。月のカレンダーの表は
/// <see cref="ShootCalendarReader"/>。
/// </summary>
public static partial class ShootListReader
{
    private const int MaxEntries = 3000, AheadDays = 400;

    private sealed record Piece(string Text, int Link, string Url, bool IsHeading);

    public static IReadOnlyList<ShootEntry> Read(string html, Uri page, DateOnly today)
    {
        var pieces = Split(html, page);
        var found = new Dictionary<(DateOnly, string, string), ShootEntry>();
        for (var i = 0; i < pieces.Count && found.Count < MaxEntries; i++)
        {
            foreach (Match m in DatePattern().Matches(pieces[i].Text))
            {
                if (DateOf(m, today) is not { } date || date < today || date > today.AddDays(AheadDays)) continue;
                var around = pieces[i].Link > 0 ? pieces.Where(p => p.Link == pieces[i].Link).ToList() : After(pieces, i, m);
                var names = around.Where(p => IsName(p.Text)).ToList();
                var hall = around.Select(p => PlaceLabel().Match(p.Text)).FirstOrDefault(p => p.Success)?.Groups[1].Value ?? "";
                if (names.Count == 0 && pieces[i].Link > 0 && Before(pieces, i) is { } before) (names, hall) = ([before.Name], before.Place);
                if (names.Count == 0) continue;
                var title = names.Find(p => p.IsHeading) ?? names.Find(p => AreaOf(p.Text).Length == 0) ?? names[0];
                var place = names.Find(p => p != title && (AreaOf(p.Text).Length > 0 || PlaceWord().IsMatch(p.Text)))?.Text ?? hall;
                var url = pieces[i].Link > 0 ? pieces[i].Url : around.Find(p => p.Url.Length > 0)?.Url ?? page.AbsoluteUri;
                var entry = new ShootEntry(date, Short(title.Text), url, Short(place), AreaOf(place.Length > 0 ? place : title.Text));
                found.TryAdd((date, entry.Title, url), entry);
            }
        }
        // カレンダーにだけある日を足す（下に詳しい案内がある日は、そちらを使う）
        var known = found.Values.ToLookup(e => e.Date, e => NameKey(e.Title));
        foreach (var (date, text, url) in ShootCalendarReader.Read(Hidden().Replace(html, " "), page, IsName))
            if (date >= today && date <= today.AddDays(AheadDays) && found.Count < MaxEntries && Short(text) is var name && NameKey(name) is var key && !known[date].Any(k => k.Contains(key, StringComparison.Ordinal)))
                found.TryAdd((date, name, url), new(date, name, url));
        return [.. found.Values.OrderBy(e => e.Date)];
    }

    /// <summary>リンクの外の日付: 同じ文字の残りと、次の日付までの続き。</summary>
    private static List<Piece> After(List<Piece> pieces, int at, Match date)
    {
        var rest = pieces[at].Text[(date.Index + date.Length)..];
        var next = DatePattern().Match(rest);
        var around = new List<Piece> { pieces[at] with { Text = (next.Success ? rest[..next.Index] : rest).Trim(Edges) } };
        for (var k = at + 1; !next.Success && k < pieces.Count && k <= at + 10 && !DatePattern().IsMatch(pieces[k].Text); k++) around.Add(pieces[k]);
        return around;
    }

    /// <summary>日付だけのリンクが並ぶ形（「名前」の下に「12/24」「12/25」）の、上の名前。同じ行き先のリンクの名前があれば、そちら。</summary>
    private static (Piece Name, string Place)? Before(List<Piece> pieces, int at)
    {
        var (nearest, place) = ((Piece?)null, "");
        for (var k = at - 1; k >= 0 && k >= at - 40; k--)
        {
            if (nearest is null && place.Length == 0 && PlaceLabel().Match(pieces[k].Text) is { Success: true } p) place = p.Groups[1].Value;
            if (!IsName(pieces[k].Text) || DatePattern().IsMatch(pieces[k].Text)) continue;
            if (pieces[k].Url == pieces[at].Url) return (pieces[k], place);
            nearest ??= pieces[k];
        }
        return nearest is null ? null : (nearest, place);
    }

    /// <summary>同じ人か比べるときの形（「架空 花子 (カクウ ハナコ)」と「架空花子」）。</summary>
    private static string NameKey(string name) => ComikeCreators.Key(Kana().Replace(name, ""));

    /// <summary>名前になりうる文字か（日付・時刻・料金・受付の札などは違う）。</summary>
    private static bool IsName(string text)
    {
        var left = Noise().Replace(DatePattern().Replace(text, " "), " ").Trim(Edges);
        return left.Length is >= 2 and <= 120 && left.Any(char.IsLetter) && !Label().IsMatch(left) && !PlaceLabel().IsMatch(text);
    }

    private static string Short(string text)
    {
        var t = Blank().Replace(DatePattern().Replace(text, " "), " ").Trim(Edges);
        return t.Length > 80 ? t[..80] + "…" : t;
    }

    private static readonly char[] Edges = [' ', '　', '・', '|', '/', '／', '：', ':', '-', '–', '—', '〜', '~', '、', ',', '★', '☆', '■', '●', '◆', '▼', '\t', '\n'];

    private static List<Piece> Split(string html, Uri page)
    {
        var pieces = new List<Piece>();
        var (link, count, url, heading) = (0, 0, "", false);
        foreach (Match m in Token().Matches(Hidden().Replace(html, " ")))
        {
            if (m.Groups[4].Success)
            {
                var text = Blank().Replace(WebUtility.HtmlDecode(m.Groups[4].Value).Nfkc(), " ").Trim();
                if (text.Length is > 0 and < 2000) pieces.Add(new(text, link, url, heading));
                continue;
            }
            var (closes, tag) = (m.Groups[1].Length > 0, m.Groups[2].Value.ToLowerInvariant());
            if (tag == "a")
            {
                (link, url) = (0, "");
                if (!closes && Href().Match(m.Groups[3].Value) is { Success: true } h && Uri.TryCreate(page, WebUtility.HtmlDecode(h.Groups[1].Value + h.Groups[2].Value).Trim(), out var to)
                    && to.Scheme is "http" or "https")
                    (link, url) = (++count, to.AbsoluteUri);
            }
            else if (tag is ['h', >= '1' and <= '6']) heading = !closes;
        }
        return pieces;
    }

    /// <summary>年のない日付は、曜日の合う年にする。曜日もなければ、これから来るほうの年。</summary>
    internal static DateOnly? DateOf(Match m, DateOnly today)
    {
        var (year, month, day, week) = (m.Groups["y"].Value, int.Parse(m.Groups["m"].ValueSpan, CultureInfo.InvariantCulture), int.Parse(m.Groups["d"].ValueSpan, CultureInfo.InvariantCulture), m.Groups["w"].Value);
        if (month is < 1 or > 12 || day is < 1 or > 31) return null;
        DateOnly? On(int y) => day <= DateTime.DaysInMonth(y, month) ? new(y, month, day) : null;
        if (year.Length > 0) return On(int.Parse(year, CultureInfo.InvariantCulture));
        if (week.Length > 0 && "日月火水木金土".IndexOf(week[0], StringComparison.Ordinal) is >= 0 and var at)
            return new[] { today.Year, today.Year + 1, today.Year - 1 }.Select(On).FirstOrDefault(d => d is { } x && (int)x.DayOfWeek == at);
        return On(today.Year) is { } near && near >= today.AddDays(-60) ? near : On(today.Year + 1);
    }

    /// <summary>文の中の、最初の都道府県。</summary>
    public static string AreaOf(string text) => Prefecture().Match(text).Value;

    [GeneratedRegex(@"<!--.*?-->|<(script|style|noscript|svg|template|select)\b.*?</\1\s*>", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex Hidden();
    [GeneratedRegex(@"<(/?)([a-z][a-z0-9]*)((?:[^>""']|""[^""]*""|'[^']*')*)>|([^<]+)", RegexOptions.IgnoreCase)]
    private static partial Regex Token();
    [GeneratedRegex(@"\bhref\s*=\s*(?:""([^""]*)""|'([^']*)')", RegexOptions.IgnoreCase)]
    private static partial Regex Href();
    [GeneratedRegex(@"\s+")]
    private static partial Regex Blank();
    [GeneratedRegex(@"^(?:会場|場所|開催地|開催場所)\s*:\s*(.+)$")]
    private static partial Regex PlaceLabel();
    [GeneratedRegex(@"\([^)]*\)")]
    private static partial Regex Kana();

    // 「1/2」のような分数を日付にしないよう、年・「月日」・曜日のどれかがあるものだけ
    [GeneratedRegex(@"(?<![\d/.])(?:(?<y>20\d\d)\s*[年/.\-]\s*(?<m>\d{1,2})\s*[月/.\-]\s*(?<d>\d{1,2})\s*日?(?:\s*[(\[]?\s*(?<w>[日月火水木金土])\s*(?:[・,]?\s*祝)?\s*[)\]])?|(?<m>\d{1,2})\s*月\s*(?<d>\d{1,2})\s*日(?:\s*[(\[]\s*(?<w>[日月火水木金土])[^)\]]{0,3}[)\]])?|(?<m>\d{1,2})\s*[/.]\s*(?<d>\d{1,2})\s*[(\[]\s*(?<w>[日月火水木金土])[^)\]]{0,3}[)\]])(?!\d)")]
    internal static partial Regex DatePattern();
    [GeneratedRegex(@"\d{1,2}\s*[:時]\s*\d{0,2}\s*分?|[¥\\]\s*[\d,]+|[\d,]+\s*円|\(?税込\)?|\(?税別\)?|ほか\s*\d+\s*日|残り?\s*\d+\s*(?:枠|名)?")]
    private static partial Regex Noise();
    [GeneratedRegex(@"^(?:[\s・|/:〜~\-]*(?:受付中|予約受付中|受付前|受付終了|予約開始|募集中|満員|満席|完売|終了|中止|延期|開催(?:中|決定|終了)?|開催日(?:時)?|日時|日程|時間|料金|会場|場所|詳細(?:を見る|はこちら)?|もっと見る|予約(?:する|はこちら|状況)?|一覧(?:を見る)?|new|coming soon|today|本日|明日|次へ|前へ|北海道・東北|北海道|東北|関東|甲信越|北陸|東海|中部|近畿|関西|中国|四国|九州|沖縄|九州・沖縄|全国)[\s・|/:〜~\-!]*)+$", RegexOptions.IgnoreCase)]
    private static partial Regex Label();
    [GeneratedRegex(@"スタジオ|ホール|会館|公園|ビル|センター|駅|市|区|町|村")]
    private static partial Regex PlaceWord();
    [GeneratedRegex(@"北海道|青森県|岩手県|宮城県|秋田県|山形県|福島県|茨城県|栃木県|群馬県|埼玉県|千葉県|東京都|神奈川県|新潟県|富山県|石川県|福井県|山梨県|長野県|岐阜県|静岡県|愛知県|三重県|滋賀県|京都府|大阪府|兵庫県|奈良県|和歌山県|鳥取県|島根県|岡山県|広島県|山口県|徳島県|香川県|愛媛県|高知県|福岡県|佐賀県|長崎県|熊本県|大分県|宮崎県|鹿児島県|沖縄県")]
    private static partial Regex Prefecture();
}
