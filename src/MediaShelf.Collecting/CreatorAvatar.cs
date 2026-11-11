using System.Text.RegularExpressions;

namespace MediaShelf.Collecting;

/// <summary>
/// 作者のページから、作者のアイコン（プロフィール画像）らしい画像を探す。
/// サイトごとの決まった場所（X のプロフィール画像、pixiv のユーザーアイコンなど）を先に見て、
/// なければ「avatar・icon・profile」などの名前が付いた正方形に近い画像、最後にページの代表画像（og:image）を使う。
/// </summary>
public static partial class CreatorAvatar
{
    /// <summary>
    /// ページで動かすスクリプト。見つかった画像の URL（文字列）か null を返す。
    /// 画像がまだ読み込まれていない（後から描かれる）ことがあるので、呼ぶ側は何度か試す。
    /// </summary>
    public const string FindScript = """
        (() => {
          const abs = (u) => { try { return u ? new URL(u, location.href).href : null; } catch { return null; } };
          const host = location.hostname.replace(/^www\./, '');
          const first = (sel) => { const e = document.querySelector(sel); return e ? abs(e.currentSrc || e.src || e.content || e.href) : null; };
          // ログイン中は自分のアイコンも小さく出るので、一番大きく描かれているものを選ぶ
          const largest = (sel) => {
            let best = null, size = 0;
            for (const e of document.querySelectorAll(sel)) {
              const r = e.getBoundingClientRect(), s = r.width * r.height;
              if (r.width >= 24 && s > size) { best = e; size = s; }
            }
            return best ? abs(best.currentSrc || best.src) : null;
          };
          // X：プロフィールの欄（main の中で、投稿より外）のアイコンだけを見る。ページの横のメニューには
          // ログイン中の自分のアイコンがあり、成人向けの注意が出るプロフィールでは作者のアイコンが描かれないため、
          // ページ全体から探すと自分のアイコンを拾ってしまう。見つからなければ null（ほかのアカウントのアイコンを使う）
          if (host === 'x.com' || host === 'twitter.com') {
            const main = document.querySelector('main');
            if (!main) return null;
            // 「プロフィールを表示」の注意の画面なら押して、次に探すときにアイコンを読む
            for (const b of main.querySelectorAll('button, [role="button"]'))
              if (/view profile|プロフィールを表示/i.test(b.textContent || '')) { b.click(); return null; }
            let best = null, size = 0;
            for (const e of main.querySelectorAll('img[src*="/profile_images/"], [style*="/profile_images/"]')) {
              if (e.closest('article')) continue;
              const r = e.getBoundingClientRect(), s = r.width * r.height;
              const m = e.tagName === 'IMG' ? null : /url\(["']?([^"')]+)/.exec(e.style.backgroundImage || '');
              const src = e.tagName === 'IMG' ? (e.currentSrc || e.src) : (m && m[1]);
              if (src && r.width >= 48 && s > size) { best = src; size = s; }
            }
            return best ? abs(best) : null;
          }
          // サイトごとの決まった場所
          const known = {
            'pixiv.net': 'img[src*="/user-profile/"]',
            'pawchive.pw': 'img[src*="/icons/"], .user-header__avatar img, .user-header__profile img',
            'rule34video.com': '.model-img img, .avatar img, img[src*="/models/"], img[src*="/avatars/"]',
            'dmm.co.jp': 'img[src*="/actress/"], img[src*="/actjpgs/"]',
            'video.dmm.co.jp': 'img[src*="/actress/"], img[src*="/actjpgs/"]',
            'fantia.jp': '.fanclub-header img.rounded-circle, img[src*="/fanclub/"][src*="icon"]',
          };
          if (known[host]) { const u = largest(known[host]); if (u) return u; }
          // 名前に avatar・icon・profile などが付いた、正方形に近い画像（大きいものを優先）
          const words = /(avatar|profile|user-?icon|usericon|icon|portrait|thumb_user|creator)/i;
          let best = null, bestSize = 0;
          for (const img of document.images) {
            const w = img.naturalWidth || img.width, h = img.naturalHeight || img.height;
            if (w < 48 || h < 48 || Math.abs(w - h) > Math.max(w, h) * 0.2) continue;
            const text = [img.className, img.alt, img.src, img.parentElement && img.parentElement.className].join(' ');
            if (!words.test(text) || /logo|favicon|emoji|banner|header-bg/i.test(text)) continue;
            const r = img.getBoundingClientRect();
            if (r.width < 24) continue;
            if (w * h > bestSize) { best = img; bestSize = w * h; }
          }
          if (best) return abs(best.currentSrc || best.src);
          return first('meta[property="og:image"]') || first('meta[name="twitter:image"]');
        })()
        """;

    /// <summary>
    /// 見つかった画像の URL を、アイコンに使う大きさに直す。X は小さい版（_normal など）を 400x400 に、pixiv は 170px 版にする。
    /// http(s) でなければ null。
    /// </summary>
    public static string? Normalize(string? url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var u) || u.Scheme is not ("https" or "http")) return null;
        if (u.Host.EndsWith("twimg.com", StringComparison.OrdinalIgnoreCase) && u.AbsolutePath.Contains("/profile_images/"))
            return XSize().Replace(url!, "_400x400$1");
        if (u.Host.EndsWith("pximg.net", StringComparison.OrdinalIgnoreCase) && u.AbsolutePath.Contains("/user-profile/"))
            return PixivSize().Replace(url!, "_170$1");
        return url;
    }

    // name_normal.jpg・name_bigger.png・name_x96.jpg・name_200x200.jpg
    [GeneratedRegex(@"_(?:normal|bigger|mini|x96|\d+x\d+)(\.[A-Za-z]+)(?=$|\?)")]
    private static partial Regex XSize();

    // 123_abc_50.jpg・123_abc_s.jpg
    [GeneratedRegex(@"_(?:\d+|s)(\.[A-Za-z]+)(?=$|\?)")]
    private static partial Regex PixivSize();
}
