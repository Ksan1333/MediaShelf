using System.Text.RegularExpressions;

namespace MediaShelf.Core.Bundles;

/// <summary>同人誌・CG 集の名前から分かること。</summary>
/// <param name="Title">題名（題名の中のかっこは残す）。店で探せない名前なら null。</param>
/// <param name="People">サークルと作者（書いていなければ空）。</param>
public sealed record BookName(string? Title, IReadOnlyList<string> People);

/// <summary>
/// 同人誌・CG 集の名前の読み取り（docs/design/features/doujin-info.md）。「(C109) [サークル (作者)] 題名 (原作) [DL版]」の頭と末尾のかっこだけを外す。
/// 「(上)」「(前編)」「(2)」は、別の本の題名と取り違えないように残す。
/// </summary>
public static partial class BookNames
{
    private const int ShortestTitle = 2;

    public static BookName Read(string name)
    {
        // かっこは半角にそろえて探し、題名は元の字のまま切り出す（長さは変わらない）
        var raw = IdMark().Replace(name.Normalize(), " ");
        var text = FolderNames.Fold(raw);
        var (from, to) = (0, text.Length);
        IReadOnlyList<string> people = [];

        // 頭：「(C109)」「[サークル (作者)]」「[DL版]」
        while (HeadPattern().Match(text[from..to]) is { Success: true } head && HasWord(text[(from + head.Length)..to]))
        {
            if (head.Groups[1].Success)
            {
                if (text[from + head.Length] != '[' && SplitNames.EventOf($"({head.Groups[1].Value})") is null)
                    break; // 「(仮) 題名」は、題名の一部
            }
            else if (people.Count == 0 && head.Groups[2].Value is var inner && !IsNote(inner))
            {
                people = NameRules.PeopleOf($"[{inner}] {text[(from + head.Length)..to]}");
            }
            from += head.Length;
        }

        // 末尾：「(原作)」「[DL版]」と、複製の「(1)」「- コピー」
        while (true)
        {
            var rest = text[from..to].TrimEnd(' ', '_');
            to = from + rest.Length;
            if (CopyPattern().Match(rest) is { Success: true } copy)
            {
                to = from + copy.Index;
                continue;
            }
            if (TailPattern().Match(rest) is not { Success: true } tail)
                break;
            var inner = (tail.Groups[1].Success ? tail.Groups[1] : tail.Groups[2]).Value.Trim();
            if (PartPattern().IsMatch(FolderNames.Normalize(inner)))
                break;
            // 角かっこは中を問わず外す。丸かっこは、原作か、版・日付などの印と分かるものだけ
            if (tail.Groups[2].Success && !IsNote(inner) && (people.Count == 0 || SplitNames.OriginOf("[" + people[0] + "] " + rest) is null))
                break;
            to = from + tail.Index;
        }
        var title = raw[from..to].Trim(' ', '　', '_');
        return new(IsTitle(title) ? title : null, people);
    }

    private static bool HasWord(string text) => text.Any(char.IsLetterOrDigit);

    /// <summary>サークルでも原作でもない印（「DL版」「pixiv」「20260101」「24P」など）。</summary>
    private static bool IsNote(string inner) => FolderNames.Normalize(inner) is var text && (NotePattern().IsMatch(text) || SplitNames.ShopOf(text) is not null || SplitNames.IsForeign(text));

    /// <summary>店で探せる題名か。番号・日付・「漫画」「downloads」のような置き場の名前は探さない。</summary>
    private static bool IsTitle(string title) =>
        title.Count(char.IsLetterOrDigit) >= ShortestTitle && !NumberPattern().IsMatch(FolderNames.Normalize(title)) && !FolderNames.IsPeriod(title) && !FolderNames.IsGeneric(title);

    [GeneratedRegex(@"[\[(【]?\s*(?<![A-Za-z0-9])(?:RJ|RE|VJ|BJ)(?:\d{8}|\d{6})(?!\d)\s*[\])】]?", RegexOptions.IgnoreCase)]
    private static partial Regex IdMark();

    [GeneratedRegex(@"^\s*(?:\(([^()]*)\)|\[([^\[\]]*)\])\s*")]
    private static partial Regex HeadPattern();

    [GeneratedRegex(@"\s*(?:\[([^\[\]]*)\]|\(([^()]*)\))$")]
    private static partial Regex TailPattern();

    [GeneratedRegex(@"\s*\(1\)$|\s*- コピー(?:\s*\(\d+\))?$")]
    private static partial Regex CopyPattern();

    /// <summary>同じ題名の、どの本かを表すもの（「上」「前編」「2」「第3話」「総集編」）。</summary>
    [GeneratedRegex(@"^(?:第?\s*[\d一二三四五六七八九十]{1,3}\s*[巻話部章編篇幕回集冊]?|[上中下前後続完終](?:巻|編|篇|章|の巻)?|(?:完結|番外|総集|特別|外伝|導入|解決)[編篇]?|その\s*[\d一二三四五六七八九十]+|(?:vol|part|ver|no|ep|act|episode|chapter|season)[.\s]*\d+(?:\.\d+)?|#\s*\d+|[IVX]{1,4})$", RegexOptions.IgnoreCase)]
    private static partial Regex PartPattern();

    [GeneratedRegex(@"^(?:.*(?:DL|ダウンロード|電子|デジタル|書籍|製品|体験|修正|完全|通常)版|同人.*|(?:成年|成人|一般)(?:向け?|コミック|漫画)?|(?:フル)?カラー(?:版|化)?|モノクロ(?:版)?|無修正|R-?1[58]G?|全年齢|オリジナル|digital|dl|decensored|uncensored|raw|日本語|japanese|C\d{2,3}(?!\d).*|\d+\s*(?:p|枚|ページ)|\d{6,}|\d{4}[-./年]\d{1,2}.*|\d{3,4}\s*x\s*\d{3,4})$", RegexOptions.IgnoreCase)]
    private static partial Regex NotePattern();

    [GeneratedRegex(@"^[\d\s.,\-_/~()#]+$|^[0-9a-f]{8,}$|^\d{5,}_p?\d+$", RegexOptions.IgnoreCase)]
    private static partial Regex NumberPattern();
}
