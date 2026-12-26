using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace MediaShelf.Collecting;

/// <summary>即売会で買うもの 1 つ。</summary>
/// <param name="Price">1 つの値段（円）。書いていなければ null。</param>
public sealed record ComikeBuy(string Name, int? Price, int Count)
{
    public long? Total => (long?)Price * Count;
}

/// <summary>
/// 買うものの書き方：1 行に 1 つで、行の終わりの数を値段と読む（「新刊セット 1500」「既刊 ¥500×2」「1,000円」）。
/// 書いた文をそのまま覚えて、出すときに読む（PC と Go で同じ読み方。Go は web/js/comike-data.js の buysOf）。
/// </summary>
public static partial class ComikeBuys
{
    /// <summary>「C109」「vol 3」の数を値段と読まないための下限（「円」か「¥」が付いていれば、いくらでも値段）。</summary>
    const int LeastBare = 100;

    public static IReadOnlyList<ComikeBuy> Parse(string? text) =>
        [.. (text ?? "").Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0).Select(Read)];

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

    public static string Yen(long price) => price.ToString("N0", CultureInfo.InvariantCulture) + " 円";

    [GeneratedRegex(@"^(?<name>.*?)(?<gap>[\s:¥\\]*)(?<price>[0-9][0-9,]*)\s*(?<yen>円)?\s*(?:[x×✕*]\s*(?<count>[0-9]{1,2})\s*[冊個部枚]?)?$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Line();
}
