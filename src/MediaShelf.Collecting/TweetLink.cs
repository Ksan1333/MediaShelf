using System.Text.RegularExpressions;

namespace MediaShelf.Collecting;

/// <summary>X の投稿 1 つ（即売会の「ツイートから入れる」）。</summary>
/// <param name="User">投稿した人（URL に書いていなければ null）。</param>
public sealed partial record TweetLink(string? User, string Id)
{
    public string Url => $"https://x.com/{User ?? "i"}/status/{Id}";

    /// <summary>文字の中の投稿の URL（何件でも。書いてある順で、同じ投稿は 1 つ）。</summary>
    public static IReadOnlyList<TweetLink> Find(string? text) =>
        [.. Pattern().Matches(text ?? "").Select(m => new TweetLink(m.Groups[1].Value is var user && user.Equals("i", StringComparison.OrdinalIgnoreCase) ? null : user, m.Groups[2].Value)).DistinctBy(t => t.Id)];

    /// <summary>投稿の URL か（同じ投稿なら、書き方が違っても同じ番号）。</summary>
    public static string? IdOf(string? url) => Find(url) is [var one, ..] ? one.Id : null;

    [GeneratedRegex(@"(?<![\w.-])(?:(?:www|mobile)\.)?(?:x|twitter|fxtwitter|vxtwitter|fixupx)\.com/(\w{1,20})(?:/web)?/status(?:es)?/(\d{5,20})", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Pattern();

    /// <summary>
    /// 投稿の文から、絵の種類の見当を付ける（画面で選び直せる）。お品書きの投稿は 1 枚目がお品書き、新刊の投稿は 1 枚目が表紙で、
    /// 残りは「サンプル」とあればサンプル。手がかりがなければお品書き。
    /// </summary>
    public static IReadOnlyList<ComikePictureKind> GuessKinds(string text, int count)
    {
        var (menu, isNew, sample) = (Menu().IsMatch(text), text.Contains("新刊", StringComparison.Ordinal) || text.Contains("表紙", StringComparison.Ordinal), Sample().IsMatch(text));
        var first = menu ? ComikePictureKind.Menu : isNew ? ComikePictureKind.New : sample ? ComikePictureKind.Sample : ComikePictureKind.Menu;
        var rest = sample || !menu && isNew ? ComikePictureKind.Sample : menu && isNew ? ComikePictureKind.New : first;
        var kinds = Enumerable.Range(0, count).Select(i => i == 0 ? first : rest).ToArray();
        if (menu && isNew && sample && count > 2)
            kinds[1] = ComikePictureKind.New;
        return kinds;
    }

    [GeneratedRegex("お?品書き?|おしながき|頒布物|頒布情報")]
    private static partial Regex Menu();

    [GeneratedRegex("サンプル|試し読み|本文見本|sample", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Sample();
}
