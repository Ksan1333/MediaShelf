using System.Text;

namespace MediaShelf.Collecting;

/// <summary>検索するページ（サイトと、検索結果の 1 ページ目の URL と、探した名前）。</summary>
public sealed record SiteSearchPage(string Source, string Url, string Term);

/// <summary>
/// 作者を足したときに、hitomi.la と Rule34Video を作者の名前で検索し、検索結果の 1 ページ目に出た作者のページから、
/// 名前が同じものをアカウントとして足す（2026-11-22 ユーザー希望「アーティスト追加したときに hitomi.la や rule34video も自動で調べてほしい。
/// その際、日本語の URL にして（hitomi.la 限定）。あとページ数 1 にしといて」。ページ数は検索結果の 1 ページ目だけを見るという意味）。
/// 成人向けのサイトなので、R-18 の作者のときだけ探す（「名前で探す」と同じ）。そのサイトのアカウントがもうある作者では探さない。
/// </summary>
public static class CreatorSiteSearch
{
    /// <summary>1 つのサイトで探す名前の数の上限（作者の名前・ほかのサイトのユーザー名）。</summary>
    public const int MaxTerms = 3;

    public static readonly string[] Sites = [Sources.Hitomi, Sources.Rule34Video];

    /// <summary>探すページ（サイトごとに、名前の数だけ）。探さなくてよい作者なら空。</summary>
    public static IReadOnlyList<SiteSearchPage> PagesFor(CreatorSummary creator)
    {
        if (!creator.Adult) return [];
        var pages = new List<SiteSearchPage>();
        foreach (var site in Sites)
        {
            if (creator.Accounts.Any(a => a.Source == site)) continue;
            foreach (var term in TermsFor(creator, site))
                pages.Add(new(site, SearchUrl(site, term), term));
        }
        return pages;
    }

    /// <summary>探す名前: 作者の名前と、ほかのサイトのユーザー名（X・hitomi.la・Rule34Video。比べて同じになる名前は 1 つにする）。</summary>
    public static IReadOnlyList<string> TermsFor(CreatorSummary creator, string site)
    {
        var terms = new List<string>();
        void Add(string? text)
        {
            var t = text?.Trim();
            if (string.IsNullOrEmpty(t) || Key(t).Length < 2 || terms.Exists(x => Key(x) == Key(t))) return;
            terms.Add(t);
        }
        Add(creator.Name);
        foreach (var a in creator.Accounts)
        {
            if (a.Source == site) continue;
            if (a.Source == Sources.X) Add(a.AccountId.TrimStart('@'));
            else if (a.Source is Sources.Hitomi or Sources.Rule34Video) Add(NameOf(a));
        }
        return terms.Take(MaxTerms).ToList();
    }

    public static string SearchUrl(string site, string term) => site switch
    {
        Sources.Hitomi => "https://hitomi.la/search.html?" + Uri.EscapeDataString(term),
        // Rule34Video の検索は /search/言葉-言葉/（「名前で探す」と同じ）
        Sources.Rule34Video => $"https://rule34video.com/search/{Uri.EscapeDataString(term.Replace(' ', '-').Replace('　', '-'))}/",
        _ => throw new ArgumentException($"検索に対応していないサイトです: {site}", nameof(site)),
    };

    /// <summary>
    /// 検索結果のページにあったリンクから、名前が探した名前と同じ作者のページを選ぶ（大文字小文字・空白・記号の違いは無視）。
    /// hitomi.la は作家（artist）とサークル（group）、Rule34Video は models・artists・members。
    /// </summary>
    public static IReadOnlyList<AccountRef> Match(string site, IEnumerable<string> links, string term)
    {
        var key = Key(term);
        if (key.Length < 2) return [];
        var found = new List<AccountRef>();
        foreach (var link in links)
        {
            if (CreatorAccounts.Parse(link) is not { } account || account.Source != site) continue;
            if (Key(NameOf(account)) != key || found.Exists(f => f.AccountId == account.AccountId)) continue;
            found.Add(account);
        }
        // 作家とサークルが両方あれば作家だけ（hitomi.la）
        if (found.Exists(a => a.AccountId.StartsWith("artist/", StringComparison.Ordinal)))
            found.RemoveAll(a => a.AccountId.StartsWith("group/", StringComparison.Ordinal));
        return found;
    }

    /// <summary>アカウントの名前の部分（「artist/akki%20gedoumaru」→「akki gedoumaru」）。</summary>
    public static string NameOf(AccountRef account)
    {
        var slash = account.AccountId.IndexOf('/');
        var name = slash >= 0 ? account.AccountId[(slash + 1)..] : account.AccountId;
        return Uri.UnescapeDataString(name);
    }

    /// <summary>比べるための形（小文字にし、空白・記号を除く。日本語の文字は残す）。</summary>
    public static string Key(string text)
    {
        var builder = new StringBuilder(text.Length);
        foreach (var ch in text.Normalize(NormalizationForm.FormKC).ToLowerInvariant())
            if (char.IsLetterOrDigit(ch)) builder.Append(ch);
        return builder.ToString();
    }
}
