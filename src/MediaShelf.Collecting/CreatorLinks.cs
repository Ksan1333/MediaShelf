using System.Text.RegularExpressions;

namespace MediaShelf.Collecting;

/// <summary>
/// 作者のプロフィール（X の自己紹介・ウェブサイト欄）や、リンク集（lit.link・linktr.ee など）に載っているリンクから、
/// 作者のほかのサイトのアカウントを見つける。X のプロフィールのリンクは全部（自己紹介の「@ほかの人」は、本人の別のアカウントと書いてあるものだけ）、
/// リンク集のリンクは作者のページと分かるもの（pixiv・FANBOX・Fantia・Patreon など）だけを使う。
/// </summary>
public static partial class CreatorLinks
{
    /// <summary>
    /// ページで動かすスクリプト。リンクの URL（文字列の配列）を返す。
    /// X では、プロフィールの欄（アイコン・名前・自己紹介・ウェブサイトの欄。投稿やタブより上）にあるリンクを取る。
    /// 自己紹介の中の別の X のアカウント（@ユーザー名）も、書いてある行を # のあとに付けて https://x.com/ユーザー名#行 として返す（その人自身のページは除く）。
    /// ほかのサイト（リンク集）では、ほかのサイトへのリンクを全部取る。
    /// </summary>
    public const string FindScript = """
        (() => {
          const host = location.hostname.replace(/^www./, '');
          const isX = host === 'x.com' || host === 'twitter.com';
          let root = document.body;
          if (isX) {
            const main = document.querySelector('main');
            if (!main) return [];
            // プロフィールの欄：アイコンから上にたどり、投稿・タブ・ナビを含む手前まで
            const img = [...main.querySelectorAll('img[src*="/profile_images/"]')]
              .sort((a, b) => b.getBoundingClientRect().width - a.getBoundingClientRect().width)[0];
            root = null;
            if (img) {
              let h = img;
              while (h.parentElement && h.parentElement !== main && !h.parentElement.querySelector('article, [role="tablist"], nav')) h = h.parentElement;
              root = h;
            }
            // 見つからなければ、ログイン中の画面の自己紹介・ウェブサイト欄
            if (!root || !root.querySelector('a[href]')) {
              const parts = main.querySelectorAll('[data-testid="UserDescription"], [data-testid="UserProfileHeader_Items"], [data-testid="UserUrl"]');
              if (parts.length) { root = document.createElement('div'); for (const e of parts) root.appendChild(e.cloneNode(true)); }
            }
            if (!root) return [];
          }
          const owner = isX ? (location.pathname.split('/')[1] || '').toLowerCase() : '';
          // 「@ユーザー名」のある行（自己紹介の文の中だけ。ウェブサイトの欄のリンクは空）
          const lineOf = (a, name) => {
            const text = a.closest('[data-testid="UserDescription"]')?.innerText ?? (a.textContent.trim().startsWith('@') ? a.parentElement?.innerText ?? '' : '');
            return text.split('\n').find((l) => l.toLowerCase().includes('@' + name.toLowerCase())) ?? '';
          };
          const out = [];
          for (const a of root.querySelectorAll('a[href]')) {
            if (isX && a.closest('article')) continue;
            let u; try { u = new URL(a.getAttribute('href'), location.href); } catch { continue; }
            if (u.protocol !== 'https:' && u.protocol !== 'http:') continue;
            const h = u.hostname.replace(/^www./, '');
            if (isX && (h === 'x.com' || h === 'twitter.com')) {
              // 別の X のアカウント（/ユーザー名 だけのリンク）
              const seg = u.pathname.split('/').filter(Boolean);
              if (seg.length !== 1 || !/^[A-Za-z0-9_]{1,15}$/.test(seg[0]) || seg[0].toLowerCase() === owner) continue;
              const x = 'https://x.com/' + seg[0], line = lineOf(a, seg[0]).slice(0, 200);
              if (!out.some((o) => o.split('#')[0] === x)) out.push(line ? x + '#' + encodeURIComponent(line) : x);
              continue;
            }
            if (h === host || h.endsWith('.' + host)) continue;
            if (isX && (h.endsWith('.x.com') || h.endsWith('.twitter.com'))) continue;
            if (!out.includes(u.href)) out.push(u.href);
          }
          return out;
        })()
        """;

    /// <summary>リンク集のサイト（開いて、載っているリンクも見る）。</summary>
    public static bool IsLinkHub(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var u)) return false;
        var host = Host(u);
        return host is "lit.link" or "linktr.ee" or "potofu.me" or "profcard.info" or "bio.link" or "solo.to" or "campsite.bio"
            or "linkin.bio" or "allmylinks.com" or "beacons.ai" or "taplink.cc" or "linkbio.co" or "fanlink.to"
            || host.EndsWith(".carrd.co", StringComparison.Ordinal);
    }

    /// <summary>
    /// 短縮 URL か（X が自己紹介のリンクを置き換えた t.co や、x.gd・bit.ly など）。元の URL に戻してから使う。
    /// t.co の先がさらに短縮 URL のこともあるので、呼ぶ側は何度かたどる。
    /// </summary>
    public static bool IsShortened(string url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var u) && Shorteners.Contains(Host(u));

    static readonly HashSet<string> Shorteners = new(StringComparer.Ordinal)
    {
        "t.co", "x.gd", "v.gd", "is.gd", "bit.ly", "bitly.com", "tinyurl.com", "ow.ly", "buff.ly", "t.ly", "cutt.ly", "rebrand.ly",
        "shorturl.at", "goo.gl", "amzn.to", "amzn.asia", "lnkd.in", "s.id", "bit.do", "tiny.cc", "rb.gy", "ux.nu", "urx.blue",
        "urx.red", "onl.bz", "onl.sc", "00m.in", "dlvr.it", "ift.tt", "trib.al", "pse.is", "reurl.cc",
    };

    /// <summary>
    /// X のプロフィールに載っていたリンクをアカウントにする（作者のページと分からないリンクも「Web」として使う）。
    /// 別の X のアカウントは、本人のものと読めるときだけ使う（<see cref="IsOwnAccount"/>）。短縮 URL のまま（元に戻せなかった）や、X の機能のページは null。
    /// </summary>
    public static AccountRef? ToProfileAccount(string? url)
    {
        if (url is null || IsShortened(url)) return null;
        if (IsXHost(url) && url.IndexOf('#') is > 0 and var at)
        {
            if (!IsOwnAccount(Uri.UnescapeDataString(url[(at + 1)..]))) return null;
            url = url[..at];
        }
        if (ToAccount(url) is { } known) return known;
        if (CreatorAccounts.Parse(url) is not { } a) return null;
        // X の機能のページ（/i/… など）は「Web」として出てくるので使わない
        return a.Source == Sources.Web && IsXHost(url) ? null : a;
    }

    /// <summary>
    /// 自己紹介の「@ユーザー名」のある行が、本人の別のアカウントのことか（「サブ垢 @…」「R18→@…」）。アイコンを描いた人・サークルの相方・所属などは、ほかの人。
    /// 前は全部足していて、別の人どうしが結び付いた（2026-12-30 ユーザー指摘「絶望!まくらちゃんとももももがなぜか紐づいてる」）。
    /// </summary>
    public static bool IsOwnAccount(string line) => OwnWords().IsMatch(line) && !OtherWords().IsMatch(line);

    [GeneratedRegex(@"垢|アカ(?!ペラ|デミ)|サブ|本家|日常|雑多|雑談|作業用|告知用|避難|予備|移行|R-?1[58]|18禁|成人|えっち|\b(?:sub|alt|main|second|2nd|nsfw|sfw|backup|another|personal|private|priv|acc(?:ount)?)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex OwnWords();

    [GeneratedRegex(@"さん|様|氏|ちゃん|くん|先生|アイコン|ヘッダー|イラスト(?:は|:|：|by)|絵師|相方|相棒|夫|妻|嫁|旦那|彼|友|所属|中の人|運営|主催|編集|担当|スタッフ|メンバー|with|\b(?:icon|header|banner|pfp|art|by|from|wife|husband|partner|staff|member|team|agency|manager)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex OtherWords();

    static bool IsXHost(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var u)) return false;
        var host = Host(u);
        return host is "x.com" or "twitter.com" or "mobile.x.com" or "mobile.twitter.com"
            || host.EndsWith(".x.com", StringComparison.Ordinal) || host.EndsWith(".twitter.com", StringComparison.Ordinal);
    }

    /// <summary>
    /// リンクが作者のページなら、そのアカウントにする。作者のページと分からないリンク（お知らせ・通販の商品・ほしい物リストなど）は null。
    /// X のアカウントは、リンク集では知り合いへのリンクのことも多いので使わない（X のプロフィールのものは <see cref="ToProfileAccount"/> で使う）。
    /// </summary>
    public static AccountRef? ToAccount(string? url)
    {
        if (!Uri.TryCreate(url?.Trim(), UriKind.Absolute, out var u) || u.Scheme is not ("https" or "http")) return null;
        var host = Host(u);
        var seg = u.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
        string? first = seg.Length > 0 ? Uri.UnescapeDataString(seg[0]) : null;
        string? canonical = null;
        switch (host)
        {
            case "pixiv.net" or "dmm.co.jp" or "video.dmm.co.jp" or "pawchive.pw" or "rule34video.com" or "hitomi.la" or "nhentai.net":
                return CreatorAccounts.Parse(u.AbsoluteUri) is { Source: not Sources.Web } a ? a : null;
            case "fanbox.cc":
                if (first is { Length: > 1 } && first[0] == '@' && Name().IsMatch(first[1..])) canonical = $"https://{first[1..].ToLowerInvariant()}.fanbox.cc/";
                break;
            case "patreon.com":
                if (first is "c" or "cw" && seg.Length > 1) first = seg[1];
                else if (first == "user" && Query(u, "u") is { } pu && Digits().IsMatch(pu)) { canonical = $"https://www.patreon.com/user?u={pu}"; break; }
                if (first != null && Name().IsMatch(first) && !PatreonReserved.Contains(first)) canonical = $"https://www.patreon.com/{first}";
                break;
            case "fantia.jp":
                if (first == "fanclubs" && seg.Length > 1 && Digits().IsMatch(seg[1])) canonical = $"https://fantia.jp/fanclubs/{seg[1]}";
                break;
            case "skeb.jp":
                if (first is { Length: > 1 } && first[0] == '@') canonical = $"https://skeb.jp/{first}";
                break;
            case "ci-en.dlsite.com":
                if (first == "creator" && seg.Length > 1 && Digits().IsMatch(seg[1])) canonical = $"https://ci-en.dlsite.com/creator/{seg[1]}";
                break;
            case "dlsite.com":
                var maker = MakerId().Match(u.AbsolutePath);
                if (maker.Success) canonical = $"https://www.dlsite.com/maniax/circle/profile/=/maker_id/{maker.Groups[1].Value}.html";
                break;
            case "bsky.app":
                if (first == "profile" && seg.Length > 1) canonical = $"https://bsky.app/profile/{seg[1]}";
                break;
            case "youtube.com":
                if (first is { Length: > 1 } && first[0] == '@') canonical = $"https://www.youtube.com/{first}";
                else if (first is "channel" or "c" && seg.Length > 1) canonical = $"https://www.youtube.com/{first}/{seg[1]}";
                break;
            case "tiktok.com":
                if (first is { Length: > 1 } && first[0] == '@') canonical = $"https://{host}/{first}";
                break;
            case "instagram.com" or "deviantart.com" or "artstation.com" or "ko-fi.com" or "note.com" or "twitch.tv" or "subscribestar.adult" or "subscribestar.com":
                if (first != null && Name().IsMatch(first) && !SiteReserved.Contains(first)) canonical = $"https://{(host == "instagram.com" ? "www." : "")}{host}/{first}";
                break;
            case "xfolio.jp":
                if (first == "portfolio" && seg.Length > 1) canonical = $"https://xfolio.jp/portfolio/{seg[1]}";
                break;
            case "nijie.info":
                if (Query(u, "id") is { } nid && Digits().IsMatch(nid) && first is "members.php" or "members_illust.php") canonical = $"https://nijie.info/members.php?id={nid}";
                break;
            default:
                canonical = Misskey.UserFromUrl(u)?.Url;
                // 作者ごとのサブドメインのサイト（abc.fanbox.cc・abc.booth.pm など）
                foreach (var site in new[] { ".fanbox.cc", ".booth.pm", ".tumblr.com", ".gumroad.com" })
                    if (host.EndsWith(site, StringComparison.Ordinal) && host.Count(ch => ch == '.') == site.Count(ch => ch == '.'))
                        canonical = $"https://{host}/";
                break;
        }
        return canonical is null ? null : CreatorAccounts.Parse(canonical);
    }

    static string Host(Uri u)
    {
        var h = u.Host.ToLowerInvariant();
        return h.StartsWith("www.", StringComparison.Ordinal) ? h[4..] : h.StartsWith("m.", StringComparison.Ordinal) ? h[2..] : h;
    }

    static string? Query(Uri u, string key)
    {
        foreach (var pair in u.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var kv = pair.Split('=', 2);
            if (kv.Length == 2 && kv[0].Equals(key, StringComparison.OrdinalIgnoreCase)) return Uri.UnescapeDataString(kv[1]);
        }
        return null;
    }

    static readonly HashSet<string> PatreonReserved = new(StringComparer.OrdinalIgnoreCase)
    {
        "posts", "join", "login", "signup", "home", "explore", "search", "messages", "notifications", "settings", "membership",
        "about", "pricing", "product", "apps", "policy", "legal", "help", "checkout", "collection", "file", "m",
    };

    static readonly HashSet<string> SiteReserved = new(StringComparer.OrdinalIgnoreCase)
    {
        "p", "reel", "reels", "stories", "explore", "accounts", "tv", "about", "search", "artwork", "artworks", "login", "signup",
        "shop", "posts", "post", "art", "tag", "tags", "s", "videos", "directory", "settings",
    };

    [GeneratedRegex(@"^[A-Za-z0-9_.-]{1,64}$")]
    private static partial Regex Name();

    [GeneratedRegex(@"^\d+$")]
    private static partial Regex Digits();

    [GeneratedRegex(@"/maker_id/(RG\d+)", RegexOptions.IgnoreCase)]
    private static partial Regex MakerId();
}
