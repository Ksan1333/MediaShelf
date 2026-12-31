// MediaShelf（集める）: 公式サイトの一覧・作品ページに、保存ボタンと確認状態を重ねて表示する。
// 表示中のページの DOM を読むだけで、サイトへ独自のリクエストは送らない。
// 2026-12-16 ユーザー希望「サイト、ダウンロードのUIを刷新できないか？」: まとめて選ぶ○をやめ（保存の 94% は 1 つずつだった）、
// 開いたときにもう見ていた作品は隠し（隠せないサイトでは薄くし）、「続きを読む」で次のページへ送る。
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
  const state = Object.create(null);   // id -> { r: 確認済み, s: 保存済み, q: 待機, p: 進捗%, f: 失敗, x: 止めた理由 }
  const known = Object.create(null);   // id -> { id, url, title }

  const idOf = (href) => {
    if (cfg.mode === 'booth') return null;   // BOOTH はライブラリに並ぶ商品だけ（scanBooth）
    try {
      const u = new URL(href, location.href);
      if (!hostRe.test(u.hostname)) return null;
      // DLsite Play は作品の画面を # 以降で表すことがある
      const m = (cfg.mode === 'dlsite' ? u.pathname + u.hash : u.pathname).match(itemRe);
      // Misskey はサーバーがいくつもあるので「ノート@サーバー」
      if (m && cfg.mode === 'misskey') return `${m[1]}@${u.hostname.toLowerCase()}`;
      // グループが複数あるとき（Pawchive の service・作者・投稿）は「.」でつなぐ
      return m ? m.slice(1).filter((g) => g !== undefined).join('.') : null;
    } catch { return null; }
  };
  // rule34video などは作品を開くとき、ページを読み直さずに URL だけ変える（重ねて表示する）ので、URL が変わったら付け直す
  let pageId = idOf(location.href);

  // e-hentai の一覧の、作品 1 つ分（表の 1 行か、絵を並べる形の 1 枚）。題名・絵・作者のタグが、リンクの外に分かれている
  const onEHentai = cfg.source === 'ehentai';
  const rowOf = (a) => (onEHentai ? a.closest('.itg tr, .gl1t') : null);

  // nhentai と e-hentai の題名は「(C99) [サークル (作者)] 題名 [日本語]」。前後の [ ] を外す（Nhentai.CleanTitle と同じ決まり）
  const cleanTitle = (t) => {
    if (cfg.source !== 'nhentai' && !onEHentai) return t;
    return t.replace(/^(?:\s*(?:\([^()]*\)|\[[^\[\]]*\]|【[^【】]*】))+/, '').replace(/(?:\s*(?:\[[^\[\]]*\]|\{[^{}]*\}))+\s*$/, '').trim() || t.trim();
  };
  const titleOf = (a) => cleanTitle(rawTitleOf(a));
  // 題名の候補を順に見て、空白だけでない最初のものを使う
  const rawTitleOf = (a) => {
    const box = a.closest('[class*="gallery"], .dj, .manga, .acg, .cg, .anime, .imageset, .item, li, article');
    const inBox = (selector) => [...(box?.querySelectorAll(selector) || [])].map((e) => e.textContent);
    const found = [
      rowOf(a)?.querySelector('.glink')?.textContent,
      a.getAttribute('title'),
      a.querySelector('.post-card__header')?.textContent,
      a.querySelector('img')?.getAttribute('alt')?.replace(/^Cover of /, ''),
      // ASMR Online のカバー（Quasar の q-img）は <img> でなく role="img" の枠に作品名を持つ
      a.querySelector('[role="img"]')?.getAttribute('aria-label')?.replace(/^Cover of /, ''),
      ...inBox('h1, h2, h3'), ...inBox('.title, .lillie, .caption'), // hitomi.la の絵のリンクも .lillie（中は空白だけ）なので、見出しを先に見る
      a.textContent,
    ];
    for (const t of found) { const name = (t || '').replace(/\s+/g, ' ').trim(); if (name) return name.slice(0, 200); }
    return '';
  };


  // ───── サムネイルの URL（ダウンロード一覧に表示するため、押した時点で見えている画像を送る） ─────
  const absUrl = (s) => { if (!s) return ''; try { const u = new URL(s, location.href); return /^https?:$/.test(u.protocol) ? u.href.slice(0, 2000) : ''; } catch { return ''; } };
  function thumbOf(a) {
    // hitomi.la は <picture> の WebP を優先（AVIF は Windows で表示できないことがあるため）
    const webp = a.querySelector('picture source[type="image/webp"]');
    const set = webp && (webp.getAttribute('srcset') || webp.getAttribute('data-srcset'));
    if (set) { const u = absUrl(set.split(',')[0].trim().split(/\s+/)[0]); if (u) return u; }
    const img = rowOf(a)?.querySelector('.glthumb img, .gl3t img, .gl1e img') || [...a.querySelectorAll('img')].find((i) => !i.closest('.post-card__footer'));   // Pawchive の絵のない投稿には、下の段の小さい印（patreon.png）だけがある
    if (!img) {
      // ASMR Online のカバー（q-img）は背景の画像
      const bg = a.querySelector('[role="img"] [style*="background-image"]')?.style.backgroundImage.match(/url\(["']?([^"')]+)["']?\)/);
      return bg ? absUrl(bg[1]) : '';
    }
    // data-rd-src は Rule34Video の、まだ見えていない絵（src は透明の絵のまま）
    for (const s of [img.getAttribute('data-original'), img.getAttribute('data-src'), img.getAttribute('data-rd-src'), img.getAttribute('data-rd-jpg'), img.getAttribute('src'), img.currentSrc]) {
      if (s && !s.startsWith('data:')) { const u = absUrl(s); if (u) return u; }
    }
    return '';
  }
  // Rule34Video の、乗せたときに流れる短い動画
  const previewOf = (a) => { const s = a.querySelector('[data-preview]')?.getAttribute('data-preview'); return s ? absUrl(s) : ''; };
  // 再生時間（rule34video は絵に重ねた .time。2026-12-18 ユーザー「再生時間をだして」）
  const timeOf = (a) => { const t = ((a.querySelector('.time') || a.closest('.item')?.querySelector('.time'))?.textContent || '').trim(); return /^\d{1,3}(:\d{2}){1,2}$/.test(t) ? t : ''; };
  // 作者（hitomi.la の一覧の作家。いなければサークル）
  const authorOf = (a) => {
    if (cfg.source === 'nhentai') {
      // 題名の「[サークル (作者)]」から（作者がなければサークル）
      const by = rawTitleOf(a).match(/^(?:\s*\([^()]*\))*\s*\[([^\[\]]*)\]/)?.[1] || '';
      return (by.match(/\(([^()]*)\)\s*$/)?.[1] || by).split(/\s*,\s*/).filter(Boolean).join('・').slice(0, 200);
    }
    if (onEHentai) {
      // 作者のタグ（「artist:名前」。いなければサークル）。タグの出ない並べ方では空のまま（hitomi.la の記録から分かる）
      for (const kind of ['artist:', 'group:']) {
        const names = [...(rowOf(a)?.querySelectorAll(`[title^="${kind}"]`) || [])].map((e) => e.title.slice(kind.length).trim()).filter(Boolean);
        if (names.length) return [...new Set(names)].join('・').slice(0, 200);
      }
      return '';
    }
    if (cfg.source !== 'hitomi') return '';
    const box = a.closest('.gallery-content > div');
    for (const kind of ['artist', 'group']) {
      const names = [...(box?.querySelectorAll(`a[href*="/${kind}/"]`) || [])].map((e) => e.textContent.replace(/\s+/g, ' ').trim()).filter(Boolean);
      if (names.length) return [...new Set(names)].join('・').slice(0, 200);
    }
    return '';
  };
  // 投稿した日時（Pawchive のカードの下の段「2026-12-30 15:04:05」と、e-hentai の表の「2026-12-30 15:04」）
  const postedOf = (a) => rowOf(a)?.querySelector('[id^="posted_"]')?.textContent.trim() || (cfg.source === 'pawchive' && (a.closest('article') || a).querySelector('time[datetime]')?.getAttribute('datetime')) || '';
  function withThumb(id) {
    let thumb = '';
    if (id === pageId) thumb = absUrl(document.querySelector('meta[property="og:image"]')?.content || '');
    if (!thumb && onEHentai && id === pageId) thumb = absUrl(document.querySelector('#gd1 div')?.style.backgroundImage.match(/url\(["']?([^"')]+)["']?\)/)?.[1]);
    if (!thumb) for (const [a, e] of entries) if (e.id === id && a.isConnected) { thumb = thumbOf(a); if (thumb) break; }
    return { ...known[id], thumb };
  }
  // ───── スタイル ─────
  // サイトのCSS（overflow や重なり順）の影響を受けないよう、ボタンはページとは別の固定レイヤーに描き、
  // サムネイルの位置に合わせて並べる。サイトのDOMには「隠す」「薄く表示」用のクラスだけを付ける。
  const PAGE_STYLE = `
  .md-gone { display: none !important; }
  .md-dim img, .md-dim video, .md-dim [role="img"] { opacity: .35 !important; filter: grayscale(1) !important; transition: opacity .2s; }
  .md-dim:hover img, .md-dim:hover video, .md-dim:hover [role="img"] { opacity: .9 !important; filter: none !important; }`;
  // ↑ ASMR Online のカバー（Quasar の q-img）は <img> でなく、role="img" の枠の背景の画像なので、枠ごと薄くする（2026-11-12 ユーザー報告「網掛がかからない」）

  // MediaShelf の配色（2026-11-12 から）：暗い地（#1C1C1E）に白い文字、青を差し色。保存済みは緑（#30D158）。
  // ふだんは丸い ↓ だけにして絵を見やすくし、絵に乗せると「保存」の札になる（2026-12-16）
  const LAYER_STYLE = `
  * { box-sizing: border-box; }
  .ov { position: absolute; left: 0; top: 0; pointer-events: none; font: 700 13px/1 "Yu Gothic UI", "Segoe UI", sans-serif; color: #FFFFFF; }
  .ov[hidden] { display: none; }
  .btn { pointer-events: auto; position: absolute; cursor: pointer; border: 1px solid transparent; color: #FFFFFF;
    display: inline-flex; align-items: center; justify-content: center; font: inherit; white-space: nowrap;
    box-shadow: 0 2px 10px rgba(0,0,0,.4); transition: background-color .12s, color .12s, border-color .12s; }
  .btn svg { width: 16px; height: 16px; flex: none; overflow: visible; }
  .dl { top: 7px; right: 7px; height: 31px; min-width: 31px; padding: 0 6.5px; border-radius: 16px; background: rgba(28,28,30,.78); }
  .dl .t, .dl .x { overflow: hidden; }
  .dl .t { max-width: 0; opacity: 0; transition: max-width .15s ease-out, opacity .12s, margin .15s ease-out; }
  .dl .x { display: none; margin: 0 4px 0 5px; }
  .ov.hover .dl .t, .ov:hover .dl .t, .dl.named .t { max-width: 160px; margin: 0 4px 0 5px; opacity: 1; }
  .ov.hover .dl, .ov:hover .dl { background: #0071E3; }
  .dl:hover { background: #0A84FF !important; }
  .dl.busy { background: #0071E3; }
  /* 保存中・待機中にもう一度押すと取りやめる（押し間違いを戻せるように。2026-12-16） */
  .dl.busy.armed:hover { background: #48484A !important; }
  .dl.busy.armed:hover .t, .dl.busy.armed:hover svg { display: none; }
  .dl.busy.armed:hover .x { display: inline; }
  .dl.saved, .dl.saved:hover { background: rgba(28,28,30,.92) !important; border-color: #30D158; color: #30D158;${cfg.again ? '' : ' cursor: default;'} }
  .ov .dl.fail { background: #D70015 !important; }
  .ov .dl.stop { background: #8A5300 !important; }
  .dl.just .ck { stroke-dasharray: 20; stroke-dashoffset: 20; animation: md-draw .3s ease-out .05s forwards; }
  @keyframes md-draw { to { stroke-dashoffset: 0; } }
  .ub { top: 0; left: 0; height: 24px; padding: 0 10px 0 8px; gap: 5px; border-radius: 12px; font-size: 12px; background: #0071E3; }
  .ub:hover { background: #0A84FF; }
  .ub[hidden] { display: none; }
  .ub svg { width: 13px; height: 13px; }
  .badge { position: absolute; left: 7px; bottom: 9px; padding: 6px 10px; border-radius: 999px; background: rgba(28,28,30,.88); display: none; }
  .badge.show { display: inline-block; }
  .prog { position: absolute; left: 0; right: 0; bottom: 0; height: 5px; background: rgba(28,28,30,.55); display: none; }
  .prog i { display: block; height: 100%; width: 0; background: #64B5FF; transition: width .4s ease-out; }
  .ov.busy .prog { display: block; }
  @media (prefers-reduced-motion: reduce) { * { animation: none !important; transition: none !important; } .dl.just .ck { stroke-dashoffset: 0; } }`;

  // アプリの画面のアイコン（Segoe Fluent Icons の ↓ と ✓）に合わせた形（2026-11-15 ユーザー希望「全ての画面でボタンのUIを統一」）
  const STROKE = 'fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round"';
  const ICON = {
    dl: `<svg viewBox="0 0 24 24"><path d="M12 4V15.5M7 10.5L12 15.5L17 10.5M5 20H19" ${STROKE}/></svg>`,
    saved: `<svg viewBox="0 0 24 24"><path class="ck" d="M5 12.5L9.5 17L19 7.5" ${STROKE} stroke-width="2.2"/></svg>`,
  };
  const DL_LABEL = cfg.dlLabel || '保存';
  const DL_HINT = cfg.dlHint || DL_LABEL;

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

  // ───── 保存・取りやめ（サムネイルのボタンと、アプリの帯の「この作品を保存」で同じ） ─────
  const pressedAt = Object.create(null);   // id -> 押した時刻（ダブルクリックの 2 回目で取りやめにしない・入れ直さない）
  const isBusy = (st) => !!(st && (st.q || st.p != null));
  function press(id) {
    if (!known[id] || Date.now() - (pressedAt[id] || 0) < 800) return;
    const st = state[id];
    if (isBusy(st)) { pressedAt[id] = Date.now(); kept.delete(id); send({ type: 'cancel', items: [known[id]] }); return; }
    if (st && st.s && !cfg.again) return;
    pressedAt[id] = Date.now();
    kept.add(id);
    send({ type: 'download', items: [withThumb(id)] });
  }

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
    ov.innerHTML = '<span class="badge">確認済み</span><button class="btn dl armed"></button><div class="prog"><i></i></div>';
    const dl = ov.querySelector('.dl');
    // 押した直後は「待機中」を見せ、1 度離れてから乗せると「取りやめる」に変わる
    swallow(dl, () => { if (!isBusy(state[id])) dl.classList.remove('armed'); press(id); });
    dl.addEventListener('mouseleave', () => dl.classList.add('armed'));
    a.addEventListener('mouseenter', () => ov.classList.add('hover'));
    a.addEventListener('mouseleave', () => ov.classList.remove('hover'));
    ensureLayer().cards.appendChild(ov);
    entries.set(a, { id, ov });
    draw(a, entries.get(a));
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
  const ours = (n) => n === layer?.host || n === note?.host;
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

  function draw(a, { id, ov }) {
    const st = state[id] || {};
    const busy = isBusy(st);
    // 保存済みは、設定に関係なく、この画面で保存したものもすぐ灰色にする（2026-12-19 ユーザー「全てのサイトで保存済みは出さないか、灰色に」）
    a.classList.toggle('md-dim', !busy && (!!st.s || (!kept.has(id) && (seen.has(id) || done.has(id)) && (cfg.canHide || hide))));
    ov.classList.toggle('busy', busy);
    ov.querySelector('.badge').classList.toggle('show', (seen.has(id) || done.has(id)) && !!st.r && !st.s && !busy && !st.f && !st.x);
    const [text, cls] = st.s ? ['保存済み', 'saved'] : st.x ? ['それでも保存', 'stop'] : st.f ? ['もう一度', 'fail']
      : st.p != null ? [st.p >= 0 ? `${st.p}%` : '保存中', 'busy'] : st.q ? ['待機中', 'busy'] : [DL_LABEL, ''];
    const dl = ov.querySelector('.dl');
    // この画面で保存中→保存済みに変わった瞬間だけ ✓ を描く動きを付ける
    // （ページを開いた時点で保存済みのものは、まとめて動くとうるさいので動かさない）
    const just = !!st.s && ov.dataset.wasBusy === '1';
    ov.dataset.wasBusy = busy ? '1' : st.s ? '0' : (ov.dataset.wasBusy || '0');
    const key = `${cls}|${text}|${just}`;
    if (dl.dataset.key !== key) {   // 進捗の数字が変わらない限り描き直さない（動きを途中で切らないため）
      dl.dataset.key = key;
      dl.className = 'btn dl' + (cls ? ` named ${cls}` : '') + (just ? ' just' : '') + (dl.classList.contains('armed') ? ' armed' : '');
      dl.innerHTML = (st.s ? ICON.saved : ICON.dl) + `<span class="t">${text}</span>` + (busy ? '<span class="x">取りやめる</span>' : '');
      dl.title = st.s ? 'この作品は保存済みです' + (cfg.again ? '。押すと、手元のものと比べて、もう一度保存するか選べます' : '') : busy ? 'もう一度押すと、保存を取りやめます' : st.x ? `${st.x}。押すと、それでも保存します` : st.f ? '保存できませんでした。押すと、もう一度保存します' : DL_HINT;
    }
    ov.querySelector('.prog i').style.width = st.p > 0 ? `${st.p}%` : '0';
  }
  // only：その ID だけ描き直す（なければ全部）
  function render(only) {
    for (const [a, e] of entries) if (!only || only.has(e.id)) draw(a, e);
    queueLayout();
  }
  const shownIds = () => [...new Set([...entries].filter(([a]) => a.isConnected).map(([, e]) => e.id))];

  // ───── もう見た作品を隠す（2026-12-16） ─────
  // 「見た」は、この画面を開いたときにもう確認済み・保存済みだったもの。この画面で保存したもの（kept）は隠さずに残し（届いたら灰色）、
  // この画面で「見終わった」にしたもの（done）は、並びが動かないように薄くするだけにする。
  const seen = new Set(), judged = new Set(), kept = new Set(), done = new Set();
  let hide = cfg.hide !== false;   // 隠せるサイトでは隠す・隠せないサイトでは薄くする
  let reveal = false;              // このページだけ、隠したものを出す
  const openedAsItem = !!pageId;   // 作品のページ（関連の作品が並ぶ）を直接開いたときは、隠さず薄くする
  const gone = new Set();          // 隠している入れ物
  const MIXED = '*';

  // 作品ひとつだけを含む、いちばん大きい入れ物。ほかの作品の入れ物と並んでいなければ null（隠すと、見出しなどまで消えるため）
  function boxOf(a, id, owner) {
    let box = a;
    while (box.parentElement && owner.get(box.parentElement) === id) box = box.parentElement;
    const list = box.parentElement;
    if (!list || owner.get(list) !== MIXED) return null;
    for (const other of list.children) {
      const own = owner.get(other);
      if (other !== box && other.tagName === box.tagName && own !== undefined && own !== MIXED && own !== id) return box;
    }
    return null;
  }

  function applyHide() {
    const boxes = new Map();   // 入れ物 -> 作品
    let left = 0;              // 見えたまま残る作品
    if (cfg.canHide && !openedAsItem) {
      const owner = new Map();   // ページの要素 -> 中にある作品（2 つ以上なら MIXED）
      for (const [a, { id }] of entries) {
        if (!a.isConnected) continue;
        for (let n = a; n && n !== document.body && n !== document.documentElement; n = n.parentElement) {
          const own = owner.get(n);
          if (own === id || own === MIXED) break;   // ここから上は、もう印が付いている
          owner.set(n, own === undefined ? id : MIXED);
        }
      }
      for (const [a, { id }] of entries) {
        if (!a.isConnected) continue;
        const box = seen.has(id) && !kept.has(id) && !isBusy(state[id]) ? boxOf(a, id, owner) : null;
        if (box) boxes.set(box, id); else left++;
      }
    }
    const hiding = hide && !reveal;
    let changed = false;
    for (const b of [...gone]) if (!hiding || !boxes.has(b)) { b.classList.remove('md-gone'); gone.delete(b); changed = true; }
    if (hiding) for (const b of boxes.keys()) {
      if (!gone.has(b)) { gone.add(b); changed = true; }
      if (!b.classList.contains('md-gone')) b.classList.add('md-gone');
    }
    updateNote(hiding && left === 0 ? new Set(boxes.values()).size : 0);
    if (!changed) return;
    queueLayout();
    // 上に詰まって見えるようになった絵を、サイトの遅れて読む仕組みに読ませる
    requestAnimationFrame(() => { for (const t of [window, document]) t.dispatchEvent(new Event('scroll')); window.dispatchEvent(new Event('resize')); });
  }

  // 全部隠れたときは、空のままにせず、そのことを書く
  let note = null;
  function updateNote(count) {
    const first = count > 0 ? [...gone].find((b) => b.isConnected) : null;
    if (!first) { note?.host.remove(); note = null; return; }
    if (!note) {
      const host = document.createElement('div');
      host.style.cssText = 'display:block;width:100%;grid-column:1/-1;flex:0 0 100%;margin:24px 0;';
      const root = host.attachShadow({ mode: 'open' });
      root.innerHTML = `<style>
        div { box-sizing: border-box; max-width: 560px; margin: 0 auto; padding: 18px 20px; border: 1px solid rgba(255,255,255,.18); border-radius: 14px; background: #2A2A2D; color: #FFFFFF;
          display: flex; align-items: center; justify-content: center; gap: 16px; font: 14px/1.5 "Yu Gothic UI", "Segoe UI", sans-serif; }
        button { flex: none; height: 34px; padding: 0 18px; border: 0; border-radius: 10px; background: #434349; color: #FFFFFF; font: 700 14px/1 "Yu Gothic UI", "Segoe UI", sans-serif; cursor: pointer; }
        button:hover { background: #55555B; }</style><div><span></span><button>出す</button></div>`;
      swallow(root.querySelector('button'), () => { reveal = true; render(); applyHide(); });
      note = { host, text: root.querySelector('span') };
    }
    note.text.textContent = `このページの作品は、もう全部見ています（${count}件を隠しています）`;
    if (note.host.nextSibling !== first) first.parentNode.insertBefore(note.host, first);
  }

  // X：動画付きの投稿（article）を探し、投稿の日時リンク（/ユーザー名/status/ID）から作品IDを取って、動画の枠にボタンを付ける。
  // 引用された投稿の動画は、引用元の投稿として扱わないよう、その動画に一番近い article の日時リンクを使う。
  // 画像の投稿と、「メディア」のページの並びは、1 枚目へのリンク（/status/ID/photo/1・/video/1）に付ける。保存するのは、その投稿の全部。
  function scanX(fresh) {
    for (const a of document.querySelectorAll('a[href*="/status/"][href$="/photo/1"], a[href*="/status/"][href$="/video/1"]')) {
      const id = a.querySelector('img') && idOf(a.getAttribute('href'));
      if (!id) continue;
      if (!known[id]) {
        const text = a.closest('article')?.querySelector('[data-testid="tweetText"]')?.textContent || '';
        known[id] = { id, url: a.href, title: `@${a.getAttribute('href').split('/').at(-5)} ${text.replace(/\s+/g, ' ').trim().slice(0, 150)}`.trim() };
        fresh.push(known[id]);
      }
      decorate(a, id);
    }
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

  // Misskey：画像か動画のあるノート（article）を、日時のリンク（/notes/ID）で見つけ、いちばん初めの絵にボタンを付ける。保存するのは、そのノートの全部。
  // 絵の枠の名前（class）は版ごとに変わるので使わず、大きさで見分ける（アイコンと絵文字は小さい）
  function scanMisskey(fresh) {
    for (const article of document.querySelectorAll('article')) {
      const link = [...article.querySelectorAll('a[href*="/notes/"]')].find((a) => a.querySelector('time') && a.closest('article') === article);
      const id = link && idOf(link.getAttribute('href'));
      if (!id) continue;
      const picture = [...article.querySelectorAll('img, video')].find((m) => !m.closest('header, a[href^="/@"]') && m.closest('article') === article && m.getBoundingClientRect().width >= 100);
      const box = picture?.closest('[title]') || picture?.parentElement;
      if (!box || box.contains(link)) continue;
      if (!known[id]) {
        const user = article.querySelector('header a[href^="/@"], a[href^="/@"]')?.getAttribute('href').slice(1) || '';
        known[id] = { id, url: new URL(link.getAttribute('href'), location.href).href, title: user || id };
        fresh.push(known[id]);
      }
      decorate(box, id);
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

  // BOOTH のライブラリ（買った商品・もらったギフト）：1 つの商品の欄ごとに 1 つ。中身（ショップ・ファイル）もアプリに送る（保存はその記録から始める）
  let sentCards = '';
  function scanBooth(fresh) {
    if (!pageUser || !cfg.cards || document.readyState === 'loading') return;
    const found = cfg.cards();
    const cards = found.map(({ el, ...card }) => card);
    const json = JSON.stringify(cards);
    if (cards.length && json !== sentCards) { sentCards = json; send({ type: 'booth', cards }); }
    for (const { el, id, title, thumb } of found) {
      if (!known[id]) { known[id] = { id, url: `https://booth.pm/ja/items/${id}`, title, thumb }; fresh.push(known[id]); }
      decorate(el, id);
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
  let pageUserLink = null;         // 作品ページで見つけたユーザー（アプリの帯にも出す）
  function scanUsers() {
    pageUserLink = null;
    if (!userRe || !pageId) return;   // 一覧のページではユーザーのリンクが並びすぎるので、作品ページだけ
    if (cfg.mode === 'x') {   // 返信した人のリンクが並ぶので、投稿した人（URL の名前）だけ
      const url = userUrlOf('/' + location.pathname.split('/')[1]);
      if (url) pageUserLink = { url, name: '@' + location.pathname.split('/')[1] };
      return;
    }
    if (cfg.mode === 'misskey') return;
    const listed = new Set([...userEntries.values()].map((e) => e.url));
    for (const a of document.querySelectorAll('a[href]')) {
      const url = userUrlOf(a.getAttribute('href'));
      if (!url || a.closest('[data-md-id]')) continue;
      const name = userName(a);
      // アプリの帯には作者（rule34video は /models/、e-hentai は artist:）を優先して1人出す
      const isAuthor = (u) => /\/(?:models\/|tag\/artist:)/.test(u);
      if (!pageUserLink || (isAuthor(url) && !isAuthor(pageUserLink.url))) pageUserLink = { url, name };
      if (userEntries.has(a) || listed.has(url)) continue;
      listed.add(url);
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
      el.style.transform = `translate(${Math.round(x)}px, ${Math.round(r.top + r.height / 2 - 12)}px)`;
    }
  }

  // ───── 次のページ（「続きを読む」） ─────
  // 見つけ方は、作者の作品を全部集めるとき（BulkCollect.CollectScript）と同じ順に、URL のページ番号を足したもの
  const PAGER = '.pagination, .page-container, .pager, .paginator, .pagination-holder, [class*="paginat" i], [id*="paginat" i], nav';
  const textOf = (e) => (e.textContent || e.getAttribute('aria-label') || e.getAttribute('title') || '').replace(/\s+/g, ' ').trim();
  const numberOf = (text) => /^\d{1,6}$/.test(text) ? parseInt(text, 10) : 0;
  function pageNumber(u) {
    if (cfg.source === 'pawchive') return Math.floor((parseInt(u.searchParams.get('o') || '0', 10) || 0) / 50) + 1;   // 50 件ずつ
    for (const k of ['page', 'p', 'from']) { const n = numberOf(u.searchParams.get(k) || ''); if (n) return n; }
    // rule34video は /latest-updates/2/・/search/言葉/2/ のように最後の区切り（/members/123/・/search/2024/ の数字はページではない）
    const m = cfg.source === 'rule34video' && u.pathname.match(/^\/(?:latest-updates|[^/]+(?:\/[^/]+)+)\/(\d{1,5})\/?$/);
    return m ? parseInt(m[1], 10) || 1 : 1;
  }
  function findNext() {
    if (cfg.mode === 'x' || cfg.mode === 'misskey' || pageId) return null;
    const mark = document.querySelector('.pagination .active, .pagination .current, .page-container .active, .pager .active, .pagination-holder .page-current, li.page-current, [aria-current="page"]');
    const at = (mark && numberOf(textOf(mark))) || pageNumber(new URL(location.href));
    const inPager = (e) => !!e.closest(PAGER);
    const links = [...document.querySelectorAll('a[href], button, [data-action="ajax"]')].filter((e) => e.getClientRects().length > 0);
    const el = document.querySelector(onEHentai ? 'a#dnext, a#unext' : 'a[rel~="next"], link[rel~="next"]')
      || links.find((e) => e.tagName === 'A' && /(?:^|\s)next(?:\s|$)/i.test(e.className))
      || document.querySelector('.next > a, li.next a, .pagination-next a, a.pagination-next')
      || links.find((e) => inPager(e) && /^(?:next|next page|次へ|次|次のページ|›|»|>|→)$/i.test(textOf(e)))
      || links.find((e) => inPager(e) && numberOf(textOf(e)) === at + 1);
    if (!el || el.disabled || el.closest('.disabled, [aria-disabled="true"]')) return null;
    const href = el.getAttribute('href') || '';
    const url = href && !/^(?:#|javascript:)/i.test(href) ? absUrl(href) : '';
    if (url && !hostRe.test(new URL(url).hostname)) return null;
    // ページを読み直さずに一覧だけを入れ替えるもの（rule34video の data-action="ajax"）は、サイトのリンクを押す
    const click = el.getAttribute('data-action') === 'ajax' || !url || url.split('#')[0] === location.href.split('#')[0];
    return { el, url, click, number: at + 1 };
  }
  let topWhenChanged = 0;
  function goNext() {
    const next = findNext();
    if (!next) return;
    if (!next.click) { location.assign(next.url); return; }
    topWhenChanged = Date.now() + 15000;   // 一覧が入れ替わったら、上から見せる
    next.el.click();
  }

  // 読み込みの途中のページで、閉じタグまで届いた要素か（題名や絵が届く前のリンクを、先に拾わないように）
  const complete = (n) => {
    if (document.readyState !== 'loading') return true;
    for (; n && n !== document.documentElement; n = n.parentNode) if (n.nextSibling) return true;
    return false;
  };
  let lastShown = '', scannedAt = 0, askedAt = 0, nextNumber = 0;
  function scan() {
    scannedAt = Date.now();
    checkUrl();
    scanUsers();
    const fresh = [];
    if (cfg.mode === 'x') scanX(fresh);
    if (cfg.mode === 'dlsite') scanDlsite(fresh);
    if (cfg.mode === 'misskey') scanMisskey(fresh);
    if (cfg.mode === 'booth') scanBooth(fresh);
    if (cfg.mode !== 'x') for (const a of document.querySelectorAll('a[href]')) {
      // 画像のない投稿カード（Pawchive の article.post-card）も対象にする
      // ASMR Online のカバー（Quasar の q-img）は <img> でなく role="img" の枠
      // 付け済みかは印（data-md-id）でなくボタンの記録で見る（ページを移って戻ると、サイトが印の残った前の要素を付け直すことがある）
      // e-hentai の表の形では、絵のリンクがないので、題名のリンクに付ける
      if (entries.has(a) || !(a.querySelector(cfg.source === 'asmrone' ? 'img, [role="img"]' : 'img, picture, video') || a.closest('article.post-card')
        || a.querySelector('.glink') && !rowOf(a)?.querySelector('.gl3t a, .gl1e a'))) continue;
      // ASMR Online のカバーはリンクが二重（<a><a>カバー</a></a>）なので、内側のリンクにだけ付ける
      if (cfg.source === 'asmrone' && a.querySelector('a[href]')) continue;
      const id = idOf(a.getAttribute('href'));
      if (!id || !complete(a)) continue;
      if (cfg.source === 'nhentai' && /^\/g\/\d+\/\d/.test(new URL(a.href).pathname)) continue;   // 作品のページに並ぶ、中のページ
      if (!known[id]) { known[id] = { id, url: a.href, title: titleOf(a) }; fresh.push(known[id]); }
      decorate(a, id);
    }
    if (pageId && !known[pageId] && document.readyState !== 'loading') {
      const named = (cfg.source === 'nhentai' || onEHentai) && ['h2.title, #gj', 'h1.title, #gn'].flatMap((s) => [...document.querySelectorAll(s)]).map((e) => e.textContent.replace(/\s+/g, ' ').trim()).find(Boolean);
      known[pageId] = { id: pageId, url: location.href, title: named ? cleanTitle(named).slice(0, 200) : document.title };
      fresh.push(known[pageId]);
    }
    if (fresh.length) { askedAt = Date.now(); send({ type: 'scan', items: fresh }); }
    const shown = shownIds().join(' ');
    if (shown !== lastShown) {
      lastShown = shown;
      if (Date.now() < topWhenChanged) { topWhenChanged = 0; scrollTo({ top: 0 }); }
    }
    nextNumber = findNext()?.number || 0;
    sendList();
    applyHide();
    queueLayout();
    updateBar();
  }

  // ───── アプリが自分で並べる一覧（cfg.list。Rule34Video・hitomi.la・nhentai・e-hentai・Pawchive） ─────
  // 並んでいる作品を、ページの並びの順に送る。中身が変わらなければ送らない
  let lastList = '';
  function sendList() {
    if (!cfg.list || pageId || document.readyState === 'loading') return;
    const rows = new Map();
    const links = [...entries].filter(([a]) => a.isConnected).sort(([a], [b]) => a.compareDocumentPosition(b) & Node.DOCUMENT_POSITION_FOLLOWING ? -1 : 1);
    for (const [a, { id }] of links) {
      if (!known[id].title) known[id].title = titleOf(a); // 読み取ったときは、題名がまだ出ていなかった
      const row = rows.get(id) || { ...known[id], thumb: '', preview: '', time: '', author: '', posted: '' };
      if (!row.thumb) row.thumb = thumbOf(a);
      if (!row.preview) row.preview = previewOf(a);
      if (!row.time) row.time = timeOf(a);
      if (!row.author) row.author = authorOf(a);
      if (!row.posted) row.posted = postedOf(a);
      rows.set(id, row);
    }
    if (!rows.size) return;
    const items = [...rows.values()], json = JSON.stringify(items);
    if (json === lastList) return;
    lastList = json;
    send({ type: 'list', items });
  }

  // ───── アプリの帯（2026-11-12 から、ページの下ではなくアプリの側に出す。ここは中身を送り、押されたら動く） ─────
  let lastBar = '';
  const barActions = {
    item: () => pageId && press(pageId),
    bulk: () => {
      if (pageUser) send({ type: 'bulk', url: pageUser,
        name: (document.querySelector('h1, .user-header__name, [itemprop="name"]')?.textContent || '').replace(/\s+/g, ' ').trim().slice(0, 80) });
      else if (pageUserLink) send({ type: 'bulk', url: pageUserLink.url, name: pageUserLink.name });
    },
    // 見終わった：いま並んでいる作品（隠しているものも）を全部送る。次に何をするかはアプリが決める
    finish: () => {
      const ids = shownIds().filter((id) => known[id]);
      for (const id of ids) done.add(id);
      send({ type: 'confirm', shown: ids.map((id) => known[id]) });
      render();
    },
    'go-next': goNext,
    refresh: () => { lastBar = ''; updateBar(); },
  };

  /** サイト自身の期間のリンク（Pawchive の人気の投稿）。アプリの絞り込みは、これがあれば同じ所へ移る */
  const periodLinks = () => cfg.source !== 'pawchive' ? [] : [...document.querySelectorAll('a[href*="period="]')]
    .map((a) => { const url = absUrl(a.getAttribute('href')); return [url && new URL(url).searchParams.get('period') || '', url]; })
    .filter(([value, url]) => value && hostRe.test(new URL(url).hostname)).slice(0, 20);

  function updateBar() {
    if (document.readyState === 'loading') return;
    const ids = shownIds();
    // 確認済みかどうかがまだ届いていないうちは、数を送らない（「未確認 24件」が一瞬出てから減るのを防ぐ。届かなければ 0.4 秒で送る）
    const wait = askedAt + 400 - Date.now();
    if (wait > 0 && ids.some((id) => !judged.has(id))) { setTimeout(updateBar, wait + 10); return; }
    const own = pageId ? state[pageId] || {} : null;
    const bar = {
      type: 'bar',
      kind: pageId ? 'item' : pageUser ? 'creator' : ids.length ? 'list' : 'none',
      shown: ids.length,
      fresh: ids.filter((id) => !(state[id] && (state[id].r || state[id].s))).length,
      seen: ids.filter((id) => seen.has(id) && !kept.has(id)).length,
      item: !own ? '' : own.s ? 'saved' : own.x ? 'stopped' : own.f ? 'failed' : own.p != null ? 'busy' : own.q ? 'queued' : 'none',
      percent: own && own.p != null ? own.p : -1,
      bulk: cfg.mode === 'booth' ? (pageUser ? 'ライブラリ' : '') : pageUser ? 'このユーザー' : pageUserLink ? (pageUserLink.name || 'このユーザー').slice(0, 40) : '',
      next: nextNumber,
      offers: periodLinks(),
    };
    // 一覧を読み込んだあとに並べるサイト（hitomi.la）で、並ぶ前に「何もないページ」と送らない
    const early = 1500 - performance.now();
    if (bar.kind === 'none' && early > 0) { setTimeout(updateBar, early + 10); return; }
    const json = JSON.stringify(bar);
    if (json === lastBar) return;
    lastBar = json;
    send(bar);
  }

  // ───── ホストからの状態通知 ─────
  try {
    window.chrome.webview.addEventListener('message', (e) => {
      const msg = typeof e.data === 'string' ? JSON.parse(e.data) : e.data;
      if (!msg) return;
      if (msg.type === 'bar-action') { barActions[msg.action]?.(); return; }
      if (msg.type !== 'state' && msg.type !== 'mode') return;
      const turned = typeof msg.hide === 'boolean' && msg.hide !== hide;
      if (turned) { hide = msg.hide; reveal = false; }
      const ids = new Set(Object.keys(msg.items || {}));
      for (const id of ids) {
        const st = state[id] = msg.items[id];
        if (judged.has(id)) continue;
        judged.add(id);
        if ((st.r || st.s) && !isBusy(st)) seen.add(id);
      }
      render(turned ? null : ids);
      applyHide();
      updateBar();
    });
  } catch { }

  function start() {
    const sheet = new CSSStyleSheet();
    sheet.replaceSync(PAGE_STYLE);
    document.adoptedStyleSheets = [...document.adoptedStyleSheets, sheet];
    addEventListener('scroll', queueLayout, { capture: true, passive: true });
    addEventListener('resize', queueLayout, { passive: true });
    // 画像の遅延読み込みなどでサムネイルの位置が変わったとき。2026-11-17: 隠れているあいだ（ほかのタブ・画面を見ている）は見ない
    setInterval(() => { if (document.hidden) return; if (checkUrl()) scan(); else queueLayout(); }, 400);
    // 「戻る」で前のページがそのまま出てきたとき（読み直しではないので、この続きが動く）は、状態を読み直す
    addEventListener('pageshow', (e) => {
      if (!e.persisted) return;
      lastBar = lastList = '';
      const all = Object.values(known);
      if (all.length) send({ type: 'scan', items: all });
      scan();
    });
    let timer = 0, due = 0;
    const queueScan = (wait) => {
      const at = Math.max(Date.now() + wait, scannedAt + 120);
      if (timer && due <= at) return;
      clearTimeout(timer);
      due = at;
      timer = setTimeout(() => { timer = 0; scan(); }, at - Date.now());
    };
    const hasLink = (n) => n.nodeType === 1 && (n.tagName === 'A' || !!n.querySelector('a[href]'));
    new MutationObserver((records) => {
      // 自分のレイヤーの追加だけなら無視する（シャドウDOM内の変化はそもそも通知されない）
      if (records.every((r) => [...r.addedNodes, ...r.removedNodes].length > 0 && [...r.addedNodes, ...r.removedNodes].every(ours))) return;
      // 作品のリンクが足されたときは早めに見る（もう見た作品が、出てから消えるのを短くする）
      queueScan(records.some((r) => [...r.addedNodes].some(hasLink)) ? 30 : 250);
    }).observe(document, { childList: true, subtree: true });
    // 読み込みの途中から見始め（上の MutationObserver）、届き終わったら必ず 1 度見る
    if (document.readyState === 'loading') document.addEventListener('DOMContentLoaded', scan, { once: true });
    else scan();
  }
  // スマホの「集める」（SiteReader）が読む一覧（2026-12-17）：見えないブラウザで開いたページから、作品を出てきた順に渡す
  if (cfg.reader) {
    const seen = Object.create(null);   // X は見えなくなった投稿を消すので、見えたときの絵（と作者・投稿日）を覚えておく
    const keepSeen = () => {
      for (const [a, { id }] of entries) {
        if (!a.isConnected) continue;
        const s = seen[id] ??= { thumb: '', author: '', posted: '' };
        s.thumb ||= thumbOf(a) || absUrl(a.querySelector('video')?.getAttribute('poster') || '');
        s.author ||= authorOf(a);
        s.posted ||= postedOf(a);
      }
    };
    window.__mediaDeskRead = () => {
      scan();
      keepSeen();
      return { items: Object.values(known).filter((k) => k.id !== pageId).map((k) => ({ ...k, ...seen[k.id] })), next: !!findNext(), url: location.href };
    };
    window.__mediaDeskMore = () => {
      keepSeen();
      if (findNext()) { goNext(); return 'next'; }
      const before = scrollY;
      scrollTo(0, document.documentElement.scrollHeight);
      return scrollY > before + 40 ? 'scroll' : 'end';
    };
  }
  start();
})();
