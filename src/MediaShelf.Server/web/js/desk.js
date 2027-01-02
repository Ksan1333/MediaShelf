// PC の MediaShelf 本体に頼む画面の土台と、作品の一覧・操作（2026-12-17 ユーザー希望「MediaShelfGOでもPCと同じ操作ができるようにしたい」）。
// #/gallery?m=<メディア> メディアの中・#/gallery?q= 全部から探す・#/authors?a=<作者> その人の作品・#/collections?c=<ID> コレクションの中・#/desk 新着の整理。
// #/desk/collect 集める・#/desk/site サイトの一覧は desk-collect.js、#/create は create.js、作者の一覧は authors.js。
// どれも PC の MediaShelf 本体がする。閉じていれば PC が窓を出さずに起こすので、起きるまで少し待って頼み直す（409 desk_starting）。
import { isOff, marks as uses, net, reconnect, request, store } from './api.js';
import { bring, change, coming, isGone, nextUndo, take, undo } from './change.js';
import { closeSite, showCollect, showSite } from './desk-collect.js';
import { openPlayer, primeAudio } from './play.js';
import { icon } from './icons.js';
import { canOpenWork, openWork, toast } from './files.js';
import { actionSheet, applyPendingScroll, ask, bindPress, calmSheet, dropSheet, esc, h, markSlot, setScreen, swapTo, viewButton, viewSheet, whyClosed } from './main.js';
import { offlineAction } from './saved.js';

const S = { inboxMedia: '', authorMedia: '', sort: store.get('desk.sort', 'new'), hand: true, q: '', searching: false, select: false, sel: new Set(), items: [], total: 0, next: 0, list: '', last: null, undo: null, key: '' };
let turn = 0;   // 画面を替えたら（main.js の route も進める）、前の画面のための返事を捨てる
export const newTurn = () => ++turn;
export const isTurn = (t) => t === turn;
newTurn.now = () => turn;
const sleep = (ms) => new Promise((r) => setTimeout(r, ms));

/** PC に頼む。PC の MediaShelf を起こしている間は、waiting を呼びながら 2 秒おきに頼み直す（90 秒まで） */
export async function desk(op, args = {}, { waiting = null, alive = () => true } = {}) {
  const until = Date.now() + 90000;
  for (;;) {
    try { return await request('POST', `desk/${op}`, args); } catch (e) {
      if (e.code !== 'desk_starting') throw e;
      if (Date.now() > until || !alive()) throw new Error('PC の MediaShelf が起きませんでした。PC で MediaShelf を開いてください。');
      waiting?.();
      await sleep(2000);
    }
  }
}

/** 小さな知らせ（「元に戻す」つき）。返すのは toast の close と change */
export function say(msg, action = null) { const close = toast(msg, action ? 8000 : 3600, action); return { close, change: close.change }; }

/** 作品を ID で聞く。gen:・clip: で始まるものは、作るの結果 */
export async function findWorks(ids) {
  const made = ids.filter((id) => /^(gen|clip):/.test(id)), rest = ids.filter((id) => !/^(gen|clip):/.test(id));
  return [...(rest.length ? (await desk('works', { ids: rest })).items : []), ...(made.length ? (await desk('create-results', { ids: made })).items : [])];
}

/**
 * 一覧を、want 件そろうか終わりまで続けて読む（items・next は、もう読んだ分と、次に読む所）。
 * 読んでいる間に新しいものが増えると、続きが後ろへずれて同じものがまた届くので、key で除く。読む所は、届いた数で進める
 */
export async function readPages(op, args, { items = [], next = 0, want, key = 'id', ...wait }) {
  const have = new Set(items.map((i) => i[key]));
  let r;
  do {
    r = await desk(op, { ...args, offset: next }, wait);
    next += r.items.length;
    items = [...items, ...r.items.filter((i) => !have.has(i[key]) && have.add(i[key]))];
  } while (items.length < want && next < r.total && r.items.length);
  return { r, items, next };
}

// ---------- 画面の頭 ----------
export const collectHead = () => `<div class="top"><h1>集める</h1><a class="btn plain-btn" href="#/desk" style="min-height:44px;padding:0 8px">${icon.inbox(20)}新着の整理</a></div>`;
export const problem = (message) => `<div class="empty"><h2>読めませんでした</h2><p>${esc(message)}</p><p style="margin-top:16px"><button class="btn" data-act="again">もう一度読み込む</button></p></div>`;
export const STARTING = '<p class="sub desk-wait" role="status">PC の MediaShelf を起こしています。10 秒から 1 分ほどかかります…</p>';

export function showDesk(sub, params) {
  if (sub === 'media') { swapTo(`#/gallery?${params}`); return; }   // 前の版の「整理 › メディア」
  if (sub !== 'site') closeSite();
  const collect = sub === 'collect' || sub === 'site';
  if (!ready(collect ? collectHead() : '<div class="top"><h1>新着の整理</h1></div>', () => showDesk(sub, params))) return;
  if (sub === 'collect') showCollect();
  else if (sub === 'site') showSite(params);
  else showWorks('inbox', params);
}

/** PC の本体に頼める状態か。頼めなければ、head の下に理由を出して false（外出先では、押してから開く） */
export function ready(head, again) {
  if (net.canUseDesk && store.get('desk', false)) return true;
  newTurn();
  if (net.online && !store.get('desk', false)) {   // 前の版の MediaShelf
    setScreen(`${head}<div class="empty">${icon.inbox(40)}<h2>この PC では使えません</h2><p>この画面は、PC の MediaShelf に頼んで動かします。PC の MediaShelf を新しい版にすると使えます。</p></div>`);
    return false;
  }
  const el = setScreen(`${head}<div class="empty">${icon.cloudOff(40)}<h2>${whyClosed()}</h2>
    <p>${net.online ? '一覧と小さな絵を読むのにデータを使います。動画・音声は、開く前にもう一度量を出します。' : 'PC が眠っているか、インターネットにつながっていません。保存したものは、下の「保存済み」から開けます。'}</p>
    <p style="margin-top:16px"><button class="btn ${net.online ? 'primary' : ''}" data-act="go">${net.online ? 'モバイル通信で開く' : 'もう一度つなぐ'}</button></p></div>`);
  el.querySelector('[data-act="go"]').addEventListener('click', async () => {
    if (net.online) net.deskHere = net.filesHere = true; else if (!(await reconnect())) { say('PC につながりませんでした。'); return; }
    again();
  });
  return false;
}

// ---------- 作品の一覧（新着・メディアの中・作者の作品・全部から探す） ----------
const COLORS = [['none', 'なし'], ['red', '赤'], ['orange', '橙'], ['yellow', '黄'], ['green', '緑'], ['blue', '青'], ['purple', '紫'], ['gray', '灰']];
const AGES = [['inherit', 'フォルダーの設定に従う'], ['general', '全年齢'], ['r15', 'R15'], ['r18', 'R18'], ['unrated', '未設定']];
export const KINDS = { video: '動画', audio: '音声', manga: '漫画', game: 'ゲーム', image: '画像', mixed: '' };
const fmtSize = (b) => (b >= 1073741824 ? `${(b / 1073741824).toFixed(1)} GB` : b >= 1048576 ? `${Math.round(b / 1048576)} MB` : `${Math.max(1, Math.round(b / 1024))} KB`);
export const thumb = (w) => `/api/desk/thumb?id=${encodeURIComponent(w.id)}&v=${encodeURIComponent(w.v)}`;
/** 絵が作れなかったものは外す（下に置いた種類の印が見える） */
export const dropBroken = (box) => box.addEventListener('error', (e) => { if (e.target.matches?.('img')) e.target.remove(); }, true);
const mediaLink = (m, root = '', path = '') => `#/gallery?${new URLSearchParams({ m, ...(root ? { r: root, p: path } : {}) })}`;
export const kindIcon = (k) => (k === 'video' ? icon.play(26) : k === 'audio' ? icon.music(26) : k === 'manga' ? icon.book(26) : k === 'image' ? icon.image(26) : k === 'game' ? icon.game(26) : icon.file(26));

const made = new WeakMap();   // カード → 作ったときの HTML
const card = (html) => { const x = h(html); made.set(x, html); return x; };
/** カードを items の順に並べる。変わっていないカードは、絵を読み直さないように、そのまま使う */
function arrange(grid, items) {
  const have = new Map([...grid.children].map((x) => [x.dataset.id, x]));
  const next = items.map((w) => { const x = have.get(w.id), html = workHtml(w); return x && made.get(x) === html ? x : card(html); });
  const stay = new Set(next);
  for (const x of [...grid.children]) if (!stay.has(x)) x.remove();
  next.forEach((x, i) => { if (grid.children[i] !== x) grid.insertBefore(x, grid.children[i] ?? null); });
}
/** 中身が変わったときだけ書き換える */
const put = (el, html) => { if (el.shows !== html) { el.shows = html; el.innerHTML = html; } };

// ---------- 覚えている一覧（change.js の知らせで、押したその場で外す・戻す） ----------
/** PC から読んだ一覧を覚える。外している途中のものは除き、戻している途中のものは元の位置に入れる */
function keep(list, items, total, next) {
  const left = items.filter((w) => !isGone(w.id));
  Object.assign(S, { list, items: left, total: total - (items.length - left.length), next });
  for (const job of coming) if (job.list === list) putBack(job);
  S.sel = new Set([...S.sel].filter((id) => S.items.some((w) => w.id === id)));
}
function leave(job) {
  const had = S.items.filter((w) => job.ids.has(w.id)).length;
  if (!had) return;
  Object.assign(job, { list: S.list, order: S.items.map((w) => w.id) });
  S.items = S.items.filter((w) => !job.ids.has(w.id));
  S.total = Math.max(0, S.total - had);
}
/** 外す前に隣にあった作品の、すぐあと（なければ、すぐ前）に戻す */
function putBack(job) {
  if (job.list !== S.list || !job.order) return;
  const place = (id) => S.items.findIndex((w) => w.id === id);
  for (const w of [...job.works].sort((a, b) => job.order.indexOf(a.id) - job.order.indexOf(b.id))) {
    const at = job.order.indexOf(w.id);
    if (at < 0 || place(w.id) >= 0) continue;
    const before = job.order.slice(0, at).findLast((id) => place(id) >= 0), after = job.order.slice(at + 1).find((id) => place(id) >= 0);
    S.items.splice(before ? place(before) + 1 : after ? place(after) : 0, 0, w);
    S.total++;
  }
}
let shown = null;   // 今出している一覧を直す（showWorks が入れる）
window.addEventListener('msgo:works', ({ detail: { kind, job } }) => {
  if (kind === 'leave') leave(job); else if (kind === 'back') putBack(job); else if (kind === 'over' && job.undo) S.undo = job.undo;
  shown?.(kind);
});

function workHtml(w) {
  const on = S.sel.has(w.id);
  const marks = [w.favorite ? icon.heart(13) : '', uses.ratings && w.rating ? `★${w.rating}` : ''].filter(Boolean).join(' ');
  return `<div class="dwork${on ? ' sel' : ''}" role="button" tabindex="0" data-id="${esc(w.id)}" aria-label="${esc(w.title)}" ${S.select ? `aria-pressed="${on}"` : ''}>
    <span class="dpic"><span class="ph">${kindIcon(w.kind)}</span><img src="${esc(thumb(w))}" alt="" loading="lazy" decoding="async" draggable="false">
      ${markSlot(w.id)}${w.kind === 'game' || w.kind === 'audio' ? `<span class="dplay">${icon.play(16)}</span>` : ''}${marks ? `<span class="dmarks">${marks}</span>` : ''}${uses.ratings && w.color !== 'none' ? `<i class="dcolor c-${w.color}"></i>` : ''}${S.select ? `<span class="mark">${on ? icon.check(14) : ''}</span>` : ''}</span>
    <span class="t">${esc(w.title)}</span><span class="a">${esc(w.author ?? KINDS[w.kind] ?? '')}</span></div>`;
}

/** part は inbox（新着の整理）・media（メディアの中）・author（その人の作品）・collection（コレクションの中）・all（全部から探す） */
export async function showWorks(part, params, keepScroll = false) {
  const t = newTurn(), at = location.hash;
  const inbox = part === 'inbox', inMedia = part === 'media', all = part === 'all', author = params.get('a') ?? '', collection = part === 'collection' ? params.get('c') ?? '' : '';
  const [root, path] = inMedia ? [params.get('r') ?? '', params.get('p') ?? ''] : ['', ''];
  const key = `${part}|${inMedia ? params.get('m') : collection || author}|${root}|${path}`;
  // 別の一覧へ移ったら、選んだものと探す言葉を忘れる（作品を開いて戻ったときは残す）
  if (S.key !== key) Object.assign(S, { key, items: [], list: '', last: null, select: false, sel: new Set(), searching: all, hand: true, q: '', authorMedia: '' });
  const media = inbox ? S.inboxMedia : part === 'author' ? S.authorMedia : inMedia ? params.get('m') ?? '' : '';
  const args = { place: part, media, author, collection, root, path, sort: collection && S.hand ? 'hand' : S.sort === 'rating' && !uses.ratings ? 'new' : S.sort, q: S.searching ? S.q : '' };
  const again = (keep = false) => { if (location.hash === at) showWorks(part, params, keep); };
  const list = JSON.stringify(args), known = S.list === list && !!S.last;   // 同じ一覧をもう一度出す（操作のあと・作品を開いて戻った）：覚えている分をすぐ出し、裏で読み直す
  const leaves = (op) => op === 'delete' || op === 'uncollect' || (op === 'reviewed' && inbox) || (op === 'move' && (inbox || inMedia));   // この一覧から出る操作
  const title = inbox ? '新着の整理' : all ? 'ギャラリーを探す' : part === 'author' ? params.get('n') || '作者' : collection ? params.get('n') || 'コレクション' : '';
  const up = all || (inMedia && !root) ? '#/gallery' : part === 'author' ? '#/authors' : collection ? '#/collections' : inMedia ? mediaLink(media, path.includes('\\') ? root : '', path.split('\\').slice(0, -1).join('\\')) : '';
  const el = setScreen(`<div class="top">${up ? `<a class="back" href="${esc(up)}" aria-label="戻る">${icon.back()}</a>` : ''}<h1 class="${up ? 'h-folder' : ''}" data-title>${esc(title)}</h1>${`<button class="icon-btn" data-act="undo" aria-label="元に戻す" hidden>${icon.undo()}</button>
      ${all ? '' : `<button class="icon-btn" data-act="search" aria-label="${S.searching ? '探すのをやめる' : '探す'}">${S.searching ? icon.close() : icon.search()}</button>`}
      <button class="btn plain-btn" data-act="select" style="min-height:44px;padding:0 8px">${S.select ? 'やめる' : '選ぶ'}</button>`}</div>
    ${S.searching ? `<label class="search">${icon.search(20)}<input type="search" placeholder="名前・作者・タグで探す" value="${esc(S.q)}" enterkeyhint="search" autocomplete="off"></label>` : ''}
    <div data-crumbs></div><div data-body>${known ? '' : all && !S.q ? ALL_HINT : '<p class="note">読み込んでいます…</p>'}</div>
    ${S.select ? `<div style="height:72px"></div><div class="selbar"><button class="icon-btn" data-act="select" aria-label="選ぶのをやめる">${icon.close()}</button><span class="grow" data-count></span>
      <button class="btn" data-act="more">ほか</button>${inbox ? `<button class="btn" data-act="tags">タグ</button><button class="btn danger" data-act="trash">削除</button><button class="btn primary" data-act="shelve">しまう</button>` : '<button class="btn primary" data-act="move">移す</button>'}</div>` : ''}`, keepScroll);
  const $ = (s) => el.querySelector(s);
  const body = $('[data-body]');
  const picked = () => S.items.filter((w) => S.sel.has(w.id));
  const count = () => {
    if (!S.select) return;
    $('[data-count]').textContent = S.sel.size ? `${S.sel.size} 件` : '選んでください';
    el.querySelectorAll('.selbar .btn').forEach((b) => { b.disabled = !S.sel.size; });
  };
  el.querySelectorAll('[data-act="select"]').forEach((b) => b.addEventListener('click', () => { S.select = !S.select; S.sel = new Set(); again(true); }));
  $('[data-act="search"]')?.addEventListener('click', () => { S.searching = !S.searching; S.q = ''; again(); if (S.searching) document.querySelector('.screen .search input')?.focus(); });
  let typing = 0, asked = 0;
  $('.search input')?.addEventListener('input', (e) => { clearTimeout(typing); typing = setTimeout(() => { if (!isTurn(t)) return; S.q = args.q = e.target.value; if (all && !S.q.trim()) { asked++; body.innerHTML = ALL_HINT; } else load(); }, 350); });
  $('[data-act="undo"]').addEventListener('click', async () => {
    const { label, job } = nextUndo(S.undo) ?? {};
    if (!label || await ask({ title: '元に戻しますか？', body: label, ok: '元に戻す' }) !== 'ok') return;
    if (job) bring(job); else undo(label, () => again(true));
  });
  const showUndo = () => { $('[data-act="undo"]').hidden = !nextUndo(S.undo); };
  const inHand = collection && params.get('r') !== '1' ? collection : '';   // 手で作ったコレクション（外せる）
  const done = () => { S.select = false; S.sel = new Set(); again(true); };
  $('.selbar [data-act="move"]')?.addEventListener('click', () => movePicker(picked(), done, leaves));
  $('.selbar [data-act="shelve"]')?.addEventListener('click', () => shelve(picked(), done, leaves));
  $('.selbar [data-act="tags"]')?.addEventListener('click', () => { const works = picked(); tagSheet(works, changer(works, done, leaves)); });
  $('.selbar [data-act="trash"]')?.addEventListener('click', () => { const works = picked(); trash(works, changer(works, done, leaves)); });
  $('.selbar [data-act="more"]')?.addEventListener('click', () => workMenu(picked(), done, null, inHand, leaves));
  count();

  /** 覚えている一覧（S）を出す。前に出したものと変わった所だけを直す */
  const draw = () => {
    const r = S.last;
    // メディアの絞り込みと並べ方は、1 つのボタンにまとめる（2026-12-17 ユーザー希望「窮屈だから整理して欲しい」）
    const kinds = inMedia || (r.media.length < 2 && !media) ? [] : [['', 'すべて'], ...r.media.map((m) => [m.id, m.name, m.count])];
    const cur = media;
    if (inMedia) {
      const names = path.split('\\').filter(Boolean), mediaName = r.media.find((m) => m.id === media)?.name ?? 'メディア';
      $('[data-title]').textContent = names.at(-1) ?? mediaName;
      if (root) $('[data-crumbs]').innerHTML = `<nav class="crumbs" style="margin-top:0" aria-label="フォルダーの道"><a href="${mediaLink(media)}">${esc(mediaName)}</a>${names.map((n, i) =>
        (i === names.length - 1 ? `<span aria-current="page">${esc(n)}</span>` : `<a href="${mediaLink(media, root, names.slice(0, i + 1).join('\\'))}">${esc(n)}</a>`)).join('')}</nav>`;
    }
    const sorts = [...(collection ? [['hand', '並べた順']] : []), ['new', '新しい順'], ['name', '名前順'], ...(uses.ratings ? [['rating', '評価順']] : [])];
    const left = S.total - S.items.length;
    const empty = S.searching && S.q ? '<div class="empty"><h2>見つかりません</h2><p>言葉を変えるか、ほかのメディアで探してください。</p></div>'
      : inbox ? `<div class="empty">${icon.check(40)}<h2>新着はありません</h2><p>「集める」で保存したものは、ここに届きます。</p></div>`
        : part === 'author' ? `<div class="empty">${icon.person(40)}<h2>作品が見つかりません</h2><p>移したか、消したのかもしれません。</p></div>`
          : collection ? `<div class="empty">${icon.layers(40)}<h2>作品はまだありません</h2><p>作品を長押しして「コレクションに入れる」を選ぶと並びます。</p></div>`
          : `<div class="empty">${icon.folder(40)}<h2>作品はまだありません</h2><p>新着から、このメディアへ移すと並びます。</p></div>`;
    const sortName = sorts.find(([k]) => k === (collection && S.hand ? 'hand' : S.sort))?.[1] ?? sorts[0][1];
    const kindName = kinds.find(([k]) => k === cur)?.[1];
    const bar = `<div class="files-head"><span class="note">${S.total ? `${S.total.toLocaleString()} 件` : ''}</span>${viewButton(kindName ? `${kindName}・${sortName}` : sortName)}</div>`;
    if (!body.querySelector('[data-top]')) {
      body.innerHTML = '<div data-top></div><div class="dgrid"></div><div data-foot></div>';
      bindCards(body.querySelector('.dgrid'));
    }
    const [top, grid, foot] = body.children;
    put(top, `${bar}${r.folders.length ? `<div class="list" style="margin-bottom:16px">${r.folders.map((f) => `<a class="item" href="${mediaLink(media || r.current || '', f.root, f.path)}">${icon.folder(22)}<span class="grow fr-name">${esc(f.name)}</span><span class="val">${f.count.toLocaleString()}</span>${icon.chevron(18)}</a>`).join('')}</div>` : ''}`);
    arrange(grid, S.items);
    put(foot, S.total ? (left > 0 ? `<p style="text-align:center;margin:20px 0"><button class="btn" data-act="next">続きを出す（あと ${left.toLocaleString()} 件）</button></p>` : '') : r.folders.length ? '' : empty);
    top.querySelector('[data-act="view"]').onclick = () => viewSheet([
      ...(kinds.length ? [{ title: 'メディア', list: kinds, cur, pick: (k) => { S[inbox ? 'inboxMedia' : 'authorMedia'] = k; again(); } }] : []),
      { title: '並べ方', list: sorts, cur: collection && S.hand ? 'hand' : S.sort, pick: (k) => { S.hand = k === 'hand'; if (!S.hand) { S.sort = k; store.set('desk.sort', k); } again(); } }]);
    const next = foot.querySelector('[data-act="next"]');
    if (next) next.onclick = () => load(true);
    showUndo();
  };
  function bindCards(grid) {
    dropBroken(grid);
    const workOf = (x) => S.items.find((i) => i.id === x.dataset.id);
    const toggle = (x) => {
      const w = workOf(x);
      if (S.sel.has(w.id)) S.sel.delete(w.id); else S.sel.add(w.id);
      x.replaceWith(card(workHtml(w)));
      count();
    };
    // 押すと開く、長押しで操作（ギャラリーの本棚と同じ。2026-12-17 ユーザー決定）。いくつも選ぶのは、上の「選ぶ」か、操作の「ほかも選ぶ」から
    const menu = (w) => workMenu([w], () => again(true), () => { S.select = true; S.sel = new Set([w.id]); again(true); }, inHand, leaves);
    bindPress(grid, '.dwork', (x) => {
      if (S.select) { toggle(x); return; }
      const w = workOf(x);
      if (w.kind === 'game') gameSheet(w, menu); else if (canOpenWork(w)) openWork(w, S.items); else menu(w);
    }, (x) => { if (S.select) toggle(x); else menu(workOf(x)); });
  }
  /** more：続きを足す。quiet：もう出ている一覧を、裏で読み直す（出していた数だけ） */
  async function load(more = false, quiet = false) {
    const n = ++asked, stale = () => n !== asked || !isTurn(t);   // 打ち直した・続きを頼み直した・ほかの画面へ移った
    let r;
    try {
      const want = more ? S.items.length + 60 : quiet ? Math.max(60, S.items.length) : 60;
      const got = await readPages('works', args, { ...(more ? { items: S.items, next: S.next } : {}), want, waiting: () => { if (!stale() && !quiet) body.innerHTML = STARTING; }, alive: () => !stale() });
      if (stale()) return;
      r = got.r;
      const over = quiet ? Math.max(0, got.items.length - want) : 0;   // 60 件ずつ届くので、出していた数で切る（操作のたびに伸びていかないように）
      keep(JSON.stringify(args), got.items.slice(0, got.items.length - over), r.total, got.next - over);
      S.last = { media: r.media, folders: r.folders, current: r.current };
    } catch (e) {
      if (stale() || quiet) return;
      body.innerHTML = problem(e.message);
      body.querySelector('[data-act="again"]').addEventListener('click', () => again());
      return;
    }
    // 選んでいたメディアの作品がもうない（最後の 1 件を移した・消した）：ほかのメディアの分が「ありません」に見えないように、「すべて」に戻す
    if ((inbox || part === 'author') && media && !r.media.some((m) => m.id === media)) { S[inbox ? 'inboxMedia' : 'authorMedia'] = ''; again(); return; }
    draw();
    count();
    if (more) return;
    applyPendingScroll();
    const s = await desk('status').catch(() => null);
    if (!s || !isTurn(t)) return;
    S.undo = s.undo;
    showUndo();
  }
  // change.js の知らせ：外した・戻した分はすぐ直し、PC が全部終えたら裏で読み直す
  shown = (kind) => {
    if (!isTurn(t) || !S.last || S.list !== JSON.stringify(args)) return;
    if (kind === 'renew') { load(false, true); return; }
    if (!S.items.length && S.total <= 0 && media && !inMedia) { S[inbox ? 'inboxMedia' : 'authorMedia'] = ''; again(); return; }   // 絞っていたメディアの、最後の作品を片づけた
    draw();
    count();
    if (!S.items.length && S.total > 0) load();   // 出していた分を全部片づけた：続きを出す
  };
  if (all && !S.q.trim()) { $('.search input').focus(); return; }
  if (known) { draw(); count(); applyPendingScroll(); }
  await load(false, known);
}
const ALL_HINT = '<p class="note" style="margin:0 4px">名前・作者・タグの言葉を入れると、全部のメディアと新着から探します。</p>';

// ---------- 作品の操作 ----------
/** 本棚の長押し・届いたものから：その作品を PC に聞いて、操作のメニューを出す */
export async function openWorkById(id, after, leaves = null) {
  say('PC に聞いています…');
  try {
    const r = await desk('works', { ids: [id] }, { waiting: () => say('PC の MediaShelf を起こしています…') });
    document.querySelectorAll('.note-toast').forEach((x) => x.remove());
    if (!r.items.length) { say('PC に作品が見つかりません。移したか、消したのかもしれません。'); return; }
    workMenu(r.items, after, null, '', leaves);
  } catch (e) { await ask({ title: '開けませんでした', body: e.message, cancel: '閉じる' }); }
}

const named = (works) => (works.length === 1 ? `「${works[0].title.length > 24 ? `${works[0].title.slice(0, 24)}…` : works[0].title}」` : `${works.length.toLocaleString()} 件`);
/** 頼んでいる間の知らせと、「元に戻す」に添える文 */
const WORDS = { delete: ['ごみ箱へ移しています', 'ごみ箱へ移した'], reviewed: ['確認済みにしています', '確認済みにした'], uncollect: ['コレクションから外しています', 'コレクションから外した'] };
/** 変える。今の一覧から出る操作（leaves）は、すぐ外して裏で頼む */
function runOn(works, op, args, after, leaves, words = WORDS[op]) {
  if (!leaves?.(op)) { change(op, args, after); return; }
  take(works, op, args, `${named(works)}を${words[0]}`, `${named(works)}を${words[1]}`);
  if (S.select) after?.();   // 選ぶのをやめる
}

/** しまう：場所は PC が作品ごとに決める（ShellViewModel.Shelf。ADR 0026）。SHELF は、場所の代わりに送る印 */
const SHELF = '*shelf*';
const shelve = (works, after, leaves) => runOn(works, 'move', { ids: works.map((w) => w.id), root: SHELF, path: '' }, after, leaves, ['しまっています', 'しまった']);

/** 作品を変える run(操作, 引数) を作る。leaves(op) は、その操作をすると、今の一覧から出るか */
const changer = (works, after, leaves) => (op, args = {}) => runOn(works, op, { ids: works.map((w) => w.id), ...args }, after, leaves);

async function trash(works, run) {
  if (works.length > 1 && await ask({ title: `${works.length} 件をごみ箱へ移しますか？`, body: 'PC のごみ箱へ移します。すぐあとなら「元に戻す」で戻せます。', ok: 'ごみ箱へ' }) !== 'ok') return;
  run('delete');
}

function workMenu(works, after, selectMore = null, collection = '', leaves = null) {
  const one = works.length === 1 ? works[0] : null;
  const all = (f) => works.every(f);
  const run = changer(works, after, leaves);
  const inbox = all((w) => w.inbox && !w.kept && w.kind !== 'game');
  // 新着の整理では、「しまう」「タグ」「ごみ箱へ」を先頭に並べる（PC の右の欄と同じ）
  const tags = { icon: icon.tag(20), label: 'タグ', val: one ? one.tags.slice(0, 2).join('、') : '', run: () => tagSheet(works, run) };
  const bin = { icon: icon.trash(20), label: 'PC のごみ箱へ', danger: true, run: () => trash(works, run) };
  const fav = all((w) => w.favorite);
  const actions = [];
  if (one?.kind === 'game') actions.push({ icon: icon.game(20), label: 'PC で起動する', run: () => playGame(one) });
  if (one && canOpenWork(one)) actions.push({ icon: kindIcon(one.kind), label: '開く', run: () => openWork(one, S.items.includes(one) ? S.items : [one]) });
  actions.push(...offlineAction(works));
  if (one && selectMore) actions.push({ icon: icon.check(20), label: 'ほかも選ぶ', run: selectMore });
  if (inbox) actions.push({ icon: icon.inbox(20), label: 'しまう（メディアのフォルダーへ）', run: () => shelve(works, after, leaves) }, tags, bin);
  if (!all((w) => w.kept)) actions.push({ icon: icon.moveTo(20), label: 'フォルダーへ移す', run: () => movePicker(works, after, leaves) });
  if (all((w) => w.inbox || w.review)) actions.push({ icon: icon.check(20), label: '確認済みにする（場所はそのまま）', run: () => run('reviewed') });
  actions.push({ icon: icon.heart(20), label: fav ? 'お気に入りから外す' : 'お気に入りに入れる', run: () => run('favorite', { on: !fav }) });
  if (!isOff('collections')) actions.push({ icon: icon.layers(20), label: 'コレクションに入れる', run: () => collectionPicker(works, after) });
  if (collection) actions.push({ icon: icon.close(20), label: 'このコレクションから外す', run: () => run('uncollect', { collection }) });
  if (uses.ratings) actions.push({ icon: icon.star(20), label: '評価', val: one?.rating ? `★${one.rating}` : '', run: () => choose('評価', works, [5, 4, 3, 2, 1, 0].map((n) => [n, n ? '★'.repeat(n) : 'なし']), one?.rating, (value) => run('rating', { value })) },
    { icon: icon.bookmark(20), label: '色ラベル', val: one && one.color !== 'none' ? COLORS.find(([k]) => k === one.color)?.[1] : '', run: () => choose('色ラベル', works, COLORS, one?.color, (value) => run('color', { value }), (k) => `<i class="dot c-${k}"></i>`) });
  if (!inbox) actions.push(tags);
  actions.push({ icon: icon.file(20), label: '年齢区分', val: one ? AGES.find(([k]) => k === one.age)?.[1] : '', run: () => choose('年齢区分', works, AGES, one ? (one.ownAge ? one.age : 'inherit') : null, (value) => run('age', { value })) });
  if (one && !one.kept) actions.push({ icon: icon.pencil(20), label: '名前を変える', run: () => renameSheet(one, run) });
  if (!inbox && !all((w) => w.kept)) actions.push(bin);
  actionSheet({ title: one ? one.title : `${works.length} 件`, sub: one ? [one.author, KINDS[one.kind], fmtSize(one.size)].filter(Boolean).join('、') : 'まとめて変えます' }, actions);
  if (!one) return;
  const menu = document.querySelector('.menu-head');
  menu.insertAdjacentHTML('afterbegin', `<span class="dpic menu-pic"><img src="${esc(thumb(one))}" alt=""></span>`);
  menu.querySelector('.menu-pic img').addEventListener('error', (e) => e.target.parentElement.remove());
  menu.querySelector('.sub').insertAdjacentHTML('afterend', `<div class="note" style="overflow-wrap:anywhere">${esc(one.folder)}</div>`);
}

/** ゲームを押した：起動を先頭に出す（中の一覧を開くと、起動が長押しの奥にしかなかった。2026-12-18 ユーザー「プレイボタンが見当たらなかった」） */
function gameSheet(w, menu) {
  const actions = [{ icon: icon.play(20), label: 'PC で起動する', run: () => playGame(w) }];
  if (canOpenWork(w)) actions.push({ icon: icon.folder(20), label: '中のファイルを見る', run: () => openWork(w, S.items) });
  actions.push({ icon: icon.menu(20), label: 'ほかの操作', run: () => menu(w) });
  actionSheet({ title: w.title, sub: [w.author, KINDS[w.kind], fmtSize(w.size)].filter(Boolean).join('、') }, actions);
}

/** PC でゲームを起動し、Go の中で遊ぶ画面を開く（ADR 0022） */
async function playGame(w, exe = '') {
  primeAudio();   // 押したその場で音の部品を起こす（iPhone は、あとからでは音を出させない）
  let r;
  try { r = await desk('play', { ids: [w.id], exe }, { waiting: () => say('PC の MediaShelf を起こしています…') }); } catch (e) { await ask({ title: '起動できませんでした', body: e.message, cancel: '閉じる' }); return; }
  if (r.choices) { actionSheet({ title: '起動するファイル', sub: '選んだものを、次からも使います' }, r.choices.map((c) => ({ icon: icon.file(20), label: c, run: () => playGame(w, c) }))); return; }
  openPlayer(w);   // PC で窓が出るまで「読み込んでいます」を出し、出たらゲームの絵とボタン（ADR 0022）
}

/** 1 つ選ぶシート */
function choose(title, works, list, cur, pick, lead = () => '') {
  actionSheet({ title, sub: works.length === 1 ? works[0].title : `${works.length} 件` }, list.map(([k, l]) => ({ icon: lead(k), label: l, val: k === cur ? '今' : '', run: () => pick(k) })));
}

/** 下から出るシートの枠 */
export function sheet(title, html, onClose = null) {
  dropSheet();
  const el = h(`<div class="ask" role="dialog" aria-modal="true" aria-label="${esc(title)}"><div class="sheet"><div class="grab"></div><h2 class="ask-title">${esc(title)}</h2>${html}</div></div>`);
  const onKey = (e) => { if (e.key === 'Escape') close(); };
  const close = () => { onClose?.(); el.remove(); calm(); document.removeEventListener('keydown', onKey); };
  const calm = calmSheet(el, close);
  el.addEventListener('click', (e) => { if (e.target === el) close(); });
  el.querySelector('[data-close]').addEventListener('click', close);
  document.addEventListener('keydown', onKey);
  document.body.append(el);
  return { el, close };
}

function renameSheet(w, run) {
  const { el, close } = sheet('名前を変える', `<form class="pair-form"><label>${w.single ? `ファイルの名前（${esc(w.ext)} は付けたまま）` : 'フォルダーの名前'}<input maxlength="200" autocomplete="off" value="${esc(w.name)}"></label>
    <div class="btns" style="margin-top:0"><button class="btn primary block">変える</button><button type="button" class="btn block plain-btn" data-close>やめる</button></div></form>`);
  const input = el.querySelector('input');
  el.querySelector('form').addEventListener('submit', (e) => {
    e.preventDefault();
    const name = input.value.trim();
    close();
    if (name && name !== w.name) run('rename', { name });
  });
  input.focus();
}

function tagSheet(works, run) {
  const add = new Set(), remove = new Set();
  const have = [...new Set(works.flatMap((w) => w.tags))];
  const { el, close } = sheet('タグ', `<div data-now></div><form class="tagadd"><input class="plain-input" placeholder="足すタグ" maxlength="60" autocomplete="off" aria-label="足すタグ"><button class="btn">足す</button></form>
    <div data-cand></div><div class="btns"><button class="btn primary block" data-ok>変える</button><button class="btn block plain-btn" data-close>やめる</button></div>`);
  const draw = () => {
    const now = [...have, ...[...add].filter((t) => !have.includes(t))];
    el.querySelector('[data-now]').innerHTML = now.length ? `<p class="note" style="margin:0 4px">付いているタグ（押すと外します）</p><div class="chips wrap">${now.map((t) => `<button class="chip" data-t="${esc(t)}" aria-pressed="${!remove.has(t)}">${esc(t)}</button>`).join('')}</div>` : '<p class="note" style="margin:0 4px 10px">タグはまだありません</p>';
    const cand = works.length === 1 ? works[0].candidates.filter((t) => !now.includes(t)) : [];
    el.querySelector('[data-cand]').innerHTML = cand.length ? `<p class="note" style="margin:12px 4px 0">フォルダーなどから見つけた候補</p><div class="chips wrap">${cand.map((t) => `<button class="chip" data-c="${esc(t)}">${icon.plus(14)}${esc(t)}</button>`).join('')}</div>` : '';
    el.querySelector('[data-ok]').disabled = !add.size && !remove.size;
  };
  const put = (t) => { remove.delete(t); if (!have.includes(t)) add.add(t); };
  el.addEventListener('click', (e) => {
    const b = e.target.closest('[data-t], [data-c]');
    if (!b) return;
    const t = b.dataset.t ?? b.dataset.c;
    if (b.dataset.c || remove.has(t)) put(t); else if (!add.delete(t)) remove.add(t);
    draw();
  });
  el.querySelector('form').addEventListener('submit', (e) => {
    e.preventDefault();
    const input = el.querySelector('input');
    if (input.value.trim()) { put(input.value.trim()); input.value = ''; draw(); }
  });
  el.querySelector('[data-ok]').addEventListener('click', () => { close(); run('tags', { add: [...add], remove: [...remove] }); });
  draw();
}

// ---------- コレクションに入れる（2026-12-20） ----------
async function collectionPicker(works, after) {
  const { el, close } = sheet(works.length === 1 ? 'コレクションに入れる' : `${works.length} 件をコレクションに入れる`, `<div class="places-box" style="min-height:0" data-list><p class="note">読み込んでいます…</p></div>
    <form class="tagadd"><input class="plain-input" placeholder="新しいコレクションの名前" maxlength="100" autocomplete="off" aria-label="新しいコレクションの名前"><button class="btn">作って入れる</button></form>
    <button class="btn block plain-btn" data-close style="margin-top:10px">やめる</button>`);
  const box = el.querySelector('[data-list]');
  const put = (to) => { close(); change('collect', { ids: works.map((w) => w.id), ...to }, after); };
  el.querySelector('form').addEventListener('submit', (e) => {
    e.preventDefault();
    const name = el.querySelector('form input').value.trim();
    if (name) put({ name });
  });
  let list;
  try { list = (await desk('collections', {}, { waiting: () => { box.innerHTML = STARTING; }, alive: () => el.isConnected })).items.filter((c) => !c.rule); } catch (e) { box.innerHTML = `<p class="err">${esc(e.message)}</p>`; return; }
  box.innerHTML = list.length ? `<div class="list">${list.map((c, i) => `<button class="item" style="width:100%;text-align:left" data-i="${i}">${icon.layers(22)}<span class="grow fr-name">${esc(c.name)}</span><span class="val">${c.count.toLocaleString()}</span></button>`).join('')}</div>`
    : '<p class="note" style="margin:0 4px">まだありません。下に名前を入れると、作って入れます。</p>';
  box.querySelectorAll('[data-i]').forEach((b) => b.addEventListener('click', () => put({ collection: list[Number(b.dataset.i)].id })));
}

// ---------- 入れる先を選ぶ ----------
function movePicker(works, after, leaves = null) {
  const { el, close } = sheet(works.length === 1 ? '移す先' : `${works.length} 件の移す先`, `<label class="search">${icon.search(20)}<input type="search" placeholder="フォルダーの名前で探す" autocomplete="off" enterkeyhint="search"></label>
    <div class="places-box" data-list><p class="note">読み込んでいます…</p></div><button class="btn block plain-btn" data-close style="margin-top:10px">やめる</button>`);
  const box = el.querySelector('[data-list]');
  const stack = [];   // たどってきたフォルダー
  let asked = 0;
  const go = (p) => { close(); const to = `「${(p.text ?? '').split(' › ').at(-1)}」へ`; runOn(works, 'move', { ids: works.map((w) => w.id), root: p.root, path: p.path }, after, leaves, [`${to}移しています`, `${to}移した`]); };
  const rows = (list, kind) => list.map((p, i) => `<button class="item" style="width:100%;text-align:left" data-k="${kind}" data-i="${i}">${icon.folder(22)}<span class="grow fr-name">${esc(p.text)}</span>${p.more ? icon.chevron(18) : ''}</button>`).join('');
  const first = { ids: works.map((w) => w.id) };   // 「しまう」とその作品の作者のフォルダーも先頭に
  const open = (p) => load(p ? { root: p.root, path: p.path } : first, p);
  async function load(args, here = null) {
    const n = ++asked;
    let r;
    try { r = await desk('places', args, { waiting: () => { if (n === asked) box.innerHTML = STARTING; }, alive: () => el.isConnected }); } catch (e) { if (n === asked) box.innerHTML = `<p class="err">${esc(e.message)}</p>`; return; }
    if (n !== asked) return;
    const own = r.own ?? [], recent = r.recent ?? [], direct = own.length + recent.length > 0;
    box.innerHTML = `${here ? `<div class="place-here"><button class="icon-btn" data-up aria-label="1 つ上へ">${icon.back()}</button><span class="grow">${esc(r.here)}</span></div><button class="btn primary block" data-here style="margin-bottom:12px">ここに入れる</button>` : ''}
      ${r.shelf ? `<button class="btn primary block" data-shelf style="margin-bottom:14px">しまう → ${esc(r.shelf)}</button>` : ''}
      ${own.length ? `<p class="note" style="margin:0 4px 6px">この作者のフォルダー（押すとすぐ移します）</p><div class="list" style="margin-bottom:14px">${rows(own, 'own')}</div>` : ''}${recent.length ? `<p class="note" style="margin:0 4px 6px">最近使った先（押すとすぐ移します）</p><div class="list" style="margin-bottom:14px">${rows(recent, 'recent')}</div>` : ''}${direct ? `<p class="note" style="margin:0 4px 6px">メディアのフォルダー</p>` : ''}
      ${r.places.length ? `<div class="list">${rows(r.places, 'places')}</div>` : `<p class="note" style="margin:0 4px">${here ? 'この中にフォルダーはありません' : args.q ? '見つかりません' : 'メディアのフォルダーがまだありません。PC の MediaShelf でメディアを足してください'}</p>`}`;
    box.scrollTop = 0;
    // 中へ入った直後：続けて押した 2 回目が、同じ所に出た別のフォルダーに当たって、そこへ移してしまわないように
    const from = Date.now(), calm = (e) => e.detail === 0 || Date.now() - from > 400;
    box.querySelector('[data-here]')?.addEventListener('click', (e) => { if (calm(e)) go(here); });
    box.querySelector('[data-shelf]')?.addEventListener('click', (e) => { if (calm(e)) { close(); shelve(works, after, leaves); } });
    box.querySelector('[data-up]')?.addEventListener('click', (e) => { if (calm(e)) { stack.pop(); open(stack.at(-1)); } });
    box.querySelectorAll('[data-i]').forEach((b) => b.addEventListener('click', (e) => {
      if (!calm(e)) return;
      const p = ({ own, recent }[b.dataset.k] ?? r.places)[Number(b.dataset.i)];
      if (p.more) { stack.push(p); open(p); } else go(p);
    }));
  }
  let typing = 0;
  el.querySelector('input').addEventListener('input', (e) => {
    clearTimeout(typing);
    typing = setTimeout(() => { stack.length = 0; const q = e.target.value.trim(); load(q ? { q } : first); }, 350);
  });
  open();
}
