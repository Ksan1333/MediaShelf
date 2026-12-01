// MediaShelf Go：画面の切り替えと、ギャラリー・シリーズ・作品・検索・転送・設定・ペアリングの画面。
// 下のメニューは「ギャラリー／転送／前回開いた作品（真ん中・大きく）／検索／設定」で固定（2026-11-30 ユーザー決定）。
import { api, coverUrl, net, progress, settings, store } from './api.js';
import { icon } from './icons.js';
import { enqueue, fmtSize, offlineSupported, packageOf, pauseAll, prefs, queue, removeSaved, resumeWifi, roomFor, run, saved } from './offline.js';
import { bindTransferSection, closeFileViewer, showFiles, transferSectionHtml } from './files.js';
import { closeReader, openReader } from './reader.js';
import { attachScrollbar } from './scrollbar.js';

const app = document.getElementById('app');
export const esc = (s) => String(s ?? '').replace(/[&<>"']/g, (c) => ({ '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;', "'": '&#39;' })[c]);
export const h = (html) => { const t = document.createElement('template'); t.innerHTML = html.trim(); return t.content.firstElementChild; };

const view = { tab: 'pc', sort: 'recent', filter: 'all', query: '', shelfQuery: '', searching: false };
let screen = null;     // 今の画面の要素
let recent = null;     // 前回開いた作品
let paired = true;
let listHash = '#/gallery';   // ビューアを閉じたら戻る画面（開く前にいた一覧）
let lastHash = null;
const scrollMemo = new Map(); // 画面ごとのスクロールの位置（ビューアから戻ったとき元の所に戻す）
let pendingScroll = null;

// ---------- 起動 ----------
async function boot() {
  if (offlineSupported) navigator.serviceWorker.register('sw.js').catch(() => { /* 保存が使えないだけ */ });
  try {
    const me = await api.me();
    net.place = me.place === 'away' ? 'away' : 'home';
  } catch (e) {
    if (e.status === 401) { showPair(); return; }
    net.online = false;
  }
  start();
}

function start() {
  app.innerHTML = '';
  screen = h('<main class="screen"></main>');
  app.append(screen, navBar());
  attachScrollbar(screen);
  window.addEventListener('hashchange', route);
  window.addEventListener('msgo:offline', onOfflineChange);
  if (net.place === 'home' && net.online) resumeWifi(); else run();
  route();
  refreshRecent();
}

window.addEventListener('msgo:unauthorized', () => { if (paired) showPair('もう一度ペアリングしてください（PC で解除されたか、期限が切れました）'); });

function navBar() {
  return h(`<nav class="nav" aria-label="メニュー">
    <a href="#/gallery" data-tab="gallery">${icon.gallery()}<span>ギャラリー</span></a>
    <a href="#/transfer" data-tab="transfer">${icon.transfer()}<span>転送</span></a>
    <a href="#/resume" class="center" data-tab="resume" aria-label="前回開いた作品"><span class="pod empty-pod">${icon.book(26)}</span></a>
    <a href="#/search" data-tab="search">${icon.search()}<span>検索</span></a>
    <a href="#/settings" data-tab="settings">${icon.settings()}<span>設定</span></a>
  </nav>`);
}

const canOpen = (id) => net.canReadPc || saved.has(id);
const pctOf = (p, pages) => (p ? (p.finished ? 100 : Math.round((p.page + 1) / pages * 100)) : 0);

async function refreshRecent() {
  // 真ん中は「この端末で最後に開いた作品」と PC の最新のうち新しいほう。読めない作品（外出先で保存していない）は出さない
  const local = store.get('last', null);
  let item = null;
  if (net.canReadPc) {
    try { item = await api.recent(); } catch { /* つながらなければ端末の記録だけ */ }
  }
  if (local && (!item || Date.parse(local.at) > Date.parse(item.lastOpenedAt ?? 0)) && canOpen(local.id)) {
    try { item = await api.work(local.id); } catch { item = saved.get(local.id); }
  }
  if (item && !canOpen(item.id)) item = null;
  recent = item;
  const pod = document.querySelector('.nav .pod');
  if (!pod) return;
  if (!item) { pod.className = 'pod empty-pod'; pod.innerHTML = icon.book(26); pod.parentElement.setAttribute('aria-label', '前回開いた作品（まだありません）'); return; }
  const pct = pctOf(progress.local(item.id) ?? item.progress, item.pages);
  pod.className = 'pod';
  pod.innerHTML = `<img src="${esc(coverUrl(item.cover))}" alt=""><span class="ring"><i style="width:${pct}%"></i></span>`;
  pod.parentElement.setAttribute('aria-label', `前回開いた作品：${item.title}（${pct}%）`);
}

// ---------- 画面の切り替え ----------
function route() {
  if (!screen) return;
  const [, name = 'gallery', id = ''] = location.hash.replace(/^#/, '').split('/');
  const params = new URLSearchParams(location.hash.split('?')[1] ?? '');
  document.querySelectorAll('.nav a').forEach((a) => {
    const tab = name === 'files' ? 'transfer' : ['search', 'transfer', 'settings', 'resume'].includes(name) ? name : 'gallery';
    if (a.dataset.tab === tab && tab !== 'resume') a.setAttribute('aria-current', 'page'); else a.removeAttribute('aria-current');
  });
  const idClean = decodeURIComponent(id.split('?')[0]);
  const hash = location.hash || '#/gallery';
  if (lastHash && lastHash !== hash && !/^#\/(read|resume)/.test(lastHash)) scrollMemo.set(lastHash, screen.scrollTop);
  if (name !== 'read' && name !== 'resume') { listHash = hash; pendingScroll = scrollMemo.get(hash) ?? null; }
  lastHash = hash;
  if (name !== 'read' && name !== 'resume') closeReader();
  if (name !== 'files') closeFileViewer();
  switch (name) {
    case 'series': return showSeries(idClean);
    case 'work': return showWork(idClean);
    case 'read': return startReading(idClean, params.get('p'));
    case 'resume': return resume();
    case 'search': return showSearch();
    case 'transfer': return showTransfer();
    case 'files': return showFiles();
    case 'settings': return showSettings();
    default: return showGallery();
  }
}
const currentRoute = () => location.hash.replace(/^#\//, '').split(/[/?]/)[0] || 'gallery';

// 保存の進み具合が変わったら、それを出している画面だけ描き直す
let redrawTimer = null;
function onOfflineChange() {
  clearTimeout(redrawTimer);
  redrawTimer = setTimeout(() => {
    const r = currentRoute();
    if (r === 'transfer') showTransfer(true);
    else if (r === 'work') document.querySelectorAll('[data-save-slot]').forEach((el) => el.dispatchEvent(new Event('refresh')));
    else if (r === 'gallery' && (view.tab === 'saved' || !net.canReadPc)) showGallery(true);
    else refreshMarks();
  }, 120);
}

export function setScreen(html, keepScroll = false) {
  const top = screen.scrollTop;
  screen.innerHTML = `<div class="wide">${html}</div>`;
  screen.scrollTop = keepScroll ? top : 0;
  return screen.firstElementChild;
}

function awayBanner() {
  if (!net.online) return `<div class="banner">${icon.cloudOff(20)}<div class="grow">PC につながっていません。保存済みの作品だけ読めます。</div></div>`;
  if (net.place === 'home') return '';
  if (net.canReadPc) return `<div class="banner light">${icon.wifi(20)}<div class="grow">外出先です。データを少なくするため、表紙とページを小さくして読みます。</div></div>`;
  return `<div class="banner">${icon.cloudOff(20)}<div class="grow">外出先です。モバイル通信を使わないよう、保存済みの作品だけ読めます。</div><button class="act" data-act="wifi">今は Wi-Fi</button></div>`;
}
function bindBanner(root) {
  root.querySelector('[data-act="wifi"]')?.addEventListener('click', () => { net.wifiHere = true; resumeWifi(); route(); refreshRecent(); });
}

// ---------- 確かめるシート ----------
export function ask({ title, body, ok, alt = null, cancel = 'やめる' }) {
  return new Promise((done) => {
    document.querySelector('.ask')?.remove();
    const el = h(`<div class="ask" role="dialog" aria-modal="true"><div class="sheet">
      <div class="grab"></div><h2 class="ask-title">${esc(title)}</h2><p class="sub" style="font-size:14px">${esc(body)}</p>
      <div class="btns">${ok ? `<button class="btn primary block" data-r="ok">${esc(ok)}</button>` : ''}${alt ? `<button class="btn block" data-r="alt">${esc(alt)}</button>` : ''}
      <button class="btn block plain-btn" data-r="cancel">${esc(cancel)}</button></div></div></div>`);
    const close = (r) => { el.remove(); done(r); };
    el.addEventListener('click', (e) => { if (e.target === el) close('cancel'); });
    el.querySelectorAll('[data-r]').forEach((b) => b.addEventListener('click', () => close(b.dataset.r)));
    document.body.append(el);
    el.querySelector('button')?.focus();
  });
}

/** 保存を始める。外出先（モバイル通信かもしれない）では、使う量を出して確かめる */
async function startSaving(works) {
  if (!offlineSupported) {
    await ask({ title: '保存は使えません', body: 'このアドレスでは保存できません。iPhone では https://…ts.net のアドレスで開き、ホーム画面に追加してから使ってください。', ok: null, cancel: '閉じる' });
    return;
  }
  const todo = works.filter((w) => !saved.has(w.id) && !queue.get(w.id));
  if (!todo.length) return;
  let pkgs;
  try { pkgs = await Promise.all(todo.map((w) => packageOf(w.id))); } catch (e) { await ask({ title: '保存できません', body: e.message, cancel: '閉じる' }); return; }
  const total = pkgs.reduce((n, p) => n + p.size, 0);
  const room = await roomFor(total);
  if (!room.ok) { await ask({ title: '保存できません', body: room.reason, cancel: '閉じる' }); return; }
  let wifi = false;
  if (net.place !== 'home' && !net.wifiHere) {
    const r = await ask({ title: 'モバイル通信で保存しますか？', body: `外出先です。保存に約 ${fmtSize(total)} を使います（${todo.length} 冊）。モバイル通信なら、その分のデータ量がかかります。`,
      ok: 'それでも保存', alt: 'Wi-Fi になったら保存' });
    if (r === 'cancel') return;
    wifi = r === 'alt';
  }
  for (let i = 0; i < todo.length; i++) await enqueue(todo[i], pkgs[i], { wifi });
}

/** 作品・巻の保存の状態を出すボタン（保存の進み具合が変わると描き直す） */
function saveSlot(work) {
  const el = h('<div data-save-slot></div>');
  const draw = () => {
    const m = saved.get(work.id), q = queue.get(work.id);
    if (m) {
      el.innerHTML = `<div class="saverow"><span class="saved-mark">${icon.check(18)}保存済み（${fmtSize(m.size)}）</span><button class="link" data-act="del">端末から消す</button></div>`;
      el.querySelector('[data-act="del"]').addEventListener('click', async () => {
        const r = await ask({ title: '端末から消しますか？', body: `「${work.title}」をこの端末から消します。PC の作品と続きからは残ります。`, ok: '消す' });
        if (r === 'ok') { await removeSaved(work.id); draw(); }
      });
    } else if (q) {
      const pct = Math.round(q.done / Math.max(1, q.total) * 100);
      const text = q.state === 'wifi' ? 'Wi-Fi になったら保存します' : q.state === 'error' ? `止まりました：${q.error}` : `保存しています（${pct}%）`;
      el.innerHTML = `<div class="saverow"><span class="sub">${esc(text)}</span><a class="link" href="#/transfer">転送で見る</a></div>
        <div class="prog"><i style="width:${pct}%"></i></div>`;
    } else {
      el.innerHTML = `<button class="btn block" data-act="save">${icon.download(20)}端末に保存（外でも読む）</button>`;
      el.querySelector('[data-act="save"]').addEventListener('click', () => startSaving([work]));
    }
  };
  el.addEventListener('refresh', draw);
  draw();
  return el;
}

// ---------- ギャラリー ----------
// 2026-12-02 ユーザー「mediashelf go のギャラリーを pocket と同じような感じに」：MediaShelf Pocket の「PC の本」（ShelfScreen）に合わせた。
// 上に探す・読み直す、絞り込み（すべて・読みかけ・未読・読了）と並べ方（最近読んだ順・追加した順・名前・作者）の 2 段のチップ、
// いちばん上に「続きから」、表紙の左上に保存済みの印・右上に冊数・左下に読了・下の端に進み具合。
// 同じ日のユーザー「要素タップしたらクッションページを挟まずビュワーに飛ばして。前回読んだ地点から開くように」：
// 本は押すとすぐビューア（続きからのページ）、シリーズは押すと続きの巻（読みかけか次の未読の巻）をすぐ開く。全巻読了のシリーズだけ巻の一覧。
// 同じ日のユーザー「要素長押しでメニューを出してダウンロードできるようにして」：長押し（PC では右クリック）でメニュー。
const shelfItems = new Map();  // 画面に出した本とシリーズ（"work:<ID>" / "series:<ID>" → 中身）
const keyOf = (it) => `${it.type === 'series' ? 'series' : 'work'}:${it.id}`;

function markHtml(id) {
  const q = queue.get(id);
  if (saved.has(id)) return `<span class="offline" title="保存済み">${icon.download(14)}</span>`;
  if (q && q.state !== 'done') {
    const pct = Math.round(q.done / Math.max(1, q.total) * 100);
    return `<span class="offline saving" title="保存しています（${pct}%）" style="--p:${pct}%">${icon.download(14)}</span>`;
  }
  return '';
}
function bookHtml(item) {
  const isSeries = item.type === 'series';
  shelfItems.set(keyOf(item), item);
  const p = !isSeries ? (progress.local(item.id) ?? item.progress) : null;
  const pct = isSeries ? item.percent : pctOf(p, item.pages);
  const st = isSeries ? item.state : !p ? 'unread' : p.finished ? 'finished' : 'reading';
  const badge = st === 'finished' ? '<span class="state done">読了</span>' : st === 'unread' && Date.now() - Date.parse(item.addedAt) < 7 * 864e5 ? '<span class="state new">新着</span>' : '';
  const sub = isSeries ? `${item.finishedCount ? `${item.finishedCount} 冊読了・` : ''}${item.author ?? ''}` : item.author;
  return `<div class="book" role="button" tabindex="0" data-key="${esc(keyOf(item))}" aria-label="${esc(item.title)}${isSeries ? `（${item.count} 冊）` : ''}">
    <span class="cover"><img src="${esc(coverUrl(item.cover))}" alt="" loading="lazy" draggable="false">
      ${isSeries ? `<span class="count">${item.count} 冊</span>` : ''}${badge}<span class="mark">${isSeries ? '' : markHtml(item.id)}</span>
      ${st === 'reading' || (isSeries && pct > 0 && pct < 100) ? `<span class="bar"><i style="width:${pct}%"></i></span>` : ''}</span>
    <span class="t">${esc(item.title)}</span><span class="a">${esc(sub)}</span></div>`;
}
function savedAsItem(m) {
  return { type: 'work', id: m.id, title: m.series ? `${m.series.title} ${m.series.label}` : m.title, author: m.author, pages: m.pages, cover: m.cover,
    progress: null, addedAt: m.addedAt ?? m.savedAt };
}
/** 保存の進み具合が変わったら、出ている表紙の印だけ描き直す */
function refreshMarks() {
  document.querySelectorAll('.screen .book[data-key^="work:"] .mark').forEach((el) => {
    const id = el.closest('.book').dataset.key.slice(5);
    const html = markHtml(id);
    if (el.innerHTML !== html) el.innerHTML = html;
  });
}
function applyPendingScroll() {
  if (pendingScroll == null) return;
  screen.scrollTop = pendingScroll;
  pendingScroll = null;
}

/** 長押しで出したメニューを、指を離したときのクリックで閉じないよう、そのクリックを 1 回だけ捨てる */
function swallowNextClick() {
  const eat = (e) => { e.stopPropagation(); e.preventDefault(); done(); };
  const done = () => { document.removeEventListener('click', eat, true); clearTimeout(t); };
  document.addEventListener('click', eat, true);
  const t = setTimeout(done, 1500);   // クリックが来ない端末（iOS の長押しなど）では、少しして外す
  document.addEventListener('pointerdown', done, { capture: true, once: true });
}

/** 本を押す・長押しする（一覧の入れ物に 1 回だけ付ける） */
function bindShelf(root) {
  if (root.dataset.bound) return;
  root.dataset.bound = '1';
  let timer = null, startAt = null, long = false, pressed = null;
  const cancel = () => { clearTimeout(timer); timer = null; pressed?.classList.remove('pressing'); pressed = null; };
  root.addEventListener('pointerdown', (e) => {
    long = false;
    const el = e.target.closest('.book');
    if (!el || e.button > 0) return;
    pressed = el; startAt = { x: e.clientX, y: e.clientY };
    el.classList.add('pressing');
    timer = setTimeout(() => { long = true; cancel(); navigator.vibrate?.(10); swallowNextClick(); openMenu(el.dataset.key); }, 480);
  });
  root.addEventListener('pointermove', (e) => { if (timer && Math.hypot(e.clientX - startAt.x, e.clientY - startAt.y) > 10) cancel(); });
  root.addEventListener('pointerup', cancel);
  root.addEventListener('pointercancel', cancel);
  root.addEventListener('contextmenu', (e) => {
    const el = e.target.closest('.book');
    if (!el) return;
    e.preventDefault();
    cancel();
    if (long) return;   // 長押しでもう開いた（Android は長押しでも contextmenu が来る）
    long = true;
    openMenu(el.dataset.key);
  });
  root.addEventListener('click', (e) => {
    const el = e.target.closest('.book');
    if (!el) return;
    e.preventDefault();
    if (long) { long = false; return; }
    openItem(el.dataset.key);
  });
  root.addEventListener('keydown', (e) => {
    const el = e.target.closest?.('.book');
    if (!el) return;
    if (e.key === 'Enter' || e.key === ' ') { e.preventDefault(); openItem(el.dataset.key); }
  });
}

/** 押した本をすぐ読む（続きから）。シリーズは続きの巻 */
async function openItem(key) {
  const it = shelfItems.get(key);
  if (!it) return;
  if (it.type !== 'series') { location.hash = `#/read/${encodeURIComponent(it.id)}`; return; }
  let s;
  try { s = await api.series(it.id); } catch { location.hash = `#/series/${encodeURIComponent(it.id)}`; return; }
  const next = s.next && s.volumes.find((v) => v.id === s.next.id);
  location.hash = next && canOpen(next.id) ? `#/read/${encodeURIComponent(next.id)}` : `#/series/${encodeURIComponent(it.id)}`;
}

/** 長押しのメニュー（下から出るシート） */
function actionSheet(item, actions) {
  document.querySelector('.ask')?.remove();
  const el = h(`<div class="ask" role="dialog" aria-modal="true" aria-label="${esc(item.title)}"><div class="sheet menu-sheet">
    <div class="grab"></div>
    <div class="menu-head"><span class="cover"><img src="${esc(coverUrl(item.cover))}" alt=""></span>
      <div class="grow"><div class="menu-title">${esc(item.title)}</div><div class="sub">${esc(item.sub ?? '')}</div></div></div>
    <div class="list">${actions.map((a, i) => `<button class="item" style="width:100%" data-i="${i}">${a.icon ?? ''}<span class="grow ${a.danger ? 'danger' : ''}">${esc(a.label)}</span>${a.val ? `<span class="val">${esc(a.val)}</span>` : ''}</button>`).join('')}</div>
    <button class="btn block plain-btn" data-close style="margin-top:10px">閉じる</button></div></div>`);
  const close = () => { el.remove(); document.removeEventListener('keydown', onKey); };
  const onKey = (e) => { if (e.key === 'Escape') close(); };
  el.addEventListener('click', (e) => { if (e.target === el) close(); });
  el.addEventListener('contextmenu', (e) => e.preventDefault());
  el.querySelector('[data-close]').addEventListener('click', close);
  el.querySelectorAll('[data-i]').forEach((b) => b.addEventListener('click', () => { close(); actions[Number(b.dataset.i)].run(); }));
  document.addEventListener('keydown', onKey);
  document.body.append(el);
  el.querySelector('[data-i]')?.focus();
}

function openMenu(key) {
  const it = shelfItems.get(key);
  if (!it) return;
  if (it.type === 'series') return seriesMenu(it);
  const p = progress.local(it.id) ?? it.progress;
  const reading = p && !p.finished && p.page > 0;
  const q = queue.get(it.id), m = saved.get(it.id);
  const actions = [
    { icon: icon.book(20), label: reading ? `続きから読む（${p.page + 1} ページ）` : p?.finished ? 'もう一度読む' : '読む', run: () => { location.hash = `#/read/${encodeURIComponent(it.id)}`; } },
  ];
  if (reading) actions.push({ icon: icon.back(20), label: 'はじめから読む', run: () => { location.hash = `#/read/${encodeURIComponent(it.id)}?p=0`; } });
  if (m) {
    actions.push({ icon: icon.trash(20), label: '端末から消す', val: fmtSize(m.size), danger: true, run: async () => {
      const r = await ask({ title: '端末から消しますか？', body: `「${it.title}」をこの端末から消します。PC の作品と続きからは残ります。`, ok: '消す' });
      if (r === 'ok') { await removeSaved(it.id); refreshMarks(); }
    } });
  } else if (q && q.state !== 'done') {
    actions.push({ icon: icon.download(20), label: q.state === 'wifi' ? 'Wi-Fi になったら保存します' : '保存しています', val: `${Math.round(q.done / Math.max(1, q.total) * 100)}%`, run: () => { location.hash = '#/transfer'; } });
  } else if (net.canReadPc) {
    actions.push({ icon: icon.download(20), label: '端末にダウンロード（外でも読む）', run: () => startSaving([it]) });
  }
  if (net.canReadPc) actions.push({ icon: icon.file(20), label: '作品の情報（しおり・タグ）', run: () => { location.hash = `#/work/${encodeURIComponent(it.id)}`; } });
  actionSheet({ ...it, sub: [it.author, it.pages ? `${it.pages} ページ` : null, p?.finished ? '読了' : reading ? `${p.page + 1} ページまで` : null].filter(Boolean).join('・') }, actions);
}

function seriesMenu(it) {
  const vols = async () => (await api.series(it.id)).volumes.filter((v) => !v.series.duplicate);
  const saveSome = async (pick) => {
    let list;
    try { list = pick(await vols()); } catch { await ask({ title: '保存できません', body: 'PC からシリーズを読めませんでした。', cancel: '閉じる' }); return; }
    if (!list.length) { await ask({ title: '保存する巻はありません', body: 'どの巻も、もう端末にあるか保存の途中です。', cancel: '閉じる' }); return; }
    startSaving(list.map((v) => ({ ...v, title: `${it.title} ${v.series.label}` })));
  };
  const actions = [
    { icon: icon.book(20), label: '続きを読む', run: () => openItem(keyOf(it)) },
    { icon: icon.pages(20), label: '巻の一覧', run: () => { location.hash = `#/series/${encodeURIComponent(it.id)}`; } },
  ];
  if (net.canReadPc) {
    actions.push({ icon: icon.download(20), label: '未読の巻を端末にダウンロード', run: () => saveSome((vs) => vs.filter((v) => !(progress.local(v.id) ?? v.progress)?.finished && !saved.has(v.id) && !queue.get(v.id))) });
    actions.push({ icon: icon.download(20), label: '全部の巻を端末にダウンロード', run: () => saveSome((vs) => vs.filter((v) => !saved.has(v.id) && !queue.get(v.id))) });
  }
  actionSheet({ ...it, sub: [it.author, `${it.count} 冊`, it.finishedCount ? `${it.finishedCount} 冊読了` : null].filter(Boolean).join('・') }, actions);
}

function continueHtml(item) {
  const pct = pctOf(progress.local(item.id) ?? item.progress, item.pages);
  return `<a class="continue" href="#/resume"><span class="cover"><img src="${esc(coverUrl(item.cover))}" alt=""></span>
    <span class="grow"><span class="k">続きから</span><span class="ct">${esc(item.title)}</span>
      <span class="prog"><i style="width:${pct}%"></i></span><span class="k">${pct}%</span></span>${icon.book(24)}</a>`;
}

async function showGallery(keepScroll = false) {
  const sorts = [['recent', '最近読んだ順'], ['added', '追加した順'], ['title', '名前'], ['author', '作者']];
  const filters = [['all', 'すべて'], ['reading', '読みかけ'], ['unread', '未読'], ['finished', '読了']];
  const tab = net.canReadPc ? view.tab : 'saved';
  const chips = (list, cur, attr) => `<div class="chips tight">${list.map(([k, l]) => `<button class="chip" ${attr}="${k}" aria-pressed="${cur === k}">${l}</button>`).join('')}</div>`;
  const root = setScreen(`
    <div class="top"><h1>ギャラリー</h1>
      ${tab === 'pc' ? `<button class="icon-btn" data-act="search" aria-label="${view.searching ? '探すのをやめる' : '探す'}">${view.searching ? icon.close() : icon.search()}</button>
      <button class="icon-btn" data-act="reload" aria-label="読み直す">${icon.reload()}</button>` : ''}</div>
    ${awayBanner()}
    ${net.canReadPc ? `<div class="seg" role="group" aria-label="見る場所" style="margin-bottom:10px">
      <button data-tab="pc" aria-pressed="${tab === 'pc'}">PC の棚</button>
      <button data-tab="saved" aria-pressed="${tab === 'saved'}">保存済み</button>
    </div>` : '<h2 class="section-title" style="margin:0 4px 10px">保存済み</h2>'}
    ${tab === 'pc' && view.searching ? `<label class="search">${icon.search(20)}<input type="search" placeholder="名前・作者・タグで探す" value="${esc(view.shelfQuery)}" enterkeyhint="search" autocomplete="off"></label>` : ''}
    ${tab === 'pc' ? chips(filters, view.filter, 'data-filter') + chips(sorts, view.sort, 'data-sort') : ''}
    <div class="body"></div>`, keepScroll);
  bindBanner(root);
  root.querySelectorAll('[data-tab]').forEach((b) => b.addEventListener('click', () => {
    if (b.dataset.tab === 'pc' && !net.canReadPc) return;
    view.tab = b.dataset.tab; showGallery();
  }));
  root.querySelectorAll('[data-sort]').forEach((b) => b.addEventListener('click', () => { view.sort = b.dataset.sort; showGallery(); }));
  root.querySelectorAll('[data-filter]').forEach((b) => b.addEventListener('click', () => { view.filter = b.dataset.filter; showGallery(); }));
  root.querySelector('[data-act="reload"]')?.addEventListener('click', () => { refreshRecent(); showGallery(true); });
  root.querySelector('[data-act="search"]')?.addEventListener('click', () => {
    view.searching = !view.searching;
    if (!view.searching) view.shelfQuery = '';
    showGallery();
    if (view.searching) setTimeout(() => screen.querySelector('.search input')?.focus(), 30);
  });
  const body = root.querySelector('.body');
  const input = root.querySelector('.search input');
  input?.addEventListener('input', () => {
    clearTimeout(searchTimer);
    searchTimer = setTimeout(() => { view.shelfQuery = input.value; loadShelf(body, true); }, 300);
  });
  bindShelf(body);
  if (tab === 'saved') {
    const list = saved.list();
    body.innerHTML = list.length
      ? `<p class="note" style="margin:0 4px 10px">${list.length} 冊・${fmtSize(saved.total())}</p><div class="shelf">${list.map((m) => bookHtml(savedAsItem(m))).join('')}</div>`
      : `<div class="empty">${icon.book(40)}<h2>保存した作品はまだありません</h2>
        <p>家の Wi-Fi で本を長押しし、「端末にダウンロード」を押すと、電波のない所でも読めるようになります。</p></div>`;
    applyPendingScroll();
    return;
  }
  await loadShelf(body, keepScroll);
}
async function loadShelf(body, quiet) {
  if (!quiet) body.innerHTML = '<p class="note">読み込んでいます…</p>';
  const q = view.searching ? view.shelfQuery.trim() : '';
  try {
    const { items } = await api.works({ sort: view.sort, filter: view.filter, ...(q ? { q } : {}) });
    if (!body.isConnected) return;
    if (!recent && !q && view.filter === 'all') await refreshRecent();
    const cont = !q && view.filter === 'all' && recent ? continueHtml(recent) : '';
    body.innerHTML = items.length || cont
      ? `${cont}<div class="shelf">${items.map(bookHtml).join('')}</div>`
      : `<div class="empty"><h2>${q || view.filter !== 'all' ? '当てはまる本がありません' : 'PC の棚に漫画がありません'}</h2><p>${q ? '別の言葉で探してください。' : '絞り込みを「すべて」に戻してください。'}</p></div>`;
    applyPendingScroll();
  } catch {
    if (body.isConnected) body.innerHTML = '<div class="empty"><h2>PC の棚を読めませんでした</h2><p>PC の MediaShelf Server が動いているか確かめてください。</p></div>';
  }
}

// ---------- シリーズ ----------
async function showSeries(id) {
  const root = setScreen(`<div class="top"><a class="back" href="#/gallery" aria-label="戻る">${icon.back()}</a><h1></h1></div><p class="note">読み込んでいます…</p>`);
  let s;
  try { s = await api.series(id); } catch { root.querySelector('.note').textContent = net.canReadPc ? 'シリーズを読めませんでした。' : '外出先では、保存済みの巻を「ギャラリー › 保存済み」から開いてください。'; return; }
  const next = s.next && s.volumes.find((v) => v.id === s.next.id);
  const nextP = next ? (progress.local(next.id) ?? next.progress) : null;
  const nextText = !next ? '全巻読了' : nextP && !nextP.finished ? `続きを読む：${next.series.label}（${nextP.page + 1} ページ）` : `読む：${next.series.label}`;
  const unsaved = s.volumes.filter((v) => !v.series.duplicate && !(progress.local(v.id) ?? v.progress)?.finished && !saved.has(v.id) && !queue.get(v.id));
  root.innerHTML = `
    <div class="top"><a class="back" href="#/gallery" aria-label="戻る">${icon.back()}</a><h1 class="sr">${esc(s.title)}</h1></div>
    <div class="hero">
      <span class="cover"><img src="${esc(coverUrl(s.cover))}" alt=""></span>
      <div class="info"><h2>${esc(s.title)}</h2><div class="meta">${esc(s.author)}</div>
        <div class="meta">${s.count} 冊・${s.finishedCount} 冊読了</div></div>
    </div>
    <div class="actions">${next ? `<a class="btn primary block" href="#/read/${encodeURIComponent(next.id)}">${icon.book(20)}${esc(nextText)}</a>` : `<span class="btn block">${nextText}</span>`}</div>
    ${unsaved.length ? `<button class="btn block" data-act="save-unread" style="margin-bottom:8px">${icon.download(20)}未読の巻を端末に保存（${unsaved.length} 冊）</button>` : ''}
    <h2 class="section-title">巻</h2>
    <div class="shelf">${s.volumes.map((v) => volumeHtml(v, s)).join('')}</div>`;
  bindShelf(root);
  root.querySelector('[data-act="save-unread"]')?.addEventListener('click', () => startSaving(unsaved));
  applyPendingScroll();
}
function volumeHtml(v, s) {
  const p = progress.local(v.id) ?? v.progress;
  const st = !p ? 'unread' : p.finished ? 'finished' : 'reading';
  const pct = pctOf(p, v.pages);
  shelfItems.set(`work:${v.id}`, { ...v, type: 'work', title: `${s.title} ${v.series.label}`, author: s.author });
  const sub = v.series.duplicate ? '重複（同じ巻がもう 1 冊）' : `${v.pages} ページ`;
  return `<div class="book" role="button" tabindex="0" data-key="work:${esc(v.id)}" aria-label="${esc(`${s.title} ${v.series.label}`)}">
    <span class="cover"><img src="${esc(coverUrl(v.cover))}" alt="" loading="lazy" draggable="false">
      ${st === 'finished' ? '<span class="state done">読了</span>' : ''}<span class="mark">${markHtml(v.id)}</span>
      ${st === 'reading' ? `<span class="bar"><i style="width:${pct}%"></i></span>` : ''}</span>
    <span class="t">${esc(v.series.label)}</span><span class="a ${v.series.duplicate ? 'dup' : ''}">${sub}</span></div>`;
}

// ---------- 作品 ----------
async function showWork(id) {
  const root = setScreen(`<div class="top"><a class="back" href="#/gallery" aria-label="戻る">${icon.back()}</a></div><p class="note">読み込んでいます…</p>`);
  let w;
  try { w = await api.work(id); } catch { root.querySelector('.note').textContent = '作品を読めませんでした。'; return; }
  const back = w.series && net.canReadPc ? `#/series/${encodeURIComponent(w.series.id)}` : '#/gallery';
  const p = progress.local(w.id) ?? w.progress;
  const reading = p && !p.finished && p.page > 0;
  root.innerHTML = `
    <div class="top"><a class="back" href="${back}" aria-label="戻る">${icon.back()}</a><h1 class="sr">${esc(w.title)}</h1></div>
    <div class="hero">
      <span class="cover"><img src="${esc(coverUrl(w.cover))}" alt=""></span>
      <div class="info"><h2>${esc(w.title)}</h2><div class="meta">${esc(w.author)}</div>
        <div class="meta">${w.pages} ページ${p ? (p.finished ? '・読了' : `・${p.page + 1} ページまで`) : ''}</div>
        <div class="tags">${(w.tags ?? []).map((t) => `<span class="tag">${esc(t)}</span>`).join('')}</div></div>
    </div>
    <div class="actions">
      <a class="btn primary block" href="#/read/${encodeURIComponent(w.id)}">${icon.book(20)}${reading ? `続きから（${p.page + 1} ページ）` : p?.finished ? 'もう一度読む' : '読む'}</a>
      ${reading ? `<a class="btn" href="#/read/${encodeURIComponent(w.id)}?p=0">はじめから</a>` : ''}
    </div>
    <div data-slot></div>
    ${w.series?.duplicate ? '<p class="note dup">この巻はシリーズの中で番号が重なっています（別の版か、同じものがもう 1 冊）。</p>' : ''}
    ${(w.bookmarks ?? []).length ? `<h2 class="section-title">しおり</h2><div class="list">${w.bookmarks.map((b) => `<a class="item" href="#/read/${encodeURIComponent(w.id)}?p=${b}">${icon.bookmarkOn(20)}<span class="grow">${b + 1} ページ</span>${icon.chevron(18)}</a>`).join('')}</div>` : ''}
    ${w.next ? `<h2 class="section-title">次の巻</h2><div class="list"><a class="item" href="#/work/${encodeURIComponent(w.next.id)}"><span class="grow">${esc(w.next.label)}</span>${icon.chevron(18)}</a></div>` : ''}`;
  root.querySelector('[data-slot]').replaceWith(saveSlot(w));
}

// ---------- 読む ----------
async function startReading(id, pageParam) {
  if (!canOpen(id)) { history.replaceState(null, '', '#/gallery'); showGallery(); return; }
  await openReader(id, { page: pageParam != null ? Number(pageParam) : null, onClose: (w) => {
    refreshRecent();
    // ビューアから戻る：開く前にいた一覧（ギャラリー・シリーズ・検索）の、同じスクロールの位置へ（2026-12-02。前は作品の画面へ戻していた）
    location.replace(listHash);
  }, onNext: (nextId) => { location.replace(`#/read/${encodeURIComponent(nextId)}`); }, onOpen: (w) => afterOpen(w) });
}
async function resume() {
  if (!recent) await refreshRecent();
  if (!recent || !canOpen(recent.id)) { location.replace('#/gallery'); return; }
  await openReader(recent.id, { page: null, onClose: () => { refreshRecent(); location.replace(listHash); },
    onNext: (nextId) => location.replace(`#/read/${encodeURIComponent(nextId)}`), onOpen: (w) => afterOpen(w) });
}
/** 保存した巻を家で開いたら、次の巻も保存する（設定の「次の巻を先に保存」。既定オン） */
function afterOpen(w) {
  if (!prefs.autoNext || !offlineSupported || net.place !== 'home' || !net.online) return;
  if (saved.has(w.id) && w.next && !saved.has(w.next.id) && !queue.get(w.next.id)) enqueue({ id: w.next.id, title: `${w.series?.title ?? w.title} ${w.next.label}` }).catch(() => { /* 次に開いたとき */ });
}

// ---------- 検索 ----------
let searchTimer = null;
function showSearch() {
  const root = setScreen(`
    <div class="top"><h1>検索</h1></div>
    ${awayBanner()}
    <label class="search">${icon.search(20)}<input type="search" placeholder="タイトル・作者・タグ" value="${esc(view.query)}" enterkeyhint="search" autocomplete="off"></label>
    <div class="body"></div>`);
  bindBanner(root);
  const input = root.querySelector('input');
  const body = root.querySelector('.body');
  bindShelf(body);
  const run2 = async () => {
    view.query = input.value;
    const q = view.query.trim().toLowerCase();
    if (!q) { body.innerHTML = `<p class="note">${net.canReadPc ? '作品・シリーズ・作者・タグから探します。' : '外出先では、保存済みの作品の中から探します。'}</p>`; return; }
    let items;
    if (!net.canReadPc) {
      items = saved.list().filter((m) => [m.title, m.author, m.series?.title].some((x) => String(x ?? '').toLowerCase().includes(q))).map(savedAsItem);
    } else {
      try { items = (await api.works({ q: view.query, sort: 'title' })).items; } catch { body.innerHTML = '<p class="note">PC につながりませんでした。</p>'; return; }
    }
    body.innerHTML = items.length ? `<p class="note" style="margin:0 4px 10px">${items.length} 件</p><div class="shelf">${items.map(bookHtml).join('')}</div>`
      : '<div class="empty"><h2>見つかりませんでした</h2><p>別の言葉で探してください。</p></div>';
    applyPendingScroll();
  };
  input.addEventListener('input', () => { clearTimeout(searchTimer); searchTimer = setTimeout(run2, 250); });
  run2();
  if (!view.query) setTimeout(() => input.focus(), 50);
}

// ---------- 転送 ----------
async function showTransfer(keepScroll = false) {
  const items = queue.items.filter((q) => q.state !== 'done');
  const list = saved.list();
  const finished = list.filter((m) => progress.local(m.id)?.finished);
  const row = (q) => {
    const pct = Math.round(q.done / Math.max(1, q.total) * 100);
    const st = { waiting: '待っています', running: `${pct}%`, wifi: 'Wi-Fi を待っています', error: `止まりました：${q.error ?? ''}` }[q.state] ?? '';
    return `<div class="item col"><div class="saverow"><span class="grow ellipsis">${esc(q.title)}</span><span class="val">${esc(st)}</span>
      <button class="icon-btn small" data-cancel="${esc(q.id)}" aria-label="やめる">${icon.close(18)}</button></div>
      <div class="prog"><i style="width:${pct}%"></i></div><span class="note">${fmtSize(q.size)}</span></div>`;
  };
  const waiting = items.some((q) => q.state === 'wifi' || q.state === 'error');
  const root = setScreen(`
    <div class="top"><h1>転送</h1></div>
    ${awayBanner()}
    ${transferSectionHtml()}
    <h2 class="section-title">外で読む漫画の保存</h2>
    ${items.length ? `<div class="list">${items.map(row).join('')}</div>
      <div style="display:flex;gap:8px;margin-top:10px">${waiting ? '<button class="btn" data-act="resume">今すぐ始める</button>' : '<button class="btn" data-act="pause">止める</button>'}</div>
      ${waiting && net.place !== 'home' ? '<p class="note" style="margin:8px 4px 0">「今すぐ始める」は、モバイル通信でもデータを使って進めます。</p>' : ''}`
      : '<div class="list"><div class="item"><span class="grow">保存中の作品はありません</span></div></div>'}
    <h2 class="section-title">保存済み</h2>
    <div class="list">
      <div class="item"><span class="grow">${list.length} 冊</span><span class="val">${fmtSize(saved.total())} / 上限 ${prefs.limitGb} GB</span></div>
      <div class="item"><span class="grow">この端末の空き</span><span class="val" data-k="free">調べています…</span></div>
      ${finished.length ? `<button class="item" style="width:100%" data-act="drop-finished"><span class="grow">読了した ${finished.length} 冊を端末から消す</span><span class="val">${fmtSize(finished.reduce((n, m) => n + m.size, 0))}</span></button>` : ''}
    </div>
    ${list.length ? `<div class="list" style="margin-top:10px">${list.map((m) => `<div class="item"><span class="grow ellipsis">${esc(m.series ? `${m.series.title} ${m.series.label}` : m.title)}</span><span class="val">${fmtSize(m.size)}</span>
      <button class="icon-btn small" data-del="${esc(m.id)}" aria-label="端末から消す">${icon.trash(18)}</button></div>`).join('')}</div>` : ''}
    ${offlineSupported ? '' : '<p class="note" style="margin:10px 4px 0">このアドレスでは保存が使えません。iPhone では https://…ts.net のアドレスで開き、ホーム画面に追加してから使ってください。</p>'}`, keepScroll);
  bindBanner(root);
  bindTransferSection(root);
  root.querySelector('[data-act="resume"]')?.addEventListener('click', () => { resumeWifi(); });
  root.querySelector('[data-act="pause"]')?.addEventListener('click', () => { pauseAll(); });
  root.querySelectorAll('[data-cancel]').forEach((b) => b.addEventListener('click', () => removeSaved(b.dataset.cancel)));
  root.querySelectorAll('[data-del]').forEach((b) => b.addEventListener('click', async () => {
    const m = saved.get(b.dataset.del);
    if ((await ask({ title: '端末から消しますか？', body: `「${m.title}」をこの端末から消します。PC の作品と続きからは残ります。`, ok: '消す' })) === 'ok') removeSaved(m.id);
  }));
  root.querySelector('[data-act="drop-finished"]')?.addEventListener('click', async () => {
    if ((await ask({ title: '読了した作品を消しますか？', body: `読了した ${finished.length} 冊をこの端末から消します。PC の作品は残ります。`, ok: '消す' })) !== 'ok') return;
    for (const m of finished) await removeSaved(m.id);
  });
  try {
    const est = await navigator.storage?.estimate?.();
    const el = root.querySelector('[data-k="free"]');
    if (el) el.textContent = est?.quota ? fmtSize(Math.max(0, est.quota - (est.usage ?? 0))) : '分かりません';
  } catch { /* 出さない */ }
}

// ---------- 設定 ----------
async function showSettings() {
  const choice = (attr, k, label, on) => `<button class="item" style="width:100%" ${attr}="${k}"><span class="grow">${label}</span>${on ? '<span class="on">選択中</span>' : ''}</button>`;
  const toggle = (attr, label, on) => `<button class="item" style="width:100%" ${attr} role="switch" aria-checked="${on}"><span class="grow">${label}</span><span class="val">${on ? 'オン' : 'オフ'}</span></button>`;
  const root = setScreen(`
    <div class="top"><h1>設定</h1></div>
    <h2 class="section-title">つないでいる PC</h2>
    <div class="list">
      <div class="item"><span class="grow">PC</span><span class="val" data-k="pc">確かめています…</span></div>
      <div class="item"><span class="grow">今いる場所</span><span class="val">${!net.online ? 'つながっていない' : net.place === 'home' ? '家' : '外出先'}</span></div>
      <button class="item" style="width:100%" data-act="logout"><span class="grow danger">接続を解除</span></button>
    </div>
    <h2 class="section-title">外出先の扱い</h2>
    <div class="list">
      ${choice('data-away', 'saved', '保存済みだけ読む（モバイル通信を使わない）', settings.away === 'saved')}
      ${choice('data-away', 'free', '制限しない（外でも PC の棚を小さくして読む）', settings.away === 'free')}
    </div>
    <p class="note" style="margin:8px 4px 0">外の Wi-Fi にいるときは、ギャラリーの上の「今は Wi-Fi」でその場だけ PC の棚を読めます。</p>
    <h2 class="section-title">端末への保存</h2>
    <div class="list">
      ${toggle('data-autonext', '保存した巻を家で読んだら、次の巻も保存する', prefs.autoNext)}
      ${toggle('data-dropfin', '読了したら端末から消す', prefs.dropFinished)}
      <div class="item"><span class="grow">保存の上限</span><span class="seg" role="group" aria-label="保存の上限">${[2, 5, 10, 20].map((g) => `<button data-limit="${g}" aria-pressed="${prefs.limitGb === g}">${g} GB</button>`).join('')}</span></div>
    </div>
    <h2 class="section-title">読み方の既定</h2>
    <div class="list">
      ${choice('data-dir', 'rtl', '右とじ（日本の漫画）', settings.direction === 'rtl')}
      ${choice('data-dir', 'ltr', '左とじ', settings.direction === 'ltr')}
      ${toggle('data-spread', '横向きのとき見開きにする', settings.spread)}
    </div>
    <p class="note" style="margin:16px 4px 0">MediaShelf Go（PC の MediaShelf の棚を、iPhone で読む画面）</p>`);
  root.querySelectorAll('[data-away]').forEach((b) => b.addEventListener('click', () => { settings.away = b.dataset.away; showSettings(); refreshRecent(); }));
  root.querySelectorAll('[data-dir]').forEach((b) => b.addEventListener('click', () => { settings.direction = b.dataset.dir; showSettings(); }));
  root.querySelector('[data-spread]').addEventListener('click', () => { settings.spread = !settings.spread; showSettings(); });
  root.querySelector('[data-autonext]').addEventListener('click', () => { prefs.autoNext = !prefs.autoNext; showSettings(); });
  root.querySelector('[data-dropfin]').addEventListener('click', () => { prefs.dropFinished = !prefs.dropFinished; showSettings(); });
  root.querySelectorAll('[data-limit]').forEach((b) => b.addEventListener('click', () => { prefs.limitGb = Number(b.dataset.limit); showSettings(); }));
  root.querySelector('[data-act="logout"]').addEventListener('click', async () => {
    const r = await ask({ title: '接続を解除しますか？', body: 'この端末と PC のつながりを消します。もう一度使うには、PC で出したコードでペアリングし直します。保存した作品は残ります。', ok: '解除する' });
    if (r !== 'ok') return;
    try { await api.logout(); } catch { /* PC につながらなくても、この端末では解除する */ }
    paired = false;
    showPair();
  });
  try {
    const p = await api.ping();
    root.querySelector('[data-k="pc"]').textContent = p.serverName;
  } catch { root.querySelector('[data-k="pc"]').textContent = 'つながっていません'; }
}

// ---------- ペアリング ----------
function guessDeviceName() {
  const ua = navigator.userAgent;
  if (/iPhone/.test(ua)) return 'iPhone';
  if (/iPad/.test(ua)) return 'iPad';
  if (/Android/.test(ua)) return 'Android';
  if (/Windows/.test(ua)) return 'Windows の PC';
  if (/Macintosh/.test(ua)) return 'Mac';
  return 'ブラウザー';
}
function showPair(message = '') {
  paired = false;
  closeReader();
  screen = null;
  const ios = /iPhone|iPad/.test(navigator.userAgent);
  const standalone = navigator.standalone === true || window.matchMedia('(display-mode: standalone)').matches;
  app.innerHTML = '';
  const el = h(`<main class="screen pair"><div class="wide" style="max-width:420px">
    <div class="pair-hero"><img src="icon.svg" alt="" width="72" height="72"><h1>MediaShelf Go</h1>
      <p class="sub" style="font-size:14px">PC の MediaShelf の設定（スマホから見る）で「端末を追加」を押し、出てきた 6 桁のコードを入れてください。</p></div>
    ${ios && !standalone ? '<div class="banner light"><div class="grow">先に、共有ボタンの「ホーム画面に追加」をしてから、ホーム画面のアイコンで開いてペアリングしてください（Safari とホーム画面のアプリは、ペアリングも保存も別に覚えます）。</div></div>' : ''}
    ${offlineSupported ? '' : '<div class="banner"><div class="grow">このアドレスでは、外で読むための保存が使えません。iPhone では https://…ts.net のアドレスで開いてください。</div></div>'}
    <form class="pair-form">
      <label>ペアリングコード<input class="code" inputmode="numeric" autocomplete="one-time-code" maxlength="7" placeholder="000 000" aria-label="ペアリングコード"></label>
      <label>この端末の名前（PC の一覧に出ます）<input class="name" maxlength="40"></label>
      <p class="err" role="alert" ${message ? '' : 'hidden'}>${esc(message)}</p>
      <button class="btn primary block" type="submit">つなぐ</button>
      <p class="note">家の Wi-Fi か、Tailscale でつないでいるときに使えます。</p>
    </form></div></main>`);
  app.append(el);
  const code = el.querySelector('.code'), name = el.querySelector('.name'), err = el.querySelector('.err'), btn = el.querySelector('button[type=submit]');
  name.value = store.get('deviceName', guessDeviceName());
  code.addEventListener('input', () => {
    const d = code.value.replace(/\D/g, '').slice(0, 6);
    code.value = d.length > 3 ? `${d.slice(0, 3)} ${d.slice(3)}` : d;
  });
  el.querySelector('form').addEventListener('submit', async (e) => {
    e.preventDefault();
    const digits = code.value.replace(/\D/g, '');
    if (digits.length !== 6) { err.hidden = false; err.textContent = '6 桁の数字を入れてください。'; code.focus(); return; }
    btn.disabled = true;
    try {
      store.set('deviceName', name.value.trim());
      await api.pair(digits, name.value.trim());
      paired = true;
      location.hash = '#/gallery';
      location.reload();
    } catch (ex) {
      err.hidden = false; err.textContent = ex.message; btn.disabled = false; code.select();
    }
  });
  code.focus();
}

boot();
