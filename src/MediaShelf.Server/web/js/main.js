// MediaShelf Go：画面の切り替えと、ギャラリー（メディア別のいちばん上と漫画の棚）・シリーズ・作品・送る・設定・ペアリングの画面。
// 下のメニューは「ギャラリー／保存済み／最後に見たメディア（真ん中・大きく）／集める／作る」、ギャラリーの上は「メディア別／作者別／コミケモード」、
// 残り（公開フォルダー・新着の整理・送る・設定など）はサイドバー（drawer.js）。2026-12-17 ユーザー決定（ADR 0020）。
import { after, api, coverUrl, isOff, marks, net, progress, recheck, reconnect, settings, store } from './api.js';
import { closeComikeMap, showComike } from './comike.js';
import { comikeToday, sendChanges } from './comike-data.js';
import { showAuthors } from './authors.js';
import { isGone } from './change.js';
import { showCollections } from './collections.js';
import { showCreate } from './create.js';
import { bindDeliver, deliverRow, startDelivery } from './deliver.js';
import { kindIcon, newTurn, openWorkById, problem, ready, say, showDesk, showWorks } from './desk.js';
import { bindDrawer, openDrawer } from './drawer.js';
import { showGuide } from './guide.js';
import { icon } from './icons.js';
import { dropLocked, enqueue, finishWipes, fmtSize, isKept, isLoose, offlineSupported, packageOf, pauseAll, prefs, queue, removeSaved, resumeWifi, roomFor, run, saved, takeUp } from './offline.js';
import { box } from './kept.js';
import { moveOld } from './moveold.js';
import { bindTransferSection, closeFileViewer, isWorkRoot, openAgain, openSaved, positionOf, showFiles, soleRoot, stopFind, transferSectionHtml } from './files.js';
import { closeReader, openReader } from './reader.js';
import { queueActions, refreshSaved, showSaved, thumbOf } from './saved.js';
import { attachScrollbar } from './scrollbar.js';
import { goBack, goUpTo, isMoving, rename, settleTrail, swapTo } from './trail.js';

const app = document.getElementById('app');
export const esc = (s) => String(s ?? '').replace(/[&<>"']/g, (c) => ({ '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;', "'": '&#39;' })[c]);
export const h = (html) => { const t = document.createElement('template'); t.innerHTML = html.trim(); return t.content.firstElementChild; };

const view = { media: null, sort: 'recent', filter: 'all', shelfQuery: '', searching: false, folder: null };
let screen = null;     // 今の画面の要素
let recent = null;     // 最後に見たメディア（漫画なら作品、ほかは { media: true, …store の 'last' }）
let paired = true;
let listHash = '#/gallery';   // ビューアを閉じたら戻る画面（開く前にいた一覧）
let galleryHash = '#/gallery';   // 巻の一覧の「戻る」の先（最後に見たギャラリーのフォルダーか検索）
let placeHash = '#/gallery';     // ギャラリーの中で最後に見ていた場所（メディア別・作者別・コミケモード）。下のメニューの「ギャラリー」の行き先
const PLACES = { media: 'ギャラリー', authors: '作者別', collections: 'コレクション', saved: '保存済み', collect: '集める', inbox: '新着の整理', create: '作る', results: '生成結果' };
let from = { hash: '#/gallery', place: 'media' };   // フォルダーの作品を開く前にいた一覧
/** フォルダーの作品の中から戻る先 */
export const workPlace = () => ({ hash: from.hash, name: PLACES[from.place] ?? '戻る' });
let place = 'media';
/** 今どこにいるか（サイドバーと下のメニューの印） */
export const currentPlace = () => place;
let lastHash = null;
let searchTimer = null;
const scrollMemo = new Map(); // 画面ごとのスクロールの位置（ビューアから戻ったとき元の所に戻す）
let pendingScroll = null;

// ---------- 新しい版 ----------
// 画面のファイルは覚えたものを先に出し、新しい版は裏で取ってくる（sw.js）。そのままだと開き直すまで前の版で動くので
// （2026-12-18 ユーザー指摘「PCで起動するを押すと、スマホで遊ぶにはMoonlight...と出る」：前の版の案内が出ていた）、新しい版が届いたら知らせる
function watchUpdate() {
  if (!navigator.serviceWorker.controller) return;   // 初めて開いたとき（届いたのは今の版）
  navigator.serviceWorker.addEventListener('controllerchange', () => {
    if (document.querySelector('.update-toast')) return;
    const el = h('<div class="toast update-toast" role="status"><span class="grow">MediaShelf Go の新しい版が届きました</span><button>更新する</button></div>');
    el.querySelector('button').addEventListener('click', () => location.reload());
    document.body.append(el);
  });
}

// ---------- 起動 ----------
// PC の返事がこれより早ければ、待ってから画面を出す（すぐ切り替わって、ちらつかないように）。遅ければ先に画面を出し、保存したものから使えるようにする
// （2026-12-26 ユーザー指摘「立ち上がりが遅いことがある。オフラインコンテンツの表示にも時間がかかる」：PC が眠っていると 1 分近く「読み込んでいます…」のままだった）
// 前に開いたときの画面（start）と一覧（media）を覚えてあれば、まったく待たずに出し、違っていたら返事が来てから直す（2026-12-29 ユーザー指摘「Go の起動が長い問題がまだ残っています」）
const GRACE = 300;
const took = { door: Math.round(performance.getEntriesByType('navigation')[0]?.responseStart ?? 0), parts: Math.round(performance.now()) };   // 起動にかかった時間（ミリ秒。設定に出す）
let touched = false;
let first = null;   // 何も選ばれずに始めた画面。違っていたら、返事が来てから移る
async function boot() {
  if (offlineSupported) {
    // 新しい版があるかは、画面を出したあとに sw.js だけで確かめる
    navigator.serviceWorker.register('sw.js').then((r) => setTimeout(() => r.update().catch(() => { /* 次に開いたとき */ }), 3000)).catch(() => { /* 保存が使えないだけ */ });
    watchUpdate();
  }
  window.addEventListener('pointerdown', () => { touched = true; }, { once: true, capture: true });
  net.asking = true;
  const asked = reconnect().finally(() => { net.asking = false; took.pc = Math.round(performance.now()); });
  const known = !!store.get('off', null), free = !location.hash;
  // 会場では、ほかのアプリと行き来するうちに iOS がこの画面を閉じることがある。開催日に少し前までコミケモードを見ていたら、そこから始める
  const fair = free && comikeToday() && Date.now() - store.get('comike.seen', 0) < 6 * 36e5;
  const last = known && free ? store.get('start', null) : null;
  let met = null;   // true：つながった・false：つながらない・null：まだ分からない
  if (!(known && fair) && !(last === 'saved' || (last === 'gallery' && mediaList))) {
    try {
      met = known ? await Promise.race([asked, after(GRACE, null)]) : await asked;   // 一度もつないでいない端末は、ペアリングが要るかを確かめてから
    } catch { showPair(); return; }
  }
  if (!met) net.online = false;
  if (fair) history.replaceState(null, '', '#/comike');
  else if (free && (met === null ? last === 'saved' : !net.canReadPc)) history.replaceState(null, '', '#/saved');   // 外出先・PC が閉じているときは、読めるものから
  start();
  if (free && !fair) first = location.hash;   // 描くと、いちばん上の画面の名前が付く
  took.screen = Math.round(performance.now());
  if (met !== null) { moveStart(); begin(); return; }
  asked.then(settle, () => { /* ペアリングの画面に移る */ });
}
/** 次に開いたときの画面を覚え、始めた画面が PC の返事と違っていたら移る（ギャラリー ⇔ 保存済み）。もう何か選んでいれば、そのまま */
function moveStart() {
  store.set('start', net.canReadPc ? 'gallery' : 'saved');
  if (first === null || location.hash !== first) return false;
  const r = currentRoute();
  if (!net.canReadPc && r !== 'saved') { first = '#/saved'; swapTo('#/saved'); return true; }
  if (net.canReadPc && r === 'saved' && !touched) { first = null; swapTo('#/gallery'); return true; }
  return false;
}
// 家にいても、Tailscale はつなぎ始めだけ中継を通ることがあり、PC からは外出先に見える。少しあとに聞き直す
async function confirmPlace() {
  for (const ms of [2500, 5000]) {
    if (!net.online || net.place === 'home') return;
    await after(ms);
    if (net.online && net.place !== 'home' && document.visibilityState === 'visible') await recheck();
  }
}
/** つながるかが決まってから始めること：保存の続き・できたものの受け取り・PC との突き合わせ */
function begin() {
  confirmPlace().finally(() => { first = null; });
  if (net.place === 'home' && net.online) resumeWifi(); else run();
  startDelivery();
  finishWipes().catch(() => { /* 次に開いたとき */ });
  dropLocked().catch(() => { /* つながったときに、また確かめる */ });
  sendChanges().catch(() => { /* ペアリングが切れていたら、次に PC に聞いたときに分かる */ });
  setTimeout(moveOld, 3000);   // 出したばかりの画面の絵を先に
}
/** 先に画面を出したあと、PC の返事が届いた（か、あきらめた） */
function settle() {
  if (!screen) return;   // ペアリングの画面に移った
  const moved = moveStart();
  begin();
  refreshRecent();
  if (moved) return;
  const r = currentRoute();
  if (r === 'read' || r === 'resume') return;   // 読んでいる本はそのまま
  if (r === 'saved') { lateBanner(); return; }
  const blocked = !!screen.querySelector('.empty, .banner, .mcards.kept') || r === 'transfer' || r === 'settings';
  if (!blocked && (!net.online || screen.contains(document.activeElement) && document.activeElement.matches('input, textarea'))) return;
  scrollMemo.set(lastHash, screen.scrollTop);
  route();
}
/** 保存済みの一覧に、つながらない・外出先の知らせを後から足す。見ている途中の並びは動かさず、押そうとした指が別の作品に当たらないようにする */
function lateBanner() {
  const banner = awayBanner(), top = screen.querySelector('.top');
  if (!banner || !top || top.querySelector('.back') || screen.querySelector('.banner') || screen.scrollTop > 0) return;
  top.after(h(banner));
  bindBanner(screen);
  screen.style.pointerEvents = 'none';
  setTimeout(() => { if (screen) screen.style.pointerEvents = ''; }, 350);
}

function start() {
  app.innerHTML = '';
  screen = h('<main class="screen"></main>');
  app.append(screen, navBar());
  attachScrollbar(screen);
  bindDrawer(screen);
  screen.addEventListener('click', (e) => {
    if (e.target.closest('.menu-btn')) { openDrawer(); return; }
    // ← とパンくずは、新しく開くのではなく、履歴の中のその画面へ戻る（端からのスワイプと同じ行き先になる）
    const up = e.target.closest('a.back, .crumbs a');
    if (!up || e.defaultPrevented || e.ctrlKey || e.metaKey || e.shiftKey) return;
    e.preventDefault();
    if (up.matches('.back')) goBack(up.getAttribute('href')); else goUpTo(up.getAttribute('href'), trailEnv);
  });
  window.addEventListener('hashchange', () => { if (!isMoving()) route(); });
  window.addEventListener('msgo:last', refreshRecent);
  window.addEventListener('msgo:offline', onOfflineChange);
  // 使っている途中で PC の MediaShelf が閉じられた：一覧は保存済みだけにする（ビューアはそのまま。保存した作品なら読み続けられる）
  window.addEventListener('msgo:pcdown', () => {
    const r = currentRoute();
    if (['gallery', 'authors', 'collections', 'files', 'desk', 'create'].includes(r)) route();
    refreshRecent();
  });
  // つながり直した・家と外を行き来した：保存の並びを合わせ、古くなった知らせの出ている画面は描き直す（ビューアはそのまま）
  window.addEventListener('msgo:net', () => {
    if (net.online && net.place === 'home') resumeWifi();
    else if (net.online && !net.canReadPc) pauseAll();   // 家で頼んだ保存を、モバイル通信で続けない（家に戻ると続ける）
    const r = currentRoute();
    if (moveStart()) { /* 移った先で描く */ } else if (r !== 'read' && r !== 'resume' && screen.querySelector('.banner, [data-act="go"], [data-act="connect"]') || (!net.canReadPc && ['gallery', 'authors', 'collections', 'files', 'desk'].includes(r))) route();
    refreshRecent();
    startDelivery();
  });
  route();
  refreshRecent();
}

window.addEventListener('msgo:unauthorized', () => { if (paired) showPair('もう一度ペアリングしてください（PC で解除されたか、期限が切れました）'); });

function navBar() {
  const nav = h(`<nav class="nav" aria-label="メニュー">
    <a href="#/gallery" data-tab="gallery">${icon.gallery()}<span>ギャラリー</span></a>
    <a href="#/saved" data-tab="saved">${icon.download()}<span>保存済み</span></a>
    <a href="#/resume" class="center" data-tab="resume" aria-label="最後に見たメディア"><span class="pod empty-pod">${icon.play(26)}</span></a>
    <a href="#/desk/collect" data-tab="collect">${icon.globe()}<span>集める</span></a>
    <a href="#/create" data-tab="create">${icon.pencil()}<span>作る</span></a>
  </nav>`);
  nav.querySelector('[data-tab="resume"]').addEventListener('click', (e) => {
    // 漫画のほかは、今の画面の上にビューアを重ねる（閉じたら、ここへ戻る）
    if (recent?.media) { e.preventDefault(); openAgain(recent); } else if (!recent) { e.preventDefault(); say('まだ何も開いていません。開いたものを、ここから続けられます。'); }
  });
  // PC で切った機能は、場所を変えずに淡色にし、押すと理由を出す
  nav.addEventListener('click', (e) => {
    const tab = e.target.closest('a[aria-disabled="true"]');
    if (tab) { e.preventDefault(); say(`「${tab.textContent.trim()}」は、PC の設定で切っています。`); }
  });
  markOff(nav);
  return nav;
}
const markOff = (nav) => nav?.querySelectorAll('[data-tab]').forEach((a) => { if (isOff(a.dataset.tab)) a.setAttribute('aria-disabled', 'true'); else a.removeAttribute('aria-disabled'); });
window.addEventListener('msgo:features', () => markOff(document.querySelector('.nav')));

// PC のフォルダーを開くことにしていれば（外出先で確かめたあと）、そこの本も読める
const canOpen = (id) => net.canReadPc || saved.has(id) || net.canReadFiles;
const pctOf = (p, pages) => (p ? (p.finished ? 100 : Math.round((p.page + 1) / pages * 100)) : 0);

let recentAsked = 0;
async function refreshRecent() {
  const n = ++recentAsked;
  // 真ん中は「この端末で最後に見たもの（種類を問わない）」と、PC で最後に読んだ漫画のうち新しいほう。読めない作品（外出先で保存していない）は出さない
  const local = store.get('last', null);
  let item = null;
  if (net.canReadPc) {
    try { item = await api.recent(); } catch { /* つながらなければ端末の記録だけ */ }
  }
  if (local && (!item || Date.parse(local.at) > Date.parse(item.lastOpenedAt ?? 0)) && local.kind) {
    item = net.online || saved.has(local.id) ? { ...local, media: true } : null;
  } else if (local && !local.kind && (!item || Date.parse(local.at) > Date.parse(item.lastOpenedAt ?? 0)) && canOpen(local.id)) {
    const m = saved.get(local.id);
    try { item = isLoose(m) ? savedAsItem(m) : await api.work(local.id); } catch { item = m; }
  }
  if (n !== recentAsked) return;   // 聞いている間に、新しく聞き直した
  if (item && !item.media && !canOpen(item.id)) item = null;
  recent = item;
  const pod = document.querySelector('.nav .pod');
  if (!pod) return;
  if (!item) { pod.className = 'pod empty-pod'; pod.innerHTML = icon.play(26); pod.parentElement.setAttribute('aria-label', '最後に見たメディア（まだありません）'); return; }
  const pct = item.media ? positionOf(item) : pctOf(progress.of(item), item.pages);
  pod.className = 'pod';
  pod.innerHTML = `${item.media ? kindIcon(item.kind) : ''}<img src="${esc(item.media ? item.cover : coverUrl(item.cover))}" alt=""><span class="ring"><i style="width:${pct}%"></i></span>`;
  pod.querySelector('img').addEventListener('error', (e) => e.target.remove());
  pod.parentElement.setAttribute('aria-label', `最後に見たメディア：${item.title}${pct ? `（${pct}%）` : ''}`);
}

// ---------- 画面の切り替え ----------
const trailEnv = { soleRoot, workFrom: (id) => (isWorkRoot(id) ? from.hash : null) };
function route() {
  if (!screen) return;
  const wait = settleTrail(trailEnv);
  if (wait) wait.then(draw); else draw();
}
function draw() {
  const [, first = '', id = ''] = location.hash.replace(/^#/, '').split('/');
  const name = first.split('?')[0] || 'gallery';
  const params = new URLSearchParams(location.hash.split('?')[1] ?? '');
  const hash = location.hash || '#/gallery';
  newTurn();   // 前の画面のための返事を捨てる
  const sub = id.split('?')[0];
  const inWork = name === 'files' && isWorkRoot(sub);   // フォルダーの作品の中：開く前にいた所のまま
  const at = name === 'gallery' ? 'media' : name === 'desk' ? (['collect', 'site'].includes(sub) ? 'collect' : 'inbox') : name === 'create' && sub === 'results' ? 'results' : name;
  if (inWork) place = from.place;
  else if (!['series', 'vols', 'work', 'read', 'resume', 'search'].includes(name)) { place = at; if (PLACES[at]) from = { hash, place }; }
  if (['media', 'authors', 'comike'].includes(place)) placeHash = `#/${place === 'media' ? 'gallery' : place}`;
  const tab = { media: 'gallery', authors: 'gallery', comike: 'gallery', collections: 'gallery', saved: 'saved', collect: 'collect', inbox: 'collect', create: 'create', results: 'create' }[place];
  document.querySelectorAll('.nav a').forEach((a) => {
    if (a.dataset.tab === tab) a.setAttribute('aria-current', 'page'); else a.removeAttribute('aria-current');
    if (a.dataset.tab === 'gallery') a.setAttribute('href', placeHash);
  });
  const idClean = decodeURIComponent(id.split('?')[0]);
  if (lastHash && lastHash !== hash && !/^#\/(read|resume)/.test(lastHash)) scrollMemo.set(lastHash, screen.scrollTop);
  if (name !== 'read' && name !== 'resume') { listHash = hash; pendingScroll = scrollMemo.get(hash) ?? null; }
  if (['gallery', 'saved', 'authors'].includes(name)) galleryHash = hash;
  lastHash = hash;
  if (name !== 'read' && name !== 'resume') closeReader();
  if (name !== 'files') closeFileViewer();
  if (name !== 'files' && name !== 'read') stopFind();   // 見ていないのに、PC がフォルダーをたどり続けないように
  if (name !== 'comike' || idClean !== 'map') closeComikeMap();
  switch (name) {
    case 'series': return showSeries(idClean);
    case 'vols': return showBundle(idClean);
    case 'work': return showWork(idClean);
    case 'read': return startReading(idClean, params.get('p'));
    case 'resume': return resume();
    case 'search': swapTo('#/gallery?q='); return;   // 前の版の「検索」のタブ
    case 'saved': return showSaved(idClean);
    case 'authors': return showAuthors(params);
    case 'collections': return showCollections(params);
    case 'create': return showCreate(idClean);
    case 'game': swapTo('#/desk'); return;   // 前の版の「ゲームを遊ぶ準備」（ADR 0022 でなくした）
    case 'transfer': return showTransfer();
    case 'files': return showFiles();
    case 'comike': return showComike(idClean, params);
    case 'guide': return showGuide(idClean, params);
    case 'desk': return showDesk(idClean, params);
    case 'settings': return showSettings();
    default:
      if (params.get('t') === 'saved') { swapTo('#/saved'); return; }   // 前の版の「ギャラリー › 保存済み」
      if (params.has('q')) return ready('<div class="top"><h1>ギャラリー</h1></div>', route) && showWorks('all', params);
      return showMedia(params);
  }
}
export const currentRoute = () => location.hash.replace(/^#\//, '').split(/[/?]/)[0] || 'gallery';

/** 今の画面のまま、アドレスだけを変える（探す言葉・配置図のホールなど。戻ってきたときに同じ所から始める） */
export function replaceHash(hash) {
  rename(hash);
  lastHash = listHash = hash;
}
export { goBack, swapTo };

/** ギャラリーの上の切り替え（3 つで固定） */
export function placeTabs(cur) {
  const tabs = [['media', 'メディア別', '#/gallery'], ['authors', '作者別', '#/authors'], ['comike', '即売会', '#/comike']];
  return `<nav class="seg places" aria-label="ギャラリーの見方">${tabs.map(([k, label, href]) =>
    `<a href="${href}" ${k === cur ? 'aria-current="page"' : ''}>${label}</a>`).join('')}</nav>`;
}

// 保存の進み具合が変わったら、それを出している画面だけ描き直す
let redrawTimer = null;
function onOfflineChange() {
  // 知らせは細かく続けて届く。届くたびに待ち直すと、終わるまで描き直さなくなる
  redrawTimer ??= setTimeout(() => {
    redrawTimer = null;
    const r = currentRoute();
    if (r === 'saved' && !/^#\/saved\/./.test(location.hash)) refreshSaved();
    else if (r === 'work') document.querySelectorAll('[data-save-slot]').forEach((el) => el.dispatchEvent(new Event('refresh')));
    else refreshMarks();
  }, 120);
}

/** 画面を描く。keepScroll なら、中身を入れ終えたあとの applyPendingScroll で今の位置に戻す（一覧は、入れるまで高さがない） */
export function setScreen(html, keepScroll = false) {
  if (keepScroll) pendingScroll ??= screen.scrollTop;
  screen.innerHTML = `<div class="wide">${html}</div>`;
  // いちばん上の画面（戻るのない画面）には、サイドバーを出すボタンを付ける
  const top = screen.querySelector('.top');
  if (top && !top.querySelector('.back')) top.prepend(h(`<button class="icon-btn menu-btn" aria-label="サイドバーを開く">${icon.menu()}</button>`));
  screen.scrollTop = 0;
  return screen.firstElementChild;
}

/** PC の一覧を読めないときの見出し */
export const whyClosed = () => (net.online ? '外出先です' : net.asking ? 'PC につないでいます…' : 'PC につながっていません');
export function awayBanner() {
  if (net.asking) return '';   // まだ分からない
  if (!net.online) return `<div class="banner">${icon.cloudOff(20)}<div class="grow">PC につながっていません（PC の MediaShelf が閉じているか、PC が眠っています）。保存したものだけ開けます。</div><button class="act" data-act="connect">つなぐ</button></div>`;
  if (net.place === 'home') return '';
  if (net.canReadPc) return `<div class="banner light">${icon.wifi(20)}<div class="grow">外出先です。データを少なくするため、表紙とページを小さくして読みます。</div></div>`;
  return `<div class="banner">${icon.cloudOff(20)}<div class="grow">外出先です。モバイル通信を使わないよう、保存したものだけを出しています。</div><button class="act" data-act="wifi">今は Wi-Fi</button></div>`;
}
export function bindBanner(root) {
  root.querySelector('[data-act="connect"]')?.addEventListener('click', async () => {
    if (await reconnect().catch(() => false)) { route(); refreshRecent(); } else say('PC につながりませんでした。');
  });
  root.querySelector('[data-act="wifi"]')?.addEventListener('click', () => { net.wifiHere = true; resumeWifi(); route(); refreshRecent(); });
}

// ---------- 確かめるシート ----------
/** 待つ前に呼ぶ。返した関数は、待つ間にほかの画面へ移ったか、ほかのものを開いていたら false（後から届いた返事で、画面を奪わない） */
let opening = 0;
export function stillHere() {
  const n = ++opening, at = location.hash;
  return () => n === opening && location.hash === at;
}
let dropAsk = null;
/** 出ているシートを外す（確かめている途中のものは「やめる」にする） */
export function dropSheet() {
  document.querySelector('.ask')?.remove();
  const drop = dropAsk;
  dropAsk = null;
  drop?.();
}
/**
 * 出したばかりのシートの決まり：続けて押した 2 回目を受け取らない（前のシートと同じ所に出た、別のボタンに当たる）。
 * 「戻る」などでほかの画面へ移ったら閉じる。返した関数は、閉じるときに呼ぶ
 */
export function calmSheet(el, close) {
  const from = Date.now();
  el.addEventListener('click', (e) => { if (e.detail > 0 && Date.now() - from < 350) { e.preventDefault(); e.stopImmediatePropagation(); } }, true);
  const away = () => { if (Date.now() - from > 450) close(); };
  window.addEventListener('hashchange', away);
  return () => window.removeEventListener('hashchange', away);
}
/** 確かめる。返すのは 'ok'・'alt'・'cancel' のどれか */
export function ask({ title, body, ok, alt = null, cancel = 'やめる' }) {
  return new Promise((done) => {
    dropSheet();
    const el = h(`<div class="ask" role="dialog" aria-modal="true"><div class="sheet">
      <div class="grab"></div><h2 class="ask-title">${esc(title)}</h2><p class="sub" style="font-size:14px">${esc(body)}</p>
      <div class="btns">${ok ? `<button class="btn primary block" data-r="ok">${esc(ok)}</button>` : ''}${alt ? `<button class="btn block" data-r="alt">${esc(alt)}</button>` : ''}
      <button class="btn block plain-btn" data-r="cancel">${esc(cancel)}</button></div></div></div>`);
    const close = (r) => { el.remove(); calm(); document.removeEventListener('keydown', onKey); if (dropAsk === drop) dropAsk = null; done(r); };
    const onKey = (e) => { if (e.key === 'Escape') close('cancel'); };
    const drop = dropAsk = () => close('cancel');
    const calm = calmSheet(el, drop);
    document.addEventListener('keydown', onKey);
    el.addEventListener('click', (e) => { if (e.target === el) close('cancel'); });
    el.querySelectorAll('[data-r]').forEach((b) => b.addEventListener('click', () => close(b.dataset.r)));
    document.body.append(el);
    el.querySelector('button')?.focus();
  });
}

/** 保存を始める。外出先（モバイル通信かもしれない）では、使う量を出して確かめる */
export async function startSaving(works) {
  if (!offlineSupported) {
    await ask({ title: '保存は使えません', body: 'このアドレスでは保存できません。iPhone では https://…ts.net のアドレスで開き、ホーム画面に追加してから使ってください。', ok: null, cancel: '閉じる' });
    return;
  }
  const again = works.filter((w) => takeUp(w.id)), todo = works.filter((w) => !saved.has(w.id) && !queue.get(w.id));
  if (again.length) say('止まっていた保存を、続きから始めます。');
  if (!todo.length) return;
  const pkgs = [];   // 1 冊ずつ聞く（PC は 1 冊ごとに書庫を開くので、何十冊も一度に頼むと HDD が詰まる）
  try { for (const w of todo) pkgs.push(await packageOf(w.id)); } catch (e) { await ask({ title: '保存できません', body: e.message, cancel: '閉じる' }); return; }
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
      el.innerHTML = `<div class="saverow"><span class="sub grow">${esc(text)}</span>${q.state === 'error' ? '<button class="link" data-act="again">再開</button><button class="link" data-act="drop">やめる</button>' : '<a class="link" href="#/saved">保存済みで見る</a>'}</div>
        <div class="prog"><i style="width:${pct}%"></i></div>`;
      el.querySelector('[data-act="again"]')?.addEventListener('click', () => { resumeWifi(work.id); draw(); });
      el.querySelector('[data-act="drop"]')?.addEventListener('click', () => { removeSaved(work.id); draw(); });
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
/** 作品の絵の左上の印（保存済み・保存している途中）。保存の進み具合が変わると描き直す */
export const markSlot = (id) => `<span data-mark="${esc(id)}">${markHtml(id)}</span>`;
export function bookHtml(item) {
  const isSeries = item.type === 'series';
  shelfItems.set(keyOf(item), item);
  const p = !isSeries ? progress.of(item) : null;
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
export function savedAsItem(m) {
  return { type: 'work', id: m.id, title: m.series ? `${m.series.title} ${m.series.label}` : m.title, author: m.author, pages: m.pages ?? m.count, cover: m.cover ?? thumbOf(m.id),
    progress: null, addedAt: m.addedAt ?? m.savedAt };
}
/** 保存の進み具合が変わったら、出ている表紙の印だけ描き直す */
function refreshMarks() {
  document.querySelectorAll('.screen .book[data-key^="work:"] .mark').forEach((el) => {
    const id = el.closest('.book').dataset.key.slice(5);
    const html = markHtml(id);
    if (el.innerHTML !== html) el.innerHTML = html;
  });
  document.querySelectorAll('.screen [data-mark]').forEach((el) => { const html = markHtml(el.dataset.mark); if (el.innerHTML !== html) el.innerHTML = html; });
}
export function applyPendingScroll() {
  if (pendingScroll == null) return;
  screen.scrollTop = pendingScroll;
  pendingScroll = null;
}
/** 画面の一部を作り直しても、見ている所を動かさない */
export function holdScroll(work) { const top = screen.scrollTop; work(); screen.scrollTop = top; }

/** 指を離したときに続けて届くクリックを 1 回だけ捨てる：長押しで出したメニューを閉じたり、タップで画面が替わったときに、下から出てきたものを押したりしないように */
export function swallowNextClick() {
  const eat = (e) => { e.stopPropagation(); e.preventDefault(); done(); };
  const done = () => { document.removeEventListener('click', eat, true); clearTimeout(t); };
  document.addEventListener('click', eat, true);
  const t = setTimeout(done, 1500);   // クリックが来ない端末（iOS の長押しなど）では、少しして外す
  document.addEventListener('pointerdown', done, { capture: true, once: true });
}

/** 押す・長押しする（PC では右クリック）。一覧の入れ物に、押すものの種類ごとに 1 回だけ付ける */
export function bindPress(root, selector, open, menu) {
  if (root.dataset.bound?.includes(selector)) return;   // 1 つの入れ物に、種類の違うものを並べることがある（保存済み）
  root.dataset.bound = `${root.dataset.bound ?? ''} ${selector}`;
  let timer = null, startAt = null, long = false, pressed = null;
  const cancel = () => { clearTimeout(timer); timer = null; pressed?.classList.remove('pressing'); pressed = null; };
  root.addEventListener('pointerdown', (e) => {
    long = false;
    const el = e.target.closest(selector);
    if (!el || e.button > 0) return;
    pressed = el; startAt = { x: e.clientX, y: e.clientY };
    el.classList.add('pressing');
    // 長押しで文字が選ばれないよう、CSS で選べなくしたうえで、選ばれていたら外す（2026-12-02 ユーザー指摘「テキスト選択状態になったりする」）
    timer = setTimeout(() => { long = true; cancel(); navigator.vibrate?.(10); window.getSelection?.()?.removeAllRanges(); swallowNextClick(); menu(el); }, 480);
  });
  root.addEventListener('pointermove', (e) => { if (timer && Math.hypot(e.clientX - startAt.x, e.clientY - startAt.y) > 10) cancel(); });
  root.addEventListener('pointerup', cancel);
  root.addEventListener('pointercancel', cancel);
  root.addEventListener('contextmenu', (e) => {
    const el = e.target.closest(selector);
    if (!el) return;
    e.preventDefault();
    cancel();
    window.getSelection?.()?.removeAllRanges();
    if (long) return;   // 長押しでもう開いた（Android は長押しでも contextmenu が来る）
    long = true;
    menu(el);
  });
  root.addEventListener('click', (e) => {
    const el = e.target.closest(selector);
    if (!el) return;
    e.preventDefault();
    if (long) { long = false; return; }
    open(el);
  });
  root.addEventListener('keydown', (e) => {
    const el = e.target.closest?.(selector);
    if (!el) return;
    if (e.key === 'Enter' || e.key === ' ') { e.preventDefault(); open(el); }
  });
}
export const bindShelf = (root) => bindPress(root, '.book', (el) => openItem(el.dataset.key, el), (el) => openMenu(el.dataset.key));

// まとめた書庫の巻（ページの API の volumes）。一度読んだら覚えておく（2 回目からはすぐ開く）
const bundleOf = new Map();
async function volumesOf(id) {
  if (bundleOf.has(id)) return bundleOf.get(id);
  const meta = await api.pages(id);
  const vols = Array.isArray(meta.volumes) && meta.volumes.length > 1 ? meta.volumes : null;
  bundleOf.set(id, vols);
  return vols;
}

/**
 * 表紙を押したとき（2026-12-02 ユーザー「表紙を開いたら、巻数ごとの画面をだして巻数をタップするとその巻をよめるように」）：
 * シリーズと、巻をまとめた書庫は巻の一覧へ。1 冊の本はすぐビューア（前回読んだページから）
 */
async function openItem(key, el = null) {
  const it = shelfItems.get(key);
  if (!it) return;
  if (it.type === 'series') { location.hash = `#/series/${encodeURIComponent(it.id)}`; return; }
  if (isLoose(saved.get(it.id))) { openSaved(saved.get(it.id)); return; }   // PC の棚にないので、巻は聞かない
  let vols = null;
  const here = stillHere();
  if (!bundleOf.has(it.id)) el?.classList.add('busy');
  try { vols = await volumesOf(it.id); } catch { /* 読めなければビューアに任せる */ }
  el?.classList.remove('busy');
  if (!here()) return;
  location.hash = vols ? `#/vols/${encodeURIComponent(it.id)}` : `#/read/${encodeURIComponent(it.id)}`;
}

/** シリーズの続きの巻（読みかけか、次の未読の巻）をすぐ読む */
async function continueSeries(id) {
  let s;
  const here = stillHere();
  try { s = await api.series(id); } catch { if (here()) location.hash = `#/series/${encodeURIComponent(id)}`; return; }
  if (!here()) return;
  const next = s.next && s.volumes.find((v) => v.id === s.next.id);
  location.hash = next && canOpen(next.id) ? `#/read/${encodeURIComponent(next.id)}` : `#/series/${encodeURIComponent(id)}`;
}

/** 長押しのメニュー（下から出るシート）。item は { title, sub, cover }（絵がなければ cover なし） */
export function actionSheet(item, actions) {
  dropSheet();
  const el = h(`<div class="ask" role="dialog" aria-modal="true" aria-label="${esc(item.title)}"><div class="sheet menu-sheet">
    <div class="grab"></div>
    <div class="menu-head">${item.cover ? `<span class="cover"><img src="${esc(coverUrl(item.cover))}" alt=""></span>` : ''}
      <div class="grow"><div class="menu-title">${esc(item.title)}</div><div class="sub">${esc(item.sub ?? '')}</div></div></div>
    <div class="list">${actions.map((a, i) => `<button class="item" style="width:100%" data-i="${i}">${a.icon ?? ''}<span class="grow ${a.danger ? 'danger' : ''}">${esc(a.label)}</span>${a.val ? `<span class="val">${esc(a.val)}</span>` : ''}</button>`).join('')}</div>
    <button class="btn block plain-btn" data-close style="margin-top:10px">閉じる</button></div></div>`);
  const close = () => { el.remove(); calm(); document.removeEventListener('keydown', onKey); };
  const onKey = (e) => { if (e.key === 'Escape') close(); };
  const calm = calmSheet(el, close);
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
  const p = progress.of(it);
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
    actions.push(...queueActions(q));
  } else if (net.canReadPc) {
    actions.push({ icon: icon.download(20), label: '端末にダウンロード（外でも読む）', run: () => startSaving([it]) });
  }
  const at = location.hash;
  if (net.canReadPc && store.get('desk', false)) actions.push({ icon: icon.moveTo(20), label: '整理する（移す・タグ・ごみ箱）', run: () => openWorkById(it.id, () => { if (location.hash === at) renewShelf?.(); }, (op) => op === 'delete' || op === 'move') });
  if (net.canReadPc && !isLoose(m)) actions.push({ icon: icon.file(20), label: marks.bookmarks ? '作品の情報（しおり・タグ）' : '作品の情報（タグ）', run: () => { location.hash = `#/work/${encodeURIComponent(it.id)}`; } });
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
    { icon: icon.book(20), label: '続きを読む', run: () => continueSeries(it.id) },
    { icon: icon.pages(20), label: '巻の一覧', run: () => { location.hash = `#/series/${encodeURIComponent(it.id)}`; } },
  ];
  if (net.canReadPc) {
    actions.push({ icon: icon.download(20), label: '未読の巻を端末にダウンロード', run: () => saveSome((vs) => vs.filter((v) => !progress.of(v)?.finished && !isKept(v.id))) });
    actions.push({ icon: icon.download(20), label: '全部の巻を端末にダウンロード', run: () => saveSome((vs) => vs.filter((v) => !isKept(v.id))) });
  }
  actionSheet({ ...it, sub: [it.author, `${it.count} 冊`, it.finishedCount ? `${it.finishedCount} 冊読了` : null].filter(Boolean).join('・') }, actions);
}

function continueHtml(item) {
  const pct = pctOf(progress.of(item), item.pages);
  return `<a class="continue" href="#/resume"><span class="cover"><img src="${esc(coverUrl(item.cover))}" alt=""></span>
    <span class="grow"><span class="k">続きから</span><span class="ct">${esc(item.title)}</span>
      <span class="prog"><i style="width:${pct}%"></i></span><span class="k">${pct}%</span></span>${icon.book(24)}</a>`;
}

// 2026-12-02 ユーザー「Pocket みたいに登録したフォルダの中をフォルダを下る感じで確認できるようにしたい。全部を一気に出さないで」：
// 漫画のメディアは、その対象フォルダーを並べ（1 つだけなら、すぐその中）、押すとその中のフォルダーと、そのフォルダーにじかにある本だけを出す（Pocket の PcBookFolders）。
// 開いているフォルダーは #/gallery?m=<メディア>&f=<フォルダー> に置く（ブラウザーの戻る・ビューアから戻ったときのスクロールの位置がフォルダーごとに効く）。
// 探すときは、開いているフォルダーの下の全部から探す。並べ方の「作者」はフォルダーでたどるのでやめた（同じ日のユーザー）。
const galleryLink = (folder) => `#/gallery?${new URLSearchParams({ m: view.media?.id ?? '', ...(folder ? { f: folder } : {}) })}`;

// ---------- メディア別 ----------
// 2026-12-17 ユーザー希望「公開フォルダを登録せずとも、メディア別のフォルダを表示するようにしてほしい」：PC のサイドバーのメディアを並べ、押すと中へ。
// 漫画は今までの棚（シリーズ・続きから）、ほかは PC の本体に聞いた一覧（desk.js）。並びは PC の本体を起こさずに出せる。
let mediaList = store.get('media', null);   // 前に出したもの。起動したとき、PC の返事を待たずに出す
async function showMedia(params) {
  const t = newTurn(), id = params.get('m');
  const top = `<div class="top"><h1>ギャラリー</h1>${(net.canUseDesk || net.asking) && store.get('desk', false) ? `<a class="icon-btn" href="#/gallery?q=" aria-label="全部のメディアから探す">${icon.search()}</a>` : ''}</div>${placeTabs('media')}`;
  if (!net.canReadPc && !net.deskHere) {
    if (net.asking && !id && mediaList) { drawMedia(top, true); return; }
    const root = setScreen(`${top}${awayBanner()}<div class="empty">${icon.gallery(40)}<h2>${whyClosed()}</h2><p>PC の作品の一覧は、${net.online ? '読むのにデータを使います。' : 'つながると出ます。'}保存したものは、いつでも開けます。</p>
      <p style="margin-top:16px;display:flex;gap:8px;justify-content:center;flex-wrap:wrap"><a class="btn primary" href="#/saved">保存済みを見る</a>${net.online ? '<button class="btn" data-act="go">モバイル通信で開く</button>' : ''}</p></div>`);
    bindBanner(root);
    root.querySelector('[data-act="go"]')?.addEventListener('click', () => { net.deskHere = net.filesHere = true; showMedia(params); });
    return;
  }
  if (!id || !mediaList) {
    if (!id && mediaList) { if (!freshen()) drawMedia(top); } else setScreen(`${top}<p class="note">読み込んでいます…</p>`);
    const before = JSON.stringify(mediaList);
    try { mediaList = await api.media(); } catch (e) {
      if (!isHere(t) || (!id && mediaList)) return;
      const root = setScreen(`${top}${problem(e.message)}`);
      root.querySelector('[data-act="again"]').addEventListener('click', () => showMedia(params));
      return;
    }
    const changed = JSON.stringify(mediaList) !== before;
    if (changed) { store.set('media', mediaList); await dropMediaPictures(); }   // 外したメディアの絵を残さない
    if (!isHere(t)) return;
    if (!id) { if (changed) drawMedia(top); return; }
  }
  const media = mediaList.find((m) => m.id === id) ?? (params.get('f') ? mediaList.find((m) => m.kind === 'manga') : null);
  if (!media) { swapTo('#/gallery'); return; }
  if (media.kind !== 'manga') { if (ready(`<div class="top"><a class="back" href="#/gallery" aria-label="戻る">${icon.back()}</a><h1 class="h-folder">${esc(media.name)}</h1></div>`, () => showMedia(params))) showWorks('media', params); return; }
  view.media = media;
  view.folder = params.get('f') || (media.folders.length === 1 ? media.folders[0] : null);
  if (view.shelfKey !== media.id) Object.assign(view, { shelfKey: media.id, shelfQuery: '', searching: false });
  showGallery();
}
const isHere = (t) => newTurn.now() === t;
const mediaPicture = (id) => `/api/shelf/media/${encodeURIComponent(id)}/thumb`;
const dropMediaPictures = () => box.drop('msgo-media').catch(() => { /* 次に変わったとき */ });
/** 覚えておいた一覧を出してあれば、並びはそのままにして、絵だけ今のものに替える（描き直すと、ちらつき、押そうとした指が外れる） */
function freshen() {
  const cards = screen.querySelector('.mcards.kept');
  if (!cards || awayBanner()) return false;
  cards.classList.remove('kept');
  cards.querySelectorAll('.mcard').forEach((a) => {
    const img = new Image();
    img.alt = '';
    img.addEventListener('load', () => { a.querySelector('.mpic img')?.remove(); a.querySelector('.mpic').append(img); });
    img.addEventListener('error', () => a.querySelector('.mpic img')?.remove());
    img.src = mediaPicture(a.dataset.id);
  });
  return true;
}
/** kept：PC の返事を待っている間に出す（絵は、前に出したものだけ） */
function drawMedia(top, kept = false) {
  const root = setScreen(`${top}${awayBanner()}<div class="mcards ${kept ? 'kept' : ''}">${mediaList.map((m) => `<a class="mcard" data-id="${esc(m.id)}" href="#/gallery?${new URLSearchParams({ m: m.id })}"><span class="mpic">${kindIcon(m.kind)}<img src="${mediaPicture(m.id)}${kept ? '?kept' : ''}" alt="" loading="lazy" decoding="async"></span><span class="t">${esc(m.name)}</span></a>`).join('')}</div>`);
  bindBanner(root);
  root.querySelector('.mcards').addEventListener('error', (e) => { if (e.target.matches?.('img')) e.target.remove(); }, true);
  applyPendingScroll();
}

// ---------- 漫画の棚 ----------

function folderHtml(f) {
  return `<a class="shelf-folder" href="${galleryLink(f.id)}" aria-label="フォルダー「${esc(f.name)}」を開く">
    <span class="sf-cover">${icon.folder(44)}</span><span class="t">${esc(f.name)}</span><span class="a">${f.count} 冊</span></a>`;
}

async function showGallery(keepScroll = false) {
  const sorts = [['recent', '最近読んだ順'], ['added', '追加した順'], ['title', '名前']];
  if (!sorts.some(([k]) => k === view.sort)) view.sort = 'recent';
  const filters = [['all', 'すべて'], ['reading', '読みかけ'], ['unread', '未読'], ['finished', '読了']];
  const folder = view.folder, top = !folder || view.media.folders.includes(folder);   // メディアの対象フォルダーの 1 つ（道は要らない）
  const nameOf = (list, k) => list.find(([x]) => x === k)[1];
  const root = setScreen(`
    <div class="top"><a class="back" href="${!folder || view.media.folders.length < 2 ? '#/gallery' : galleryLink()}" data-act="up" aria-label="${top ? '戻る' : '上のフォルダーへ'}">${icon.back()}</a><h1 class="h-folder">${folder && !(top && view.media.folders.length < 2) ? '' : esc(view.media.name)}</h1>
      ${`<button class="icon-btn" data-act="search" aria-label="${view.searching ? '探すのをやめる' : '探す'}">${view.searching ? icon.close() : icon.search()}</button>`}
      <button class="icon-btn" data-act="reload" aria-label="${net.online ? '読み直す' : 'PC にもう一度つなぐ'}">${icon.reload()}</button></div>
    ${top ? '' : '<nav class="crumbs" aria-label="フォルダーの道"></nav>'}
    ${awayBanner()}
    ${view.searching ? `<label class="search">${icon.search(20)}<input type="search" placeholder="${top ? '名前・作者・タグで探す' : 'このフォルダーの中を探す'}" value="${esc(view.shelfQuery)}" enterkeyhint="search" autocomplete="off"></label>` : ''}
    <div class="files-head"><span class="note" data-count></span>${viewButton(`${nameOf(filters, view.filter)}・${nameOf(sorts, view.sort)}`)}</div>
    <div class="body"></div>`, keepScroll);
  bindBanner(root);
  root.querySelector('[data-act="view"]')?.addEventListener('click', () => viewSheet([
    { title: '絞り込み', list: filters, cur: view.filter, pick: (k) => { view.filter = k; showGallery(); } },
    { title: '並べ方', list: sorts, cur: view.sort, pick: (k) => { view.sort = k; showGallery(); } }]));
  root.querySelector('[data-act="reload"]')?.addEventListener('click', async () => {
    // PC が閉じていた（つながらない）なら、もう一度聞いて、開いていれば PC の棚に戻す
    if (!net.online) await reconnect().catch(() => { /* ペアリングの画面に移る */ });
    refreshRecent();
    if (root.isConnected) showGallery(true);
  });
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
    searchTimer = setTimeout(() => { view.shelfQuery = input.value; loadShelf(root, body, true); }, 300);
  });
  bindShelf(body);
  await loadShelf(root, body, keepScroll);
}

/** 並べ方と絞り込みをまとめたボタン（今の選び方を文字で出す）。押したら viewSheet を出す */
export const viewButton = (label) => `<button class="view-btn" data-act="view" aria-label="並べ方・絞り込み：${esc(label)}"><span class="ellipsis">${esc(label)}</span>${icon.chevron(14)}</button>`;

/** 並べ方・絞り込みのシート。groups は { title, list: [[値, 名前, 数]], cur, pick }。選ぶとすぐ効き、続けて選べる */
export function viewSheet(groups) {
  dropSheet();
  const el = h(`<div class="ask" role="dialog" aria-modal="true" aria-label="並べ方・絞り込み"><div class="sheet"><div class="grab"></div>${groups.map((g, i) => `<h2 class="section-title">${esc(g.title)}</h2>
    <div class="chips wrap">${g.list.map(([k, l, n]) => `<button class="chip" data-g="${i}" data-v="${esc(k)}" aria-pressed="${k === g.cur}">${esc(l)}${n != null ? `<span>${n.toLocaleString()}</span>` : ''}</button>`).join('')}</div>`).join('')}
    <button class="btn primary block" data-close style="margin-top:20px">閉じる</button></div></div>`);
  const onKey = (e) => { if (e.key === 'Escape') close(); };
  const close = () => { el.remove(); document.removeEventListener('keydown', onKey); window.removeEventListener('hashchange', away); };
  const away = () => { if (Date.now() - picked > 400) close(); };   // 選んで画面が替わったのではなく、戻るなどで離れた
  let picked = 0;
  el.addEventListener('click', (e) => {
    if (e.target === el || e.target.closest('[data-close]')) { close(); return; }
    const b = e.target.closest('[data-g]');
    if (!b) return;
    el.querySelectorAll(`[data-g="${b.dataset.g}"]`).forEach((x) => x.setAttribute('aria-pressed', x === b));
    picked = Date.now();
    groups[Number(b.dataset.g)].pick(b.dataset.v);
  });
  document.addEventListener('keydown', onKey);
  window.addEventListener('hashchange', away);
  document.body.append(el);
  el.querySelector('[aria-pressed="true"]')?.focus();
}

// スマホから消した・移した本は、PC が終えるのを待たずに外す（戻す）。全部終わったら、裏で読み直す（change.js の知らせ）
let renewShelf = null;   // 今出している棚を読み直す
window.addEventListener('msgo:works', ({ detail: { kind, job } }) => {
  if (kind === 'renew') { renewShelf?.(); return; }
  if (kind === 'over') return;
  for (const id of job.ids) screen?.querySelectorAll(`.book[data-key="${CSS.escape(`work:${id}`)}"]`).forEach((x) => { x.hidden = kind === 'leave'; });
});

let shelfAsked = 0;
async function loadShelf(root, body, quiet) {
  renewShelf = () => { if (body.isConnected) loadShelf(root, body, true); };
  const n = ++shelfAsked, stale = () => n !== shelfAsked || !body.isConnected;   // 打ち直した・ほかの画面へ移った
  if (!quiet) body.innerHTML = '<p class="note">読み込んでいます…</p>';
  const folder = view.folder, media = view.media, bases = media.folders;
  const under = (id) => bases.some((b) => id === b || id.startsWith(b.endsWith('/') ? b : `${b}\\`));
  const q = view.searching ? view.shelfQuery.trim() : '';
  try {
    // 探すときは下のフォルダーも全部。たどるときはフォルダーの一覧と、ここにじかにある本
    const ask = { sort: view.sort, filter: view.filter, ...(q ? { q } : {}), ...(folder ? { folder } : bases.length ? { folder: bases } : {}), ...(folder && !q ? { exact: '1' } : {}) };
    let [tree, list] = await Promise.all([q ? null : api.folders(folder), q || folder ? api.works(ask) : null]);
    if (stale()) return;
    if (folder && tree) {
      // 道は、メディアの対象フォルダーから下だけを出す
      const path = (tree.path ?? []).filter((p) => !bases.length || under(p.id));
      const here = path[path.length - 1], only = bases.length === 1;
      if (here && !(only && here.id === bases[0])) root.querySelector('h1').textContent = here.name;
      if (path.length > 1) root.querySelector('[data-act="up"]').href = galleryLink(path[path.length - 2].id);
      const crumbs = root.querySelector('.crumbs');
      if (crumbs) crumbs.innerHTML = [`<a href="${galleryLink()}">${esc(media.name)}</a>`, ...path.filter((p) => !(only && p.id === bases[0])).map((p) => (p === here
        ? `<span aria-current="page">${esc(p.name)}</span>` : `<a href="${galleryLink(p.id)}">${esc(p.name)}</a>`))].join('<span class="sep">›</span>');
    }
    let folders = tree?.folders ?? [];
    // いちばん上（対象フォルダーがいくつもある）は、棚の全部ではなく、このメディアの対象フォルダーを並べる
    if (!folder && !q && bases.length) folders = (await Promise.all(bases.map(async (id) => { const f = await api.folders(id).catch(() => null); return f && { id, name: f.path?.at(-1)?.name ?? media.name, count: f.here + f.folders.reduce((n, x) => n + x.count, 0) }; }))).filter(Boolean);
    const staying = (all) => all.filter((i) => i.type === 'series' || !isGone(i.id));
    let items = staying(list?.items ?? []);
    // 登録したフォルダーが 1 つもない（古い PC）ときは、今までどおり全部を出す
    if (!folder && !q && !folders.length) { list = await api.works(ask); items = staying(list.items); }
    if (!recent && !q && view.filter === 'all') await refreshRecent();
    if (stale()) return;
    const cont = !q && (!folder || bases.includes(folder)) && view.filter === 'all' && recent && !recent.media ? continueHtml(recent) : '';
    const empty = !folders.length && !items.length;
    const count = root.querySelector('[data-count]');
    if (count) count.textContent = `${(items.reduce((n, i) => n + (i.type === 'series' ? i.count ?? 1 : 1), 0) + folders.reduce((n, f) => n + (f.count ?? 0), 0)).toLocaleString()} 冊${list?.next ? '以上' : ''}`;
    body.innerHTML = empty && !cont
      ? `<div class="empty"><h2>${q || view.filter !== 'all' ? '当てはまる本がありません' : folder ? 'このフォルダーに本はありません' : 'PC の棚に漫画がありません'}</h2><p>${q ? '別の言葉で探してください。' : view.filter !== 'all' ? '絞り込みを「すべて」に戻してください。' : ''}</p></div>`
      : `${cont}<div class="shelf">${folders.map(folderHtml).join('')}${items.map(bookHtml).join('')}</div>`;
    // 一度に届くのは 1,000 件まで。残りは押して続きに足す
    const rest = (r) => {
      if (!r?.next) return;
      const foot = h(`<p style="text-align:center;margin:20px 0"><button class="btn">続きを出す（あと ${(r.total - Number(r.next)).toLocaleString()} 件）</button></p>`);
      body.append(foot);
      foot.firstElementChild.addEventListener('click', async (e) => {
        e.target.disabled = true;
        try {
          const more = await api.works({ ...ask, offset: r.next });
          if (stale()) return;
          foot.remove();
          body.querySelector('.shelf').insertAdjacentHTML('beforeend', staying(more.items).map(bookHtml).join(''));
          rest(more);
        } catch (err) { e.target.disabled = false; say(err.message); }
      });
    };
    rest(list);
    applyPendingScroll();
  } catch {
    if (stale()) return;
    body.innerHTML = '<div class="empty"><h2>PC の棚を読めませんでした</h2><p>PC の MediaShelf が動いているか確かめてください。</p></div>';
    applyPendingScroll();
  }
}

// ---------- まとめた書庫の巻 ----------
// 2026-12-02 ユーザー「読む時に巻数でわけてほしい」「表紙を開いたら、巻数ごとの画面をだして巻数をタップするとその巻をよめるように」：
// 巻ごとの書庫をまとめた書庫（PC のビューアのサイドバーで巻の枝が出るもの）は、巻の一覧を出し、押した巻だけをビューアで読む。
// 続きから・しおりのページ番号は書庫の全体のまま（PC・Pocket と同じ）。
async function showBundle(id) {
  const root = setScreen(`<div class="top"><a class="back" href="${galleryHash}" aria-label="戻る">${icon.back()}</a><h1></h1></div><p class="note">読み込んでいます…</p>`);
  let w, vols;
  try { [w, vols] = await Promise.all([api.work(id), volumesOf(id)]); } catch { root.querySelector('.note').textContent = '作品を読めませんでした。'; return; }
  if (!root.isConnected) return;
  if (!vols) { swapTo(`#/read/${encodeURIComponent(id)}`); return; }
  const p = progress.of(w);
  const cur = p && !p.finished ? vols.findIndex((v) => p.page >= v.first && p.page < v.first + v.count) : -1;
  const stateOf = (v, i) => (p?.finished || (p && p.page >= v.first + v.count) ? 'finished' : i === cur ? 'reading' : 'unread');
  const startOf = (v, i) => (i === cur ? p.page : v.first);
  const nextIdx = cur >= 0 ? cur : p?.finished ? -1 : Math.max(0, vols.findIndex((v, i) => stateOf(v, i) === 'unread'));
  const nv = vols[nextIdx];
  const readHref = (v, i) => `#/read/${encodeURIComponent(id)}?p=${startOf(v, i)}`;
  const thumb = (v) => `/api/shelf/works/${encodeURIComponent(id)}/pages/${v.first}?w=320&q=70`;
  root.innerHTML = `
    <div class="top"><a class="back" href="${galleryHash}" aria-label="戻る">${icon.back()}</a><h1 class="sr">${esc(w.title)}</h1></div>
    <div class="hero">
      <span class="cover"><img src="${esc(coverUrl(w.cover))}" alt=""></span>
      <div class="info"><h2>${esc(w.title)}</h2><div class="meta">${esc(w.author ?? '')}</div>
        <div class="meta">${vols.length} 巻・${w.pages} ページ${p?.finished ? '・読了' : ''}</div></div>
    </div>
    <div class="actions">${nv ? `<a class="btn primary block" href="${readHref(nv, nextIdx)}">${icon.book(20)}${esc(nextIdx === cur ? `続きを読む：${nv.label}（${p.page - nv.first + 1} ページ）` : `読む：${nv.label}`)}</a>` : '<span class="btn block">全巻読了</span>'}</div>
    <h2 class="section-title">巻</h2>
    <div class="shelf">${vols.map((v, i) => {
      const st = stateOf(v, i);
      const pct = st === 'reading' ? Math.round((p.page - v.first + 1) / v.count * 100) : 0;
      return `<a class="book" href="${readHref(v, i)}" aria-label="${esc(`${w.title} ${v.label}`)}">
        <span class="cover"><img src="${esc(thumb(v))}" alt="" loading="lazy" draggable="false">
          ${st === 'finished' ? '<span class="state done">読了</span>' : ''}${st === 'reading' ? `<span class="bar"><i style="width:${pct}%"></i></span>` : ''}</span>
        <span class="t">${esc(v.label)}</span><span class="a">${v.count} ページ</span></a>`;
    }).join('')}</div>`;
  applyPendingScroll();
}

// ---------- シリーズ ----------
async function showSeries(id) {
  const root = setScreen(`<div class="top"><a class="back" href="${galleryHash}" aria-label="戻る">${icon.back()}</a><h1></h1></div><p class="note">読み込んでいます…</p>`);
  let s;
  try { s = await api.series(id); } catch { root.querySelector('.note').textContent = net.canReadPc ? 'シリーズを読めませんでした。' : '外出先では、保存した巻を「保存済み」から開いてください。'; return; }
  if (!root.isConnected) return;
  const next = s.next && s.volumes.find((v) => v.id === s.next.id);
  const nextP = next ? progress.of(next) : null;
  const nextText = !next ? '全巻読了' : nextP && !nextP.finished ? `続きを読む：${next.series.label}（${nextP.page + 1} ページ）` : `読む：${next.series.label}`;
  const unsaved = s.volumes.filter((v) => !v.series.duplicate && !progress.of(v)?.finished && !isKept(v.id));
  root.innerHTML = `
    <div class="top"><a class="back" href="${galleryHash}" aria-label="戻る">${icon.back()}</a><h1 class="sr">${esc(s.title)}</h1></div>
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
  const p = progress.of(v);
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
  const root = setScreen(`<div class="top"><a class="back" href="${galleryHash}" aria-label="戻る">${icon.back()}</a></div><p class="note">読み込んでいます…</p>`);
  let w;
  try { w = await api.work(id); } catch { root.querySelector('.note').textContent = '作品を読めませんでした。'; return; }
  if (!root.isConnected) return;
  const back = w.series && net.canReadPc ? `#/series/${encodeURIComponent(w.series.id)}` : '#/gallery';
  const p = progress.of(w);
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
    ${marks.bookmarks && (w.bookmarks ?? []).length ? `<h2 class="section-title">しおり</h2><div class="list">${w.bookmarks.map((b) => `<a class="item" href="#/read/${encodeURIComponent(w.id)}?p=${b}">${icon.bookmarkOn(20)}<span class="grow">${b + 1} ページ</span>${icon.chevron(18)}</a>`).join('')}</div>` : ''}
    ${w.next ? `<h2 class="section-title">次の巻</h2><div class="list"><a class="item" href="#/work/${encodeURIComponent(w.next.id)}"><span class="grow">${esc(w.next.label)}</span>${icon.chevron(18)}</a></div>` : ''}`;
  root.querySelector('[data-slot]').replaceWith(saveSlot(w));
  applyPendingScroll();
}

// ---------- 読む ----------
// 隣の巻へ移るとき（page が -1 なら最後のページから。前の巻へ戻ったとき）
const readLink = (id, page) => `#/read/${encodeURIComponent(id)}${page != null ? `?p=${page}` : ''}`;
async function startReading(id, pageParam) {
  if (!canOpen(id)) { swapTo('#/saved'); return; }
  await openReader(id, { page: pageParam != null ? Number(pageParam) : null, onClose: (w) => {
    refreshRecent();
    // ビューアから戻る：開く前にいた一覧（ギャラリー・シリーズ・検索）の、同じスクロールの位置へ（2026-12-02。前は作品の画面へ戻していた）。
    // 履歴も 1 つ戻す（2026-12-16。一覧を置き換えて出していたときは、同じ画面が 2 つ並び、次の「戻る」が 1 回効かなかった）
    goBack(listHash);
  }, onNext: (nextId, page) => swapTo(readLink(nextId, page)), onOpen: (w) => afterOpen(w) });
}
async function resume() {
  if (!recent) await refreshRecent();
  if (!recent || recent.media || !canOpen(recent.id)) { const last = recent; swapTo('#/gallery'); if (last?.media) setTimeout(() => openAgain(last), 100); return; }
  await openReader(recent.id, { page: null, onClose: () => { refreshRecent(); goBack(listHash); },
    onNext: (nextId, page) => swapTo(readLink(nextId, page)), onOpen: (w) => afterOpen(w) });
}
/** 保存した巻を家で開いたら、次の巻も保存する（設定の「次の巻を先に保存」。既定オン） */
async function afterOpen(w) {
  if (!prefs.autoNext || !offlineSupported || net.place !== 'home' || !net.online) return;
  if (!saved.has(w.id) || !w.next || saved.has(w.next.id) || queue.get(w.next.id)) return;
  try {
    const pkg = await packageOf(w.next.id);
    if ((await roomFor(pkg.size)).ok) await enqueue({ id: w.next.id, title: `${w.series?.title ?? w.title} ${w.next.label}` }, pkg);   // 上限を超えるときは、黙って保存しない
  } catch { /* 次に開いたとき */ }
}

// ---------- 写真・動画を PC へ送る ----------
function showTransfer() {
  const root = setScreen(`<div class="top"><h1>PC へ送る</h1></div>${awayBanner()}<p class="note" style="margin:0 4px 12px">スマホの写真や動画を、元の日時のまま PC のフォルダーに入れます。</p>${transferSectionHtml()}`);
  bindBanner(root);
  bindTransferSection(root);
  applyPendingScroll();
}

// ---------- 設定 ----------
const sec = (ms) => (ms == null ? '—' : `${(ms / 1000).toFixed(2)} 秒`);
async function showSettings() {
  const choice = (attr, k, label, on) => `<button class="item" style="width:100%" ${attr}="${k}"><span class="grow">${label}</span>${on ? '<span class="on">選択中</span>' : ''}</button>`;
  const toggle = (attr, label, on) => `<button class="item" style="width:100%" ${attr} role="switch" aria-checked="${on}"><span class="grow">${label}</span><span class="val">${on ? 'オン' : 'オフ'}</span></button>`;
  const root = setScreen(`
    <div class="top"><h1>設定</h1></div>
    <h2 class="section-title" style="margin-top:0">画面の色</h2>
    <div class="list">${[['auto', '端末に合わせる'], ['light', 'ライト'], ['dark', 'ダーク']].map(([k, l]) => choice('data-theme-pick', k, l, store.get('theme', 'auto') === k)).join('')}</div>
    <h2 class="section-title">つないでいる PC</h2>
    <div class="list">
      <div class="item"><span class="grow">PC</span><span class="val" data-k="pc">確かめています…</span></div>
      <div class="item"><span class="grow">今いる場所</span><span class="val">${!net.online ? 'つながっていない' : net.place === 'home' ? '家' : '外出先'}</span></div>
      <button class="item" style="width:100%" data-act="logout"><span class="grow danger">接続を解除</span></button>
    </div>
    <h2 class="section-title">外出先の扱い</h2>
    <div class="list">
      ${choice('data-away', 'saved', '保存したものだけ開く（モバイル通信を使わない）', settings.away === 'saved')}
      ${choice('data-away', 'free', '制限しない（外でも PC の作品を小さくして読む）', settings.away === 'free')}
    </div>
    <p class="note" style="margin:8px 4px 0">外の Wi-Fi にいるときは、画面の上の「今は Wi-Fi」で、その場だけ PC の作品を読めます。</p>
    <h2 class="section-title">端末への保存</h2>
    <div class="list">
      ${toggle('data-autonext', '保存した巻を家で読んだら、次の巻も保存する', prefs.autoNext)}
      ${toggle('data-dropfin', '読了したら端末から消す', prefs.dropFinished)}
      <div class="item"><span class="grow">保存の上限</span><span class="seg" role="group" aria-label="保存の上限">${[2, 5, 10, 20].map((g) => `<button data-limit="${g}" aria-pressed="${prefs.limitGb === g}">${g} GB</button>`).join('')}</span></div>
    </div>
    ${deliverRow()}
    <h2 class="section-title">読み方の既定</h2>
    <div class="list">
      ${choice('data-dir', 'rtl', '右とじ（日本の漫画）', settings.direction === 'rtl')}
      ${choice('data-dir', 'ltr', '左とじ', settings.direction === 'ltr')}
      ${toggle('data-spread', '横向きのとき見開きにする', settings.spread)}
    </div>
    <p class="note" style="margin:16px 4px 0">MediaShelf Go（PC の MediaShelf を、スマホで使う画面）<br>今回の起動：画面が出るまで ${sec(took.screen)}（入口 ${sec(took.door)}・部品 ${sec(took.parts)}）、PC の返事まで ${sec(took.pc)}</p>`, true);
  applyPendingScroll();
  bindDeliver(root);
  root.querySelectorAll('[data-theme-pick]').forEach((b) => b.addEventListener('click', () => { store.set('theme', b.dataset.themePick); window.dispatchEvent(new Event('msgo:theme')); showSettings(); }));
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
  mediaList = null;   // つながりを消したら、PC の一覧も端末に残さない
  store.set('media', null); store.set('start', null); dropMediaPictures();
  newTurn();
  dropSheet();
  closeReader();
  closeFileViewer();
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
