using System.Text.RegularExpressions;

namespace MediaShelf.Collecting;

/// <summary>作者のアカウント（サイトと、そのサイトでのユーザーの識別子）。</summary>
/// <param name="Source">提供元（<see cref="Sources"/> の値か、<see cref="CreatorAccounts.Pixiv"/>・<see cref="CreatorAccounts.Fanza"/>）。</param>
/// <param name="AccountId">サイトの中でユーザーを表す、正規化した識別子（照合に使う）。</param>
/// <param name="Url">開くときの URL。</param>
public sealed record AccountRef(string Source, string AccountId, string Url);

/// <summary>
/// 作者のページの URL から、どのサイトのどのユーザーかを見分ける。
/// 保存した作品の投稿者もこの識別子で記録し、作者に登録したアカウントと照らし合わせる。
/// </summary>
public static partial class CreatorAccounts
{
    /// <summary>pixiv（<see cref="Sources.Pixiv"/> と同じ。作者のページから「全部保存」できる）。</summary>
    public const string Pixiv = Sources.Pixiv;
    /// <summary>FANZA（保存はしない。リンク集として使う）。</summary>
    public const string Fanza = "fanza";

    public static string SiteName(string source) => source switch
    {
        Fanza => "FANZA",
        Sources.Web => "Web",
        _ => Sources.DisplayName(source),
    };

    /// <summary>hitomi.la の作家・サークルの日本語の作品の一覧（name は URL のままの名前。「some%20name」）。</summary>
    public static string HitomiJapaneseUrl(string kind, string name) => $"https://hitomi.la/{kind}/{name}-japanese.html";

    /// <summary>成人向けのサイトか（そのサイトのアカウントから作者を登録するとき、R-18 を初めから選んでおく）。</summary>
    public static bool IsAdultSite(string source) => source is Sources.Rule34Video or Sources.Hitomi or Sources.Nhentai or Sources.Pawchive or Fanza;

    /// <summary>DLsite のサークルのページ（どのフロアでも /maker_id/RG12345）。</summary>
    [GeneratedRegex(@"/circle/profile/=/maker_id/(RG\d+)(?:\.html)?/?$", RegexOptions.IgnoreCase)]
    private static partial Regex DlsiteCircle();

    /// <summary>DLsite のクリエイター（声優など）の検索（/fsr/=/keyword_creater/"名前"/…）。</summary>
    [GeneratedRegex(@"/fsr/=/keyword_creater/([^/]+)", RegexOptions.IgnoreCase)]
    private static partial Regex DlsiteCreater();

    /// <summary>
    /// アカウントのサイトのアイコンを保存する名前。サイドバーのサイト（X・Pawchive など）は、サイドバーと同じ名前にして同じ画像を使う。
    /// それ以外（FANZA・Web）はホスト名ごと。
    /// </summary>
    public static string IconKey(AccountRef account)
    {
        if (account.Source is Sources.Rule34Video or Sources.Hitomi or Sources.Nhentai or Sources.Pawchive or Sources.X or Sources.Pixiv or Sources.Dlsite or Sources.YouTube or Sources.Misskey or Sources.Booth) return account.Source;
        var host = Uri.TryCreate(account.Url, UriKind.Absolute, out var u) ? u.Host.ToLowerInvariant() : account.Source;
        if (host.StartsWith("www.")) host = host[4..];
        return "site-" + new string(host.Select(ch => char.IsAsciiLetterOrDigit(ch) || ch is '.' or '-' ? ch : '_').ToArray());
    }

    /// <summary>アカウントのサイトのアイコン（favicon）の URL。保存したものがないときに 1 回だけ取りに行く。</summary>
    public static string? IconUrl(AccountRef account) =>
        account.Source == Sources.X ? "https://abs.twimg.com/favicons/twitter.3.ico"
        : Uri.TryCreate(account.Url, UriKind.Absolute, out var u) && u.Scheme is "https" or "http" ? $"{u.Scheme}://{u.Host}/favicon.ico"
        : null;

    /// <summary>X のユーザー名として使われない、サイトの機能のパス。</summary>
    static readonly HashSet<string> XReserved = new(StringComparer.OrdinalIgnoreCase)
    {
        "home", "explore", "notifications", "messages", "settings", "search", "compose", "i", "intent", "hashtag",
        "login", "logout", "signup", "tos", "privacy", "jobs", "about", "share", "lists", "bookmarks", "communities",
        "premium", "account", "jf", "download", "rules", "help", "sw.js", "manifest.json",
    };

    /// <summary>X のユーザー名として使われないパスを、正規表現の「|」でつないだもの（ページのスクリプトにも渡す）。</summary>
    internal static string XReservedPaths => string.Join('|', XReserved.Order(StringComparer.Ordinal).Select(Regex.Escape));

    /// <summary>
    /// 入力された URL（https:// は省略可）をアカウントにする。対応サイトの作者ページならそのサイトとして、
    /// それ以外の http(s) の URL は「Web」として受け付ける。URL でなければ null。
    /// </summary>
    public static AccountRef? Parse(string? text)
    {
        text = (text ?? "").Trim();
        if (text.Length == 0 || text.Any(char.IsWhiteSpace)) return null;
        if (!text.Contains("://")) text = "https://" + text;
        if (!Uri.TryCreate(text, UriKind.Absolute, out var u) || u.Scheme is not ("https" or "http") || !u.Host.Contains('.')) return null;
        var host = u.Host.ToLowerInvariant();
        if (host.StartsWith("www.")) host = host[4..];
        var path = u.AbsolutePath;
        Match m;
        switch (host)
        {
            case "x.com" or "twitter.com" or "mobile.x.com" or "mobile.twitter.com":
                m = XUser().Match(path);
                if (m.Success && !XReserved.Contains(m.Groups[1].Value))
                    return new(Sources.X, m.Groups[1].Value.ToLowerInvariant(), $"https://x.com/{m.Groups[1].Value}");
                break;
            case "pixiv.net":
                m = PixivUser().Match(path);
                var pid = m.Success ? m.Groups[1].Value
                    : path.Equals("/member.php", StringComparison.OrdinalIgnoreCase) && QueryValue(u, "id") is { } q && Digits().IsMatch(q) ? q : null;
                if (pid != null) return new(Pixiv, pid, $"https://www.pixiv.net/users/{pid}");
                break;
            case "dmm.co.jp" or "video.dmm.co.jp":
                m = FanzaActressPath().Match(path);
                var aid = m.Success ? m.Groups[1].Value : QueryValue(u, "actress") is { } a && Digits().IsMatch(a) ? a : null;
                if (aid != null) return new(Fanza, "actress." + aid, u.GetLeftPart(UriPartial.Query));
                break;
            case "dlsite.com":
                m = DlsiteCircle().Match(path);
                if (m.Success)
                {
                    var rg = m.Groups[1].Value.ToUpperInvariant();
                    return new(Sources.Dlsite, rg, Dlsite.CircleUrl(rg));
                }
                m = DlsiteCreater().Match(path);
                if (m.Success && Uri.UnescapeDataString(m.Groups[1].Value.Replace('+', ' ')).Trim().Trim('"', '“', '”').Trim() is { Length: > 0 } cname)
                    return new(Sources.Dlsite, Dlsite.CreatorAccountId(cname), Dlsite.CreatorUrl(cname));
                break;
            case "pawchive.pw":
                m = PawchiveUser().Match(path);
                if (m.Success) return new(Sources.Pawchive, $"{m.Groups[1].Value}.{m.Groups[2].Value}",
                    $"https://pawchive.pw/{m.Groups[1].Value}/user/{m.Groups[2].Value}");
                break;
            case "rule34video.com":
                m = Rule34User().Match(path);
                if (m.Success)
                {
                    var (kind, name) = (m.Groups[1].Value.ToLowerInvariant(), m.Groups[2].Value.ToLowerInvariant());
                    return new(Sources.Rule34Video, $"{kind}/{name}", $"https://rule34video.com/{kind}/{name}/");
                }
                break;
            case "nhentai.net":
                m = NhentaiUser().Match(path);
                if (m.Success)
                {
                    var (kind, name) = (m.Groups[1].Value.ToLowerInvariant(), m.Groups[2].Value.ToLowerInvariant());
                    return new(Sources.Nhentai, $"{kind}/{name}", $"{Nhentai.Origin}/{kind}/{name}/");
                }
                break;
            case "e-hentai.org":
                if (EHentai.AccountOf(path) is { } onHitomi) return onHitomi;
                break;
            case "hitomi.la":
                m = HitomiUser().Match(path);
                if (m.Success)
                {
                    var (kind, name) = (m.Groups[1].Value.ToLowerInvariant(), m.Groups[2].Value.ToLowerInvariant());
                    // 見分けるのは名前だけ（言語が違っても同じ作者）。URL はいつも日本語の一覧にする
                    // （2026-11-22 ユーザー希望「日本語の URL にして（hitomi.la 限定）」。前は登録したときの言語のまま）
                    return new(Sources.Hitomi, $"{kind}/{name}", HitomiJapaneseUrl(kind, name));
                }
                break;
        }
        if (Shops.BoothShop(u) is { } shop)
            return new(Sources.Booth, shop, Booth.ShopUrl(shop));
        if (Misskey.UserFromUrl(u) is { } onMisskey)
            return new(Sources.Misskey, onMisskey.AccountId, onMisskey.Url);
        // 対応していないページは、ホスト＋パス＋クエリで見分ける（# と末尾の / は無視）
        var id = host + path.TrimEnd('/') + u.Query;
        return new(Sources.Web, id.ToLowerInvariant(), u.GetLeftPart(UriPartial.Query));
    }

    /// <summary>
    /// 作品の投稿者として記録してある識別子から、作者のページのアカウントを作る（まだ登録していない作者を登録するとき。2026-12-16）。
    /// <see cref="Parse"/> で同じ識別子に戻る URL が作れないものは null。
    /// </summary>
    public static AccountRef? FromId(string source, string accountId)
    {
        var dot = accountId.IndexOf('.');
        var slash = accountId.IndexOf('/');
        var url = source switch
        {
            Sources.X => "https://x.com/" + accountId,
            Sources.Pixiv => "https://www.pixiv.net/users/" + accountId,
            Sources.Pawchive when dot > 0 => $"https://pawchive.pw/{accountId[..dot]}/user/{accountId[(dot + 1)..]}",
            Sources.Rule34Video => $"https://rule34video.com/{accountId}/",
            Sources.Hitomi when slash > 0 => HitomiJapaneseUrl(accountId[..slash], accountId[(slash + 1)..]),
            Sources.Nhentai => $"{Nhentai.Origin}/{accountId}/",
            Sources.Misskey => Misskey.UserUrl(accountId),
            Sources.Booth => Booth.ShopUrl(accountId),
            Sources.Dlsite => accountId.StartsWith("creater/", StringComparison.Ordinal) ? Dlsite.CreatorUrl(accountId["creater/".Length..]) : Dlsite.CircleUrl(accountId),
            _ => null,
        };
        return url is not null && Parse(url) is { } account && account.Source == source && account.AccountId == accountId ? account : null;
    }

    /// <summary>識別子のうち、人が読む名前の部分（「models/some-name」→「some name」。番号だけのアカウントなら空）。</summary>
    public static string NameInId(string source, string accountId)
    {
        var last = source is Sources.Rule34Video or Sources.Hitomi or Sources.Nhentai || accountId.StartsWith("creater/", StringComparison.Ordinal)
            ? accountId[(accountId.IndexOf('/') + 1)..] : source is Sources.X or Sources.Booth ? accountId : source == Sources.Misskey ? accountId.Split('@')[0] : "";
        last = Uri.UnescapeDataString(last).Replace('-', ' ').Trim();
        return last.All(char.IsAsciiDigit) ? "" : last;
    }

    /// <summary>
    /// 作品の ID・URL だけで投稿者が分かる場合、そのアカウントの識別子を返す。
    /// Pawchive は作品 ID に作者が入っている（patreon.123.456 → patreon.123）。X は投稿の URL にユーザー名が入っている。
    /// </summary>
    public static string? AccountOfItem(string source, string id, string? url)
    {
        switch (source)
        {
            case Sources.Pawchive:
                var parts = id.Split('.');
                return parts.Length == 3 && parts.All(p => p.Length > 0) ? $"{parts[0]}.{parts[1]}" : null;
            case Sources.X:
                if (!Uri.TryCreate(url, UriKind.Absolute, out var u)) return null;
                var m = XStatus().Match(u.AbsolutePath);
                return m.Success && !XReserved.Contains(m.Groups[1].Value) ? m.Groups[1].Value.ToLowerInvariant() : null;
            default:
                return null;
        }
    }

    /// <summary>ページのタイトルから、作者の名前らしい部分を取り出す（登録の入力欄の初期値。違っていれば利用者が直す）。</summary>
    public static string GuessName(string? title, AccountRef account)
    {
        var t = (title ?? "").Trim();
        // 「名前 (@user) / X」「名前 - pixiv」「名前 | サイト」などの、サイト名の側を外す
        foreach (var sep in new[] { " (@", "（@", " / ", " - ", " | ", " – ", "｜" })
        {
            var i = t.IndexOf(sep, StringComparison.Ordinal);
            if (i > 0) t = t[..i];
        }
        t = t.Trim();
        if (t.Length > 0 && t.Length <= 60) return t;
        // タイトルが使えなければ、識別子の最後の部分（ユーザー名など）
        var last = account.AccountId.Split('/', '.')[^1];
        return Uri.UnescapeDataString(last);
    }

    static string? QueryValue(Uri u, string key)
    {
        foreach (var pair in u.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var kv = pair.Split('=', 2);
            if (kv.Length == 2 && kv[0].Equals(key, StringComparison.OrdinalIgnoreCase)) return Uri.UnescapeDataString(kv[1]);
        }
        return null;
    }

    // /user、/user/media、/user/status/123 など（先頭の部分がユーザー名）
    [GeneratedRegex(@"^/@?([A-Za-z0-9_]{1,15})(?:/|$)")] // 「twitter.com/@名前」と書いてある一覧もある
    private static partial Regex XUser();

    [GeneratedRegex(@"^/([A-Za-z0-9_]{1,15})/status(?:es)?/\d+")]
    private static partial Regex XStatus();

    // /users/123、/en/users/123、/users/123/artworks
    [GeneratedRegex(@"^/(?:[a-z]{2}/)?users/(\d+)(?:/|$)")]
    private static partial Regex PixivUser();

    // /digital/videoa/-/list/=/article=actress/id=123/
    [GeneratedRegex(@"/article=actress/id=(\d+)(?:/|$)")]
    private static partial Regex FanzaActressPath();

    [GeneratedRegex(@"^/([a-z]+)/user/([A-Za-z0-9_-]+)(?:/|$)")]
    private static partial Regex PawchiveUser();

    [GeneratedRegex(@"^/(models|members|artists)/([^/?#]+)/?$", RegexOptions.IgnoreCase)]
    private static partial Regex Rule34User();

    // /artist/名前/、/group/名前/（後ろに並び順が付くこともある）
    [GeneratedRegex(@"^/(artist|group)/([^/?#]+)(?:/popular[a-z-]*)?/?$", RegexOptions.IgnoreCase)]
    private static partial Regex NhentaiUser();

    // /artist/名前-all.html、/group/名前-japanese.html（最後の「-言語」を外したものが名前）
    [GeneratedRegex(@"^/(artist|group)/(.+)-([a-z]+)\.html$", RegexOptions.IgnoreCase)]
    private static partial Regex HitomiUser();

    [GeneratedRegex(@"^\d+$")]
    private static partial Regex Digits();
}
