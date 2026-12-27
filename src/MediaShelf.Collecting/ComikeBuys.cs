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
}

/// <summary>
/// 買うものの書き方：1 行に 1 つで、行の終わりの数を値段と読む（「新刊セット 1500」「既刊 ¥500×2」「1,000円」）。
/// 行の頭に「✓」があれば、もう買えたもの。
/// 書いた文をそのまま覚えて、出すときに読む（PC と Go で同じ読み方。Go は web/js/comike-data.js の buysOf）。
/// </summary>
public static partial class ComikeBuys
{
    /// <summary>「C109」「vol 3」の数を値段と読まないための下限（「円」か「¥」が付いていれば、いくらでも値段）。</summary>
    const int LeastBare = 100;

    public const string Tick = "✓";

    public static IReadOnlyList<ComikeBuy> Parse(string? text) =>
        [.. Lines(text).Select(l => IsTicked(l) ? Read(Untick(l)) with { Bought = true } : Read(l))];

    static IEnumerable<string> Lines(string? text) => (text ?? "").Split('\n').Select(l => l.Trim()).Where(l => Untick(l).Length > 0);

    internal static bool IsTicked(string line) => line[0] is '✓' or '✔' or '☑';

    internal static string Untick(string line) => line.TrimStart('✓', '✔', '☑', '\uFE0F', ' ', '\u3000');

    /// <summary>「買えた」の印を付ける・外す。index は <see cref="Parse"/> の並び（null なら全部）。</summary>
    public static string WithBought(string? text, int? index, bool bought) =>
        string.Join('\n', Lines(text).Select((l, i) => index is { } at && at != i ? l : bought ? $"{Tick} {Untick(l)}" : Untick(l)));

    static ComikeBuy Read(string line)
    {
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

    /// <summary>値段の書いてあるものの合計（円）。</summary>
    public static long Total(string? text) => Parse(text).Sum(b => b.Total ?? 0);

    /// <summary>もう買ったものの合計（円）。</summary>
    public static long Spent(string? text) => Parse(text).Where(b => b.Bought).Sum(b => b.Total ?? 0);

    public static string Yen(long price) => price.ToString("N0", CultureInfo.InvariantCulture) + " 円";

    [GeneratedRegex(@"^(?<name>.*?)(?<gap>[\s:¥\\]*)(?<price>[0-9][0-9,]*)\s*(?<yen>円)?\s*(?:[x×✕*]\s*(?<count>[0-9]{1,2})\s*[冊個部枚]?)?$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Line();
}
