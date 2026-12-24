using System.Net;
using System.Text.RegularExpressions;

namespace MediaShelf.Collecting;

/// <summary>
/// 出演者が 18 歳以上だと、主催者が書いているか（2026-12-23 ユーザーに示した条件「対象は出演者が 18 歳以上だと主催者が明記している撮影会だけ」）。
/// 参加する人の年齢の決まり（「18 歳以上の方だけ参加できます」）とは区別する。
/// </summary>
public static partial class ShootAges
{
    /// <summary>見つけた記載（なければ null）。</summary>
    /// <param name="isRecruiting">モデルの募集のページ（応募の条件が、出演者の条件になる）。</param>
    public static string? Statement(string html, bool isRecruiting)
    {
        var lines = Lines(html);
        for (var i = 0; i < lines.Count; i++)
        {
            var m = Adult().Match(lines[i]);
            if (!m.Success || Visitor().IsMatch(Joined().Replace(lines[i], ""))) continue;
            var near = string.Join(' ', lines.Skip(Math.Max(0, i - 2)).Take(Math.Min(i, 2) + 1));
            if (isRecruiting || Performer().IsMatch(near)) return lines[i].Length > 80 ? lines[i].Cut(80) + "…" : lines[i];
        }
        return null;
    }

    /// <summary>18 歳未満の人が出る撮影会も扱っているか（あれば、18 歳以上の記載があっても対象にしない）。</summary>
    public static bool HasMinors(string html) => Lines(html).Any(l => Minor().IsMatch(l) && !Denied().IsMatch(l));

    /// <summary>ページの中の、規約やモデルの募集のページ（出演者の条件が書いてありそうな順）。募集のページは、外のサイトに置く主催者もある。</summary>
    public static IReadOnlyList<(string Url, bool IsRecruiting)> RulePages(string html, Uri page)
    {
        var found = new List<(string Url, bool IsRecruiting)>();
        foreach (Match m in Link().Matches(html))
        {
            if (!Uri.TryCreate(page, WebUtility.HtmlDecode(m.Groups[1].Value), out var to) || to.Scheme is not ("http" or "https") || to.GetLeftPart(UriPartial.Path) == page.GetLeftPart(UriPartial.Path)) continue;
            var text = Tag().Replace(m.Groups[2].Value, "").Nfkc();
            var recruiting = Recruiting().IsMatch(text);
            if (!recruiting && !(to.Host == page.Host && Rules().IsMatch(text))) continue;
            var url = to.GetLeftPart(UriPartial.Query);
            if (!found.Any(f => f.Url == url)) found.Add((url, recruiting));
        }
        return [.. found.OrderByDescending(f => f.IsRecruiting).Take(4)];
    }

    private static List<string> Lines(string html) =>
        [.. WebUtility.HtmlDecode(Tag().Replace(Hidden().Replace(html, ""), "\n")).Nfkc().Split(['\n', '。', '!', '！'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)];

    [GeneratedRegex(@"(?:満\s*)?(?:18|十八)\s*[歳才]\s*(?:\([^)]*\)\s*)?以上|(?:18|十八)\s*[歳才]\s*未満[^、]{0,20}(?:不可|お断り|おりません|いません|できません|出演しません)")]
    private static partial Regex Adult();
    [GeneratedRegex(@"モデル|出演|キャスト|被写体|演者|応募(?:資格|条件)")]
    private static partial Regex Performer();
    [GeneratedRegex(@"参加|お客|客様|カメラマン|撮影者|来場|入場|利用|会員|閲覧|購入")]
    private static partial Regex Visitor();
    /// <summary>「モデル・参加者ともに 18 歳以上」のように、出演者と並べた参加者。</summary>
    [GeneratedRegex(@"(?<=モデル|出演者|キャスト|被写体)\s*(?:[・、/&]|と|および|及び)\s*(?:ご?参加者|お客様|カメラマン|撮影者)(?:様|の方)?")]
    private static partial Regex Joined();
    [GeneratedRegex(@"ジュニア(?:アイドル|モデル)|(?:小学生|中学生|高校生|[JＪ][SCKＳＣＫ])\s*(?:モデル|アイドル|撮影会)")]
    private static partial Regex Minor();
    [GeneratedRegex(@"不可|お断り|おりません|いません|できません|禁止|扱っていません")]
    private static partial Regex Denied();
    [GeneratedRegex(@"(?:モデル|出演|キャスト|被写体)[^。]{0,8}(?:募集|応募)|(?:募集|応募)[^。]{0,6}モデル")]
    private static partial Regex Recruiting();
    [GeneratedRegex(@"規約|ルール|ガイド|注意|概要|について|募集|よくある|FAQ|Q&A", RegexOptions.IgnoreCase)]
    private static partial Regex Rules();
    [GeneratedRegex(@"<a\b[^>]*\bhref\s*=\s*[""']([^""'#]+)[^>]*>(.*?)</a>", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex Link();
    [GeneratedRegex(@"<!--.*?-->|<(script|style)\b.*?</\1\s*>", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex Hidden();
    [GeneratedRegex(@"<[^>]+>")]
    private static partial Regex Tag();
}
