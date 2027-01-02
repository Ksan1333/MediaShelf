using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace MediaShelf.Collecting;

/// <summary>題名で探して見つけた DLsite の作品。</summary>
/// <param name="People">検索結果に書いてある作家（書いていなければ null）。</param>
public sealed record DlsiteCandidate(string Id, string Title, string? Maker = null, IReadOnlyList<string>? People = null);

public enum DlsiteInfoState
{
    /// <summary>見つからなかった。</summary>
    NotFound,
    /// <summary>完全に同じ題名がなく、持ち主に選んでもらうのを待っている。</summary>
    Undecided,
    /// <summary>作品番号か、完全に同じ題名で 1 つに決まった。</summary>
    Sure,
    /// <summary>持ち主が選んだ。</summary>
    Chosen,
    /// <summary>持ち主が「どれでもない」と決めた。</summary>
    Declined,
}

/// <summary>手元の音声作品の名前と、DLsite で見つけた作品。</summary>
/// <param name="Key"><see cref="DlsiteLookup.KeyOf"/>。</param>
/// <param name="Name">探した名前。</param>
/// <param name="Adult">R-18 の売り場も探したか。</param>
/// <param name="Cover">保存した表紙のファイルの名前（まだなら null、絵がなければ空）。</param>
public sealed record DlsiteInfo(string Key, string Name, DateTimeOffset CheckedAt, DlsiteInfoState State, DlsiteWork? Work = null,
    IReadOnlyList<DlsiteCandidate>? Candidates = null, bool Adult = false, string? Cover = null)
{
    /// <summary>1 曲ずつの作品のまま使う（まとめる一覧に、もう出さない）。</summary>
    public bool KeepTracks { get; init; }

    /// <summary>サークルを作者別に足した（あとで消しても、もう足さない）。</summary>
    public bool CircleAdded { get; init; }

    /// <summary>探し方の版（<see cref="DlsiteLookup.SearchRules"/>）。</summary>
    public int Rules { get; init; }

    [JsonIgnore]
    public bool IsUsed => State is DlsiteInfoState.Sure or DlsiteInfoState.Chosen && Work is not null;

    [JsonIgnore]
    public IReadOnlyList<DlsiteCandidate> Choices => Candidates ?? [];
}

/// <summary>覚えておくファイル（データのフォルダーの dlsite-info.json）。</summary>
public sealed class DlsiteInfoStore(string path) : InfoStore<DlsiteInfo>(path, "Works", i => i.Key);

/// <summary>手元の音声作品の名前から、DLsite の作品を探す言葉を作り、見つけた題名と照らし合わせる（docs/spec/authors-collect.md）。</summary>
public static partial class DlsiteLookup
{
    /// <summary>これより短い名前は、どの作品か決められないので調べない（「音声」「mp3」など）。</summary>
    private const int ShortestName = 5;

    /// <summary>飾り（【】の中）を除いて同じ題名も同じとみなす、いちばん短い長さ。</summary>
    private const int ShortestBare = 6;

    /// <summary>候補に出す、いちばん低い似かた。</summary>
    private const double LeastSimilar = 0.5;

    private const int MostCandidates = 6;

    /// <summary>名前に入っている作品番号（大文字にそろえる）。</summary>
    public static string? IdIn(string name) => Id().Match(name.Nfkc()) is { Success: true } m ? m.Value.ToUpperInvariant() : null;

    /// <summary>フォルダーやファイルの名前から、作品番号・頭の [サークル]・末尾の (1) を外した題名。</summary>
    public static string NameOf(string name)
    {
        var text = Copy().Replace(IdMark().Replace(name, " "), "").Trim(' ', '　', '_', '-');
        while (Lead().Match(text) is { Success: true } lead && text[lead.Length..].Any(char.IsLetterOrDigit))
            text = text[lead.Length..].TrimStart(' ', '　', '_', '-');
        return text;
    }

    /// <summary>覚えておくときの鍵。番号があれば番号、なければ題名。調べられない名前は null。</summary>
    public static string? KeyOf(string name) =>
        IdIn(name) ?? (NewReleases.FoldTitle(NameOf(name)) is { Length: >= ShortestName } key && !Common().IsMatch(NameOf(name)) ? key : null);

    /// <summary>作品の題名ではなく、作品の中のフォルダーによくある名前か（本編・mp3・SEあり など）。</summary>
    public static bool IsPartName(string name) => Part().IsMatch(name.Nfkc().Trim());

    /// <summary>探す言葉。飾りの【】と記号を外す（記号があると、題名に当たらない）。</summary>
    public static string Query(string name) => Words(NameOf(name));

    /// <summary>題名から、探す言葉を作る。</summary>
    public static string Words(string title)
    {
        var bare = Bare(title);
        var words = string.Join(' ', Mark().Split(NewReleases.FoldTitle(bare).Length >= ShortestBare ? bare : title).Where(w => w.Length > 0));
        return words.Cut(80).Trim();
    }

    /// <summary>探し方の版。上げると、前に見つからなかった作品を一度だけ探し直す。1: 1 件も返らないときに、題名の一部でも探す（2027-01-02）。</summary>
    public const int SearchRules = 1;

    /// <summary>
    /// 1 件も返らないときに、代わりに探す題名の一部（長いものから 2 つ）。DLsite は「調教」などの言葉の入った検索を、その題名の作品があっても 0 件にするので、
    /// その言葉の入っていない所で探す（2027-01-02 に確かめた）。区切りのない題名は、半分ずつにする。
    /// </summary>
    public static IReadOnlyList<string> Fallbacks(string query)
    {
        var words = query.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (words is [{ Length: >= 2 * ShortestBare } only])
            words = [only[..(only.Length / 2)], only[(only.Length / 2)..]];
        return [.. words.Where(w => w.Length >= ShortestBare && w != query).OrderByDescending(w => w.Length).Take(2)];
    }

    /// <summary>音声の作品を題名で探すページ（floor は home か maniax）。</summary>
    public static ShopPage SearchPage(string query, string floor) =>
        new(Shops.Dlsite, $"{Dlsite.Origin}/{floor}/fsr/=/language/jp/keyword/{Dlsite.SearchWords(query)}/work_type_category%5B0%5D/audio/", floor == "maniax");

    public static ShopPage ProductPage(string id) => new(Shops.Dlsite, Dlsite.ProductApi(id));

    private static string Bare(string title) => Ornament().Replace(title, " ");

    /// <summary>手元の名前と題名が、どのくらい同じか（1 は完全に同じ、0.99 は飾りの【】だけが違う）。</summary>
    public static double Match(string name, string title) => Score(NameOf(name), title);

    /// <summary>2 つの題名が、どのくらい同じか（<see cref="Match"/> と同じ決まり）。</summary>
    public static double Score(string own, string title)
    {
        var (a, b) = (NewReleases.FoldTitle(own), NewReleases.FoldTitle(title));
        if (a.Length >= ShortestName && a == b)
            return 1;
        var (x, y) = (NewReleases.FoldTitle(Bare(own)), NewReleases.FoldTitle(Bare(title)));
        if (x.Length >= ShortestBare && x == y)
            return 0.99;
        if (IsMaskOf(title, a))
            return 1;
        if (IsMaskOf(Bare(title), x))
            return 0.99;
        var (shorter, longer) = x.Length <= y.Length ? (x, y) : (y, x);
        var part = shorter.Length >= ShortestBare && longer.Contains(shorter, StringComparison.Ordinal) ? 0.9 : 0;
        return Math.Max(part, 0.9 * Math.Max(SeriesLookup.Similarity(a, b), SeriesLookup.Similarity(x, y)));
    }

    /// <summary>店の題名の伏せ字（「逆レ○プ」の ○）のほかが、手元の題名（<see cref="NewReleases.FoldTitle"/> したもの）と同じか。</summary>
    private static bool IsMaskOf(string title, string own)
    {
        var parts = MaskMark().Split(title);
        if (parts.Length == 1 || own.Length < ShortestBare || NewReleases.FoldTitle(title).Length * 4 < own.Length * 3)
            return false;
        var pattern = string.Concat(parts.Select(p => MaskMark().IsMatch(p) ? $".{{{p.Length}}}" : Regex.Escape(NewReleases.FoldTitle(p))));
        return Regex.IsMatch(own, $"^{pattern}$", RegexOptions.CultureInvariant);
    }

    /// <summary>
    /// 見つけた作品から、題名が同じものを 1 つに決める（いくつもあれば、サークルが同じもの）。決まらなければ、似ている順の候補を返す。
    /// </summary>
    public static (DlsiteCandidate? Sure, IReadOnlyList<DlsiteCandidate> Others) Choose(string name, string? circle, IReadOnlyList<DlsiteCandidate> found)
    {
        var scored = found.DistinctBy(f => f.Id).Select(f => (Work: f, Score: Match(name, f.Title))).OrderByDescending(f => f.Score).ToList();
        foreach (var least in new[] { 1, 0.99 })
        {
            var same = scored.Where(f => f.Score >= least).Select(f => f.Work).ToList();
            if (same.Count > 1 && circle is not null)
                same = [.. same.Where(f => IsSameCircle(circle, f.Maker))];
            if (same is [var only])
                return (only, []);
        }
        return (null, [.. scored.Where(f => f.Score >= LeastSimilar).Take(MostCandidates).Select(f => f.Work)]);
    }

    private static bool IsSameCircle(string a, string? b) => b is not null && NewReleases.FoldTitle(a) == NewReleases.FoldTitle(b);

    /// <summary>もう一度調べるころか。決まったもの・選んでもらうのを待つものは調べ直さない。</summary>
    /// <param name="adult">R-18 の売り場も探すようになったら、見つからなかったものをもう一度探す。</param>
    public static bool IsDue(DlsiteInfo? info, bool adult, DateTimeOffset now) =>
        info is null || info.State is DlsiteInfoState.NotFound or DlsiteInfoState.Undecided && adult && !info.Adult
        || info.State == DlsiteInfoState.NotFound && now - info.CheckedAt >= TimeSpan.FromDays(30)
        || info is { IsUsed: true, Work.Illustrators: null }; // イラストの人を読む前に覚えた情報は、番号で一度だけ読み直す

    /// <summary>音声作品に付けるタグ（<see cref="TagsOf"/> と、イラストの人。本では作者と同じ人なので付けない）。</summary>
    public static IReadOnlyList<string> AudioTagsOf(DlsiteWork work) => [.. TagsOf(work), .. (work.Illustrators ?? []).Select(i => "イラスト:" + TagValue(i))];

    /// <summary>作品に付けるタグ（声優・ジャンル・シリーズ）。タグの名前に使えない「:」は全角にする。</summary>
    public static IReadOnlyList<string> TagsOf(DlsiteWork work) =>
    [
        .. (work.Voices ?? []).Select(v => "声優:" + TagValue(v)), .. (work.Genres ?? []).Select(g => "ジャンル:" + TagValue(g)),
        .. work.Series is { } series ? ["シリーズ:" + TagValue(series)] : Array.Empty<string>(),
    ];

    private static string TagValue(string value) => value.Replace(':', '：').Trim();

    [GeneratedRegex(@"(?<![A-Za-z0-9])(?:RJ|RE|VJ|BJ)(?:\d{8}|\d{6})(?!\d)", RegexOptions.IgnoreCase)]
    private static partial Regex Id();

    [GeneratedRegex(@"[\[(【（［]?\s*(?<![A-Za-z0-9])(?:RJ|RE|VJ|BJ)(?:\d{8}|\d{6})(?!\d)\s*[\])】）］]?", RegexOptions.IgnoreCase)]
    private static partial Regex IdMark();

    [GeneratedRegex(@"^\s*(?:\[[^\]]*\]|［[^］]*］)\s*")]
    private static partial Regex Lead();

    [GeneratedRegex(@"\s*\(\d{1,2}\)\s*$|\s*- コピー\s*$")]
    private static partial Regex Copy();

    [GeneratedRegex(@"【[^】]*】|〔[^〕]*〕|\[[^\]]*\]|［[^］]*］|≪[^≫]*≫|《[^》]*》|\([^)]*\)|（[^）]*）")]
    private static partial Regex Ornament();

    [GeneratedRegex(@"[^\p{L}\p{N}]+")]
    private static partial Regex Mark();

    [GeneratedRegex("([○●〇◯]+)")]
    private static partial Regex MaskMark();

    [GeneratedRegex(@"^(?:track|トラック|disc|ディスク|new folder|新しいフォルダー?|音声作品|ボイス作品|ダウンロード|downloads?)[\s_\-]*\d*$", RegexOptions.IgnoreCase)]
    private static partial Regex Common();

    [GeneratedRegex(@"^[\[(【]?\s*(?:mp3|wav|flac|ogg|m4a|aac|本編|おまけ|特典|台本|音声|音源|ボイス|イラスト|画像|disc\s*\d*|cd\s*\d*|\d+|(?:se|bgm|効果音)\s*[_\-]?\s*(?:あり|なし|有り?|無し?|on|off)?)\s*(?:版|ver\.?|形式|ファイル|データ|\d+\s*(?:k?hz|bit|kbps))*\s*[\])】]?(?:[\s_\-]*(?:mp3|wav|flac|あり|なし|版|24bit|16bit))*$", RegexOptions.IgnoreCase)]
    private static partial Regex Part();
}
