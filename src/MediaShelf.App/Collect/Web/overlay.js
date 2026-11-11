// MediaPick: 公式サイトの一覧・作品ページに、保存ボタンと確認状態を重ねて表示する。
// 表示中のページの DOM を読むだけで、サイトへ独自のリクエストは送らない。
(() => {
  'use strict';
  if (window.top !== window || window.__mediaDesk) return;
  const cfg = window.__mediaDeskConfig;
  if (!cfg) return;
  const hostRe = new RegExp(cfg.host, 'i');
  if (!hostRe.test(location.hostname)) return;
  window.__mediaDesk = true;

  const itemRe = new RegExp(cfg.pattern);
  const send = (m) => { try { window.chrome.webview.postMessage(JSON.stringify(m)); } catch { /* ホスト外 */ } };
  const state = Object.create(null);   // id -> { r: 確認済み, s: 保存済み, q: 待機, p: 進捗%, f: 失敗 }
  const known = Object.create(null);   // id -> { id, url, title }
  const selected = new Set();
  let dim = true;
  try { dim = localStorage.getItem('mediadesk-dim') !== '0'; } catch { }

  const idOf = (href) => {
    try {
      const u = new URL(href, location.href);
      if (!hostRe.test(u.hostname)) return null;
      // DLsite Play は作品の画面を # 以降で表すことがある
      const m = (cfg.mode === 'dlsite' ? u.pathname + u.hash : u.pathname).match(itemRe);
      // グループが複数あるとき（Pawchive の service・作者・投稿）は「.」でつなぐ
      return m ? m.slice(1).filter((g) => g !== undefined).join('.') : null;
    } catch { return null; }
  };
  // rule34video などは作品を開くとき、ページを読み直さずに URL だけ変える（重ねて表示する）ので、URL が変わったら付け直す
  let pageId = idOf(location.href);

  const titleOf = (a) => {
    const t = a.getAttribute('title')
      || a.querySelector('.post-card__header')?.textContent
      || a.querySelector('img')?.getAttribute('alt')?.replace(/^Cover of /, '')
      // ASMR Online のカバー（Quasar の q-img は <img> でなく role="img" の枠に作品名を持つ）
      || a.querySelector('[role="img"]')?.getAttribute('aria-label')?.replace(/^Cover of /, '')
      || a.closest('[class*="gallery"], .dj, .manga, .acg, .cg, .item, li, article')?.querySelector('h1, h2, h3, .title, .lillie')?.textContent
      || a.textContent;
    return (t || '').replace(/\s+/g, ' ').trim().slice(0, 200);
  };


  // ───── サムネイルの URL（ダウンロード一覧に表示するため、押した時点で見えている画像を送る） ─────
  const absUrl = (s) => { try { const u = new URL(s, location.href); return /^https?:$/.test(u.protocol) ? u.href.slice(0, 2000) : ''; } catch { return ''; } };
  function thumbOf(a) {
    // hitomi.la は <picture> の WebP を優先（AVIF は Windows で表示できないことがあるため）
    const webp = a.querySelector('picture source[type="image/webp"]');
    const set = webp && (webp.getAttribute('srcset') || webp.getAttribute('data-srcset'));
    if (set) { const u = absUrl(set.split(',')[0].trim().split(/\s+/)[0]); if (u) return u; }
    const img = a.querySelector('img');
    if (!img) {
      // ASMR Online のカバー（q-img）は背景の画像
      const bg = a.querySelector('[role="img"] [style*="background-image"]')?.style.backgroundImage.match(/url\(["']?([^"')]+)["']?\)/);
      return bg ? absUrl(bg[1]) : '';
    }
    for (const s of [img.getAttribute('data-original'), img.getAttribute('data-src'), img.getAttribute('src'), img.currentSrc]) {
      if (s && !s.startsWith('data:')) { const u = absUrl(s); if (u) return u; }
    }
    return '';
  }
  function withThumb(id) {
    let thumb = '';
    if (id === pageId) thumb = absUrl(document.querySelector('meta[property="og:image"]')?.content || '');
    if (!thumb) for (const [a, e] of entries) if (e.id === id && a.isConnected) { thumb = thumbOf(a); if (thumb) break; }
    return { ...known[id], thumb };
  }
  // ───── スタイル ─────
  // サイトのCSS（overflow や重なり順）の影響を受けないよう、ボタンはページとは別の固定レイヤーに描き、
  // サムネイルの位置に合わせて並べる。サイトのDOMには「薄く表示」用のクラスだけを付ける。
  const PAGE_STYLE = `
  .md-dim img, .md-dim video { opacity: .35 !important; filter: grayscale(.7) !important; transition: opacity .2s; }
  .md-dim:hover img, .md-dim:hover video { opacity: .9 !important; filter: none !important; }`;

  // MediaPick の和モダンな配色：墨（#1F1B16）の地に生成り（#F7F2E9）の文字、朱（#C8442F）を差し色、金（#C9A35A）を補助に
  const LAYER_STYLE = `
  * { box-sizing: border-box; }
  .ov { position: absolute; left: 0; top: 0; pointer-events: none; border-radius: 8px;
    font: 700 12px/1 "Yu Gothic UI", "Segoe UI", sans-serif; color: #F7F2E9; transition: box-shadow .2s ease-out; }
  .ov[hidden] { display: none; }
  .ov.picked { box-shadow: inset 0 0 0 3px #C8442F, 0 10px 26px rgba(200,68,47,.35); }
  .btn { pointer-events: auto; position: absolute; top: 6px; height: 30px; border-radius: 999px; cursor: pointer;
    border: 1px solid rgba(247,242,233,.22); background: rgba(31,27,22,.82); color: #F7F2E9; padding: 0 11px 0 9px;
    display: inline-flex; align-items: center; gap: 5px; font: inherit; white-space: nowrap;
    box-shadow: 0 2px 10px rgba(0,0,0,.4); transition: opacity .15s, background-color .15s, color .15s, border-color .15s, transform .15s cubic-bezier(.3,1.6,.5,1); }
  .btn:hover { background: #C8442F; border-color: #C8442F; transform: translateY(-1px); }
  .btn:active { transform: scale(.94); }
  .btn svg { width: 15px; height: 15px; flex: none; overflow: visible; }
  /* 粒（穂の一粒）：保存は「箕へ拾う」、選択は「朱の判子」 */
  .g { transform-box: fill-box; transform-origin: center; transition: transform .15s ease-out; }
  .dl:hover .g { transform: translateY(-3px) rotate(-10deg); }
  .dl { right: 6px; }
  .dl.saved { background: #F7F2E9; border-color: #F7F2E9; color: #1F1B16; }
  .dl.busy { background: rgba(200,68,47,.94); border-color: #C8442F; }
  .dl.fail { background: rgba(168,38,28,.94); border-color: #A8261C; }
  .dl.just { animation: md-bump .45s cubic-bezier(.3,1.6,.5,1); }
  .dl.just .g { animation: md-hop .35s cubic-bezier(.3,.7,.4,1) forwards; }
  .dl.just .ck { stroke-dasharray: 12; stroke-dashoffset: 12; animation: md-draw .22s ease-out .25s forwards; }
  @keyframes md-hop { 35% { transform: translateY(-6px) rotate(-14deg); } 100% { transform: translateY(8px) scale(.5); opacity: 0; } }
  @keyframes md-draw { to { stroke-dashoffset: 0; } }
  @keyframes md-bump { 40% { transform: scale(1.12); } }
  .sel { left: 6px; width: 30px; padding: 0; justify-content: center; opacity: 0; }
  .ov.hover .sel, .ov:hover .sel, .sel.on { opacity: 1; }
  .sel .g { fill: transparent; stroke: #F7F2E9; stroke-width: 1.5px; transition: fill .18s ease-out, stroke .18s ease-out; }
  .sel.on { background: #C8442F; border-color: #C8442F; }
  .sel.on .g { fill: #F7F2E9; stroke: #F7F2E9; }
  .sel.pop .g { animation: md-pop .3s cubic-bezier(.3,1.6,.5,1); }
  @keyframes md-pop { 45% { transform: scale(1.4) rotate(-12deg); } }
  /* 選んだ作品に押す朱の判子「拾」 */
  .stamp { position: absolute; right: 10px; bottom: 12px; width: 42px; height: 42px; border-radius: 9px; border: 3px solid #C8442F;
    background: rgba(247,242,233,.93); color: #C8442F; display: none; align-items: center; justify-content: center;
    font: 800 24px/1 "Yu Mincho", "MS PMincho", serif; transform: rotate(-8deg); box-shadow: 0 4px 12px rgba(0,0,0,.25); }
  .ov.picked .stamp { display: flex; }
  .stamp.press { animation: md-stamp .45s cubic-bezier(.3,1.6,.5,1) both; }
  @keyframes md-stamp { 0% { transform: scale(2.6) rotate(-30deg); opacity: 0; } 55% { transform: scale(.88) rotate(8deg); opacity: 1; } 100% { transform: scale(1) rotate(-8deg); opacity: 1; } }
  .ub { top: 0; left: 0; height: 22px; padding: 0 9px 0 7px; gap: 4px; font-size: 11px; background: #C8442F; border-color: #C8442F; color: #fff; }
  .ub:hover { background: #9E3020; border-color: #9E3020; }
  .ub[hidden] { display: none; }
  .ub svg { width: 13px; height: 13px; }
  .badge { position: absolute; left: 6px; bottom: 8px; padding: 5px 9px; border-radius: 999px;
    background: rgba(247,242,233,.94); color: #1F1B16; display: none; }
  .badge.show { display: inline-block; }
  .prog { position: absolute; left: 0; right: 0; bottom: 0; height: 5px; background: rgba(31,27,22,.55); display: none; overflow: visible; }
  .prog i { position: relative; display: block; height: 100%; width: 0; transition: width .4s cubic-bezier(.2,.8,.2,1);
    background: linear-gradient(90deg, #C8442F, #E0785F 50%, #C8442F) 0 0 / 120px 100%; animation: md-shine 1.1s linear infinite; }
  @keyframes md-shine { to { background-position: 120px 0; } }
  /* 進捗の先端に金の一粒 */
  .prog i::after { content: ""; position: absolute; right: -7px; top: -4px; width: 12px; height: 12px; border-radius: 50%; background: #E7C98A; }
  .prog i[style*="width: 0"]::after { display: none; }
  .ov.busy .prog { display: block; }
  /* 確定したとき、朱と金の筆の帯が画面を横切る */
  .sweep { position: fixed; inset: 0; pointer-events: none;
    background: linear-gradient(90deg, transparent, rgba(200,68,47,.42) 40%, rgba(201,163,90,.36) 60%, transparent);
    animation: md-sweep .9s ease-out both; }
  @keyframes md-sweep { 0% { transform: translateX(-110%) skewX(-18deg); opacity: 0; } 20% { opacity: 1; } 100% { transform: translateX(130%) skewX(-18deg); opacity: 0; } }
  @media (prefers-reduced-motion: reduce) { *, *::after { animation: none !important; transition: none !important; } .dl.just .g { opacity: 0; } .dl.just .ck { stroke-dashoffset: 0; } .sweep { display: none; } }`;

  // 粒の形は共通（細長い楕円）。保存＝粒と籠、保存済み＝籠とチェック、選択＝粒
  const GRAIN = 'M11 2.5C14.6 5.5 14.6 10.5 11 13.5C7.4 10.5 7.4 5.5 11 2.5Z';
  const BASKET = '<path d="M4 15H20L18 21H6Z" fill="none" stroke="currentColor" stroke-width="2" stroke-linejoin="round"/>';
  const ICON = {
    dl: `<svg viewBox="0 0 24 24"><path class="g" d="${GRAIN}" fill="currentColor" transform="rotate(25 11 8)"/>${BASKET}</svg>`,
    busy: `<svg viewBox="0 0 24 24"><path class="g" d="${GRAIN}" fill="#E7C98A" transform="rotate(25 11 8)"/>${BASKET}</svg>`,
    saved: `<svg viewBox="0 0 24 24"><path class="g" d="${GRAIN}" fill="#C8442F" opacity="0" transform="rotate(25 11 8)"/>${BASKET}<path class="ck" d="M8 10.5L10.5 13L15.5 8" fill="none" stroke="#C8442F" stroke-width="2.2" stroke-linecap="round" stroke-linejoin="round"/></svg>`,
    savedJust: `<svg viewBox="0 0 24 24"><path class="g" d="${GRAIN}" fill="#C8442F" transform="rotate(25 11 8)"/>${BASKET}<path class="ck" d="M8 10.5L10.5 13L15.5 8" fill="none" stroke="#C8442F" stroke-width="2.2" stroke-linecap="round" stroke-linejoin="round"/></svg>`,
    sel: '<svg viewBox="0 0 14 18" style="width:14px;height:18px"><path class="g" d="M7 1C11.4 5 11.4 13 7 17C2.6 13 2.6 5 7 1Z"/></svg>',
  };
  const DL_LABEL = cfg.dlLabel || '保存';

  const swallow = (el, handler) => {
    for (const type of ['pointerdown', 'mousedown', 'mouseup', 'touchstart']) el.addEventListener(type, (e) => e.stopPropagation(), true);
    el.addEventListener('click', (e) => { e.preventDefault(); e.stopPropagation(); handler(); }, true);
  };

  // ───── ボタンを描く固定レイヤー ─────
  let layer;
  function ensureLayer() {
    if (layer) return layer;
    const host = document.createElement('div');
    host.style.cssText = 'position:fixed;inset:0;pointer-events:none;z-index:2147483000;overflow:hidden;';
    const root = host.attachShadow({ mode: 'open' });
    root.innerHTML = `<style>${LAYER_STYLE}</style><div class="cards"></div>`;
    document.documentElement.appendChild(host);
    layer = { host, cards: root.querySelector('.cards') };
    return layer;
  }

  const entries = new Map();   // サイトの <a> -> { id, ov }

  function decorate(a, id) {
    // 印（data-md-id）だけ残ってボタンがないもの（ページを移って戻ったときに、サイトが前の要素を付け直したもの）は付け直す
    if (a.dataset.mdId === id && entries.has(a)) return;
    if (a.dataset.mdId) {
      // X のタイムラインは要素を使い回すので、別の投稿に変わっていたら付け直す
      entries.get(a)?.ov.remove();
      entries.delete(a);
    }
    a.dataset.mdId = id;
    const ov = document.createElement('div');
    ov.className = 'ov';
    ov.innerHTML = `<span class="badge"></span>
      <button class="btn sel" title="選択（画面下のボタンでまとめて保存）">${ICON.sel}</button>
      <button class="btn dl"></button>
      <span class="stamp" aria-hidden="true">拾</span>
      <div class="prog"><i></i></div>`;
    const sel = ov.querySelector('.sel');
    const stamp = ov.querySelector('.stamp');
    sel.addEventListener('animationend', () => sel.classList.remove('pop'));
    stamp.addEventListener('animationend', () => stamp.classList.remove('press'));
    swallow(sel, () => {
      if (selected.has(id)) selected.delete(id);
      // 選んだときだけ粒が一瞬ふくらみ、朱の判子が押される
      else { selected.add(id); sel.classList.add('pop'); stamp.classList.add('press'); }
      render(id); updateBar();
    });
    swallow(ov.querySelector('.dl'), () => send({ type: 'download', items: [withThumb(id)] }));
    a.addEventListener('mouseenter', () => ov.classList.add('hover'));
    a.addEventListener('mouseleave', () => ov.classList.remove('hover'));
    ensureLayer().cards.appendChild(ov);
    entries.set(a, { id, ov });
    render(id);
  }

  // サムネイル（画像・動画）の範囲。見つからなければリンク全体。
  function rectOf(a) {
    let l = Infinity, t = Infinity, r = -Infinity, b = -Infinity;
    for (const m of a.querySelectorAll('img, video, picture')) {
      const x = m.getBoundingClientRect();
      if (x.width < 40 || x.height < 40) continue;
      l = Math.min(l, x.left); t = Math.min(t, x.top); r = Math.max(r, x.right); b = Math.max(b, x.bottom);
    }
    if (r > l) return { left: l, top: t, width: r - l, height: b - t };
    const x = a.getBoundingClientRect();
    return x.width >= 40 && x.height >= 40 ? x : null;
  }

  function layout() {
    layoutUsers();
    const vh = innerHeight, vw = innerWidth;
    for (const [a, { ov }] of entries) {
      if (!a.isConnected) { ov.remove(); entries.delete(a); delete a.dataset.mdId; a.classList.remove('md-dim'); continue; }
      const r = rectOf(a);
      const visible = !!r && r.top + r.height > 0 && r.top < vh && r.left + r.width > 0 && r.left < vw
        && getComputedStyle(a).visibility !== 'hidden';
      // ほかの要素（サイトの重ねて開く画面・メニューなど）の下に隠れているサムネイルにはボタンを出さない
      ov.hidden = !visible || !reachable(a, r);
      if (ov.hidden) continue;
      ov.style.transform = `translate(${Math.round(r.left)}px, ${Math.round(r.top)}px)`;
      ov.style.width = `${Math.round(r.width)}px`;
      ov.style.height = `${Math.round(r.height)}px`;
    }
  }
  const ours = (n) => n === layer?.host || n === bar?.host || n.dataset?.mdBulk === '1';
  // サムネイルの中央・ボタンの位置の一番上にあるのが、そのリンク（の中身）か
  function reachable(a, r) {
    const pts = [[r.left + r.width / 2, r.top + r.height / 2], [r.left + r.width - 24, r.top + 20], [r.left + 20, r.top + 20]];
    return pts.some(([x, y]) => {
      if (x < 0 || y < 0 || x >= innerWidth || y >= innerHeight) return false;
      const e = document.elementsFromPoint(x, y).find((n) => !ours(n));
      return !!e && (e === a || a.contains(e) || e.contains(a));
    });
  }
  let layoutQueued = false;
  const queueLayout = () => {
    if (layoutQueued) return;
    layoutQueued = true;
    requestAnimationFrame(() => { layoutQueued = false; layout(); });
  };

  function stateText(st) {
    if (!st) return null;
    if (st.s) return '保存済み';
    if (st.f) return '失敗';
    if (st.p != null) return st.p >= 0 ? `${st.p}%` : '保存中';
    if (st.q) return '待機中';
    if (st.r) return '確認済み';
    return null;
  }

  function render(id) {
    const st = state[id] || {};
    const busy = !!(st.q || st.p != null);
    for (const [a, e] of entries) {
      if (e.id !== id) continue;
      a.classList.toggle('md-dim', !!(dim && (st.r || st.s) && !selected.has(id)));
      const ov = e.ov;
      ov.classList.toggle('picked', selected.has(id));
      ov.classList.toggle('busy', busy);
      const badge = ov.querySelector('.badge');
      const showBadge = !!st.r && !st.s && !busy && !st.f;
      badge.className = 'badge' + (showBadge ? ' show' : '');
      badge.textContent = showBadge ? '確認済み' : '';
      const [text, cls] = st.s ? ['保存済み', 'saved'] : st.f ? ['失敗・再試行', 'fail']
        : st.p != null ? [st.p >= 0 ? `${st.p}%` : '保存中', 'busy'] : st.q ? ['待機中', 'busy'] : [DL_LABEL, ''];
      const dl = ov.querySelector('.dl');
      // この画面で保存中→保存済みに変わった瞬間だけ「粒が籠に入る」動きを付ける
      // （ページを開いた時点で保存済みのものは、まとめて動くとうるさいので動かさない）
      const just = !!st.s && ov.dataset.wasBusy === '1';
      ov.dataset.wasBusy = busy ? '1' : st.s ? '0' : (ov.dataset.wasBusy || '0');
      const key = `${cls}|${text}|${just}`;
      if (dl.dataset.key !== key) {   // 進捗の数字が変わらない限り描き直さない（動きを途中で切らないため）
        dl.dataset.key = key;
        dl.className = 'btn dl' + (cls ? ` ${cls}` : '') + (just ? ' just' : '');
        const icon = st.s ? (just ? ICON.savedJust : ICON.saved) : cls === 'busy' ? ICON.busy : ICON.dl;
        dl.innerHTML = icon + `<span>${text}</span>`;
      }
      dl.title = st.s ? 'この作品は保存済みです' : DL_LABEL;
      ov.querySelector('.sel').classList.toggle('on', selected.has(id));
      ov.querySelector('.prog i').style.width = st.p > 0 ? `${st.p}%` : '0';
    }
    queueLayout();
  }
  const renderAll = () => { for (const id of Object.keys(known)) render(id); };
  const shownIds = () => [...new Set([...entries].filter(([a]) => a.isConnected).map(([, e]) => e.id))];

  // X：動画付きの投稿（article）を探し、投稿の日時リンク（/ユーザー名/status/ID）から作品IDを取って、動画の枠にボタンを付ける。
  // 引用された投稿の動画は、引用元の投稿として扱わないよう、その動画に一番近い article の日時リンクを使う。
  function scanX(fresh) {
    for (const player of document.querySelectorAll('[data-testid="videoPlayer"], [data-testid="videoComponent"]')) {
      const article = player.closest('article');
      if (!article || player.parentElement?.closest('[data-testid="videoPlayer"], [data-testid="videoComponent"]')) continue;
      const link = [...article.querySelectorAll('a[href*="/status/"]')].find((a) => a.querySelector('time') && a.closest('article') === article);
      const id = link && idOf(link.getAttribute('href'));
      if (!id) continue;
      if (!known[id]) {
        const text = article.querySelector('[data-testid="tweetText"]')?.textContent || '';
        const user = link.getAttribute('href').split('/')[1] || '';
        known[id] = { id, url: link.href, title: (user ? `@${user} ` : '') + text.replace(/\s+/g, ' ').trim().slice(0, 150) };
        fresh.push(known[id]);
      }
      decorate(player, id);
    }
  }

  // DLsite：DLsite Play（購入済みの一覧）は作品のリンクがないことがあるので、サムネイル（img.dlsite.jp の画像。名前に作品番号が入る）
  // から作品番号を取り、画像を囲むカードにボタンを付ける。作品のページへのリンクがあるカードは、ふつうのリンクとして扱う
  const DLSITE_ID = /(?:^|[/_])((?:RJ|RE|VJ|BJ)\d{6,8})(?=[_./]|$)/i;
  function scanDlsite(fresh) {
    for (const img of document.querySelectorAll('img')) {
      const src = img.currentSrc || img.getAttribute('src') || img.getAttribute('data-src') || '';
      let u;
      try { u = new URL(src, location.href); } catch { continue; }
      if (!/(^|\.)dlsite\.(jp|com)$/i.test(u.hostname)) continue;
      const m = u.pathname.match(DLSITE_ID);
      if (!m) continue;
      const link = img.closest('a[href]');
      if (link && idOf(link.getAttribute('href'))) continue;
      const card = link || img.closest('li, article, [role="listitem"], [class*="item" i], [class*="card" i], [class*="work" i]') || img.parentElement;
      if (!card || card === document.body || entries.has(card)) continue;
      const id = m[1].toUpperCase();
      if (!known[id]) {
        const t = img.getAttribute('alt') || card.getAttribute('title') || card.textContent || id;
        known[id] = { id, url: `https://www.dlsite.com/maniax/work/=/product_id/${id}.html`, title: t.replace(/\s+/g, ' ').trim().slice(0, 200) };
        fresh.push(known[id]);
      }
      decorate(card, id);
    }
  }

  // ───── ユーザー（作者・モデル）ごとの「全部保存」 ─────
  // 作品ページにあるユーザーへのリンクの横に小さなボタンを置く。押すとアプリがユーザーのページを巡って作品を集め、件数を確かめてから保存する。
  const userRe = cfg.userPattern ? new RegExp(cfg.userPattern) : null;
  const userUrlOf = (href) => {
    if (!userRe) return null;
    try {
      const u = new URL(href, location.href);
      return hostRe.test(u.hostname) && userRe.test(u.pathname) ? u.origin + u.pathname : null;
    } catch { return null; }
  };
  let pageUser = userUrlOf(location.href);
  let lastHref = location.href;
  function checkUrl() {
    if (location.href === lastHref) return false;
    lastHref = location.href;
    pageId = idOf(lastHref);
    pageUser = userUrlOf(lastHref);
    return true;
  }
  const userName = (a) => (a.textContent || a.getAttribute('title') || '').replace(/\s+/g, ' ').trim().slice(0, 80);
  // サイトの枠（overflow:hidden など）で切れないよう、ボタンは保存ボタンと同じ固定レイヤーに描き、リンクの右に並べる。
  // 最初は隠れていたリンク（折りたたまれた情報欄など）も、あとで見えたらボタンを出す
  const userEntries = new Map();   // サイトの <a> -> { el, url }
  let pageUserLink = null;         // 作品ページで見つけたユーザー（下のバーにも出す）
  function scanUsers() {
    pageUserLink = null;
    if (!userRe || !pageId) return;   // 一覧のページではユーザーのリンクが並びすぎるので、作品ページだけ
    const seen = new Set([...userEntries.values()].map((e) => e.url));
    for (const a of document.querySelectorAll('a[href]')) {
      const url = userUrlOf(a.getAttribute('href'));
      if (!url || a.closest('[data-md-id]')) continue;
      const name = userName(a);
      // 下のバーには作者（rule34video は /models/）を優先して1人出す
      if (!pageUserLink || (url.includes('/models/') && !pageUserLink.url.includes('/models/'))) pageUserLink = { url, name };
      if (userEntries.has(a) || seen.has(url)) continue;
      seen.add(url);
      const el = document.createElement('button');
      el.className = 'btn ub';
      el.title = (name ? name + ' の' : 'このユーザーの') + '作品を全部保存（件数を確かめてから保存します）';
      el.innerHTML = ICON.dl + '<span>全部保存</span>';
      swallow(el, () => send({ type: 'bulk', url, name }));
      ensureLayer().cards.appendChild(el);
      userEntries.set(a, { el, url });
    }
  }
  function layoutUsers() {
    for (const [a, { el }] of userEntries) {
      if (!a.isConnected || !pageId) { el.remove(); userEntries.delete(a); continue; }
      const r = a.getBoundingClientRect();
      const visible = r.width > 0 && r.height > 0 && r.bottom > 0 && r.top < innerHeight && r.left < innerWidth && reachable(a, r);
      el.hidden = !visible;
      if (!visible) continue;
      const w = el.offsetWidth || 90;
      const x = r.right + 6 + w <= innerWidth ? r.right + 6 : Math.max(0, r.right - w);
      el.style.transform = `translate(${Math.round(x)}px, ${Math.round(r.top + r.height / 2 - 11)}px)`;
    }
  }

  function scan() {
    checkUrl();
    scanUsers();
    const fresh = [];
    if (cfg.mode === 'x') scanX(fresh);
    if (cfg.mode === 'dlsite') scanDlsite(fresh);
    if (cfg.mode !== 'x') for (const a of document.querySelectorAll('a[href]')) {
      // 画像のない投稿カード（Pawchive の article.post-card）も対象にする
      // ASMR Online のカバー（Quasar の q-img）は <img> でなく role="img" の枠
      // 付け済みかは印（data-md-id）でなくボタンの記録で見る（ページを移って戻ると、サイトが印の残った前の要素を付け直すことがある）
      if (entries.has(a) || !(a.querySelector(cfg.source === 'asmrone' ? 'img, [role="img"]' : 'img, picture, video') || a.closest('article.post-card'))) continue;
      // ASMR Online のカバーはリンクが二重（<a><a>カバー</a></a>）なので、内側のリンクにだけ付ける
      if (cfg.source === 'asmrone' && a.querySelector('a[href]')) continue;
      const id = idOf(a.getAttribute('href'));
      if (!id) continue;
      if (!known[id]) { known[id] = { id, url: a.href, title: titleOf(a) }; fresh.push(known[id]); }
      decorate(a, id);
    }
    if (pageId && !known[pageId]) {
      known[pageId] = { id: pageId, url: location.href, title: document.title };
      fresh.push(known[pageId]);
    }
    if (fresh.length) send({ type: 'scan', items: fresh });
    const shown = new Set(shownIds());
    for (const id of selected) if (!shown.has(id) && id !== pageId) selected.delete(id);
    queueLayout();
    updateBar();
  }

  // ───── 画面下のツールバー ─────
  let bar;
  function buildBar() {
    const host = document.createElement('div');
    host.style.cssText = 'position:fixed;left:50%;bottom:18px;transform:translateX(-50%);z-index:2147483646;';
    const root = host.attachShadow({ mode: 'open' });
    root.innerHTML = `<style>
      .bar { display:flex; align-items:center; gap:6px; padding:7px; border-radius:18px; background:rgba(31,27,22,.92);
        backdrop-filter:blur(14px); border:1px solid rgba(201,163,90,.35); box-shadow:0 10px 32px rgba(0,0,0,.45);
        font:500 13px "Yu Gothic UI","Segoe UI",sans-serif; color:#F7F2E9; white-space:nowrap; position:relative; overflow:hidden;
        animation: md-in .45s cubic-bezier(.2,1.3,.4,1) both; }
      @keyframes md-in { from { transform: translateY(30px); opacity: 0; } }
      .info { padding:0 10px; color:#C9BFAE; }
      button { border:0; border-radius:999px; padding:9px 15px; font:inherit; cursor:pointer; color:#F7F2E9; background:rgba(247,242,233,.09);
        transition: background-color .15s ease-out, transform .15s cubic-bezier(.3,1.6,.5,1); }
      button:active { transform: scale(.94); }
      button:hover { background:rgba(247,242,233,.18); }
      button.primary { background:#C8442F; color:#fff; font-weight:700; }
      button.primary:hover { background:#9E3020; }
      button.hot { animation: md-pulse 1.6s ease infinite; }
      @keyframes md-pulse { 0%,100% { box-shadow: 0 0 0 0 rgba(200,68,47,.55); } 50% { box-shadow: 0 0 0 9px rgba(200,68,47,0); } }
      button[hidden] { display:none; }
      .logo { width:8px; height:13px; border-radius:50%; background:#D9503A; margin-left:10px; transform:rotate(-18deg);
        animation: md-hopl 2.6s ease-in-out infinite; }
      @keyframes md-hopl { 0%,100% { transform: translateY(0) rotate(-18deg); } 45%,60% { transform: translateY(-4px) rotate(0deg); } }
      .brush { position:absolute; inset:0; pointer-events:none;
        background:linear-gradient(90deg, transparent, rgba(200,68,47,.65) 40%, rgba(201,163,90,.55) 60%, transparent);
        animation: md-brush .8s ease-out both; }
      @keyframes md-brush { 0% { transform: translateX(-110%) skewX(-18deg); } 100% { transform: translateX(120%) skewX(-18deg); } }
      .info.done { color:#E7C98A; font-weight:700; animation: md-done .4s cubic-bezier(.3,1.6,.5,1); }
      @keyframes md-done { from { transform: scale(1.3); } }
      @media (prefers-reduced-motion: reduce) { * { transition: none !important; animation: none !important; } .brush { display:none; } }
    </style>
    <div class="bar">
      <span class="logo"></span>
      <span class="info"></span>
      <button class="primary item"></button>
      <button class="primary bulk" hidden>このユーザーを全部保存</button>
      <button class="dim"></button>
      <button class="clear">選択解除</button>
      <button class="primary confirm"></button>
    </div>`;
    const $ = (s) => root.querySelector(s);
    $('.dim').addEventListener('click', () => {
      dim = !dim;
      try { localStorage.setItem('mediadesk-dim', dim ? '1' : '0'); } catch { }
      renderAll(); updateBar();
    });
    $('.clear').addEventListener('click', () => { selected.clear(); renderAll(); updateBar(); });
    $('.item').addEventListener('click', () => pageId && send({ type: 'download', items: [withThumb(pageId)] }));
    $('.bulk').addEventListener('click', () => {
      if (pageUser) send({ type: 'bulk', url: pageUser,
        name: (document.querySelector('h1, .user-header__name, [itemprop="name"]')?.textContent || '').replace(/\s+/g, ' ').trim().slice(0, 80) });
      else if (pageUserLink) send({ type: 'bulk', url: pageUserLink.url, name: pageUserLink.name });
    });
    $('.confirm').addEventListener('click', () => {
      const shown = shownIds().map((id) => known[id] && (selected.has(id) ? withThumb(id) : known[id])).filter(Boolean);
      if (!shown.length) return;
      send({ type: 'confirm', shown, selected: [...selected] });
      celebrate(selected.size, shown.length);
      selected.clear(); renderAll(); updateBar();
    });
    document.documentElement.appendChild(host);
    bar = { host, $, root };
  }

  // 確定したときの演出：画面とツールバーに朱と金の筆の帯を走らせ、件数をひと言出す
  var doneUntil = 0;
  function celebrate(picked, shown) {
    const sweep = document.createElement('div');
    sweep.className = 'sweep';
    sweep.addEventListener('animationend', () => sweep.remove());
    ensureLayer().cards.appendChild(sweep);
    const brush = document.createElement('div');
    brush.className = 'brush';
    brush.addEventListener('animationend', () => brush.remove());
    bar.root.querySelector('.bar').appendChild(brush);
    const info = bar.$('.info');
    info.textContent = picked > 0 ? `${picked}件を拾いました` : `${shown}件を見送りました`;
    info.classList.remove('done'); void info.offsetWidth; info.classList.add('done');
    doneUntil = Date.now() + 2200;
    setTimeout(() => { info.classList.remove('done'); updateBar(); }, 2300);
  }

  function updateBar() {
    if (!document.documentElement) return;
    if (!bar) buildBar();
    const shown = shownIds();
    const n = selected.size, m = shown.length;
    const { $ } = bar;
    const pageState = pageId ? stateText(state[pageId]) : null;
    $('.item').hidden = !pageId;
    $('.bulk').hidden = !pageUser && !pageUserLink;
    $('.bulk').textContent = pageUser ? 'このユーザーを全部保存'
      : pageUserLink ? `「${(pageUserLink.name || 'このユーザー').slice(0, 20)}」を全部保存` : '';
    $('.item').textContent = pageState && pageState !== '確認済み' ? `この作品：${pageState}` : `この作品を${DL_LABEL}`;
    $('.confirm').hidden = m === 0;
    $('.confirm').textContent = n > 0 ? `${n}件を拾って、表示${m}件を確認済みに` : `表示${m}件を見送る（確認済みに）`;
    $('.confirm').classList.toggle('hot', n > 0);
    $('.clear').hidden = n === 0;
    $('.dim').hidden = m === 0;
    $('.dim').textContent = dim ? '確認済みを薄く：オン' : '確認済みを薄く：オフ';
    const reviewed = shown.filter((id) => state[id] && (state[id].r || state[id].s)).length;
    if (Date.now() >= doneUntil) $('.info').textContent = m ? `未確認 ${m - reviewed} / ${m}` : 'MediaPick';
    bar.host.style.display = !pageId && !pageUser && m === 0 ? 'none' : '';
  }

  // ───── ホストからの状態通知 ─────
  try {
    window.chrome.webview.addEventListener('message', (e) => {
      const msg = typeof e.data === 'string' ? JSON.parse(e.data) : e.data;
      if (msg && msg.type === 'state') {
        for (const [id, st] of Object.entries(msg.items || {})) { state[id] = st; render(id); }
        updateBar();
      }
    });
  } catch { }

  function start() {
    const style = document.createElement('style');
    style.textContent = PAGE_STYLE;
    (document.head || document.documentElement).appendChild(style);
    scan();
    addEventListener('scroll', queueLayout, { capture: true, passive: true });
    addEventListener('resize', queueLayout, { passive: true });
    setInterval(() => { if (checkUrl()) scan(); else queueLayout(); }, 400);   // 画像の遅延読み込みなどでサムネイルの位置が変わったとき
    let timer = 0;
    new MutationObserver((records) => {
      // 自分のレイヤー・ツールバーの追加だけなら無視する（シャドウDOM内の変化はそもそも通知されない）
      if (records.every((r) => [...r.addedNodes, ...r.removedNodes].length > 0 && [...r.addedNodes, ...r.removedNodes].every(ours))) return;
      clearTimeout(timer);
      timer = setTimeout(scan, 250);
    }).observe(document.documentElement, { childList: true, subtree: true });
  }
  if (document.readyState === 'loading') document.addEventListener('DOMContentLoaded', start, { once: true });
  else start();
})();
