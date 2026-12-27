using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace MediaShelf.Collecting;

/// <summary>投稿の文の値段（2026-12-27 ユーザー希望「値段ってツイートに書いてあることもある」）。</summary>
public static partial class ComikeMenuText
{
    /// <summary>かっこの題名がなく、これより長い「名前」は文なので、終わりの一区切りだけにする。</summary>
    const int LongestPhrase = 30, LongestName = 60;

    /// <summary>
    /// 投稿の文から、「円」か「¥」の付いた値段と、その名前（同じ行の前 → 上の行）を書いてある順に。
    /// 印のない数は、日付や場所と見分けられないので読まない。読み違えることがあるので、入れる前に確かめてもらう。
    /// </summary>
    public static IReadOnlyList<ComikeMenuItem> ReadPost(string? text)
    {
        var items = new List<ComikeMenuItem>();
        string? above = null;
        foreach (var raw in (text ?? "").ReplaceLineEndings("\n").Split('\n'))
        {
            var line = PostNoise().Replace(raw.Normalize(NormalizationForm.FormKC), " ").Trim();
            var (at, first) = (0, true);
            foreach (Match m in PostPrice().Matches(line))
            {
                var before = line[at..m.Index];
                at = m.Index + m.Length;
                if (NotSoldHere().IsMatch(before) || !int.TryParse(Separator().Replace(m.Groups["price"].Value, ""), CultureInfo.InvariantCulture, out var price) || price is < Least or > Most)
                    continue;
                items.Add(new(PostName(before) ?? (first ? above : null) ?? "新刊", price, default));
                first = false;
            }
            if (at == 0)
                above = PostName(line) ?? above;
        }
        return [.. items.DistinctBy(i => (i.Name, i.Price))];
    }

    /// <summary>値段の前の文字か上の行を、名前にする（名前にならなければ null）。</summary>
    static string? PostName(string text)
    {
        var name = Clean(text);
        if (name.Length > LongestPhrase && !name.Contains('「') && !name.Contains('『'))
            name = name.Split(['。', '!', '?', '、', ' ']).Select(Clean).LastOrDefault(IsName) ?? name;
        return !IsName(name) || Heading().IsMatch(name) ? null : name.Length > LongestName ? name[..LongestName] : name;

        static string Clean(string s) => Tidy(EmptyBrackets().Replace(NotName().Replace(Spec().Replace(s, " "), " "), " ").TrimStart(')', ']', '】', '」', '』', '、', ',', '。', '!', ' ', '/', '+', '&').TrimEnd('、', ',', '。', ' ', '/', '→', '⇒', '=', '>', '+', '&', '…'));
    }

    [GeneratedRegex(@"(?:[¥\\]\s*(?<price>[0-9]{1,3}(?:,[0-9]{3})+|[0-9]{2,6})(?:\s*円)?|(?<![0-9.,])(?<price>[0-9]{1,3}(?:,[0-9]{3})+|[0-9]{2,6})\s*(?:円|えん|yen(?![a-z])))(?!\s*(?:以上|以下|未満|札|玉|硬貨|ごと|毎|引|オフ|off|分|単位|ずつ|台|くらい|ぐらい))", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex PostPrice();

    /// <summary>URL・ハッシュタグ・@ID と、絵文字。</summary>
    [GeneratedRegex(@"https?://\S+|(?:pic\.x|pic\.twitter|x|twitter)\.com/\S+|[#@][\w・]+|[\p{Cs}\uFE0F\u200D]", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex PostNoise();

    /// <summary>会場では買わないもの。</summary>
    [GeneratedRegex("通販|送料|手数料|書店|委託|BOOTH|DLsite|FANZA|メロン|とらのあな|電子版|DL版|支援", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex NotSoldHere();

    /// <summary>名前に付いた、値段の説明。</summary>
    [GeneratedRegex("会場(?:価格|頒布|特価|限定価格)?|イベント(?:価格|頒布)|お?値段|予価|予定")]
    private static partial Regex NotName();

    /// <summary>品物ではない行：見出し・日と場所。</summary>
    [GeneratedRegex(@"^\W*(?:お?品書き|おしながき|頒布物(?:一覧)?|コミ(?:ックマーケット|ケット?)\s*[0-9]*|C[0-9]{2,3})\W*$|[0-9一二三]日目|[0-9]{1,2}/[0-9]{1,2}|[東西南北][0-9]?(?:ホール|地区)?\s*[\p{IsKatakana}\p{IsHiragana}A-Z]\s*-?\s*[0-9]{2}", RegexOptions.CultureInvariant)]
    private static partial Regex Heading();

    [GeneratedRegex(@"[(\[【「『][\s/・,|:+]*[)\]】」』]|(?<=[/・|])\s*[/・|]")]
    private static partial Regex EmptyBrackets();
}
