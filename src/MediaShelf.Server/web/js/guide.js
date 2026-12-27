// MediaShelf Go の「お役立ち情報」（2026-12-23 ユーザー決定「PC とスマホの両方」）：PC が保存したコミケのガイド（入場・日程・企業ブース・持ち物など）を読む。
// #/guide 目次と検索・#/guide/<ページ>?at=<ページの中の場所>・?b=<何番目のかたまり>（探した結果から）
// 会場では電波が弱いので、家にいるときに目次・ページ・絵を端末の「msgo-guide」へ入れておく（絵は sw.js が返す）。サイトへは読みに行かない。
import './sha256.js';
import { wordsOf } from './comike-data.js';
import { after, net, reconnect, request } from './api.js';
import { icon } from './icons.js';
import { find } from './kept.js';
import { applyPendingScroll, esc, setScreen, whyClosed } from './main.js';
import { offlineSupported } from './offline.js';

const CACHE = 'msgo-guide', INDEX = '/api/guide';
const G = { index: null, pages: new Map(), q: '', why: '', saving: null, asked: '' };
const pagePath = (p) => `/api/guide/pages/${encodeURIComponent(p.slug)}?v=${encodeURIComponent(p.version)}`;
const picturePath = (url) => `/api/guide/pictures/${new globalThis.Sha256().update(new TextEncoder().encode(url)).hex().slice(0, 40)}`;

// ---------- 読む・端末に残す ----------
async function kept(path) {
  if (!offlineSupported) return null;
  try { return await (await find(CACHE, path))?.json() ?? null; } catch { return null; }
}
async function keep(path, data) {
  if (!offlineSupported) return;
  try { await (await caches.open(CACHE)).put(path, new Response(JSON.stringify(data), { headers: { 'Content-Type': 'application/json' } })); } catch { /* 空きがない。保存できないだけで、見ることはできる */ }
}
/** 目次。PC に聞けるなら聞き、だめなら端末に保存したもの */
async function loadIndex() {
  G.why = '';
  let data = null;
  if (net.canReadComike) {
    const asked = request('GET', INDEX.slice('/api/'.length)).then((d) => { keep(INDEX, d); return d; });
    asked.catch(() => { /* 待つのをやめたあとの失敗 */ });
    // 保存した目次があれば、PC の返事を長く待たない
    try { data = G.index ? await asked : await Promise.race([asked, after(800, null)]) ?? await kept(INDEX) ?? await asked; } catch (e) { G.why = e.message; }
  }
  G.index = data ?? G.index ?? await kept(INDEX);
  return !!G.index;
}
/** ページ 1 つ。版が同じなら、端末に保存したものを使う。読めなければ null */
async function loadPage(entry) {
  const path = pagePath(entry);
  let page = G.pages.get(path) ?? await kept(path);
  if (!page && net.canReadComike) {
    try { page = await request('GET', path.slice('/api/'.length)); keep(path, page); } catch (e) { G.why = e.message; }
  }
  if (page) G.pages.set(path, page);
  return page;
}
const picturesOf = (blocks) => (blocks ?? []).flatMap((b) => [...(b.image ? [b.image] : []), ...picturesOf(b.blocks)]);

/** 会場で見る分を端末に残す（家にいるとき、イベントの画面を開くと裏で進む。足りない分だけ取る） */
export async function saveGuide() {
  if (!offlineSupported || G.saving || !net.online || !(net.place === 'home' || net.wifiHere)) return;
  if (!G.index && !(await loadIndex())) return;
  const at = JSON.stringify([G.index.checkedAt, ...G.index.pages.map(pagePath)]);   // PC で読み直したら、足りなかった絵をもう一度取る
  if (G.asked === at || G.saving) return;   // この起動で、もう全部入れた
  G.saving = { done: 0, total: 0 };
  let missed = 0;
  try {
    const cache = await caches.open(CACHE), want = new Set([INDEX]);
    for (const entry of G.index.pages) {
      const page = await loadPage(entry);
      if (!page) { missed++; continue; }
      want.add(pagePath(entry));
      for (const url of picturesOf(page.blocks)) want.add(picturePath(url));
    }
    const have = new Set((await cache.keys()).map((r) => { const u = new URL(r.url); return u.pathname + u.search; }));
    const todo = [...want].filter((p) => !have.has(p) && p.includes('/pictures/'));
    G.saving.total = todo.length;
    showState();
    for (const path of todo) {
      try {
        const res = await fetch(path, { credentials: 'same-origin' });
        if (res.ok) await cache.put(path, res);
        else if (res.status !== 404) missed++;   // 404 は、PC にもない絵（あとで PC が読んだら入る）
      } catch { missed++; if (!navigator.onLine) break; }
      G.saving.done++;
      if (G.saving.done % 10 === 0) showState();
    }
    if (!missed) {
      for (const p of have) if (!want.has(p)) await cache.delete(p);   // 前の版
      G.asked = at;
    }
  } catch { /* 次に開いたときに続ける */ } finally { G.saving = null; showState(); }
}

// ---------- 文字 ----------
const runsText = (runs) => (runs ?? []).map((r) => r.text).join('');
const textOf = (b) => [b.mark, runsText(b.runs), b.runs?.length ? '' : b.alt, ...(b.rows ?? []).map((row) => row.map((c) => runsText(c.runs)).join(' ')), ...(b.blocks ?? []).map(textOf)].filter(Boolean).join(' ');
const plain = (s) => s.normalize('NFKC').toLowerCase();
/** 言葉のある所（元の文字の番号の組）。㎏ → kg のように字の数が変わっても、元の字に戻せるように 1 字ずつそろえる */
function spots(chars, words) {
  let p = '';
  const at = [];
  chars.forEach((ch, i) => { const n = plain(ch); p += n; for (let k = 0; k < n.length; k++) at.push(i); });
  const on = new Set();
  for (const w of words) for (let i = p.indexOf(w); i >= 0; i = p.indexOf(w, i + w.length)) for (let k = 0; k < w.length; k++) on.add(at[i + k]);
  return on;
}
/** 言葉に色を付ける */
function lit(text, words) {
  if (!words.length) return esc(text);
  const chars = [...text], on = spots(chars, words);
  let out = '';
  for (let i = 0; i < chars.length;) { let j = i; while (j < chars.length && on.has(j) === on.has(i)) j++; const part = esc(chars.slice(i, j).join('')); out += on.has(i) ? `<mark>${part}</mark>` : part; i = j; }
  return out;
}
/** 見つかった言葉のまわりを切り出す */
function around(text, words) {
  const chars = [...text.replace(/\s+/g, ' ').trim()], first = Math.min(...spots(chars, words)), from = first > 30 && Number.isFinite(first) ? first - 16 : 0;
  return `${from ? '…' : ''}${lit(chars.slice(from, from + 90).join(''), words)}${chars.length > from + 90 ? '…' : ''}`;
}
/** 何の中身か：カードの見出し、なければ手前の見出し */
function titleOf(blocks, n) {
  const b = blocks[n], inside = b.blocks?.find((x) => x.kind === 'h');
  if (inside) return runsText(inside.runs);
  for (let i = b.kind === 'h' ? -1 : n - 1; i >= 0; i--) if (blocks[i].kind === 'h') return runsText(blocks[i].runs);
  return '';
}
const when = (iso) => { if (!iso) return ''; const d = new Date(iso); return `${d.getMonth() + 1}/${d.getDate()} ${d.getHours()}:${String(d.getMinutes()).padStart(2, '0')}`; };
const day = (iso) => (iso ? when(iso).split(' ')[0] : '');

// ---------- 本文 ----------
const web = (url) => /^https?:\/\//.test(url ?? '');
const same = (a, b) => a.replace(/\/$/, '') === b.replace(/\/$/, '');
function runsHtml(runs, words) {
  return (runs ?? []).map((r) => {
    const text = r.bold ? `<b>${lit(r.text, words)}</b>` : lit(r.text, words);
    if (!web(r.url)) return text;
    const [path, anchor = ''] = r.url.split('#'), to = G.index.pages.find((p) => same(p.url, path));
    return to ? `<a href="#/guide/${encodeURIComponent(to.slug)}${anchor ? `?at=${encodeURIComponent(decodeURIComponent(anchor))}` : ''}">${text}</a>`
      : `<a href="${esc(r.url)}" target="_blank" rel="noopener noreferrer">${text}</a>`;
  }).join('');
}
function blockHtml(b, words) {
  const ids = b.ids?.length ? ` data-ids="${esc(b.ids.join(' '))}"` : '', runs = runsHtml(b.runs, words), inner = () => (b.blocks ?? []).map((x) => blockHtml(x, words)).join('');
  const deep = b.level && b.kind !== 'h' ? ` style="margin-left:${b.level * 18}px"` : '';
  switch (b.kind) {
    case 'h': { const tag = `h${Math.min(4, Math.max(2, b.level || 2))}`; return `<${tag}${ids}>${runs}</${tag}>`; }
    case 'li': return `<div class="g-li"${ids}${deep}><span class="m">${esc(b.mark || '・')}</span><span>${runs}</span></div>`;
    case 'note': return `<div class="g-note"${ids}>${runs ? `<p>${runs}</p>` : ''}${inner()}</div>`;
    case 'card': return `<div class="g-card"${ids}>${runs ? `<p>${runs}</p>` : ''}${inner()}</div>`;
    case 'fold': return `<details class="g-fold"${ids}><summary>${icon.chevron(16)}<span>${runs}</span></summary>${inner()}</details>`;
    case 'table': return `<div class="g-table"${ids}><table>${(b.rows ?? []).map((row) => `<tr>${row.map((c) => { const t = c.head ? 'th' : 'td'; return `<${t}${c.across > 1 ? ` colspan="${c.across}"` : ''}${c.down > 1 ? ` rowspan="${c.down}"` : ''}>${runsHtml(c.runs, words)}</${t}>`; }).join('')}</tr>`).join('')}</table></div>`;
    case 'img': { const src = esc(picturePath(b.image)); return `<figure${ids}><a href="${src}" target="_blank" rel="noopener"><img src="${src}" alt="${esc(b.alt ?? '')}" loading="lazy" decoding="async"></a><figcaption>${runs || lit(b.alt ?? '', words)}</figcaption></figure>`; }
    case 'map': return `<a class="btn g-map"${ids} href="${esc(web(b.url) ? b.url : '#/guide')}" target="_blank" rel="noopener noreferrer">${icon.map(20)}<span>${runs || '図'}（元のページで見る）</span></a>`;
    default: return `<p${ids}${deep}>${runs}</p>`;
  }
}

// ---------- 画面 ----------
const onIndex = () => /^#\/guide(\?|$)/.test(location.hash);
function stateText() {
  const i = G.index, parts = [];
  if (G.saving?.total) parts.push(`端末に保存しています（絵 ${G.saving.done} / ${G.saving.total}）`);
  else if (!offlineSupported) parts.push('このアドレスでは端末に保存できません。会場で見るには https://…ts.net のアドレスで開いてください');
  else if (G.asked) parts.push('端末に保存済み。電波がなくても見られます');
  if (i?.checkedAt) {
    const old = Math.floor((Date.now() - Date.parse(i.checkedAt)) / 86_400_000);
    parts.push(old > 0 ? `${old} 日前の内容です。PC の「お役立ち情報」の「読み直す」で新しくできます` : `${when(i.checkedAt)} の内容です`);
  }
  return parts.join('・');
}
function showState() { const el = document.querySelector('.gstate'); if (el) el.textContent = stateText(); }

export async function showGuide(slug, params) {
  if (slug) await showPage(slug, params); else await showIndex();
}

async function showIndex() {
  if (G.index) drawIndex(); else setScreen('<div class="top"><h1>お役立ち情報</h1></div><p class="note">読み込んでいます…</p>');
  const before = JSON.stringify(G.index), ok = await loadIndex();
  if (!onIndex()) return;
  if (!ok) { drawNothing(); return; }
  if (JSON.stringify(G.index) !== before) drawIndex();
  saveGuide();
}

function drawNothing(retry = showIndex, back = false) {
  const away = net.online && !net.canReadComike;
  const el = setScreen(`<div class="top">${back ? backHtml : ''}<h1>お役立ち情報</h1></div><div class="empty">${icon.cloudOff(40)}<h2>${away ? '外出先です' : net.online ? 'まだ読めません' : whyClosed()}</h2>
    <p>${away ? 'この端末には、お役立ち情報をまだ保存していません。PC から読むのに約 1.5 MB を使います（絵は、見えた分だけ別に読みます）。'
      : net.online ? esc(G.why) : 'この端末には、お役立ち情報をまだ保存していません。家の Wi-Fi でつないで一度開くと、会場でも見られます。'}</p>
    <p style="margin-top:16px"><button class="btn ${away ? 'primary' : ''}" data-act="go">${away ? 'モバイル通信で読む' : 'もう一度読む'}</button></p></div>`);
  el.querySelector('[data-act="go"]').addEventListener('click', async () => {
    if (away) net.comikeHere = true; else if (!net.online) await reconnect();
    retry();
  });
}

const row = (p) => `<a class="item" href="#/guide/${encodeURIComponent(p.slug)}"><span class="grow"><b>${esc(p.label)}</b><span class="note ellipsis g-title">${esc(p.title)}</span></span><span class="val">${esc(day(p.updated))}</span>${icon.chevron(16)}</a>`;
function drawIndex() {
  const root = setScreen(`<div class="top"><h1>お役立ち情報</h1></div>
    <p class="note gstate" role="status">${esc(stateText())}</p>
    <label class="search">${icon.search(20)}<input type="search" placeholder="作品・企業・人の名前、持ち物など" value="${esc(G.q)}" enterkeyhint="search" autocomplete="off" aria-label="全部のページから探す"></label>
    <div class="body"></div>`);
  const input = root.querySelector('.search input'), body = root.querySelector('.body');
  let timer = 0;
  input.addEventListener('input', () => { clearTimeout(timer); timer = setTimeout(() => { G.q = input.value; fill(body); }, 250); });
  body.addEventListener('click', (e) => { const b = e.target.closest('[data-more]'); if (b) { b.parentElement.querySelectorAll('[hidden]').forEach((x) => { x.hidden = false; }); b.remove(); } });
  fill(body).then(applyPendingScroll);
}
async function fill(body) {
  const words = wordsOf(G.q), pages = G.index.pages, asked = G.q;
  if (!words.length) {
    const now = pages.filter((p) => !p.isOld), old = pages.filter((p) => p.isOld);
    body.innerHTML = `<div class="list">${now.map(row).join('')}</div>${old.length ? `<h2 class="section-title">前の回・読みもの</h2><div class="list">${old.map(row).join('')}</div>` : ''}
      <p class="note g-from">秋葉原ベースキャンプのガイドを、PC が保存したものです。最新の案内は、各ページの「元のページ」で確かめてください。</p>`;
    return;
  }
  const read = await Promise.all(pages.map(loadPage));
  if (!body.isConnected || G.q !== asked) return;   // 読んでいる間に、言葉を変えた
  const SHOWN = 4;
  const found = pages.map((p, i) => ({ p, hits: (read[i]?.blocks ?? []).map((b, n) => ({ n, text: textOf(b), title: titleOf(read[i].blocks, n) })).filter(({ text }) => { const t = plain(text); return words.every((w) => t.includes(w)); }) })).filter((x) => x.hits.length);
  const missing = read.filter((x) => !x).length;
  body.innerHTML = `${missing ? `<p class="note">${missing} ページは、この端末に保存していないので探していません。</p>` : ''}${found.map(({ p, hits }) => `<h2 class="section-title">${esc(p.label)}<span class="g-count">${hits.length.toLocaleString()}</span></h2><div class="list g-found">${hits.map(({ n, text, title }, i) =>
    `<a class="item" href="#/guide/${encodeURIComponent(p.slug)}?b=${n}"${i >= SHOWN ? ' hidden' : ''}><span class="grow">${title ? `<b class="ellipsis">${lit(title, words)}</b>` : ''}${around(title && text.startsWith(title) ? text.slice(title.length) : text, words)}</span>${icon.chevron(16)}</a>`).join('')}${hits.length > SHOWN ? `<button class="item more" data-more>ほか ${(hits.length - SHOWN).toLocaleString()} 件を見る</button>` : ''}</div>`).join('')
    || `<div class="empty"><h2>見つかりませんでした</h2><p>「${esc(G.q.trim())}」は、どのページにもありません。</p></div>`}`;
}

const backHtml = `<a class="back" href="#/guide" aria-label="戻る">${icon.back()}</a>`;
async function showPage(slug, params) {
  const here = () => location.hash.startsWith(`#/guide/${encodeURIComponent(slug)}`);
  if (!G.index) {
    setScreen(`<div class="top">${backHtml}<h1>お役立ち情報</h1></div><p class="note">読み込んでいます…</p>`);
    const ok = await loadIndex();
    if (!here()) return;
    if (!ok) { drawNothing(() => showPage(slug, params), true); return; }
  }
  const entry = G.index.pages.find((p) => p.slug === slug), page = entry && await loadPage(entry);
  if (!here()) return;
  if (!page) {
    if (entry) { drawNothing(() => showPage(slug, params), true); return; }
    setScreen(`<div class="top">${backHtml}<h1>お役立ち情報</h1></div><div class="empty"><h2>ページがありません</h2><p>PC で読み直したときに、なくなったようです。</p></div>`);
    return;
  }
  const words = params.has('b') ? wordsOf(G.q) : [];
  const heads = page.blocks.map((b, n) => ({ b, n })).filter(({ b }) => b.kind === 'h' && b.level === 2);
  const root = setScreen(`<div class="top">${backHtml}<h1 class="ellipsis">${esc(entry.label)}</h1><a class="btn g-site" href="${esc(page.url)}" target="_blank" rel="noopener noreferrer">${icon.link(18)}元のページ</a></div>
    <article class="guide"><p class="g-name">${esc(page.title)}</p><p class="note">秋葉原ベースキャンプ${page.updated ? `　${esc(when(page.updated))} 更新` : ''}</p>
    ${heads.length > 1 ? `<details class="g-fold g-toc"><summary>${icon.chevron(16)}<span>このページの見出し（${heads.length}）</span></summary>${heads.map(({ b, n }) => `<button data-go="${n}">${esc(runsText(b.runs))}</button>`).join('')}</details>` : ''}
    ${page.blocks.map((b, n) => `<div data-n="${n}">${blockHtml(b, words)}</div>`).join('')}</article>`);
  root.addEventListener('error', (e) => {   // まだ PC にない絵
    if (e.target.matches?.('figure img')) e.target.closest('a').replaceWith(Object.assign(document.createElement('div'), { className: 'g-nopic note', textContent: '絵はまだ保存されていません' }));
  }, true);
  const go = (el) => {
    if (!el) return;
    for (let x = el.closest('details'); x; x = x.parentElement.closest('details')) x.open = true;
    el.scrollIntoView({ block: 'start' });
  };
  const at = (name) => root.querySelector(`[data-ids~="${CSS.escape(name)}"]`);
  root.addEventListener('click', (e) => {
    const b = e.target.closest('[data-go]');
    if (b) { b.closest('details').open = false; go(root.querySelector(`[data-n="${b.dataset.go}"]`)); return; }
    const a = e.target.closest('a[href^="#/guide/"]'), [path, query = ''] = a?.getAttribute('href').split('?') ?? [];
    if (a && !a.matches('.back') && path === `#/guide/${encodeURIComponent(slug)}`) { e.preventDefault(); const name = new URLSearchParams(query).get('at'); if (name) go(at(name)); else root.closest('.screen').scrollTop = 0; }
  });
  applyPendingScroll();
  if (params.get('at')) go(at(params.get('at')));
  else if (params.has('b')) {
    const hit = root.querySelector(`[data-n="${CSS.escape(params.get('b'))}"]`);
    hit?.querySelectorAll('details').forEach((d) => { if (d.querySelector('mark')) d.open = true; });
    go(hit && hit.offsetHeight > innerHeight * 0.6 ? hit.querySelector('mark')?.closest('.g-li, p, td, h3, h4') ?? hit : hit);   // 長いかたまりだけ、言葉の所まで進む
  }
}
