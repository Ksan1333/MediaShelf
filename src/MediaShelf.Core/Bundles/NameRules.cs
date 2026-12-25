using System.Text;
using System.Text.RegularExpressions;

namespace MediaShelf.Core.Bundles;

/// <summary>フォルダーの名前が何を表すか。</summary>
public enum NameMeaning
{
    /// <summary>決めない（名前のまま出す）。</summary>
    None,

    /// <summary>作った人・出ている人。</summary>
    Person,

    /// <summary>作品名。</summary>
    Work,

    /// <summary>そのほかの分類（ジャンル・キャラなど）。フォルダーはカードにせず、中を並べる。</summary>
    Tag,
}

/// <summary>名前を読み取った結果。「[作者] 題名」なら Value は作者、Title は題名。</summary>
public sealed record NameReading(string Rule, string Value, string Title);

/// <summary>見つけた名前の付け方（「作者^○○」「[○○] 題名」）。</summary>
/// <param name="Key">覚えるときの名前。</param>
/// <param name="Label">画面に出す形。</param>
/// <param name="Guess">先に選んでおく意味（手がかりがなければ None）。</param>
/// <param name="Folders">この付け方のフォルダー。</param>
public sealed record NameRule(string Key, string Label, NameMeaning Guess, string Why, IReadOnlyList<BundleFolder> Folders, int Works);

/// <summary>
/// フォルダーの名前の付け方を見つける。人によって違うので（「作者^」「artist_」「[名前] 題名」）、決まった形を当てはめず、
/// 同じ印が 3 つ以上のフォルダーに付いているものを規則とみなす。意味は候補を出すだけで、決めるのは使う人。
/// </summary>
public sealed partial class NameRules
{
    public const int Least = 3;

    private readonly HashSet<string> _accepted;

    private NameRules(IReadOnlyList<NameRule> rules) => (Rules, _accepted) = (rules, [.. rules.Select(r => r.Key)]);

    /// <summary>作品の多い順。</summary>
    public IReadOnlyList<NameRule> Rules { get; }

    public static NameRules None { get; } = new([]);

    /// <summary>見つけた規則で名前を読む（どの規則にも合わなければ null）。</summary>
    public NameReading? Read(string name) => Mark(name) is { } mark && _accepted.Contains(mark.Key) ? new(mark.Key, mark.Value, mark.Title) : null;

    /// <param name="people">人の名前だと分かっているもの（ファイル名の「[作者]」・登録した作者）。小文字にそろえておく。</param>
    public static NameRules Find(IEnumerable<BundleFolder> roots, IReadOnlySet<string> people)
    {
        var marks = roots.SelectMany(r => r.Below()).Select(f => (Folder: f, Mark: Mark(f.Name))).Where(x => x.Mark is not null)
            .GroupBy(x => x.Mark!.Key, StringComparer.Ordinal);
        var found = new List<NameRule>();
        foreach (var group in marks)
        {
            var items = group.ToList();
            var values = items.Select(x => x.Mark!.Value).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            var first = items[0].Mark!;
            var known = first.Word is { } word ? MeaningOf(word) : NameMeaning.None;
            // 知っている言葉の印は 2 つから、「[○○] 題名」は同じ人の作品が並ぶだけのこともあるので数だけを見る
            var least = known == NameMeaning.None ? Least : 2;
            if (items.Count < least || first.Word is not null && values.Count < least)
                continue;
            var (guess, why) = (known, $"「{first.Word}」という言葉から考えました。");
            if (known == NameMeaning.None)
            {
                var hits = items.Count(x => people.Contains(PersonKey(x.Mark!.Value)));
                (guess, why) = hits * 10 >= items.Count * 3
                    ? (NameMeaning.Person, "作者として知っている名前が多くありました。")
                    : (NameMeaning.None, "名前からは決められませんでした。");
            }
            found.Add(new(group.Key, first.Label, guess, why, [.. items.Select(x => x.Folder)], items.Sum(x => x.Folder.Total)));
        }
        return new([.. found.OrderByDescending(r => r.Works).ThenBy(r => r.Key, StringComparer.Ordinal)]);
    }

    /// <summary>「[作者] 題名」「(イベント) [サークル (作者)] 題名」の作者（題名がない・番号だけなら空）。</summary>
    public static IReadOnlyList<string> PeopleOf(string fileName) => FileAuthorPattern().Match(FolderNames.Normalize(fileName)) is { Success: true } m && !NumberOnly().IsMatch(m.Groups[1].Value)
        ? [.. m.Groups[1].Value.Split('(', ')').Select(p => p.Trim()).Where(p => p.Length >= 2)]
        : [];

    /// <summary>名前の頭の記号（「@@商業」の「@@」。なければ空）。</summary>
    public static string SymbolOf(string name) => SymbolPattern().Match(FolderNames.Fold(name.Trim())) is { Success: true } m ? m.Groups[1].Value : "";

    public static string PersonKey(string name) => FolderNames.Normalize(name).ToLowerInvariant();

    /// <param name="Word">印の言葉（「artist」。「[○○] 題名」のように形だけのものは null）。</param>
    private sealed record NameMark(string Key, string Label, string? Word, string Value, string Title);

    private static NameMark? Mark(string raw)
    {
        raw = raw.Normalize(NormalizationForm.FormC).Trim();
        var name = FolderNames.Fold(raw);
        if (name.Length == 0 || FolderNames.IsPeriod(name) || FolderNames.IsEvent(name) || FolderNames.IsGeneric(name))
            return null;
        var symbol = "";
        if (SymbolPattern().Match(name) is { Success: true } s)
            (symbol, name, raw) = (s.Groups[1].Value, s.Groups[2].Value, Raw(s.Groups[2]));
        // 印の言葉と区切り（「作者^」「artist_」「Artist - 」）
        if (WordPattern().Match(name) is { Success: true } w)
        {
            var (word, mid, rest) = (w.Groups[1].Value, SpacePattern().Replace(w.Groups[2].Value, " "), Raw(w.Groups[3]));
            if (CameraWord().IsMatch(word) || NumberOnly().IsMatch(rest))
                return null;
            if (mid != " - " || MeaningOf(word) != NameMeaning.None)
                return new($"{symbol}{word.ToLowerInvariant()}{mid}", $"{symbol}{word}{mid}○○", word, rest, rest);
        }
        if (symbol.Length == 0 && BracketPattern().Match(name) is { Success: true } b)
        {
            var (open, inner, close, rest) = (b.Groups[1].Value, Raw(b.Groups[2]), b.Groups[3].Value, Raw(b.Groups[4]));
            if (rest.Length > 0 && MeaningOf(inner) != NameMeaning.None)
                return new($"{open}{inner.ToLowerInvariant()}{close}", $"{open}{inner}{close} ○○", inner, rest, rest);
            return NumberOnly().IsMatch(inner) ? null
                : rest.Length > 0 ? new($"{open}{close} *", $"{open}○○{close} 題名", null, inner, rest)
                : new($"{open}{close}", $"{open}○○{close}", null, inner, inner);
        }
        if (symbol.Length > 0)
            return new(symbol, $"{symbol}○○", symbol, raw, raw);
        if (SpacedWord().Match(name) is { Success: true } p && MeaningOf(p.Groups[1].Value) != NameMeaning.None)
            return new($"{p.Groups[1].Value.ToLowerInvariant()} ", $"{p.Groups[1].Value} ○○", p.Groups[1].Value, Raw(p.Groups[2]), Raw(p.Groups[2]));
        if (SuffixPattern().Match(name) is { Success: true } t)
            return new($"*{t.Groups[2].Value}", $"○○{t.Groups[2].Value}", t.Groups[2].Value, Raw(t.Groups[1]), Raw(t.Groups[1]));
        if (TailPattern().Match(name) is { Success: true } e && !TailNoise().IsMatch(e.Groups[2].Value))
            return new("* ()", "題名 (○○)", null, Raw(e.Groups[2]), Raw(e.Groups[1]));
        if (MiddlePattern().Match(name) is { Success: true } d && !NumberOnly().IsMatch(d.Groups[1].Value))
            return new("* - *", "○○ - 題名", null, Raw(d.Groups[1]), Raw(d.Groups[2]));
        return null;

        string Raw(Group group) => raw.Substring(group.Index, group.Length).Trim();
    }

    private static NameMeaning MeaningOf(string word) => Words.GetValueOrDefault(word.ToLowerInvariant());

    private static readonly Dictionary<string, NameMeaning> Words = new (NameMeaning Meaning, string Words)[]
    {
        (NameMeaning.Person, "作者 作家 著者 絵師 漫画家 作 サークル 声優 出演 女優 モデル 歌手 投稿者 レイヤー さん 先生 氏 artist artists author authors circle creator by user cv singer actor actress model cosplayer performer"),
        (NameMeaning.Work, "作品 シリーズ 原作 題名 タイトル アニメ 番組 series title parody anime show work copyright"),
        (NameMeaning.Tag, "ジャンル 分類 属性 カテゴリ カテゴリー 種類 タグ キャラ キャラクター genre genres tag tags category type character chara char"),
    }.SelectMany(x => x.Words.Split(' ').Select(w => (Word: w, x.Meaning))).ToDictionary(x => x.Word, x => x.Meaning, StringComparer.Ordinal);

    [GeneratedRegex(@"^([@#!+&★☆◆●■]+)\s*(.+)$")]
    private static partial Regex SymbolPattern();

    [GeneratedRegex(@"^([^\s\^:=_~\-\d\[(【「『][^\s\^:=_~\-]{0,14})([\^:=_~]|\s+-\s+|-)\s*(\S.*)$")]
    private static partial Regex WordPattern();

    [GeneratedRegex(@"\s+")]
    private static partial Regex SpacePattern();

    [GeneratedRegex(@"^(?:img|dsc|dcim|p|cimg|mov|vid|mvimg|pxl)$", RegexOptions.IgnoreCase)]
    private static partial Regex CameraWord();

    [GeneratedRegex(@"^[\d_\-.,\s]+$")]
    private static partial Regex NumberOnly();

    [GeneratedRegex(@"^([\[【(「『])([^\]】)」』]{1,60})([\]】)」』])\s*(.*)$")]
    private static partial Regex BracketPattern();

    [GeneratedRegex(@"^(\S+)\s+(\S.*)$")]
    private static partial Regex SpacedWord();

    [GeneratedRegex(@"^(.+?)\s*(さん|先生|氏|作品集|まとめ|全集)$")]
    private static partial Regex SuffixPattern();

    [GeneratedRegex(@"^(.+?)\s*\(([^)]{2,40})\)$")]
    private static partial Regex TailPattern();

    [GeneratedRegex(@"^(?:[\d\s巻話全\-~]+|\d{4}.*)$")]
    private static partial Regex TailNoise();

    [GeneratedRegex(@"^(\S.*?)\s+-\s+(\S.*)$")]
    private static partial Regex MiddlePattern();

    [GeneratedRegex(@"^(?:\([^)]*\)\s*)?\[([^\[\]]{2,60})\]\s*\S")]
    private static partial Regex FileAuthorPattern();
}
