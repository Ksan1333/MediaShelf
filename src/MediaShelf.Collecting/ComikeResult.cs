using System.Globalization;
using System.Text.RegularExpressions;

namespace MediaShelf.Collecting;

/// <summary>そのサークルで、買えたか。</summary>
public enum ComikeOutcome { None, Bought, Missed }

/// <summary>
/// サークルごとの「買えた・買えなかった」と、出した金額・委託の有無（2026-12-30 ユーザー希望「かえたか、かえなかったか、かえなかったら委託はあるか、分かるようにしたい」）。
/// お気に入りの buys の 1 行として覚える（PC とスマホの合わせ方〔<see cref="ComikeTextMerge"/>〕を、そのまま使うため。Go は web/js/comike-data.js の resultOf・withResult）：
/// 「✓ 買えた 1500円」「✕ 買えなかった」「〒 委託あり」「✕ 委託なし」「✕ 買わない」。あとで手に入ったら、頭に「✓✕」を付ける。
/// この行がなければ、前の版で書いた品物の印（✓・✕・〒）から読む。
/// </summary>
/// <param name="Paid">出した金額（入れていなければ null）。</param>
/// <param name="Consigned">買えなかったときの、委託の有無（まだ調べていなければ null）。</param>
/// <param name="Got">会場では買えなかったが、あとで手に入った。</param>
/// <param name="Skip">買えなかったが、もう買わないことにした（委託も調べない）。</param>
public sealed partial record ComikeResult(ComikeOutcome Outcome, long? Paid = null, bool? Consigned = null, bool Got = false, bool Skip = false)
{
    public static readonly ComikeResult None = new(ComikeOutcome.None);

    /// <summary>買えなかったままの（まだ手に入れておらず、買わないとも決めていない）サークル。</summary>
    public bool IsMissing => Outcome == ComikeOutcome.Missed && !Got && !Skip;

    /// <summary>一覧の行に出す言葉（何も付けていなければ空）。</summary>
    public string Text => Outcome switch
    {
        ComikeOutcome.Bought => Paid is { } yen ? $"買えた　{ComikeBuys.Yen(yen)}" : "買えた　金額はまだ",
        ComikeOutcome.Missed when Got => "買えなかった　入手できた",
        ComikeOutcome.Missed when Skip => "買えなかった　買わない",
        ComikeOutcome.Missed => Consigned switch { true => "買えなかった　委託あり", false => "買えなかった　委託なし", _ => "買えなかった" },
        _ => "",
    };

    string Line => Outcome switch
    {
        ComikeOutcome.Bought => $"✓ 買えた{(Paid is { } yen ? $" {yen.ToString(CultureInfo.InvariantCulture)}円" : "")}",
        ComikeOutcome.Missed when Skip => "✕ 買わない",
        ComikeOutcome.Missed => (Consigned, Got) switch
        {
            (true, _) => (Got ? "✓✕〒" : "〒") + " 委託あり",
            (false, _) => (Got ? "✓✕" : "✕") + " 委託なし",
            _ => (Got ? "✓✕" : "✕") + " 買えなかった",
        },
        _ => "",
    };

    static IEnumerable<string> Lines(string? text) => (text ?? "").Split('\n').Select(l => l.Trim()).Where(l => ComikeBuys.Untick(l).Length > 0);

    static bool IsResult(string line) => ComikeBuys.MarkOf(line) != ' ' && Words().IsMatch(ComikeBuys.Untick(line));

    public static ComikeResult Of(string? buys)
    {
        var lines = Lines(buys).ToList();
        if (lines.FindLast(IsResult) is not { } line)
        {
            var items = ComikeBuys.Parse(buys);
            return items.Any(b => b.Bought) ? new(ComikeOutcome.Bought, ComikeBuys.Spent(buys) is > 0 and var spent ? spent : null)
                : items.Any(b => b.Mail) ? new(ComikeOutcome.Missed, null, true, items.All(b => b.Got || !b.Mail))
                : items.Any(b => b.SoldOut || b.Got) ? new(ComikeOutcome.Missed, null, null, items.All(b => !b.SoldOut)) : None;
        }
        var words = Words().Match(ComikeBuys.Untick(line));
        if (words.Groups["bought"].Success)
            return new(ComikeOutcome.Bought, words.Groups["yen"].Success && long.TryParse(words.Groups["yen"].Value.Replace(",", ""), NumberStyles.None, CultureInfo.InvariantCulture, out var yen) ? yen : null);
        if (words.Groups["skip"].Success)
            return new(ComikeOutcome.Missed, Skip: true);
        return new(ComikeOutcome.Missed, null, words.Groups["yes"].Success ? true : words.Groups["no"].Success ? false : null, ComikeBuys.IsGot(line));
    }

    /// <summary>この結果にした文。前の版で書いた品物の行は残す（結果を外すときは、その行の印も外す）。</summary>
    public string In(string? buys)
    {
        var others = Lines(buys).Where(l => !IsResult(l)).Select(l => Outcome == ComikeOutcome.None ? ComikeBuys.Untick(l) : l);
        return string.Join('\n', Outcome == ComikeOutcome.None ? others : others.Append(Line));
    }

    /// <summary>PC とスマホの両方で付けて、結果の行が 2 つになったら、あとから書いたほうの 1 つにする。</summary>
    internal static string Settle(string merged, string? mine)
    {
        if (Lines(merged).Count(IsResult) < 2)
            return merged;
        return (Lines(mine).Any(IsResult) ? Of(mine) : Of(merged)).In(merged);
    }

    /// <summary>前の版で書いた品物（結果の行のほか）。</summary>
    public static IReadOnlyList<ComikeBuy> ItemsOf(string? buys) => ComikeBuys.Parse(string.Join('\n', Lines(buys).Where(l => !IsResult(l))));

    [GeneratedRegex(@"^(?:(?<bought>買えた)(?:[\s　]+(?<yen>[0-9][0-9,]{0,9})円)?|買えなかった|(?<yes>委託あり)|(?<no>委託なし)|(?<skip>買わない))$", RegexOptions.CultureInvariant)]
    private static partial Regex Words();
}
