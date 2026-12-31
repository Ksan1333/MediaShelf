using System.Globalization;
using System.Text.RegularExpressions;

namespace MediaShelf.Collecting;

/// <summary>X の投稿か pixiv の作品 1 つ（即売会の「X・pixiv から入れる」）。</summary>
/// <param name="Site"><see cref="Sources.X"/> か <see cref="Sources.Pixiv"/>。</param>
/// <param name="User">投稿した人（URL に書いていなければ null。pixiv の URL には書いていない）。</param>
public sealed partial record PostLink(string Site, string? User, string Id)
{
    public bool IsPixiv => Site == Sources.Pixiv;

    public string Url => IsPixiv ? Pixiv.ArtworkUrl(Id) : $"https://x.com/{User ?? "i"}/status/{Id}";

    /// <summary>同じ投稿かを見分ける番号（X と pixiv で同じ番号があっても、別のものとして扱う）。</summary>
    public string Key => IsPixiv ? "pixiv:" + Id : Id;

    /// <summary>文字の中の投稿と作品の URL（何件でも。書いてある順で、同じものは 1 つ）。</summary>
    public static IReadOnlyList<PostLink> Find(string? text) =>
        [.. Pattern().Matches(text ?? "").Select(m => m.Groups["work"] is { Success: true } work ? new PostLink(Sources.Pixiv, null, work.Value)
            : new PostLink(Sources.X, m.Groups["user"].Value is var user && user.Equals("i", StringComparison.OrdinalIgnoreCase) ? null : user, m.Groups["post"].Value)).DistinctBy(t => t.Key)];

    /// <summary>X の投稿の日時（番号に入っている。pixiv の作品は null）。</summary>
    public DateTimeOffset? PostedAt => !IsPixiv && long.TryParse(Id, NumberStyles.None, CultureInfo.InvariantCulture, out var id) ? DateTimeOffset.FromUnixTimeMilliseconds((id >> 22) + 1_288_834_974_657) : null;

    /// <summary>投稿か作品の URL なら、その番号（同じものなら、書き方が違っても同じ）。</summary>
    public static string? KeyOf(string? url) => Find(url) is [var one, ..] ? one.Key : null;

    [GeneratedRegex(@"(?<![\w.-])(?:(?:(?:www|mobile)\.)?(?:x|twitter|fxtwitter|vxtwitter|fixupx)\.com/(?<user>\w{1,20})(?:/web)?/status(?:es)?/(?<post>\d{5,20})"
        + @"|(?:(?:www|touch)\.)?ph?ixiv\.net/(?:[a-z]{2}/)?(?:artworks/|i/|member_illust\.php\?(?:[^\s#""'<>]*?&)?illust_id=)(?<work>\d{1,12})(?!\d))", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Pattern();

    /// <summary>
    /// 投稿の文から、絵の種類の見当を付ける（画面で選び直せる）。お品書きの投稿は 1 枚目がお品書き、新刊の投稿は 1 枚目が表紙で、
    /// 残りは「サンプル」とあればサンプル。手がかりがなければ <paramref name="otherwise"/>。
    /// </summary>
    public static IReadOnlyList<ComikePictureKind> GuessKinds(string text, int count, ComikePictureKind otherwise = ComikePictureKind.Menu)
    {
        var (menu, isNew, sample) = (Menu().IsMatch(text), text.Contains("新刊", StringComparison.Ordinal) || text.Contains("表紙", StringComparison.Ordinal), Sample().IsMatch(text));
        var first = menu ? ComikePictureKind.Menu : isNew ? ComikePictureKind.New : sample ? ComikePictureKind.Sample : otherwise;
        var rest = sample || !menu && isNew ? ComikePictureKind.Sample : menu && isNew ? ComikePictureKind.New : first;
        var kinds = Enumerable.Range(0, count).Select(i => i == 0 ? first : rest).ToArray();
        if (menu && isNew && sample && count > 2)
            kinds[1] = ComikePictureKind.New;
        return kinds;
    }

    /// <summary>
    /// その回のお品書き・新刊・サンプルの投稿か（まとめて入れるときに、ふだんの絵や、前の回のものを入れないように）。
    /// 文に手がかりがあり、開催の 60 日前から 2 週間後までに投稿されたもの。開催の日が分からなければ、文だけで見る。
    /// </summary>
    public bool IsFor(ComikeEvent comike, string text) =>
        (Menu().IsMatch(text) || Sample().IsMatch(text) || text.Contains("新刊", StringComparison.Ordinal) || text.Contains("表紙", StringComparison.Ordinal))
        && (comike.Days.Count == 0 || PostedAt is not { } at || DateOnly.FromDateTime(at.LocalDateTime) is var day && day >= comike.Days[0].AddDays(-60) && day <= comike.Days[^1].AddDays(14));

    [GeneratedRegex("お?品書き?|おしながき|頒布物|頒布情報")]
    private static partial Regex Menu();

    [GeneratedRegex("サンプル|試し読み|本文見本|sample", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Sample();
}
