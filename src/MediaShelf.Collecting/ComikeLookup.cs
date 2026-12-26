using System.Text.RegularExpressions;

namespace MediaShelf.Collecting;

/// <summary>貼った 1 行と、それに合うサークル。</summary>
/// <param name="Sure">1 つに決まった（X・場所・名前がぴったり同じ）。</param>
public sealed record ComikeFound(string Line, IReadOnlyList<ComikeCircle> Circles, bool Sure);

/// <summary>
/// まとめて登録（2026-12-27 ユーザー希望）：1 行に 1 つ書いた X のアドレス・@ID・場所・サークル名・作者名から、サークルを探す。
/// ぴったり同じものが 1 つならそれに決め、いくつもあるときと、名前の一部だけが合うときは、選んでもらう。
/// </summary>
public static partial class ComikeLookup
{
    /// <summary>1 行に出す候補の数。</summary>
    public const int MostChoices = 8;

    /// <summary>名前の一部だけで探すときの、いちばん短い長さ。</summary>
    const int LeastLetters = 2;

    public static IReadOnlyList<ComikeFound> Find(string text, IReadOnlyList<ComikeCircle> circles)
    {
        var lines = text.Split('\n').Select(l => l.Trim().TrimStart('・', '-', '*', '◎', '○', '△', ' ', '\u3000')).Where(l => l.Length > 0).Distinct().ToList();
        if (lines.Count == 0)
            return [];
        var byX = circles.Where(c => c.X is not null).ToLookup(c => c.X!, StringComparer.OrdinalIgnoreCase);
        var byPlace = circles.ToLookup(c => PlaceKey(ComikePlace.Parse(c.Place)));
        var names = circles.Select(c => (Circle: c, Name: ComikeCreators.Key(c.Name), Keys: ComikeCreators.Authors(c).Select(ComikeCreators.Key).Append(ComikeCreators.Key(c.Name)).Where(k => k.Length > 0).Distinct().ToList())).ToList();
        var byName = names.SelectMany(n => n.Keys.Select(k => (k, n.Circle))).ToLookup(n => n.k, n => n.Circle, StringComparer.Ordinal);
        return [.. lines.Select(Look)];

        ComikeFound Look(string line)
        {
            if (Handle().Match(line) is { Success: true } handle && byX[handle.Groups[1].Success ? handle.Groups[1].Value : handle.Groups[2].Value].ToList() is { Count: > 0 } mine)
                return Of(line, mine);
            var rest = Handle().Replace(line, " ").Trim();
            var key = ComikeCreators.Key(rest);
            if (rest.Split([' ', '\u3000', '「', '」', '・', ','], StringSplitOptions.RemoveEmptyEntries).Select(ComikePlace.Parse).OfType<ComikePlace>().Select(PlaceKey).SelectMany(p => byPlace[p]).Distinct().ToList() is { Count: > 0 } there)
            {
                // 同じ場所は日ごとに別のサークルなので、名前も書いてあれば、それで決める
                var named = there.Where(c => ComikeCreators.Key(c.Name) is { Length: >= LeastLetters } n && key.Contains(n, StringComparison.Ordinal)).ToList();
                return Of(line, named.Count > 0 ? named : there);
            }
            if (key.Length == 0)
                return new(line, [], false);
            if (byName[key].Concat(byX[rest]).Distinct().ToList() is { Count: > 0 } same)
                return Of(line, same);
            return key.Length < LeastLetters ? new(line, [], false)
                : new(line, [.. names.Where(n => n.Keys.Any(k => k.Contains(key, StringComparison.Ordinal)) || n.Name.Length > LeastLetters && key.Contains(n.Name, StringComparison.Ordinal)).Select(n => n.Circle).Take(MostChoices)], false);
        }
    }

    static ComikeFound Of(string line, List<ComikeCircle> found) => new(line, [.. found.Take(MostChoices)], found.Count == 1);

    static string PlaceKey(ComikePlace? p) => p is null ? "" : $"{p.Area}{p.Block}{p.Number}{p.Side}";

    /// <summary>「x.com/名前」か「@名前」。</summary>
    [GeneratedRegex(@"(?:https?://)?(?:(?:www|mobile)\.)?(?:x|twitter)\.com/@?([A-Za-z0-9_]{1,15})(?![A-Za-z0-9_])\S*|(?<![A-Za-z0-9_.])[@＠]([A-Za-z0-9_]{1,15})(?![A-Za-z0-9_])", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Handle();
}
