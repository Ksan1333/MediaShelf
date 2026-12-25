using System.Text.RegularExpressions;

namespace MediaShelf.Core.Bundles;

/// <summary>名前から分かる、即売会・買った所・原作。</summary>
public static partial class SplitNames
{
    /// <summary>「(C109) [作者] 題名」の即売会。コミケは回ごと、ほかは回の番号を除いた名前（「例大祭 8」→「例大祭」）。</summary>
    public static string? EventOf(string name)
    {
        var text = FolderNames.Normalize(name);
        if (ComiketPattern().Match(text) is { Success: true } comiket)
            return "C" + comiket.Groups[1].Value.TrimStart('0');
        if (HeadPattern().Match(text) is not { Success: true } head || NotEventPattern().IsMatch(head.Groups[1].Value))
            return null;
        var label = head.Groups[1].Value.Trim();
        if (label.StartsWith("COMIC1", StringComparison.OrdinalIgnoreCase))
            return "COMIC1";
        var bare = CountPattern().Replace(label, "").Trim();
        return bare.Length >= 2 ? bare.ToUpperInvariant() : null;
    }

    /// <summary>即売会・ダウンロード版・総集編など、同人誌に付く印があるか。</summary>
    public static bool HasDoujinMark(string name) => DoujinPattern().IsMatch(FolderNames.Normalize(name));

    /// <summary>「[作者] 題名 (原作)」の原作。</summary>
    public static string? OriginOf(string name)
    {
        var text = FolderNames.Normalize(name);
        if (!text.Contains('[', StringComparison.Ordinal) || OriginPattern().Match(text) is not { Success: true } m || NotOriginPattern().IsMatch(m.Groups[1].Value))
            return null;
        return Tidy(m.Groups[1].Value);
    }

    /// <summary>「名前 (作品)」の形の AI のタグから、作品。</summary>
    public static string? OriginOfTag(string tag) => CharacterPattern().Match(tag) is { Success: true } m ? Tidy(m.Groups[1].Value) : null;

    internal static string? Tidy(string origin)
    {
        var text = SpacePattern().Replace(FolderNames.Normalize(origin), " ");
        return text.Length < 2 ? null : text.StartsWith("東方", StringComparison.Ordinal) || text.Equals("touhou", StringComparison.OrdinalIgnoreCase) ? "東方Project" : text;
    }

    /// <summary>名前かフォルダー 1 つから分かる、店やサイト。</summary>
    public static string? ShopOf(string name)
    {
        if (ShopPattern().Match(FolderNames.Normalize(name)) is not { Success: true } m)
            return null;
        foreach (var (group, label) in Shops)
            if (m.Groups[group].Success)
                return label;
        return null;
    }

    private static readonly (string Group, string Label)[] Shops =
    [
        ("dlsite", "DLsite"), ("fanza", "FANZA"), ("fantia", "Fantia"), ("fanbox", "FANBOX"), ("patreon", "Patreon"), ("booth", "BOOTH"), ("skeb", "Skeb"), ("gumroad", "Gumroad"),
        ("melon", "メロンブックス"), ("tora", "とらのあな"), ("nico", "ニコニコ"), ("pixiv", "pixiv"),
    ];

    /// <summary>名前によくある言葉（「総集編」や、かっこの中の「DL版」など）。即売会・作者・原作と番号は除く。</summary>
    public static IReadOnlyList<string> CommonWords(IEnumerable<string> names, int most)
    {
        var counts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var name in names)
        {
            var text = FolderNames.Normalize(name);
            var found = new HashSet<string>(PlainWords.Where(w => text.Contains(w, StringComparison.OrdinalIgnoreCase)), StringComparer.OrdinalIgnoreCase);
            if (text.AsSpan().IndexOfAny(Openers) >= 0)
            {
                var (origin, people, hasEvent) = (OriginOf(name), string.Join('\n', NameRules.PeopleOf(name)), EventOf(name) is not null);
                foreach (Match m in BracketPattern().Matches(text))
                {
                    var word = m.Groups[1].Value.Trim();
                    if (word.Length >= 2 && !NotWordPattern().IsMatch(word) && word != origin && !people.Contains(word, StringComparison.Ordinal) && !(hasEvent && (m.Index == 0 || EventOf($"({word})") is not null)))
                        found.Add(word);
                }
            }
            foreach (var word in found)
                counts[word] = counts.GetValueOrDefault(word) + 1;
        }
        return [.. counts.Where(c => c.Value >= 3).OrderByDescending(c => c.Value).ThenBy(c => c.Key, StringComparer.Ordinal).Take(most).Select(c => c.Key)];
    }

    private const string Openers = "[(【";

    private static readonly string[] PlainWords = ["総集編", "フルカラー", "モノクロ", "体験版", "製品版", "修正版", "完全版", "特典", "おまけ", "合同", "字幕", "吹替", "予告"];

    /// <summary>名前に、外国語だと書いてあるか（「[英訳]」「[Chinese]」）。</summary>
    public static bool IsForeign(string name) => ForeignPattern().IsMatch(FolderNames.Normalize(name));

    [GeneratedRegex(@"[(\[]\s*(?:C|コミケ|コミックマーケット)\s*(\d{2,3})(?!\d)[^)\]]{0,10}[)\]]", RegexOptions.IgnoreCase)]
    private static partial Regex ComiketPattern();

    [GeneratedRegex(@"^\(([^()]{2,24})\)\s*\[")]
    private static partial Regex HeadPattern();

    [GeneratedRegex(@"^[\d\s.\-]+$|同人|成年|成人|一般|漫画|CG|誌|画集|ゲーム|アニメ|音声|DL|コミック(?!マーケット|シティ|1)", RegexOptions.IgnoreCase)]
    private static partial Regex NotEventPattern();

    [GeneratedRegex(@"[\s\d.\-~#☆第回]+$")]
    private static partial Regex CountPattern();

    [GeneratedRegex(@"\((?:C\d{2,3}|例大祭|COMIC1|サンクリ|コミティア|こみトレ|(?!\d+\))[^()]*\d{1,2})\)|\[DL版\]|総集編|まとめ|合本|総集|全集|作品集", RegexOptions.IgnoreCase)]
    private static partial Regex DoujinPattern();

    [GeneratedRegex(@"\(([^()]{2,40})\)\s*(?:\[[^\[\]]*\]\s*)*$")]
    private static partial Regex OriginPattern();

    [GeneratedRegex(@"^[\d\s.,\-_/~]+$|^C\d{2,3}|例大祭|DL版|総集編|ページ|修正|カラー|訳|翻訳|中国|版$|^\d+\s*[pP]$|^v?\d", RegexOptions.IgnoreCase)]
    private static partial Regex NotOriginPattern();

    [GeneratedRegex(@"^.+ \(([^()]{2,40})\)$")]
    private static partial Regex CharacterPattern();

    [GeneratedRegex(@"\s+")]
    private static partial Regex SpacePattern();

    [GeneratedRegex(@"[\[(【]([^\[\]()【】]{2,12})[\])】]")]
    private static partial Regex BracketPattern();

    /// <summary>番号・日付・大きさ・作品の番号。</summary>
    [GeneratedRegex(@"^[\d\s.,\-_/~x×]+[pP巻話回枚日月年]?$|^v?\d|^[A-Z]{2}\d{5,}$|^[0-9A-Fa-f]{6,}$", RegexOptions.IgnoreCase)]
    private static partial Regex NotWordPattern();

    [GeneratedRegex(@"(?<![a-z])(?:(?<dlsite>dlsite|[rbv]j\d{6,8}(?!\d))|(?<fanza>fanza|dmm|(?<!\d)d_\d{5,7}(?!\d))|(?<fantia>fantia|ファンティア)|(?<fanbox>(?:pixiv)?fanbox|ファンボックス)|(?<patreon>patreon)|(?<booth>booth)|(?<skeb>skeb)|(?<gumroad>gumroad)|(?<melon>melonbooks|メロンブックス)|(?<tora>toranoana|とらのあな)|(?<nico>niconico|ニコニコ)|(?<pixiv>pixiv))(?![a-z])", RegexOptions.IgnoreCase)]
    private static partial Regex ShopPattern();

    [GeneratedRegex(@"\b(?:english|chinese|korean)\b|英訳|英語版|中国語|中国翻訳|中文|漢化|汉化|韓国語", RegexOptions.IgnoreCase)]
    private static partial Regex ForeignPattern();
}
