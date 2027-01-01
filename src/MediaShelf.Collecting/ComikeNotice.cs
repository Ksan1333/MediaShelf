using System.Globalization;
using System.Text.RegularExpressions;

namespace MediaShelf.Collecting;

/// <summary>貼った文から読んだ、サークル参加 1 つ分。</summary>
/// <param name="Text">読んだ元の行。</param>
/// <param name="Day">日（書いていないか、場所と数が合わないときは 0。選んでもらう）。</param>
/// <param name="Place">場所（「東ア12a」）。</param>
/// <param name="Name">サークル名（読めなければ空）。</param>
public sealed record ComikeNotice(string Text, int Day, string Place, string Name)
{
    public string Author { get; init; } = "";
    public ComikeAccounts? Accounts { get; init; }

    /// <summary>自分で入れるサークルにする。番号は、回・日・場所から決まる（もう一度入れても増えない）。</summary>
    public ComikeCircle ToCircle(string eventId) => new(CircleListReader.IdOf($"{eventId}\n{Day}\n{Place}"), Day, "", Place, Name.Length > 0 ? Name : Accounts?.X is { } x ? "@" + x : Place, Author, "")
    {
        X = Accounts?.X, Pixiv = Accounts?.Pixiv,
    };
}

/// <summary>
/// コミケの告知の文（X の投稿など）から、場所・日・サークル名・X を読む（2027-01-01 ユーザー希望。「C110 土曜日 東ア-12a「架空サークル」で参加します！」）。
/// 1 行に 1 つ書いた一覧も読む。読めなかった欄は空のままにして、入れる前に直してもらう。
/// </summary>
public static partial class ComikeNotices
{
    public static IReadOnlyList<ComikeNotice> Read(string text, ComikeEvent info) => ReadWithRest(text, info).Notices;

    /// <summary>
    /// 投稿の文と、画面に出ている名前（「架空の作者@土曜東ア12a」）から読む。同じ場所が両方にあれば 1 つにする。サークル名が文になければ、作者の名前にする。
    /// </summary>
    /// <param name="shown">投稿した人の、画面に出ている名前（分からなければ空）。</param>
    /// <param name="owner">投稿した人の X か pixiv。</param>
    public static IReadOnlyList<ComikeNotice> OfPost(string shown, ComikeAccounts owner, string text, ComikeEvent info)
    {
        var author = AuthorIn(shown);
        return [.. Read(text, info).Concat(Read(shown, info).Select(n => n with { Name = "" })).GroupBy(n => n.Place).SelectMany(g => g.Any(n => n.Day > 0) ? g.Where(n => n.Day > 0).DistinctBy(n => n.Day) : g.Take(1))
            .Select(n => n with { Name = n.Name.Length > 0 ? n.Name : author, Author = n.Author.Length > 0 ? n.Author : author, Accounts = new(owner.X ?? n.Accounts?.X, owner.Pixiv ?? n.Accounts?.Pixiv) })];
    }

    /// <summary>画面に出ている名前から、後ろ（なければ前）に足した告知を除く。</summary>
    static string AuthorIn(string shown)
    {
        var plain = Plain(shown);
        var name = Before(plain);
        if (name.Length == 0 && Place().Match(plain) is { Success: true } m)
            name = Before(plain[(m.Index + m.Length)..].TrimStart(" \t/|@)】]」』:・-".ToCharArray()));
        return AsWritten(shown, name);

        static string Before(string text) =>
            Clean(text[..new[] { Place().Match(text), ExactDay().Match(text), WeekDay().Match(text), AfterName().Match(text) }.Where(m => m.Success).Select(m => m.Index).DefaultIfEmpty(text.Length).Min()]);
    }

    /// <summary>X のプロフィールのページの題（「架空の作者@土曜東ア12a（@fic_kaku）さん / X」）から、画面に出ている名前と ID。ほかのページなら null。</summary>
    public static (string Shown, string User)? ProfileOf(string? url, string? title) =>
        Uri.TryCreate(url, UriKind.Absolute, out var at) && at.Host is "x.com" or "twitter.com" && Profile().Match(title ?? "") is { Success: true } m
            && at.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries) is [var user, ..] && user.Equals(m.Groups[2].Value, StringComparison.OrdinalIgnoreCase) ? (m.Groups[1].Value, m.Groups[2].Value) : null;

    /// <summary>読んだ告知と、場所の書いていないまとまり（空の行で分けた、名前や @ID だけの一覧など）。</summary>
    public static (IReadOnlyList<ComikeNotice> Notices, string Others) ReadWithRest(string text, ComikeEvent info)
    {
        var (found, rest) = (new List<ComikeNotice>(), new List<string>());
        foreach (var block in Blank().Split(text.ReplaceLineEndings("\n")))
        {
            // 場所のある行から次の場所のある行の前までが 1 つ。はじめの場所より前の行（「【C110】」）は、1 つ目に付ける
            var parts = new List<(List<string> Lines, int At)>();
            var before = new List<string>();
            foreach (var line in block.Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0))
                if (Place().IsMatch(Plain(line)))
                {
                    parts.Add(([.. parts.Count == 0 ? before : [], line], parts.Count == 0 ? before.Count : 0));
                    before.Clear();
                }
                else if (parts.Count > 0)
                    parts[^1].Lines.Add(line);
                else
                    before.Add(line);
            foreach (var (lines, at) in parts)
                found.AddRange(ReadOne(lines, at, info));
            if (parts.Count == 0)
                rest.Add(block);
        }
        return ([.. found.DistinctBy(n => (n.Day, n.Place))], string.Join('\n', rest));
    }

    static IEnumerable<ComikeNotice> ReadOne(List<string> lines, int at, ComikeEvent info)
    {
        var all = string.Join('\n', lines);
        var (line, whole) = (Plain(lines[at]), Plain(all));
        var places = Place().Matches(line).Select(PlaceOf).Distinct().ToList();
        var days = DaysIn(line, info);
        if (days.Count == 0)
            days = DaysIn(whole, info);
        var (name, author) = NameIn(whole, line);
        (name, author) = (AsWritten(all, name), AsWritten(all, author));
        var accounts = ComikeAccounts.Find(whole) ?? (Handle().Match(whole) is { Success: true } m ? new ComikeAccounts(X: m.Groups[1].Value) : null);
        for (var i = 0; i < places.Count; i++)
            yield return new(lines[at], days.Count == places.Count ? days[i] : days.Count == 1 ? days[0] : info.DayCount == 1 ? 1 : 0, places[i], name) { Author = author, Accounts = accounts };
    }

    /// <summary>全角と半角をそろえる（全角の空白は、欄の区切りとして残す）。</summary>
    static string Plain(string text) => text.Replace('\u3000', '\t').Nfkc();

    /// <summary>そろえた名前を、書いてあったとおりの字に戻す。</summary>
    static string AsWritten(string text, string plain)
    {
        for (var i = 0; plain.Length > 0 && i < text.Length; i++)
            for (var length = 1; length <= plain.Length * 2 && i + length <= text.Length; length++)
                if (text[i + length - 1] == '\n') break;
                else if (Plain(text.Substring(i, length)) == plain) return text.Substring(i, length).Trim();
        return plain;
    }

    static string PlaceOf(Match m) => $"{m.Groups[1].Value}{m.Groups[2].Value}{int.Parse(m.Groups[3].ValueSpan, CultureInfo.InvariantCulture):00}{m.Groups[4].Value.ToLowerInvariant()}";

    /// <summary>「2日目」と日付を先に、なければ曜日で。その回にない日は数えない（「12日（土）はお休み」）。</summary>
    static List<int> DaysIn(string text, ComikeEvent info)
    {
        var exact = ExactDay().Matches(text).Select(m => m.Groups[1].Success ? int.Parse(m.Groups[1].ValueSpan, CultureInfo.InvariantCulture)
            : DateDay(m.Groups["month"].Success ? int.Parse(m.Groups["month"].ValueSpan, CultureInfo.InvariantCulture) : null, int.Parse(m.Groups["date"].ValueSpan, CultureInfo.InvariantCulture))).ToList();
        return exact.Count > 0 ? [.. exact.Where(IsDay).Distinct()]
            : [.. WeekDay().Matches(text).Select(m => "日月火水木金土".IndexOf((m.Groups[1].Success ? m.Groups[1] : m.Groups[2]).Value, StringComparison.Ordinal))
                .Select(w => info.Days.Select((d, i) => (d, i)).Where(d => (int)d.d.DayOfWeek == w).Select(d => d.i + 1).FirstOrDefault()).Where(IsDay).Distinct()];

        bool IsDay(int day) => day >= 1 && day <= info.DayCount;

        int DateDay(int? month, int date) => info.Days.Select((d, i) => (d, i)).Where(d => d.d.Day == date && (month is null || d.d.Month == month)).Select(d => d.i + 1).FirstOrDefault();
    }

    static (string Name, string Author) NameIn(string whole, string line)
    {
        // 「サークル名：○○」・「サークル『○○』」・かっこの中の名前
        var bare = Place().Replace(whole, " ");
        if (Labeled().Match(bare) is { Success: true } labeled && Clean(labeled.Groups[1].Success ? labeled.Groups[1].Value : labeled.Groups[2].Value) is { Length: > 0 } named)
            return (named, "");
        if (Quoted().Matches(bare).Select(m => Clean(m.Groups[1].Value)).FirstOrDefault(n => n.Length > 1 && !Comike.IsComike(n)) is { } quoted)
            return (quoted, "");
        // 「土 東ア12a 架空サークル　架空の人 @fic_kaku」の一覧。文になっているものは、名前とみなさない
        var rest = Place().Replace(WeekDay().Replace(ExactDay().Replace(line, " "), " "), "\t");
        rest = Noise().Replace(Handle().Replace(Url().Replace(rest, " "), " "), " ");
        if (Sentence().IsMatch(rest))
            return ("", "");
        var parts = rest.Split(['\t', '／', '/', '|'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).SelectMany(p => Wide().Split(p)).Select(Clean).Where(p => p.Length > 0).ToList();
        return parts.Count == 0 ? ("", "") : (parts[0], parts.Count > 1 ? parts[1] : "");
    }

    static string Clean(string name) => name.Trim(' ', '\t', ':', '・', '-', '、', ',', '。', '「', '」', '『', '』', '【', '】', '(', ')', '[', ']').Cut(60);

    /// <summary>場所：「東ア-12a」「西2ホール け 44b」「南2ホール「k」01a」。NFKC にそろえてから。</summary>
    [GeneratedRegex("""(?<!関)(東|西|南)\s*(?:[1-8](?:\s*[・,\-]?\s*[1-8]){0,2})?\s*(?:ホール|地区|館)?\s*["'「『(\[<“‘]*\s*([ぁ-んァ-ヶA-Za-z])\s*["'」』)\]>”’]*\s*(?:ブロック)?\s*[-‐‑–—ー~〜]?\s*(\d{1,2})\s*(ab|a|b)(?![A-Za-z0-9])""", RegexOptions.IgnoreCase)]
    private static partial Regex Place();

    [GeneratedRegex(@"([1-9])\s*日目|(?<![\d/])(?<month>\d{1,2})\s*/\s*(?<date>\d{1,2})(?![\d/])|(?:(?<month>\d{1,2})\s*月\s*)?(?<date>\d{1,2})\s*日(?!目|間|曜)")]
    private static partial Regex ExactDay();

    [GeneratedRegex(@"(?<![0-9一-龥])([日月火水木金土])(?:曜日?|(?=\s*(?:東|西|南)))|[(（]\s*([日月火水木金土])\s*(?:曜日?)?\s*[)）]")]
    private static partial Regex WeekDay();

    [GeneratedRegex(@"サークル\s*(?:名)?\s*(?:[:：は]\s*[「『]?([^\n」』。、]{1,60})|[「『]([^\n」』]{1,60})[」』])")]
    private static partial Regex Labeled();

    [GeneratedRegex(@"[「『]([^\n」』]{1,60})[」』]")]
    private static partial Regex Quoted();

    [GeneratedRegex(@"(?<![A-Za-z0-9_.])@([A-Za-z0-9_]{1,15})(?![A-Za-z0-9_])")]
    private static partial Regex Handle();

    [GeneratedRegex(@"https?://\S+|\b(?:x|twitter|pixiv)\.\S+")]
    private static partial Regex Url();

    [GeneratedRegex(@"\bC\d{2,3}\b|コミックマーケット\s*\d*|コミケ\s*\d*|[◎○△●☆★■◆【】]|^[\s・\-*]+", RegexOptions.IgnoreCase)]
    private static partial Regex Noise();

    [GeneratedRegex(@"。|[!?](?=\s|$)|です|ます|ました|ません|ください|参加|お品書き|新刊|頒布|当選")]
    private static partial Regex Sentence();

    /// <summary>名前のあとに足した告知（「@」「／」「｜」やかっこから後ろ）。</summary>
    [GeneratedRegex(@"[@/|(【\[]|\bC\d{2,3}\b|コミケ", RegexOptions.IgnoreCase)]
    private static partial Regex AfterName();

    [GeneratedRegex(@"^(?:\(\d+\+?\)\s*)?(.+?)\s*[（(]@([A-Za-z0-9_]{1,15})[）)][^（(]*$")]
    private static partial Regex Profile();

    [GeneratedRegex(@" {2,}")]
    private static partial Regex Wide();

    [GeneratedRegex(@"\n\s*\n")]
    private static partial Regex Blank();
}
