namespace MediaShelf.Collecting;

/// <summary>名前で探すときの行き先（メニューの1項目）。</summary>
/// <param name="Label">メニューに出す名前。</param>
/// <param name="Url">開く URL。</param>
/// <param name="Adult">成人向けのサイトか（R-18 の作者のときだけ出す）。</param>
public sealed record SearchLink(string Label, string Url, bool Adult = false);

/// <summary>
/// 作者の名前から、Google と主要なサイトの検索ページの URL を作る。
/// Google は主要なサイトにしぼった検索（site: を OR でつなぐ）と、しぼらない検索の2つ。R-18 の作者なら成人向けのサイトも含め、セーフサーチを外す。
/// </summary>
public static class CreatorSearch
{
    /// <summary>Google でしぼり込むサイト（どの作者でも）。</summary>
    static readonly string[] GeneralSites = ["x.com", "pixiv.net", "fantia.jp", "booth.pm", "youtube.com", "dlsite.com"];

    /// <summary>R-18 の作者のときに足すサイト。</summary>
    static readonly string[] AdultSites = ["dmm.co.jp", "hitomi.la", "nhentai.net", "rule34video.com"];

    public static IReadOnlyList<SearchLink> Links(string name, bool adult)
    {
        name = name.Trim();
        if (name.Length == 0) return [];
        var q = Uri.EscapeDataString(name);
        var sites = adult ? GeneralSites.Concat(AdultSites) : GeneralSites;
        var safe = adult ? "&safe=off" : "";
        var list = new List<SearchLink>
        {
            new("Google（主要なサイトにしぼる）", $"https://www.google.com/search?q={Uri.EscapeDataString(SiteQuery(name, sites))}{safe}"),
            new("Google（すべて）", $"https://www.google.com/search?q={Uri.EscapeDataString(Quote(name))}{safe}"),
            new("X", $"https://x.com/search?q={q}&f=user"),
            new("pixiv", $"https://www.pixiv.net/search_user.php?nick={q}&s_mode=s_usr"),
            new("Fantia", $"https://fantia.jp/fanclubs?keyword={q}"),
            new("BOOTH", $"https://booth.pm/ja/search/{q}"),
            new("YouTube", $"https://www.youtube.com/results?search_query={q}"),
            new("DLsite", adult ? $"https://www.dlsite.com/maniax/fsr/=/keyword/{q}/" : $"https://www.dlsite.com/home/fsr/=/keyword/{q}/"),
            new("FANZA", $"https://www.dmm.co.jp/search/=/searchstr={q}/", Adult: true),
            new("hitomi.la", $"https://hitomi.la/search.html?{q}", Adult: true),
            new("nhentai", $"{Nhentai.Origin}/search/?q={q}", Adult: true),
            new("Rule34Video", $"https://rule34video.com/search/{Uri.EscapeDataString(name.Replace(' ', '-').Replace('　', '-'))}/", Adult: true),
        };
        return adult ? list : list.Where(l => !l.Adult).ToList();
    }

    /// <summary>X で、その人の撮影会の告知を探すページ（本人の投稿と、名前の入った主催者の投稿。新しい順）。X は自動の読み取りを断っているので、開くだけで、読み取らない。</summary>
    /// <param name="account">本人の X のアカウント（分からなければ null）。</param>
    public static string ShootUrl(string name, string? account)
    {
        var who = Quote(ComikeCreators.NameOnly(name.Trim()));
        if (account?.TrimStart('@') is { Length: > 0 } id) who = $"(from:{id} OR {who})";
        return $"https://x.com/search?q={Uri.EscapeDataString($"{who} (撮影会 OR 個撮 OR 個人撮影 OR 団体撮影)")}&f=live";
    }

    /// <summary>「"名前" (site:a OR site:b …)」。</summary>
    public static string SiteQuery(string name, IEnumerable<string> sites) =>
        $"{Quote(name)} ({string.Join(" OR ", sites.Select(s => "site:" + s))})";

    static string Quote(string name) => "\"" + name.Replace("\"", "") + "\"";
}
