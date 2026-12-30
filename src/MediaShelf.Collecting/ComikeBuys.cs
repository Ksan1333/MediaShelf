using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace MediaShelf.Collecting;

/// <summary>即売会で買うもの 1 つ。</summary>
/// <param name="Price">1 つの値段（円）。書いていなければ null。</param>
public sealed record ComikeBuy(string Name, int? Price, int Count)
{
    public long? Total => (long?)Price * Count;

    /// <summary>もう買えた（行の頭の「✓」）。</summary>
    public bool Bought { get; init; }

    /// <summary>完売で買えなかった（行の頭の「✕」）。合計には入れない。</summary>
    public bool SoldOut { get; init; }

    /// <summary>会場では買わず、あとで通販で買う（行の頭の「〒」）。会場のお金の計算には入れない。</summary>
    public bool Mail { get; init; }

    /// <summary>通販で、もう注文した（行の頭の「✓〒」）。</summary>
    public bool Ordered { get; init; }

    /// <summary>会場では買えなかったが、あとで手に入った（行の頭に「✓」と「✕」の両方。通販だったものは「✓✕〒」）。会場のお金の計算には入れない。</summary>
    public bool Got { get; init; }

    /// <summary>委託先など、行に書いてある URL。</summary>
    public string? Url { get; init; }

    /// <summary>まだ何も印がない。</summary>
    public bool IsOpen => !Bought && !SoldOut && !Mail && !Got;

    /// <summary>会場で買うもの（完売・通販・あとで手に入ったもののほか）。</summary>
    public bool AtVenue => Bought || IsOpen;
}

/// <summary>
/// 買うものの書き方：1 行に 1 つで、行の終わりの数を値段と読む（「新刊セット 1500」「既刊 ¥500×2」「1,000円」）。
/// 行の頭に「✓」があれば、もう買えたもの。「✕」があれば、完売で買えなかったもの。「〒」は、あとで通販で買うもの（「✓〒」は注文したもの）。
/// 「✓✕」は、完売のあとで手に入ったもの（「✓✕〒」は通販で）。前の版は「買えた」「注文した」と読む。行の中の URL は、その品の委託先。
/// 書いた文をそのまま覚えて、出すときに読む（PC と Go で同じ読み方。Go は web/js/comike-data.js の buysOf）。
/// </summary>
public static partial class ComikeBuys
{
    /// <summary>「C109」「vol 3」の数を値段と読まないための下限（「円」か「¥」が付いていれば、いくらでも値段）。</summary>
    const int LeastBare = 100;

    public const string Tick = "✓";
    public const string Cross = "✕";
    public const string Post = "〒";

    public static IReadOnlyList<ComikeBuy> Parse(string? text) =>
        [.. Lines(text).Select(l => Read(Untick(l)) with { Bought = IsTicked(l) && !IsMail(l) && !IsGot(l), SoldOut = IsCrossed(l) && !IsMail(l), Mail = IsMail(l), Ordered = IsTicked(l) && IsMail(l), Got = IsGot(l) })];

    static IEnumerable<string> Lines(string? text) => (text ?? "").Split('\n').Select(l => l.Trim()).Where(l => Untick(l).Length > 0);

    internal static bool IsTicked(string line) => line[0] is '✓' or '✔' or '☑';

    internal static bool IsCrossed(string line) => line[0] is '✕' or '✖' or '✗' or '✘';

    internal static bool IsMail(string line) => Head(line).Contains('〒');

    /// <summary>「✓」と「✕」の両方が付いている。</summary>
    internal static bool IsGot(string line) => IsTicked(line) && Head(line).IndexOfAny("✕✖✗✘") >= 0;

    static ReadOnlySpan<char> Head(string line) => line.AsSpan(0, line.Length - Untick(line).Length);

    /// <summary>行の頭の印（「✓」「✕」「〒」）を除いた文。</summary>
    internal static string Untick(string line) => line.TrimStart('✓', '✔', '☑', '✕', '✖', '✗', '✘', '〒', '〶', '\uFE0F', ' ', '\u3000');

    /// <summary>行の印を 1 つの字にしたもの（「✉」は注文した通販、「★」「☆」はあとで手に入ったもの）。</summary>
    internal static char MarkOf(string line) => IsGot(line) ? IsMail(line) ? '☆' : '★' : IsMail(line) ? IsTicked(line) ? '✉' : '〒' : IsTicked(line) ? '✓' : IsCrossed(line) ? '✕' : ' ';

    /// <summary>「買えた」（通販の行なら「注文した」）の印を付ける・外す。index は <see cref="Parse"/> の並び（null なら、まだ印のないものと買えたものの全部）。</summary>
    public static string WithBought(string? text, int? index, bool bought) =>
        string.Join('\n', Lines(text).Select((l, i) => (index is { } at ? at != i : IsCrossed(l) || IsMail(l) || IsGot(l)) ? l
            : IsGot(l) && !bought ? Missed(l) : $"{(bought ? Tick : "")}{(IsMail(l) ? Post : "")} {Untick(l)}".TrimStart()));

    /// <summary>「完売」の印を付ける・外す。index は <see cref="Parse"/> の並び（null なら、買えたものと通販のほかの全部）。</summary>
    public static string WithSoldOut(string? text, int? index, bool soldOut) =>
        string.Join('\n', Lines(text).Select((l, i) => (index is { } at ? at != i : IsTicked(l) || IsMail(l)) ? l : soldOut ? $"{Cross} {Untick(l)}" : Untick(l)));

    /// <summary>完売か通販の行の「入手できた」を付ける・外す（外すと、完売か、まだ注文していない通販に戻る）。index は <see cref="Parse"/> の並び。</summary>
    public static string WithGot(string? text, int index, bool got) =>
        string.Join('\n', Lines(text).Select((l, i) => index != i ? l : got ? $"{Tick}{Cross}{(IsMail(l) ? Post : "")} {Untick(l)}" : Missed(l)));

    static string Missed(string line) => $"{(IsMail(line) ? Post : Cross)} {Untick(line)}";

    /// <summary>何も書いていないサークルを「あとで通販で買う」にしたときの品物。</summary>
    public const string MailDefault = "新刊";

    /// <summary>
    /// 「あとで通販で買う」の印を付ける・外す（外すと、買えなかったものなので「完売」に戻る）。index が null なら、買えたもののほかの全部（完売も）。
    /// 何も書いていなければ、「新刊」を 1 行足す。
    /// </summary>
    public static string WithMail(string? text, int? index, bool mail) => index is null && mail && !Lines(text).Any() ? $"{Post} {MailDefault}"
        : string.Join('\n', Lines(text).Select((l, i) => (index is { } at ? at != i : IsTicked(l) || IsMail(l) == mail) ? l : $"{(mail ? Post : Cross)} {Untick(l)}"));

    /// <summary>まだ注文していない、通販で買うものの数。</summary>
    public static int MailLeft(string? text) => Parse(text).Count(b => b.Mail && !b.Ordered);

    /// <summary>通販で買うものの合計（円。注文したものも）。</summary>
    public static long MailTotal(string? text) => Parse(text).Where(b => b.Mail).Sum(b => b.Total ?? 0);

    static ComikeBuy Read(string line)
    {
        if (Link().Match(line) is { Success: true } link)
        {
            var rest = $"{line[..link.Index].TrimEnd()} {line[(link.Index + link.Length)..].Trim()}".Trim();
            return (rest.Length > 0 ? Read(rest) : new(Uri.TryCreate(link.Value, UriKind.Absolute, out var page) ? page.Host : link.Value, null, 1)) with { Url = link.Value };
        }
        if (Line().Match(line.Normalize(NormalizationForm.FormKC)) is not { Success: true } m)
            return new(line, null, 1);
        var (name, gap, digits) = (m.Groups["name"].Value.TrimEnd(), m.Groups["gap"].Value, m.Groups["price"].Value.Replace(",", ""));
        if (digits.Length > 7)
            return new(line, null, 1);
        var price = int.Parse(digits, CultureInfo.InvariantCulture);
        var sure = m.Groups["yen"].Success || gap.Contains('¥') || gap.Contains('\\');
        if (!sure && (price < LeastBare || gap.Length == 0 && name.Length > 0 && char.IsAscii(name[^1])))
            return new(line, null, 1);
        return new(name, price, m.Groups["count"].Success ? Math.Max(1, int.Parse(m.Groups["count"].Value, CultureInfo.InvariantCulture)) : 1);
    }

    /// <summary>会場で買うものの合計（円）。完売で買えなかったものと、通販で買うもの、あとで手に入ったものは入れない。</summary>
    public static long Total(string? text) => Parse(text).Where(b => b.AtVenue).Sum(b => b.Total ?? 0);

    /// <summary>もう買ったものの合計（円）。</summary>
    public static long Spent(string? text) => Parse(text).Where(b => b.Bought).Sum(b => b.Total ?? 0);

    public static string Yen(long price) => price.ToString("N0", CultureInfo.InvariantCulture) + " 円";

    [GeneratedRegex(@"^(?<name>.*?)(?<gap>[\s:¥\\]*)(?<price>[0-9][0-9,]*)\s*(?<yen>円)?\s*(?:[x×✕*]\s*(?<count>[0-9]{1,2})\s*[冊個部枚]?)?$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Line();

    [GeneratedRegex(@"https?://[^\s　]+", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Link();
}
