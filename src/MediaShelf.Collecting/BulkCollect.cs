using System.Text.RegularExpressions;

namespace MediaShelf.Collecting;

/// <summary>
/// ユーザー（作者・モデル・投稿者）ごとの一括保存。ユーザーのページを見えないブラウザで開き、作品のリンクをページ送りしながら集める。
/// 保存そのものは通常の保存待ち（サイトごとの順番・一時停止）に入れる。
/// </summary>
public static class BulkCollect
{
    /// <summary>集めるページ数・作品数の上限（終わらないページ送りや巨大な一覧で止まらないため）。</summary>
    public const int MaxPages = 100;
    public const int MaxItems = 2000;

    /// <summary>ユーザーのページのパス（クエリ・# は含めない）。対応していない提供元は null。</summary>
    public static string? UserPattern(string source) => source switch
    {
        // /models/名前/・/members/123/・/artists/名前/
        Sources.Rule34Video => @"^/(?:models|members|artists)/[^/?#]+/?$",
        // /artist/名前-all.html・/group/名前-japanese.html
        Sources.Hitomi => @"^/(?:artist|group)/[^/?#]+\.html$",
        // /artist/名前/・/group/名前/（作品は API の一覧からまとめて読む）
        Sources.Nhentai => @"^/(?:artist|group)/[^/?#]+/?$",
        // /tag/artist:名前・/tag/group:名前（作品は hitomi.la の同じ作者のページから集める）
        Sources.EHentai => @"^/tag/(?:artist|group):[^/?#]+/?$",
        // /patreon/user/123（作品は /patreon/user/123/post/456）
        Sources.Pawchive => @"^/[a-z]+/user/[A-Za-z0-9_-]+/?$",
        // /users/123・/en/users/123・/users/123/artworks など（作品は作者の作品一覧の API からまとめて読む）
        Sources.Pixiv => @"^/(?:[a-z]{2}/)?users/\d+(?:/(?:artworks|illustrations|manga))?/?$",
        // /ユーザー名・/ユーザー名/media など（投稿は、本人の「メディア」のページを下へ送りながら集める）
        Sources.X => $@"^/(?!(?:{CreatorAccounts.XReservedPaths})(?:/|$))[A-Za-z0-9_]{{1,15}}(?:/(?:media|with_replies|highlights))?/?$",
        // /@名前・/@名前@ほかのサーバー（後ろの /files なども。ノートは API からまとめて読む）
        Sources.Misskey => @"^/@[A-Za-z0-9_.-]+(?:@[A-Za-z0-9.-]+)?(?:/[a-z-]*)?/?$",
        // 買った商品・もらったギフトの一覧（自分のライブラリだけ。ショップのページからは集めない）
        Sources.Booth => Booth.LibraryPattern,
        _ => null,
    };

    public static bool IsUserUrl(string source, string? url) =>
        UserPattern(source) is { } p && Uri.TryCreate(url, UriKind.Absolute, out var u) && u.Scheme is "https" or "http"
        && Regex.IsMatch(u.AbsolutePath, p);

    /// <summary>
    /// 確かめる窓や進み具合に出す、そのユーザーの名前。ページから読んだ名前を使い、なければ URL から読む。
    /// hitomi.la の作者のページは見出し（h1）が作品の題で、X と Misskey は名前の場所が決まっていないので、いつも URL の名前を使う。
    /// </summary>
    public static string UserName(string source, string url, string? onPage)
    {
        var name = onPage?.Trim() ?? "";
        if ((name.Length == 0 || source is Sources.Hitomi or Sources.Nhentai or Sources.X or Sources.Misskey) && CreatorAccounts.Parse(url) is { } account
            && CreatorAccounts.NameInId(account.Source, account.AccountId) is { Length: > 0 } inUrl)
            name = inUrl;
        return name.Length > 0 ? name : Uri.UnescapeDataString(new Uri(url).AbsolutePath.TrimEnd('/').Split('/')[^1]);
    }

    /// <summary>
    /// 表示中のページから作品のリンクと次のページを集めるスクリプト。
    /// 返す値：{ items: [{ id, url, title, thumb }], next: 次のページの URL か null, click: 次へがページ内の切り替え（押して待つ）か }。
    /// click が true のとき、次へのボタンは window.__hiroiNext に入れておく（<see cref="ClickNextScript"/> で押す）。
    /// </summary>
    public static string CollectScript(string hostPattern, string itemPattern) => """
        (() => {
          const hostRe = new RegExp(__HOST__, 'i'), itemRe = new RegExp(__ITEM__);
          const abs = (s) => { try { const u = new URL(s, location.href); return /^https?:$/.test(u.protocol) ? u.href.slice(0, 2000) : ''; } catch { return ''; } };
          const idOf = (href) => {
            try {
              const u = new URL(href, location.href);
              if (!hostRe.test(u.hostname)) return null;
              const m = u.pathname.match(itemRe);
              return m ? m.slice(1).filter((g) => g !== undefined).join('.') : null;
            } catch { return null; }
          };
          const thumbOf = (a) => {
            const webp = a.querySelector('picture source[type="image/webp"]');
            const set = webp && (webp.getAttribute('srcset') || webp.getAttribute('data-srcset'));
            if (set) { const u = abs(set.split(',')[0].trim().split(/\s+/)[0]); if (u) return u; }
            const img = a.querySelector('img');
            if (!img) return '';
            for (const s of [img.getAttribute('data-original'), img.getAttribute('data-src'), img.getAttribute('src')])
              if (s && !s.startsWith('data:')) { const u = abs(s); if (u) return u; }
            return '';
          };
          const titleOf = (a) => (a.getAttribute('title')
            || a.querySelector('.post-card__header')?.textContent
            || a.querySelector('img')?.getAttribute('alt')
            || a.closest('[class*="gallery"], .dj, .manga, .acg, .cg, .item, li, article')?.querySelector('h1, h2, h3, .title, .lillie')?.textContent
            || a.textContent || '').replace(/\s+/g, ' ').trim().slice(0, 200);
          // 遅延読み込み・無限スクロールの一覧のため、下まで送っておく
          try { window.scrollTo(0, document.documentElement.scrollHeight); } catch { }
          const items = [], seen = new Set();
          for (const a of document.querySelectorAll('a[href]')) {
            if (!(a.querySelector('img, picture, video') || a.closest('article.post-card'))) continue;
            // そのユーザーの作品ではない欄（お気に入り・関連・おすすめ）は除く
            if (a.closest('[id*="fav" i], [class*="fav" i], [id*="related" i], [class*="related" i], [id*="recommend" i], [class*="recommend" i], aside, header, footer')) continue;
            const id = idOf(a.getAttribute('href'));
            if (!id || seen.has(id)) continue;
            seen.add(id);
            const time = ((a.querySelector('.time') || a.closest('.item')?.querySelector('.time'))?.textContent || '').trim();
            items.push({ id, url: a.href, title: titleOf(a), thumb: thumbOf(a), time: /^\d{1,3}(:\d{2}){1,2}$/.test(time) ? time : '' });
          }
          // 次のページ：rel=next → 「次へ」の印 → ページ番号の並びで今のページの次の番号
          const here = location.href.split('#')[0];
          const links = [...document.querySelectorAll('a[href], button, [data-action="ajax"]')].filter((e) => e.offsetParent !== null || e.getClientRects().length);
          const text = (e) => (e.textContent || e.getAttribute('aria-label') || e.getAttribute('title') || '').replace(/\s+/g, ' ').trim();
          let next = document.querySelector('a[rel~="next"], link[rel~="next"]')
            || links.find((e) => /(?:^|\s)next(?:\s|$)/i.test(e.className) && e.tagName === 'A')
            || document.querySelector('.next > a, li.next a, .pagination-next a, a.pagination-next')
            || links.find((e) => /^(?:next|next page|次へ|次|次のページ|›|»|>|→|load more|show more|もっと見る)$/i.test(text(e)));
          if (!next) {
            // 今のページの印がなければ、URL のページ番号（?page=2 など。なければ 1）。2026-12-22: hitomi.la のページ番号の並びには印がなく、
            // 今の番号はリンクになっていないだけなので、1 ページ目（25 件）で止まっていた（サイトの画面の「続きを読む」と同じ見つけ方にした）
            const numberOf = (t) => /^\d{1,6}$/.test(t) ? parseInt(t, 10) : 0;
            const fromUrl = () => { const u = new URL(location.href); for (const k of ['page', 'p', 'from']) { const n = numberOf(u.searchParams.get(k) || ''); if (n) return n; } return 1; };
            const cur = document.querySelector('.pagination .active, .pagination .current, .page-container .active, .pager .active, [aria-current="page"], .pagination-holder .page-current, li.page-current');
            const n = (cur && numberOf(text(cur))) || fromUrl();
            next = links.find((e) => numberOf(text(e)) === n + 1 && e.closest('.pagination, .page-container, .pager, .paginator, nav, .pagination-holder, [class*="paginat" i], [id*="paginat" i]'));
          }
          if (!next || next.closest('.disabled, [aria-disabled="true"]') || next.disabled) return { items, next: null, click: false };
          const href = next.getAttribute('href') || '';
          const url = href && !/^(?:#|javascript:)/i.test(href) ? abs(href) : '';
          if (url && url.split('#')[0] !== here && next.getAttribute('data-action') !== 'ajax') return { items, next: url, click: false };
          window.__hiroiNext = next;
          return { items, next: 'click:' + (next.getAttribute('data-parameters') || text(next)), click: true };
        })()
        """.Replace("__HOST__", Js(hostPattern)).Replace("__ITEM__", Js(itemPattern));

    /// <summary>ページ内の「次へ」（一覧だけが入れ替わるもの）を押す。</summary>
    public const string ClickNextScript = "(() => { const e = window.__hiroiNext; if (!e || !e.isConnected) return false; e.scrollIntoView({ block: 'center' }); e.click(); return true; })()";

    static string Js(string s) => System.Text.Json.JsonSerializer.Serialize(s);
}
