// MediaShelf Go の PC のフォルダー：たどる・探す・開く・スマホに保存する・スマホから PC へ送る。
// MediaRelay の Web の画面（web/app.js の iPhone の画面）を移した（2026-11-30）。API は MediaRelay の道と中身のまま
// （/api/roots・/api/list・/api/thumb・/api/preview・/api/file・/api/zip・/api/lite・/api/folder・/api/upload/...。設計書 4 章）。
// 探す（/api/find）・文字（/api/text）・本として開く（/api/book）は 2026-12-16 に足した。
// 変えないこと：転送しても撮影日時・作成日時・更新日時が変わらない（送るのは元のバイト列。日時は PC が守る）。
import './sha256.js';
import { api, net, reconnect, request, store } from './api.js';
import { icon } from './icons.js';
import { lazyList } from './lazy.js';
import { finder, scriptPane, soundTools, toolsHtml, wakeIfUsed } from './listen.js';
import { barHtml, captions, clock, lineAt, parseVtt, playBar } from './playbar.js';
import { findWorks } from './desk.js';
import { actionSheet, applyPendingScroll, ask, bindPress, calmSheet, dropSheet, esc, goBack, h, replaceHash, setScreen, stillHere, whyClosed, workPlace } from './main.js';
import { saved, savedFiles, savedUrl, renewCaption } from './offline.js';
import { keepOffline, offlineAction, thumbOf } from './saved.js';
import { pushOver } from './trail.js';

const S = {
  roots: null,           // 公開フォルダー（PC で公開したもの）
  loc: null,             // { root, path }
  entries: null,         // そのフォルダーの中身（読み込むまでは null）
  datesLeft: 0,          // 撮影日をまだ読んでいない写真・動画の数（PC が裏で読んでいる）
  error: null,
  select: false,
  sel: new Set(),
  get sort() { return store.get('files.sort', 'taken'); },
  set sort(v) { store.set('files.sort', v); },
  get rowSort() { return store.get('files.rowSort', 'name'); },
  set rowSort(v) { store.set('files.rowSort', v); },
};
/** スマホから PC へ送る分（この画面を開いている間だけ進む。iOS の Web は裏で送れない） */
export const uploads = [];
let pumping = false;
let viewer = null;

const qs = (o) => new URLSearchParams(Object.entries(o).filter(([, v]) => v != null && v !== '')).toString();
/** 秒を「1:02:03」「2:03」に */
const relJoin = (dir, name) => (dir ? `${dir}/${name}` : name);
const parentOf = (p) => (p.includes('/') ? p.slice(0, p.lastIndexOf('/')) : '');
const baseName = (p) => p.slice(p.lastIndexOf('/') + 1);
const rootById = (id) => S.roots?.find((r) => r.id === id) ?? works.get(id) ?? null;
/** 作品を開くための、仮の公開フォルダー（番号 → { id, name, work }）。公開フォルダーの一覧には出さない */
const works = new Map();
export const isWorkRoot = (id) => Number(id) >= 2 ** 52;
export const locHash = (root, path = '') => `#/files/${root}${path ? `/${path.split('/').map(encodeURIComponent).join('/')}` : ''}`;

export function fmtBytes(b) {
  if (b == null) return '';
  if (b < 1024) return `${b} B`;
  if (b < 1024 * 1024) return `${Math.round(b / 1024)} KB`;
  if (b < 1024 ** 3) return `${(b / 1024 / 1024).toFixed(b < 10 * 1024 * 1024 ? 1 : 0)} MB`;
  return `${(b / 1024 ** 3).toFixed(1)} GB`;
}
const two = (n) => String(n).padStart(2, '0');
const fmtDate = (ms) => { if (ms == null) return 'なし'; const d = new Date(ms); return `${d.getFullYear()}/${d.getMonth() + 1}/${d.getDate()} ${two(d.getHours())}:${two(d.getMinutes())}`; };
const fmtDay = (ms) => { if (ms == null) return ''; const d = new Date(ms); return `${d.getFullYear()}/${d.getMonth() + 1}/${d.getDate()}`; };

// ---------- 通信の扱い ----------
// 家・外の Wi-Fi（「今は Wi-Fi」）・「制限しない」ではそのまま開く。外出先（モバイル通信かもしれない）では確かめてから開き、
// 開いたあとはサムネイルと写真を小さくして読む（PC に保存するのはいつも元のファイル）。
const mobileMaybe = () => net.place !== 'home' && !net.wifiHere;
async function confirmData(title, bytes, what, e = null) {
  if (!mobileMaybe() || e?.src) return true;   // 端末に保存したものは、通信を使わない
  const r = await ask({ title, body: `外出先です。${bytes ? `${what}に約 ${fmtBytes(bytes)} を` : `${what}にデータを`}使います。モバイル通信なら、その分のデータ量がかかります。`, ok: 'それでも進める' });
  return r === 'ok';
}

const thumbUrl = (root, path, e, size = 320) => e?.art ?? `/api/thumb?${qs({ root, path, size: net.light ? Math.round(size * 0.75) : size, q: net.light ? 70 : null, v: ver(e) })}`;
const ver = (e) => (e ? `${e.modified ?? 0}-${e.size ?? 0}` : null);
/** 中身のアドレス：端末に保存したものは端末から、ほかは PC から */
const srcOf = (e) => e.src ?? fileUrl(rootOf(e), pathOf(e));
const fileUrl = (root, path, extra = {}) => `/api/file?${qs({ root, path, ...extra })}`;
const SAFARI = /^((?!chrome|android|crios|fxios).)*safari/i.test(navigator.userAgent);
function viewUrl(root, e, path, full) {
  if (e.src) return e.src;
  if (net.light && !full) return `/api/preview?${qs({ root, path, size: 1600, q: 75, v: ver(e) })}`;
  const ext = e.name.toLowerCase().split('.').pop();
  const convert = ['heic', 'heif', 'avif', 'tif', 'tiff', 'dng'].includes(ext);
  const native = SAFARI && ['heic', 'heif', 'avif'].includes(ext);
  return convert && !native ? `/api/preview?${qs({ root, path })}` : fileUrl(root, path);
}

// ---------- 転送のタブに出す部分 ----------
/** 「写真・動画を PC へ送る」の画面の中身（送れる公開フォルダー）。描いたあとで bindTransferSection を呼ぶ */
export function transferSectionHtml() {
  return `<div data-files-roots><div class="list"><div class="item"><span class="grow sub">読み込んでいます…</span></div></div></div>
    <div data-uploads></div>`;
}
export async function bindTransferSection(root) {
  const slot = root.querySelector('[data-files-roots]');
  drawUploads(root);
  const look = `<a class="item" href="#/files">${icon.folder(22)}<span class="grow">PC の公開フォルダーを見る</span>${icon.chevron(18)}</a>`;
  if (!net.online) { slot.innerHTML = `<div class="list"><div class="item"><span class="grow">${whyClosed()}</span></div></div>`; return; }
  let roots = [];
  if (net.canReadFiles) {
    try { roots = S.roots = (await request('GET', 'roots')).roots; } catch (e) { slot.innerHTML = `<div class="list"><div class="item"><span class="grow">${esc(e.message)}</span></div></div>`; return; }
  }
  const to = roots.filter((r) => r.writable);
  slot.innerHTML = `<div class="list">${to.map((r) => `<a class="item" href="${locHash(r.id)}">${icon.upload(22)}<span class="grow ellipsis"><b>${esc(r.name)}</b> へ送る</span>${icon.chevron(18)}</a>`).join('')}${look}</div>
    ${to.length || !net.canReadFiles ? '' : '<p class="note" style="margin:8px 4px 0">送れるフォルダーがありません。PC の MediaShelf の「ツール › スマホから見る」で、公開フォルダーの「スマホから書き込める」を入れると、ここから送れます。</p>'}`;
}

function drawUploads(root) {
  const slot = root.querySelector('[data-uploads]');
  if (!slot) return;
  if (!uploads.length) { slot.innerHTML = ''; return; }
  const done = uploads.filter((u) => ['saved', 'exists', 'failed'].includes(u.state)).length;
  const all = done === uploads.length;
  const sent = uploads.reduce((n, u) => n + (u.state === 'wait' ? 0 : u.size * u.pct / 100), 0);
  const total = uploads.reduce((n, u) => n + u.size, 0);
  slot.innerHTML = `<h2 class="section-title">${all ? 'PC へ送り終わりました' : `PC へ送っています（${done} / ${uploads.length}）`}</h2>
    ${all ? '' : `<div class="prog" style="margin:0 0 10px"><i style="width:${Math.round(sent / Math.max(1, total) * 100)}%"></i></div>`}
    <div class="list">${uploads.map((u) => `<div class="item col"><div class="saverow"><span class="grow ellipsis">${esc(u.name)}</span>
      <span class="val ${u.state === 'failed' ? 'danger' : ''}">${u.state === 'failed' ? '失敗' : u.state === 'hash' || u.state === 'send' ? `${u.pct}%` : u.state === 'wait' ? '待っています' : ''}</span></div>
      <span class="note ${u.state === 'failed' ? 'danger' : ''}">${esc(u.msg)}</span></div>`).join('')}</div>
    ${all ? '<button class="btn block" data-act="clear-up" style="margin-top:10px">一覧を消す</button>'
      : '<p class="note" style="margin:8px 4px 0">送るのはこの画面を開いている間だけです。閉じたら、もう一度選び直すと続きから送ります。</p>'}`;
  slot.querySelector('[data-act="clear-up"]')?.addEventListener('click', () => { uploads.length = 0; window.dispatchEvent(new Event('msgo:uploads')); });
}
// 送る間は 4 MB ごとに知らせが来る。何百枚も選ぶと行を作り直すのが重いので、0.25 秒に 1 回まで
let upTimer = null, upAt = 0;
window.addEventListener('msgo:uploads', () => {
  upTimer ??= setTimeout(() => {
    upTimer = null;
    upAt = Date.now();
    document.querySelectorAll('[data-uploads]').forEach((el) => drawUploads(el.parentElement));
  }, Math.max(0, 250 - (Date.now() - upAt)));
});

// ---------- フォルダーの画面 ----------
// 2026-12-16 ユーザー希望「PCデータを閲覧したい」：サイドバーの「PC の公開フォルダー」から、PC の公開フォルダーをたどる。
// 写真・動画のほか、漫画の書庫と PDF は漫画のビューアで、音声・文字はここで開く。虫めがねは、開いているフォルダーの下を全部、近い所から探す。
// #/files（公開フォルダーの一覧。1 つだけなら、その中）・#/files/<番号>/<フォルダー…>・探すときは ?q=<言葉>。
function parseFilesHash() {
  const [route, query = ''] = location.hash.replace(/^#\/?/, '').split('?');
  const parts = route.split('/').filter(Boolean);
  let path = '';
  try { path = parts.slice(2).map(decodeURIComponent).join('/'); } catch { path = ''; }
  const q = new URLSearchParams(query).get('q');
  return { root: Number(parts[1]) || 0, path, q };
}
const onFiles = () => /^#\/files\b/.test(location.hash);
const byName = (a, b) => a.name.localeCompare(b.name, 'ja', { numeric: true, sensitivity: 'base' });
const isMedia = (e) => e.kind === 'image' || e.kind === 'video';
// フォルダーの画面をまだ開いていないとき（保存したものを開いたなど）は、S.loc がない
const pathOf = (e) => e.path ?? relJoin(e.dir ?? S.loc?.path ?? '', e.name);
const rootOf = (e) => e.root ?? S.loc?.root ?? 0;   // 整理から開いたものは、作品ごとに番号が違う

/** 公開フォルダーが 1 つだけなら、その番号 */
export const soleRoot = () => (S.roots?.length === 1 ? S.roots[0].id : 0);

export async function showFiles() {
  closeFileViewer();
  if (!net.canReadFiles) { drawClosed(); return; }
  const loc = parseFilesHash();
  if (!S.roots || !loc.root) {
    if (!S.roots) setScreen(`${placeHead()}<p class="note">読み込んでいます…</p>`);
    try { S.roots = (await request('GET', 'roots')).roots; } catch (e) { next = null; if (onFiles()) drawProblem(e.message); return; }
    if (!onFiles()) return;
    if (!loc.root && S.roots.length === 1) loc.root = S.roots[0].id;
    if (!loc.root) { drawRoots(); return; }
  }
  if (!S.loc || S.loc.root !== loc.root || S.loc.path !== loc.path) { S.select = false; S.sel = new Set(); S.entries = null; }
  S.loc = loc;
  if (loc.q != null) { drawFind(); return; }
  stopFind();
  // 前に見ていたフォルダーなら、覚えている中身をすぐ出し、変わっていたときだけ描き直す
  if (!S.entries || !document.querySelector('.screen [data-folder]')) draw();
  const before = S.error ? null : S.entries;
  S.error = null;
  let entries;
  try {
    const r = await request('GET', `list?${qs({ root: loc.root, path: loc.path })}`);
    entries = r.entries;
    S.datesLeft = r.datesLeft ?? 0;
    const i = S.roots.findIndex((x) => x.id === r.root.id);
    if (isWorkRoot(r.root.id)) works.set(r.root.id, { ...works.get(r.root.id), ...r.root });
    else if (i >= 0) S.roots[i] = { ...S.roots[i], ...r.root }; else S.roots.push(r.root);
  } catch (e) { S.error = e.message; }
  if (S.loc !== loc || !onFiles()) return;
  if (before && entries && JSON.stringify(entries) === JSON.stringify(before)) { openNext(); return; }
  S.entries = entries ?? [];
  draw(!!before);
  openNext();
}
/** 「最後に見たメディア」で開くとき：フォルダーの一覧を出したあと、その中のこのファイルを開く */
let next = null;   // { root, path }
function openNext() {
  const e = next && next.root === S.loc.root && S.entries.find((x) => pathOf(x) === next.path);
  next = null;
  if (e) openEntry(e, isMedia(e) ? sorted(S.entries.filter(isMedia), S.sort) : S.entries.filter((x) => x.open === e.open));
}

/** いちばん上の画面の頭 */
const placeHead = (buttons = '') => `<div class="top"><h1>公開フォルダー</h1>${buttons}</div>`;

function drawClosed() {
  const el = setScreen(`${placeHead()}
    <div class="empty">${icon.cloudOff(40)}<h2>${whyClosed()}</h2>
    <p>${net.online ? 'PC のフォルダーを開くと、一覧とサムネイル、開いた本を読むのにデータを使います（小さくして読みます）。動画・音声の再生と保存は、その前にもう一度量を出します。' : '家の Wi-Fi か Tailscale でつないでいるときに開けます。'}</p>
    <p style="margin-top:16px"><button class="btn ${net.online ? 'primary' : ''}" data-act="go">${net.online ? 'モバイル通信で開く' : 'もう一度つなぐ'}</button></p></div>`);
  el.querySelector('[data-act="go"]').addEventListener('click', async () => {
    if (net.online) net.filesHere = true; else if (!(await reconnect())) { toast('PC につながりませんでした。'); return; }
    showFiles();
  });
}
function drawProblem(message) {
  const el = setScreen(`${placeHead()}<div class="empty"><h2>開けませんでした</h2><p>${esc(message)}</p><p style="margin-top:16px"><button class="btn" data-act="reload">もう一度読み込む</button></p></div>`);
  el.querySelector('[data-act="reload"]').addEventListener('click', () => showFiles());
}
function drawRoots() {
  S.loc = null;
  setScreen(`${placeHead()}
    ${S.roots.length ? `<div class="list files">${S.roots.map((r) => `<a class="item" href="${locHash(r.id)}">${icon.folder(22)}<span class="grow ellipsis"><b>${esc(r.name)}</b></span>${icon.chevron(18)}</a>`).join('')}</div>
      <p class="note" style="margin:10px 4px 0">ほかのフォルダーも見るには、PC の MediaShelf の「ツール › スマホから見る」で公開フォルダーに足してください。</p>`
      : `<div class="empty">${icon.folder(40)}<h2>公開しているフォルダーがありません</h2><p>PC の MediaShelf の「ツール › スマホから見る」で、見たいフォルダーを公開フォルダーに足してください。</p></div>`}`);
  applyPendingScroll();
}

/** フォルダーの道（公開フォルダーの名前から）と、1 つ上 */
function crumbs(root, path) {
  const names = path.split('/').filter(Boolean);
  const list = [[rootById(root)?.name ?? 'フォルダー', locHash(root)], ...names.map((n, i) => [n, locHash(root, names.slice(0, i + 1).join('/'))])];
  if (isWorkRoot(root)) { const from = workPlace(); list.unshift([from.name, from.hash]); } else if (S.roots.length > 1) list.unshift(['公開フォルダー', '#/files']);
  return list;
}
function folderHead({ q = null, buttons = '' } = {}) {
  const { root, path } = S.loc;
  const list = crumbs(root, path);
  const here = list[list.length - 1], up = list[list.length - 2];
  const find = isWorkRoot(root) ? (works.get(root)?.work ? `<button class="icon-btn" data-act="keep" aria-label="この作品をオフライン保存">${icon.download()}</button>` : '') : `<button class="icon-btn" data-act="find" aria-label="${q == null ? 'このフォルダーの下を探す' : '探すのをやめる'}">${q == null ? icon.search() : icon.close()}</button>`;
  const field = q == null ? '' : `<label class="search">${icon.search(20)}<input type="search" placeholder="${esc(here[0])} の下を名前で探す" value="${esc(q)}" enterkeyhint="search" autocomplete="off"></label>`;
  // 公開フォルダーが 1 つだけなら、一覧を飛ばしてその中を出している
  if (!up) return `${placeHead(buttons + find)}${field || `<p class="note" style="margin:0 4px 12px">${esc(here[0])}の中です。ほかのフォルダーは、PC の「ツール › スマホから見る」で足せます。</p>`}`;
  return `<div class="top"><a class="back" href="${up[1]}" aria-label="上のフォルダーへ">${icon.back()}</a><h1 class="h-folder">${esc(here[0])}</h1>${buttons}${find}</div>
    <nav class="crumbs" aria-label="フォルダーの道">${list.map(([n, href], i) => (i === list.length - 1 ? `<span aria-current="page">${esc(n)}</span>` : `<a href="${href}">${esc(n)}</a>`)).join('<span class="sep">›</span>')}</nav>${field}`;
}

// 本・音声などの並べ方は名前から、写真・動画は撮影日から始める（選んだものはこの端末が覚える）
const SORTS = [['taken', '新しい順'], ['name', '名前順'], ['size', '大きい順']];
const sorted = (list, sort) => list.sort(sort === 'name' ? byName : sort === 'size' ? (a, b) => (b.size ?? 0) - (a.size ?? 0) || byName(a, b)
  : (a, b) => (b.taken ?? b.modified ?? 0) - (a.taken ?? a.modified ?? 0) || byName(a, b));
const sortBox = (attr, cur) => `<label class="sort"><span class="sr">並べ方</span><select ${attr}>${SORTS.map(([k, l]) => `<option value="${k}" ${k === cur ? 'selected' : ''}>${l}</option>`).join('')}</select>${icon.chevron(16)}</label>`;

const rowIcon = (e) => (e.kind === 'dir' ? icon.folder(22) : e.open === 'book' ? icon.book(22) : e.open === 'audio' ? icon.music(22) : e.open === 'text' ? icon.text(22) : e.kind === 'video' ? icon.play(22) : e.kind === 'image' ? icon.image(22) : icon.file(22));
/** 1 行（フォルダー・本・音声など、見つかったもの）。note は名前の下に出す */
function rowHtml(e, attr, note = null) {
  const on = S.select && S.sel.has(e.name);
  const lead = isMedia(e) ? `<span class="fthumb">${rowIcon(e)}<img src="${esc(thumbUrl(rootOf(e), pathOf(e), e, 120))}" alt="" loading="lazy" decoding="async"></span>` : rowIcon(e);
  return `<div class="item frow" role="button" tabindex="0" ${attr} data-name="${esc(e.name)}">${S.select ? `<span class="check${on ? ' on' : ''}">${on ? icon.check(14) : ''}</span>` : ''}${lead}
    <span class="grow"><span class="fr-name">${esc(e.name)}</span>${note ? `<span class="note ellipsis">${esc(note)}</span>` : ''}</span>${e.kind === 'dir' ? (S.select ? '' : icon.chevron(18)) : `<span class="val">${fmtBytes(e.size)}</span>`}</div>`;
}
function tileHtml(e, i) {
  const on = S.select && S.sel.has(e.name);
  return `<div class="ftile${on ? ' sel' : ''}" role="button" tabindex="0" data-m="${i}" data-name="${esc(S.sort === 'taken' ? fmtDay(e.taken ?? e.modified) : e.name)}" aria-label="${esc(e.name)}">
    <span class="ph">${e.kind === 'video' ? icon.play(26) : icon.image(26)}</span><img src="${esc(thumbUrl(rootOf(e), pathOf(e), e))}" alt="" decoding="async">
    ${e.kind === 'video' ? `<span class="vb">${icon.play(12)}動画</span>` : ''}${S.select ? `<span class="mark">${on ? icon.check(14) : ''}</span>` : ''}</div>`;
}
const ROWS = (w) => ({ cols: w >= 720 ? 2 : 1, height: 60 });
const TILES = (w) => { const wide = window.innerWidth > 760; const gap = wide ? 6 : 3; const cols = wide ? Math.max(3, Math.floor((w + gap) / (150 + gap))) : 3; return { cols, height: Math.round(((w - gap * (cols - 1)) / cols + gap) * 100) / 100 }; };

function draw(keepScroll = false) {
  const all = S.entries ?? [];
  const dirs = all.filter((e) => e.kind === 'dir').sort(byName);
  const files = sorted(all.filter((e) => e.kind !== 'dir' && !isMedia(e)), S.rowSort);
  const media = sorted(all.filter(isMedia), S.sort);
  const writable = !!rootById(S.loc.root)?.writable;
  const select = all.length ? `<button class="btn plain-btn" data-act="select" style="min-height:44px;padding:0 8px">${S.select ? 'やめる' : '選ぶ'}</button>` : '';
  const el = setScreen(`
    ${folderHead({ buttons: select })}
    ${net.light ? `<div class="banner light">${icon.wifi(20)}<div class="grow">外出先なので、サムネイルと写真を小さくして読みます。保存するのはいつも元のファイルです。</div></div>` : ''}
    ${writable && !S.select ? `<div class="actions factions"><button class="btn primary" data-act="upload">${icon.upload(20)}写真・動画を PC へ送る</button>
      <button class="btn" data-act="mkdir" aria-label="フォルダーを作る" title="フォルダーを作る" style="width:48px;padding:0">${icon.folderPlus(22)}</button></div>` : ''}
    <div data-uploads></div>
    <div class="files" data-folder>
    ${S.error ? `<div class="empty"><h2>開けませんでした</h2><p>${esc(S.error)}</p><p style="margin-top:16px"><button class="btn" data-act="reload">もう一度読み込む</button></p></div>` : ''}
    ${dirs.length ? '<div class="list rows" data-dirs></div>' : ''}
    ${files.length ? `<div class="files-head"><span class="note">本・音声・そのほか ${files.length.toLocaleString()}</span>${sortBox('data-sort-rows', S.rowSort)}</div><div class="list rows" data-files></div>` : ''}
    ${media.length ? `<div class="files-head"><span class="note">写真・動画 ${media.length.toLocaleString()}</span>${sortBox('data-sort', S.sort)}</div>
      ${S.datesLeft && S.sort === 'taken' ? `<p class="note" style="margin:0 4px 10px">撮影日を PC が読んでいます（残り ${S.datesLeft.toLocaleString()}）。まだの分は更新日で並べ、次に開いたときに並べ直します。</p>` : ''}<div class="fgrid" data-media></div>` : ''}
    ${!S.entries ? '<p class="sub" style="text-align:center;padding:32px 0">読み込んでいます…</p>'
      : !S.error && !all.length ? `<div class="empty">${icon.folder(40)}<h2>このフォルダーは空です</h2>${writable ? '<p>「写真・動画を PC へ送る」で、スマホの写真や動画をここに入れられます。右のボタンでフォルダーを作れます。</p>' : ''}</div>` : ''}
    </div>
    ${S.select ? `<div style="height:72px"></div><div class="selbar"><button class="icon-btn" data-act="unselect" aria-label="選ぶのをやめる">${icon.close()}</button><span class="grow" data-count></span>
      <button class="btn primary" data-act="zip">${icon.download(20)}ZIP で保存</button></div>` : ''}`, keepScroll);
  const slot = (name) => el.querySelector(`[data-${name}]`);
  if (dirs.length) lazyList(slot('dirs'), dirs.length, ROWS, (i) => rowHtml(dirs[i], `data-d="${i}"`));
  if (files.length) lazyList(slot('files'), files.length, ROWS, (i) => rowHtml(files[i], `data-f="${i}"`));
  if (media.length) lazyList(slot('media'), media.length, TILES, (i) => tileHtml(media[i], i));
  drawUploads(el);
  const count = () => { const c = slot('count'); if (!c) return; c.textContent = S.sel.size ? `${S.sel.size} 個を選んでいます` : '選んでください'; el.querySelector('[data-act="zip"]').disabled = !S.sel.size; };
  count();
  const on = (act, fn) => el.querySelector(`[data-act="${act}"]`)?.addEventListener('click', fn);
  for (const act of ['select', 'unselect']) on(act, () => { S.select = !S.select; S.sel = new Set(); draw(true); });
  on('reload', () => showFiles());
  on('keep', () => workSheet(works.get(S.loc.root).work));
  on('upload', pickUpload);
  on('mkdir', makeFolder);
  on('zip', () => zipSelected([...S.entries.filter((e) => S.sel.has(e.name))]));
  on('find', () => { location.hash = `${location.hash.split('?')[0]}?q=`; });
  slot('sort')?.addEventListener('change', (e) => { S.sort = e.target.value; draw(true); });
  slot('sort-rows')?.addEventListener('change', (e) => { S.rowSort = e.target.value; draw(true); });
  const entryOf = (x) => (x.dataset.d ? dirs[x.dataset.d] : x.dataset.f ? files[x.dataset.f] : media[x.dataset.m]);
  const box = el.querySelector('.files');
  bindPress(box, '.frow, .ftile', (x) => {
    const e = entryOf(x);
    if (!S.select) { openEntry(e, isMedia(e) ? media : files); return; }
    const chosen = !S.sel.has(e.name);
    if (chosen) S.sel.add(e.name); else S.sel.delete(e.name);
    const mark = x.querySelector('.check, .mark');
    x.classList.toggle('sel', chosen && isMedia(e));
    mark.classList.toggle('on', chosen && !isMedia(e));
    mark.innerHTML = chosen ? icon.check(14) : '';
    count();
  }, (x) => entryMenu(entryOf(x), isMedia(entryOf(x)) ? media : files));
  bindThumbs(box);
  if (S.entries) applyPendingScroll();
}
/** 絵が作れなかったサムネイルは外す（下に置いた種類の印が見える） */
const bindThumbs = (box) => box.addEventListener('error', (e) => { if (e.target.matches?.('img')) e.target.remove(); }, true);

/** 開く：フォルダーは中へ、本は漫画のビューア、ほかはここで見る（list は、前・次で移る並び） */
async function openEntry(e, list) {
  const path = pathOf(e);
  if (e.kind === 'dir') { location.hash = locHash(rootOf(e), path); return; }
  if (e.open === 'book') {
    const here = stillHere();
    try { const id = await api.book(rootOf(e), path); if (here()) location.hash = `#/read/${encodeURIComponent(id)}`; } catch (err) { if (here()) toast(err.message); }
    return;
  }
  const kindOf = (x) => (isMedia(x) ? 'media' : x.open === 'audio' ? 'audio' : x);
  const set = list.filter((x) => kindOf(x) === kindOf(e));
  if (e.open === 'audio') sorted(set, 'name');   // 曲は、並べ方にかかわらず名前の順に続ける
  openFileViewer(set, set.indexOf(e));
}
/** 整理の作品を、ここで開けるか（開けない種類は、操作のメニューを出す） */
export const canOpenWork = (w) => !!w.file && (w.file.kind !== 'file' || !!w.file.open);
/** 整理の作品を開く：写真・動画・音声は一覧の同じ種類を前後に並べる。フォルダーの作品は、漫画なら棚の本として、ほかは中の一覧を出す */
export async function openWork(w, list) {
  const here = stillHere();   // 待つ間にほかの画面へ移ったら、後から開かない
  if (saved.has(w.id) && w.kind !== 'manga') { openSaved(saved.get(w.id)); return; }   // 保存してあれば、通信を使わない
  const entry = (x) => ({ ...x.file, path: '', size: x.size, modified: Date.parse(x.added), album: x.author || x.title, art: x.file.kind === 'file' && x.file.open === 'audio' ? deskThumb(x) : null, work: x });
  if (w.file.kind === 'dir') {
    if (w.kind === 'manga') {
      try { await api.work(w.id); if (here()) location.hash = `#/read/${encodeURIComponent(w.id)}`; return; } catch { /* 棚にない（新着など）：中の一覧を出す */ }
      if (!here()) return;
    }
    works.set(w.file.root, { id: w.file.root, name: w.file.name, work: w });
    // 音声のフォルダーは、中の一覧ではなく、すぐ 1 曲目から鳴らす（2026-12-18 ユーザー「フォルダをタップした時点で再生したい」）
    // 一覧へは移らないので、「戻る」で元の画面へ戻る
    const t = w.kind === 'audio' ? await firstTrack(w.file.root, here) : null;
    if (!here()) return;
    if (!t) { location.hash = locHash(w.file.root); return; }
    const list = t.tracks.map((x) => ({ ...x, root: w.file.root, dir: t.dir, work: w, album: w.title, art: deskThumb(w) }));
    await openEntry(list[0], list);
    return;
  }
  const entries = list.filter(canOpenWork).filter((x) => x.file.kind !== 'dir').map((x) => [x, entry(x)]);
  await openEntry(entries.find(([x]) => x === w)[1], entries.map(([, e]) => e));
}
/** 曲を探す順：mp3・m4a などの小さい形を先に、wav・flac・SE なし・おまけは後に。同じなら名前の順 */
const trackRank = (name) => (/(^|[^a-z])(mp3|m4a|aac|ogg|opus)([^a-z]|$)/i.test(name) ? 0 : /wav|flac|ハイレゾ|hi-?res|se\s*(なし|無し|off)|おまけ|特典|bonus|omake/i.test(name) ? 2 : 1);
const byTrack = (a, b) => trackRank(a.name) - trackRank(b.name) || byName(a, b);
/** フォルダーの作品の曲：曲のある最初のフォルダー（直下になければ、形の良いフォルダーから 3 段下まで）と、その曲を名前の順で。なければ null */
async function firstTrack(root, here) {
  toast('曲を探しています…', 30000);
  try {
    let level = [''];
    for (let depth = 0; depth < 4 && level.length; depth++) {
      const below = [];
      for (const path of level.slice(0, 8)) {
        if (!here()) return null;
        const { entries } = await request('GET', `list?${qs({ root, path })}`);
        const tracks = entries.filter((x) => x.open === 'audio').sort(byTrack);
        if (tracks.length) return { dir: path, tracks: tracks.sort(byName) };
        below.push(...entries.filter((x) => x.kind === 'dir').sort(byTrack).map((x) => relJoin(path, x.name)));
      }
      level = below;
    }
    return null;
  } catch { return null; } finally { hideToast(); }
}
const deskThumb = (w) => `/api/desk/thumb?${qs({ id: w.id, v: w.v })}`;
const workSheet = (w) => actionSheet({ title: w.title, sub: [w.author, fmtBytes(w.size)].filter(Boolean).join('、') }, offlineAction([w]));
/** オフライン保存で頼む相手：作品のファイルなら作品（フォルダーの作品は、まるごと）、公開フォルダーのファイルなら、そのファイル */
function keepable(e) {
  const root = rootOf(e), path = pathOf(e), w = e.work ?? works.get(root)?.work;
  if (w) return w;
  if (e.kind === 'dir' || isWorkRoot(root) || !(isMedia(e) || e.open === 'audio' || e.open === 'text')) return null;
  return { id: `f:${root}:${path}`, title: e.name, author: rootById(root)?.name, kind: e.kind === 'file' ? (e.open === 'audio' ? 'audio' : 'other') : e.kind, size: e.size, path,
    added: new Date(e.modified ?? Date.now()).toISOString(), file: { root, name: e.name, kind: e.kind, open: e.open, mime: e.mime } };
}

// ---------- 端末に保存したもの ----------
/** 保存した作品の中のファイル（ビューアで開ける形） */
export async function savedEntries(m) {
  return (await savedFiles(m.id)).map((f) => ({ ...f, dir: parentOf(f.path), size: f.stored, src: savedUrl(m.id, f), subs: f.sub ? `/saved/${encodeURIComponent(m.id)}/s/${f.i}` : null, art: m.single || f.open === 'audio' ? thumbOf(m.id) : null, album: m.title, saved: m }));
}
/** 保存した作品を開く。path があれば、その中のファイルから */
export async function openSaved(m, path = null) {
  if ((m.kind ?? 'manga') === 'manga' && m.pages) { location.hash = `#/read/${encodeURIComponent(m.id)}`; return; }
  const all = !m.single && path == null && m.kind === 'audio' ? await savedEntries(m) : null;
  if (all) path = all.filter((x) => x.open === 'audio').sort((a, b) => trackRank(a.path) - trackRank(b.path) || a.path.localeCompare(b.path, 'ja', { numeric: true }))[0]?.path ?? null;
  if (!m.single && path == null) { location.hash = `#/saved/${encodeURIComponent(m.id)}`; return; }
  const list = all ?? await savedEntries(m), e = list.find((x) => x.path === path) ?? list[0];
  if (!e) { toast('保存したものが見つかりません。端末が空きを作るために消したのかもしれません。'); return; }
  openEntry(e, list.filter((x) => x.dir === e.dir));
}

// ---------- 最後に見たメディア・再生の続き ----------
// どちらもこの端末だけが覚える（漫画の続きからは、今までどおり PC と合わせる。api.js の progress）。
/** 写真・動画・音声を開いた：下のメニューの真ん中から、もう一度開けるように */
function remember(e) {
  if (!isMedia(e) && e.open !== 'audio') return;
  const w = e.saved ?? e.work ?? works.get(rootOf(e))?.work, path = pathOf(e), root = e.src ? null : rootOf(e);
  store.set('last', { at: new Date().toISOString(), kind: e.kind === 'file' ? 'audio' : e.kind, title: w?.title ?? e.name, path,
    ...(w ? { id: w.id, cover: e.saved ? thumbOf(w.id) : deskThumb(w) } : { root, cover: thumbUrl(root, path, e) }) });
}
/** 「最後に見たメディア」を開く。last は store の 'last'（漫画のほか） */
export async function openAgain(last) {
  const m = last.id && saved.get(last.id);
  if (m) { openSaved(m, last.path); return; }
  if (!net.canReadFiles && !(await confirmData('モバイル通信で開きますか？', null, '開くの'))) return;
  if (!last.id) { openIn(last.root, last.path); return; }
  toast('PC に聞いています…', 30000);
  const here = stillHere();
  try {
    const [w] = await findWorks([last.id]);
    hideToast();
    if (!here()) return;
    if (!w?.file) toast('PC に見つかりません。移したか、消したのかもしれません。');
    else if (w.file.kind === 'dir') { works.set(w.file.root, { id: w.file.root, name: w.file.name, work: w }); openIn(w.file.root, last.path); } else openWork(w, [w]);
  } catch (e) { toast(e.message); }
}
function openIn(root, path) {
  if (!net.canReadFiles) net.filesHere = true;   // 外出先で、確かめたあと
  next = { root, path };
  const hash = locHash(root, parentOf(path));
  if (location.hash === hash) openNext(); else location.hash = hash;
}
const posKey = (e) => `${(e.saved ?? e.work ?? works.get(rootOf(e))?.work)?.id ?? rootOf(e)}|${pathOf(e)}`;
export const positionOf = (last) => { const p = new Map(store.get('pos', [])).get(`${last.id ?? last.root}|${last.path}`); return p ? Math.round(p[0] / p[1] * 100) : 0; };
/** 動画・音声の続きから：5 秒おきに覚え、次に開いたときにそこから始める。終わりまで見たら忘れる。新しいほうから 300 件 */
/** 覚えた所から続ける。from は、この 1 回だけ始める所（なければ null） */
function keepPosition(media, entryOf, from = () => null) {
  let wrote = 0;   // この曲で、最後に覚えた所
  const put = (e, value) => { const k = posKey(e); store.set('pos', [...store.get('pos', []).filter(([x]) => x !== k), ...(value ? [[k, value]] : [])].slice(-300)); };
  media.addEventListener('loadedmetadata', () => {
    const e = entryOf(), start = from();
    wrote = 0;
    if (start != null) { media.currentTime = start; return; }   // 台本で、この曲の行を押した
    if (e.at != null) { media.currentTime = e.at; return; }   // セリフで見つけたものは、その所から
    const p = new Map(store.get('pos', [])).get(posKey(e));
    if (p && p[0] > 10 && p[0] < media.duration - 15) media.currentTime = p[0];
  });
  media.addEventListener('timeupdate', () => {
    const { currentTime: at, duration } = media;
    if (Math.abs(at - wrote) < 5 || !(duration > 60)) return;   // 短いものは、いつも頭から
    wrote = at;
    put(entryOf(), at > duration - 15 ? null : [Math.round(at), Math.round(duration)]);
  });
  media.addEventListener('ended', () => put(entryOf(), null));
}

function entryMenu(e, list) {
  if (S.select) return;
  const path = pathOf(e), dir = e.kind === 'dir';
  const actions = [{ icon: rowIcon(e), label: dir || e.open === 'book' || e.open || isMedia(e) ? '開く' : '詳しく見る', run: () => openEntry(e, list) }];
  if (e.dir != null) actions.push({ icon: icon.folder(22), label: '入っているフォルダーを開く', run: () => { location.hash = locHash(S.loc.root, e.dir); } });
  const keep = keepable(e);
  if (keep) actions.push(...offlineAction([keep]));
  actions.push({ icon: icon.download(20), label: dir ? 'ZIP で保存' : 'ファイルとして保存', val: dir ? '' : fmtBytes(e.size),
    run: async () => { if (dir) zipSelected([e]); else if (await confirmData('モバイル通信で保存しますか？', e.size, '保存')) downloadFile(e, path); } });
  actionSheet({ title: e.name, sub: dir ? 'フォルダー' : `${fmtDate(e.modified)} 更新` }, actions);
}

// ---------- 下のフォルダーも探す ----------
// E ドライブのような大きな所を全部たどると何分もかかるので、PC は近いフォルダーから調べ、見つけたものから 1 行ずつ送ってくる。
// 見つけたものは覚えておく（開いて戻ってきたとき、探し直さない）。
let find = null;   // { root, path, q, items, seen, state: 'run'|'end'|'stop'|'fail', more, ctrl, why }
export function stopFind() { if (find?.state === 'run') { find.state = 'stop'; find.ctrl.abort(); } }
async function startFind(q) {
  stopFind();
  const f = { root: S.loc.root, path: S.loc.path, q, items: [], seen: 0, state: 'run', more: false, ctrl: new AbortController(), why: '' };
  find = f;
  try {
    const res = await fetch(`/api/find?${qs({ root: f.root, path: f.path, q })}`, { credentials: 'same-origin', signal: f.ctrl.signal });
    if (!res.ok) throw new Error((await res.json().catch(() => ({}))).message || `PC から ${res.status} が返りました`);
    const reader = res.body.getReader(), utf8 = new TextDecoder();
    let rest = '';
    for (;;) {
      const { done, value } = await reader.read();
      if (done) break;
      const lines = (rest + utf8.decode(value, { stream: true })).split('\n');
      rest = lines.pop();
      for (const line of lines) {
        const o = JSON.parse(line);
        if (o.name) f.items.push(o); else if (o.end) { f.more = o.more; f.state = 'end'; } else if (o.seen) f.seen = o.seen;
      }
      if (find === f) drawFound();
    }
    if (f.state === 'run') throw new Error('途中で切れました');
  } catch (e) {
    if (f.state === 'run') { f.state = 'fail'; f.why = e.message; }
  }
  if (find === f) drawFound();
}
function drawFind() {
  const { q } = S.loc;
  const base = location.hash.split('?')[0];
  const el = setScreen(`${folderHead({ q })}<p class="note find-state" aria-live="polite"></p><div class="files"><div class="list found"></div></div>`);
  const input = el.querySelector('.search input');
  el.querySelector('[data-act="find"]').addEventListener('click', () => { stopFind(); goBack(base); });
  let timer = null;
  const go = () => {
    clearTimeout(timer);
    const text = input.value.trim();
    if (text === (find?.q ?? '') && find?.root === S.loc.root && find?.path === S.loc.path) return;
    replaceHash(`${base}?q=${encodeURIComponent(text)}`);
    S.loc.q = text;
    if (text) startFind(text); else { stopFind(); find = null; }
    drawFound();
  };
  input.addEventListener('input', () => { clearTimeout(timer); timer = setTimeout(go, 500); });
  input.addEventListener('keydown', (e) => { if (e.key === 'Enter') { go(); input.blur(); } });
  const list = el.querySelector('.found');
  const on = (act) => (x) => { const e = find.items[x.dataset.r]; act(e, isMedia(e) ? find.items.filter(isMedia) : [e]); };
  bindPress(list, '.frow', on(openEntry), on(entryMenu));
  bindThumbs(list);
  if (find && !(find.q === q && find.root === S.loc.root && find.path === S.loc.path)) { stopFind(); find = null; }
  if (q && !find) startFind(q);
  drawFound();
  applyPendingScroll();
  if (!q) setTimeout(() => input.focus(), 50);
}
/** 見つかった分だけを足す */
function drawFound() {
  const state = document.querySelector('.find-state'), list = document.querySelector('.found');
  if (!state || !list) return;
  const f = find, n = f?.items.length ?? 0;
  if (list.childElementCount > n) list.textContent = '';
  let html = '';
  for (let i = list.childElementCount; i < n; i++) {
    const e = f.items[i];
    html += rowHtml(e, `data-r="${i}"`, e.said ? `${clock(e.at)}「${e.said}」` : e.dir || rootById(S.loc.root)?.name);
  }
  if (html) list.insertAdjacentHTML('beforeend', html);
  const seen = f ? `${f.seen.toLocaleString()} フォルダーを調べました` : '';
  state.innerHTML = !f ? 'フォルダーとファイルの名前と、文字に起こした動画・音声のセリフから、下のフォルダーも全部探します。空白で区切ると、全部の言葉が入ったものだけを出します。'
    : f.state === 'run' ? `探しています…${n ? `${n} 件・` : ''}${seen}<button class="link" data-act="stop">やめる</button>`
      : f.state === 'fail' ? `探せませんでした：${esc(f.why)}`
        : f.more ? `${n} 件まで出しました。言葉を足すと絞れます。` : n ? `${n} 件（${seen}${f.state === 'stop' ? '。途中でやめました' : ''}）` : `見つかりませんでした（${seen}${f.state === 'stop' ? '。途中でやめました' : ''}）。`;
  state.querySelector('[data-act="stop"]')?.addEventListener('click', () => { stopFind(); drawFound(); });
}

// ---------- ZIP・ダウンロード・共有 ----------
async function zipSelected(items) {
  if (!items.length) return;
  const files = items.filter((e) => e.kind !== 'dir');
  const bytes = files.reduce((n, e) => n + (e.size ?? 0), 0);
  const { root } = S.loc;
  if (!(await confirmData('モバイル通信で保存しますか？', bytes, `ZIP の保存${items.some((e) => e.kind === 'dir') ? '（フォルダーの中身の量は数えていません）' : ''}`))) return;
  const form = h(`<form method="POST" action="/api/zip" style="display:none"><input type="hidden" name="root"><input type="hidden" name="paths"></form>`);
  form.root.value = String(root);
  form.paths.value = JSON.stringify(items.map(pathOf));
  document.body.append(form);
  form.submit();
  form.remove();
  if (S.select) { S.select = false; S.sel = new Set(); draw(true); }
  toast('ZIP を作っています。ダウンロードが始まるまで少し待ってください。');
}
function downloadFile(e, path) {
  const a = h(`<a style="display:none"></a>`);
  a.href = e.src ?? fileUrl(rootOf(e), path, { dl: 1 });
  // 見られる形に作り直して保存した動画は、中身（MP4）に合わせた名前にする
  a.download = e.src && e.type === 'video/mp4' ? e.name.replace(/\.[^.]+$/, '.mp4') : e.name;
  document.body.append(a);
  a.click();
  a.remove();
}
async function shareFile(e, path) {
  // 準備の間に次の写真へ進んだ・閉じたら、やめる（違う写真に、前の写真の共有ボタンを出さない）
  const v = viewer, still = () => viewer === v && v.files[v.i] === e;
  toast('準備しています…', 60000);
  try {
    const res = await fetch(srcOf(e), { credentials: 'same-origin' });
    if (!res.ok) throw new Error(`読み込めませんでした（${res.status}）`);
    const blob = await res.blob();
    if (!still()) { hideToast(); return; }
    // 名前と更新日時は PC のまま。写真アプリの日付は撮影日時（ファイルの中の Exif）になる
    const file = new File([blob], e.name, { type: blob.type || e.mime || 'application/octet-stream', lastModified: e.modified ?? Date.now() });
    hideToast();
    if (!navigator.canShare?.({ files: [file] })) { toast('この端末では共有できません。「ファイルとして保存」を使ってください。'); return; }
    try { await navigator.share({ files: [file] }); } catch (err) {
      // 読み込みに時間がかかると、押したことにならず共有シートが開かない：もう一度押してもらう
      if (err?.name === 'NotAllowedError' && still()) { v.ready = file; drawViewer(); }
    }
  } catch (err) { toast(err.message); }
}

// ---------- 送る（スマホから PC へ） ----------
function pickUpload() {
  const input = h('<input type="file" multiple accept="image/*,video/*" style="display:none">');
  input.addEventListener('change', async () => {
    const files = [...input.files];
    input.remove();
    if (!files.length) return;
    const bytes = files.reduce((n, f) => n + f.size, 0);
    if (!(await confirmData('モバイル通信で送りますか？', bytes, `${files.length} 個を送るの`))) return;
    const target = { root: S.loc.root, dir: S.loc.path };
    for (const f of files) uploads.push({ file: f, name: f.name, size: f.size, target, state: 'wait', pct: 0, msg: '待っています' });
    window.dispatchEvent(new Event('msgo:uploads'));
    pump();
  });
  document.body.append(input);
  input.click();
}
const setUp = (it, state, pct, msg) => { it.state = state; it.pct = pct; it.msg = msg; window.dispatchEvent(new Event('msgo:uploads')); };
async function pump() {
  if (pumping) return;
  pumping = true;
  try {
    let it;
    while ((it = uploads.find((u) => u.state === 'wait'))) {
      try { await uploadOne(it); } catch (e) { setUp(it, 'failed', it.pct, e.message || String(e)); }
    }
  } finally { pumping = false; }
  if (onFiles() && S.loc?.q == null && !viewer) showFiles();
}
async function hashFile(it) {
  const f = it.file, step = 4 * 1024 * 1024;
  const s = new globalThis.Sha256();
  for (let off = 0; off < f.size; off += step) {
    const buf = new Uint8Array(await f.slice(off, Math.min(f.size, off + step)).arrayBuffer());
    s.update(buf);
    setUp(it, 'hash', Math.round(((off + buf.length) / Math.max(1, f.size)) * 100), '同じファイルが PC にないか確かめています');
  }
  return s.hex();
}
async function uploadOne(it) {
  const f = it.file;
  setUp(it, 'hash', 0, '同じファイルが PC にないか確かめています');
  const sha256 = await hashFile(it);
  const init = await request('POST', 'upload/init', { root: it.target.root, dir: it.target.dir, name: f.name, size: f.size, sha256, modified: f.lastModified || Date.now() });
  if (init.status === 'exists') { setUp(it, 'exists', 100, `同じファイルが PC にありました（${init.name}）`); return; }
  let offset = init.offset;
  const chunk = init.chunkSize || 8 * 1024 * 1024;
  let tries = 0;
  while (offset < f.size) {
    const end = Math.min(f.size, offset + chunk);
    setUp(it, 'send', Math.round(offset / Math.max(1, f.size) * 100), '送っています');
    let res = null;
    try {
      res = await fetch(`/api/upload/${encodeURIComponent(init.id)}`, { method: 'PATCH', credentials: 'same-origin', headers: { 'Content-Range': `bytes ${offset}-${end - 1}/${f.size}` }, body: f.slice(offset, end) });
    } catch { /* 下で、つなぎ直す */ }
    if (!res || [502, 503, 504].includes(res.status)) {   // 回線が切れた・PC の MediaShelf が開き直している
      if (++tries > 5) throw new Error('通信が途切れました。もう一度選ぶと続きから送ります');
      setUp(it, 'send', it.pct, 'つなぎ直しています…');
      await new Promise((r) => setTimeout(r, 1500 * tries));
      continue;
    }
    const data = await res.json().catch(() => ({}));
    if (res.ok) { offset = data.offset; tries = 0; continue; }
    if ((res.status === 409 || res.status === 400) && typeof data.offset === 'number' && ++tries <= 5) { offset = data.offset; continue; }
    if (res.status === 401) window.dispatchEvent(new CustomEvent('msgo:unauthorized'));
    throw new Error(data.message || `送れませんでした（${res.status}）`);
  }
  setUp(it, 'send', 100, 'PC に保存しています');
  const done = await request('POST', `upload/${encodeURIComponent(init.id)}/complete`);
  if (done.status === 'exists') setUp(it, 'exists', 100, `同じファイルが PC にありました（${done.name}）`);
  else setUp(it, 'saved', 100, done.name === f.name ? 'PC に保存しました' : `「${done.name}」として PC に保存しました`);
}

// ---------- フォルダーを作る ----------
function makeFolder() {
  const el = h(`<div class="ask" role="dialog" aria-modal="true"><form class="sheet">
    <div class="grab"></div><h2 class="ask-title">フォルダーを作る</h2>
    <div class="pair-form"><label>名前<input class="name" maxlength="120" autocomplete="off"></label><p class="err" role="alert" hidden></p></div>
    <div class="btns"><button class="btn primary block" type="submit">作る</button><button class="btn block plain-btn" type="button" data-r="cancel">やめる</button></div></form></div>`);
  const input = el.querySelector('input'), err = el.querySelector('.err');
  const close = () => { el.remove(); calm(); };
  const calm = calmSheet(el, close);
  const { root, path: dir } = S.loc, make = el.querySelector('[type="submit"]'), here = stillHere();
  el.addEventListener('click', (e) => { if (e.target === el) close(); });
  el.querySelector('[data-r="cancel"]').addEventListener('click', close);
  el.querySelector('form').addEventListener('submit', async (e) => {
    e.preventDefault();
    if (make.disabled) return;
    const name = input.value.trim();
    if (!name) { err.hidden = false; err.textContent = '名前を入れてください。'; return; }
    make.disabled = true;
    try {
      const r = await request('POST', 'folder', { root, dir, name });
      close();
      if (here()) location.hash = locHash(root, r.path);
    } catch (ex) { err.hidden = false; err.textContent = ex.message; make.disabled = false; }
  });
  dropSheet();
  document.body.append(el);
  input.focus();
}

// ---------- ファイルを見る ----------
// 写真・動画は左右に送れる大きな表示（写真はタップで画面いっぱい、ダブルタップ・2 本指で拡大）、音声は曲の一覧つきのプレーヤー、文字はそのまま読む。
// 開くときに履歴を 1 つ足し、ブラウザーの「戻る」（Android の戻るボタン・iOS の端からのスワイプ）でも閉じるようにする。
/** 見終えた動画・音声の読み込みを止める（外すだけだと、ブラウザーがしばらく読み続けて、PC の HDD が動く） */
const letGo = (el) => el.querySelectorAll('video, audio').forEach((m) => { m.pause(); m.removeAttribute('src'); m.load(); });
/** PC で文字に起こした動画には、起こした文を字幕で出す（2026-12-21。起こしていなければ何も足さない）。 */
async function addSubtitles(e, path) {
  const url = e.subs ?? `/api/subtitles?${qs({ root: rootOf(e), path, v: ver(e) })}`;   // 保存したものは、いっしょに入れた字幕
  let lines;
  try {
    const r = await fetch(url, { method: 'GET', credentials: 'same-origin' });
    if (!r.ok) return;
    lines = parseVtt(await r.text());
  } catch { return; }
  const v = viewer, video = v?.el.querySelector('video.fv-video');
  if (!video || v.files[v.i] !== e || video.querySelector('track')) return;
  video.insertAdjacentHTML('beforeend', `<track kind="subtitles" srclang="ja" label="文字起こし" default src="${esc(url)}">`);
  const track = video.textTracks[0];
  if (track) track.mode = 'showing';
  if (!lines.length) return;
  addLineList(v, lines, video, v.el.querySelector('.fv-actions'));
  const bar = v.el.querySelector('.bottombar');
  // 下の帯が高くなった分、動画を上へ詰める（再生のつまみに帯を重ねない）
  v.fit = new ResizeObserver(() => v.el.style.setProperty('--bars', `calc(var(--safe-t) + 56px) 0 ${bar.offsetHeight}px`));
  v.fit.observe(bar);
}
/** 起こした文の一覧（PC の「文字」の欄と同じ。今の所の文に色を付け、押した文の所から再生する）。before の前に置く。前の一覧は外す */
function addLineList(v, lines, media, before) {
  v.linesOff?.abort();
  v.el.querySelector('.fv-lines')?.remove();
  if (!before || !lines.length) return;
  const off = v.linesOff = new AbortController();
  before.insertAdjacentHTML('beforebegin', `<details class="fv-lines"><summary>起こした文（${lines.length.toLocaleString()} 行）</summary>
    <ol>${lines.map((l, i) => `<li><button type="button" data-line="${i}"><span class="t">${clock(l.from)}</span>${esc(l.text)}</button></li>`).join('')}</ol></details>`);
  const list = v.el.querySelector('.fv-lines'), rows = list.querySelector('ol');
  let held = false;   // 自分で送った：今の所の文が見える所へ戻すか、文を押すまで、勝手に動かさない
  const hold = () => { held = true; };
  rows.addEventListener('wheel', hold, { passive: true });
  rows.addEventListener('touchmove', hold, { passive: true });
  list.addEventListener('click', (ev) => {
    const b = ev.target.closest('[data-line]');
    if (!b) return;
    held = false;
    media.currentTime = lines[Number(b.dataset.line)].from + 0.05;   // ちょうど境目だと、前の文の字幕も重なって出る
    media.play().catch(() => {});
  });
  let shown = -1;
  media.addEventListener('timeupdate', () => {
    const at = lineAt(lines, media.currentTime);
    if (at === shown) return;
    list.querySelector('.now')?.classList.remove('now');
    shown = at;
    const b = at >= 0 ? list.querySelector(`[data-line="${at}"]`) : null;
    if (!b) return;
    b.classList.add('now');
    if (!list.open) return;
    const r = b.getBoundingClientRect(), box = rows.getBoundingClientRect();
    if (held && r.bottom > box.top && r.top < box.bottom) held = false;
    if (!held) rows.scrollTop += Math.min(0, r.top - box.top) || Math.max(0, r.bottom - box.bottom);   // 一覧の中だけを送る（画面ごと動かさない）
  }, { signal: off.signal });
}
export function closeFileViewer() {
  if (!viewer) return;
  const v = viewer;
  viewer = null;
  letGo(v.el);
  v.find?.close(); v.script?.close(); v.sound?.close(); v.bar?.close(); v.cc?.close();
  if (v.audio && 'mediaSession' in navigator) { navigator.mediaSession.metadata = null; for (const a of ['previoustrack', 'nexttrack']) navigator.mediaSession.setActionHandler(a, null); }
  v.el.remove();
  document.removeEventListener('keydown', v.onKey);
  window.dispatchEvent(new Event('msgo:last'));
}
window.addEventListener('popstate', () => closeFileViewer());
const leaveViewer = () => (history.state?.viewer ? history.back() : closeFileViewer());

function openFileViewer(files, i) {
  closeFileViewer();
  const el = h('<div class="reader fview" role="dialog" aria-modal="true"></div>');
  viewer = { files, i, el, zoom: null, full: new Set(), play: null, lite: null, ready: null, broken: false, audio: null, onKey: null };
  viewer.onKey = (ev) => {
    if (ev.key === 'Escape') leaveViewer();
    else if (ev.target.matches?.('audio, video, input')) return;
    else if (viewer.bar) {   // 音声：スペースで再生・一時停止、← → で 10 秒
      if (ev.key === ' ' && !ev.target.closest?.('button, summary, a')) { ev.preventDefault(); viewer.bar.toggle(); }
      else if (ev.key === 'ArrowLeft') viewer.bar.jump(-10);
      else if (ev.key === 'ArrowRight') viewer.bar.jump(10);
    }
    else if (ev.key === 'ArrowLeft') step(-1);
    else if (ev.key === 'ArrowRight') step(1);
  };
  document.addEventListener('keydown', viewer.onKey);
  document.body.append(el);
  pushOver({ viewer: true });
  const first = files[i];
  if (first.open === 'audio') { openAudio(); return; }
  if (first.open === 'text') { openText(); return; }
  bindViewer(viewer);
  drawViewer();
}
/** 指の操作（漫画のビューアと同じ）：横のスワイプで前後へ、下へ払うと閉じる。写真はタップで上下のバーを出す・隠す、ダブルタップ・2 本指で拡大し、拡大中は指で動かす */
function bindViewer(v) {
  const el = v.el, pts = new Map();
  let start = null, pinch = null, moved = false, lastTap = 0, timer = 0;
  const image = () => v.files[v.i].kind === 'image';
  /** 画面の (px, py) にある所を動かさずに、大きさを s 倍にする（1〜5） */
  const zoomTo = (px, py, s) => {
    const z = v.zoom, next = Math.max(1, Math.min(5, s));
    moveTo(px - (px - z.x) * next / z.s, py - (py - z.y) * next / z.s, next);
  };
  const moveTo = (x, y, s) => {
    const W = el.clientWidth, H = el.clientHeight;
    v.zoom = { s, x: Math.min(0, Math.max(W - W * s, x)), y: Math.min(0, Math.max(H - H * s, y)) };
    el.querySelector('.spread').style.transform = s === 1 ? '' : `translate(${v.zoom.x}px, ${v.zoom.y}px) scale(${s})`;
    if (s > 1 && !el.classList.contains('zoomed')) el.classList.add('hide-chrome');
    el.classList.toggle('zoomed', s > 1);   // 拡大中にバーを出しても、写真の場所を変えない
  };
  el.addEventListener('pointerdown', (ev) => {
    if (ev.target.closest('.chrome, video, button') || ev.button > 0) return;
    el.setPointerCapture(ev.pointerId);
    pts.set(ev.pointerId, [ev.clientX, ev.clientY]);
    if (pts.size === 1) { start = { x: ev.clientX, y: ev.clientY, zx: v.zoom.x, zy: v.zoom.y }; moved = false; }
    else if (pts.size === 2 && image()) { const [a, b] = [...pts.values()]; pinch = { d: Math.hypot(a[0] - b[0], a[1] - b[1]), s: v.zoom.s }; moved = true; }
  });
  el.addEventListener('pointermove', (ev) => {
    if (!pts.has(ev.pointerId)) return;
    pts.set(ev.pointerId, [ev.clientX, ev.clientY]);
    if (pinch && pts.size === 2) { const [a, b] = [...pts.values()]; zoomTo((a[0] + b[0]) / 2, (a[1] + b[1]) / 2, pinch.s * Math.hypot(a[0] - b[0], a[1] - b[1]) / pinch.d); return; }
    if (!start) return;
    const dx = ev.clientX - start.x, dy = ev.clientY - start.y;
    if (Math.hypot(dx, dy) > 10) moved = true;
    if (moved && v.zoom.s > 1) moveTo(start.zx + dx, start.zy + dy, v.zoom.s);
  });
  const up = (ev) => {
    if (!pts.delete(ev.pointerId)) return;
    pinch = null;
    if (pts.size) { const [p] = pts.values(); start = { x: p[0], y: p[1], zx: v.zoom.x, zy: v.zoom.y }; return; }   // 2 本から 1 本になった：残った指から動かし直す
    const from = start;
    start = null;
    if (!from || ev.type === 'pointercancel') return;
    const dx = ev.clientX - from.x, dy = ev.clientY - from.y;
    clearTimeout(timer);
    if (moved) {
      if (v.zoom.s > 1) return;
      if (Math.abs(dx) > 60 && Math.abs(dx) > Math.abs(dy)) step(dx < 0 ? 1 : -1);
      else if (dy > 90 && dy > Math.abs(dx)) leaveViewer();
      return;
    }
    if (!image()) return;
    if (performance.now() - lastTap < 280) { lastTap = 0; zoomTo(ev.clientX, ev.clientY, v.zoom.s > 1 ? 1 : 2.5); return; }
    lastTap = performance.now();
    timer = setTimeout(() => { if (image()) el.classList.toggle('hide-chrome'); }, 280);   // ダブルタップかどうかを待つ
  };
  el.addEventListener('pointerup', up);
  el.addEventListener('pointercancel', up);
}
function step(d) {
  if (!viewer) return;
  const n = viewer.i + d;
  if (n < 0 || n >= viewer.files.length) return;
  if (viewer.audio) { playTrack(n); return; }
  Object.assign(viewer, { i: n, play: null, lite: null, ready: null, broken: false });
  drawViewer();
}
/** ビューアの中の「オフライン保存」。フォルダーの作品は、まるごと保存する */
const keepBtn = (e, cls = 'btn') => (e.saved || !keepable(e) ? '' : `<button class="${cls}" data-act="keep">${icon.download(20)}オフライン保存</button>`);
const bindKeep = (v, entryOf) => v.el.querySelector('[data-act="keep"]')?.addEventListener('click', () => {
  const w = keepable(entryOf());
  if (saved.has(w.id)) toast('もうこの端末に保存してあります。'); else keepOffline([w]);
});
const viewerTop = (title, count = '') => `<div class="chrome topbar"><button class="icon-btn" data-act="close" aria-label="閉じる">${icon.close()}</button>
  <div class="title">${esc(title)}</div><span class="note" data-k="count" style="padding-right:8px;font-variant-numeric:tabular-nums">${count}</span></div>`;
const saveFile = async (e) => { if (await confirmData('モバイル通信で保存しますか？', e.size, '保存', e)) downloadFile(e, pathOf(e)); };

function drawViewer() {
  const v = viewer;
  if (!v) return;
  const e = v.files[v.i];
  const path = pathOf(e);
  const reduced = e.kind === 'image' && !e.src && net.light && !v.full.has(e);
  remember(e);
  let stage;
  v.zoom = { s: 1, x: 0, y: 0 };
  v.el.classList.remove('zoomed');
  if (e.kind !== 'image') v.el.classList.remove('hide-chrome');
  // 大きな写真は、届くまで一覧の小さい絵を広げて見せておく
  const before = !reduced && !e.src && e.size > 1024 * 1024 ? ` style="background-image: url('${esc(thumbUrl(rootOf(e), path, e))}')"` : '';
  if (e.kind === 'image') stage = `<div class="spread fv-photo"${before}><img class="fv-img" src="${esc(viewUrl(rootOf(e), e, path, !reduced))}" alt="${esc(e.name)}" draggable="false"></div>`;
  else if (e.kind === 'video' && !e.src && (net.light || v.broken) && !v.play) stage = videoChoice(e, path);
  else if (e.kind === 'video') stage = `<video class="fv-video" controls autoplay playsinline preload="metadata" src="${esc(v.play === 'lite' ? `/api/lite?${qs({ root: rootOf(e), path, v: ver(e) })}` : srcOf(e))}"></video>`;
  else stage = `<div class="fv-msg">${icon.file(48)}<p>この種類のファイルはここでは表示できません。</p></div>`;
  letGo(v.el);
  v.fit?.disconnect();
  v.fit = null;
  v.el.style.removeProperty('--bars');
  if (e.kind === 'video' && (!e.src || e.subs)) addSubtitles(e, path);
  const media = isMedia(e);
  const canShare = media && typeof navigator.canShare === 'function';
  v.el.innerHTML = `
    <div class="stage fv-stage">${stage}
      <button class="icon-btn fv-nav prev" data-act="prev" aria-label="前へ" ${v.i === 0 ? 'disabled' : ''}>${icon.back()}</button>
      <button class="icon-btn fv-nav next" data-act="next" aria-label="次へ" ${v.i === v.files.length - 1 ? 'disabled' : ''}>${icon.chevron()}</button></div>
    ${viewerTop(e.name, v.files.length > 1 ? `${(v.i + 1).toLocaleString()} / ${v.files.length.toLocaleString()}` : '')}
    <div class="chrome bottombar">
      <div class="fv-info">${media && e.taken !== undefined && !e.takenUnread ? `<span><b>撮影</b>${fmtDate(e.taken)}</span>` : ''}<span><b>更新</b>${fmtDate(e.modified)}</span><span><b>サイズ</b>${fmtBytes(e.size)}</span></div>
      <div class="fv-actions">
        ${v.ready ? `<button class="btn primary" data-act="share-now">${icon.share(20)}共有シートを開く</button>`
          : canShare ? `<button class="btn primary" data-act="share">${icon.share(20)}${e.kind === 'video' ? 'ビデオに保存' : '写真に保存'}</button>` : ''}
        ${keepBtn(e)}<button class="btn" data-act="download">${icon.download(20)}ファイルとして保存</button>
        ${reduced ? `<button class="btn plain-btn" data-act="full">元の画質で見る（${fmtBytes(e.size)}）</button>` : ''}
      </div>
      <p class="note fv-hint">${media ? `${canShare ? `「${e.kind === 'video' ? 'ビデオ' : '写真'}に保存」から共有シートの「${e.kind === 'video' ? 'ビデオ' : '画像'}を保存」を選ぶと、写真アプリに入ります。` : ''}写真アプリの日付は撮影日時になります。${reduced ? '表示しているのは縮小版です（保存するのは元の写真）。' : ''}` : '「ファイルとして保存」で、ファイル アプリに入ります。'}</p>
    </div>`;
  const on = (act, fn) => v.el.querySelector(`[data-act="${act}"]`)?.addEventListener('click', fn);
  on('close', leaveViewer);
  on('prev', () => step(-1));
  on('next', () => step(1));
  on('full', () => { v.full.add(e); drawViewer(); });
  on('download', () => saveFile(e));
  bindKeep(v, () => e);
  on('share', async () => { if (await confirmData('モバイル通信で保存しますか？', e.size, '保存', e)) shareFile(e, path); });
  on('share-now', async () => { const f = v.ready; v.ready = null; try { await navigator.share({ files: [f] }); } catch { /* 閉じただけ */ } drawViewer(); });
  on('lite', () => startLite(e, path));
  on('play-full', async () => { if (await confirmData('元の画質で再生しますか？', e.size, '再生')) { v.play = 'full'; drawViewer(); } });
  v.el.querySelector('.fv-img')?.addEventListener('load', (ev) => { ev.target.parentElement.style.backgroundImage = ''; }, { once: true });
  v.el.querySelector('.fv-img')?.addEventListener('error', (ev) => { ev.target.parentElement.style.backgroundImage = ''; ev.target.outerHTML = `<div class="fv-msg">${icon.image(48)}<p>この写真は表示できません（HEIC などは PC に ffmpeg が要ります）。</p></div>`; }, { once: true });
  const video = v.el.querySelector('.fv-video');
  if (video) keepPosition(video, () => e);
  // MKV・AVI など、ブラウザーがそのまま再生できない動画は、PC が作り直した版で見る
  video?.addEventListener('error', (ev) => {
    if (viewer !== v) return;
    if (v.play === 'lite' || e.src) { ev.target.outerHTML = `<div class="fv-msg">${icon.play(48)}<p>この動画はここでは再生できません。「ファイルとして保存」で開いてください。</p></div>`; return; }
    Object.assign(v, { broken: true, play: null, lite: null });
    drawViewer();
  }, { once: true });
}

// 外出先の動画と、そのままでは再生できない形式の動画：自動で再生せず、低画質版（PC が作る。約 2 Mbps）か元の画質かを選ぶ
function videoChoice(e, path) {
  const { lite, broken } = viewer;
  const working = lite?.status === 'working';
  const pct = working && lite.progress != null ? ` ${Math.round(lite.progress * 100)}%` : '';
  return `<div class="fv-choice"><img src="${esc(thumbUrl(rootOf(e), path, e, 640))}" alt="">
    <div class="btns"><button class="btn primary" data-act="lite" ${working ? 'disabled' : ''}>${icon.play(18)}${working ? `${broken ? '見られる形' : '低画質版'}を作っています…${pct}` : broken ? 'PC で作り直して再生' : '低画質で再生（1 分で約 15 MB）'}</button>
    ${broken ? '' : `<button class="btn" data-act="play-full">元の画質で再生（${fmtBytes(e.size)}）</button>`}</div>
    <p class="note">${lite?.status === 'failed' ? esc(lite.message) : broken ? 'この形式はブラウザーではそのまま再生できないので、PC が見られる形に作り直します。長い動画ほど待ちます（1 分で約 15 MB）。'
      : '外出先では、動画を自動で再生しません。低画質版は PC が作ります（はじめは少し待ちます）。'}</p></div>`;
}
async function startLite(e, path) {
  const v = viewer, job = v.lite = { status: 'working', progress: null };
  const still = () => viewer === v && v.files[v.i] === e && v.lite === job;
  drawViewer();
  for (let missed = 0; still();) {
    let r;
    try { r = await request('POST', 'lite', { root: rootOf(e), path }); missed = 0; } catch (err) {
      // 何分もかかるので、電波が一瞬切れただけなら聞き直す
      if (still() && !(err.status && err.status < 500) && ++missed <= 5) { await new Promise((res) => setTimeout(res, 3000)); continue; }
      r = { status: 'failed', message: err.message };
    }
    if (!still()) return;
    if (r.status === 'ready') { v.lite = null; v.play = 'lite'; drawViewer(); return; }
    if (r.status === 'failed') { v.lite = { status: 'failed', message: r.message || '低画質版を作れませんでした' }; drawViewer(); return; }
    job.progress = r.progress;
    // 全部を描き直さず、ボタンの文字だけを直す（押しかけた「次へ」や「保存」が消えないように）
    const b = v.el.querySelector('[data-act="lite"]');
    if (b && r.progress != null) b.lastChild.textContent = `${v.broken ? '見られる形' : '低画質版'}を作っています… ${Math.round(r.progress * 100)}%`;
    await new Promise((res) => setTimeout(res, 1500));
  }
}

// ---------- 音声 ----------
/** 同じフォルダーの絵から、ジャケットらしいもの（名前で選び、なければ 1 枚目） */
function jacketOf(e) {
  const images = (e.dir == null && e.root == null && S.entries ? S.entries : []).filter((x) => x.kind === 'image').sort(byName);
  return images.find((x) => /jacket|cover|folder|front|ジャケ|表紙|パッケージ|main|メイン/i.test(x.name)) ?? images[0] ?? null;
}
function openAudio() {
  wakeIfUsed();
  const v = viewer, e = v.files[v.i];
  const owner = e.src ? null : works.get(rootOf(e))?.work;   // フォルダーの作品なら、題名と作品の絵を使う（mp3 などの下のフォルダーには絵がないことが多い）
  const art = jacketOf(e), dir = e.album ?? owner?.title ?? ((e.dir ?? S.loc?.path) || rootById(S.loc?.root)?.name || '');
  const artUrl = e.art ?? (art ? thumbUrl(rootOf(art), pathOf(art), art, 640) : owner ? deskThumb(owner) : null);
  v.el.classList.add('faudio');
  v.el.innerHTML = `${viewerTop(baseName(dir))}
    <div class="fa-body"><div class="fa-in">
      <span class="fa-art">${icon.music(56)}${artUrl ? `<img src="${esc(artUrl)}" alt="">` : ''}</span>
      <h2 class="fa-title"></h2>
      <audio preload="metadata"></audio>${toolsHtml()}
      <div class="fa-more"><div class="list rows">${v.files.map((f, i) => `<button class="item" style="width:100%" data-t="${i}"><span class="grow fr-name">${esc(f.name)}</span><span class="val">${fmtBytes(f.size)}</span></button>`).join('')}</div>
      <div style="margin-top:12px">${keepBtn(e, 'btn block')}</div>
      <button class="btn block" data-act="download" style="margin-top:8px">${icon.download(20)}この曲をファイルとして保存</button></div>
    </div></div>${barHtml(v.files.length > 1)}`;
  v.audio = v.el.querySelector('audio');
  v.sound = soundTools({ audio: () => v.audio, el: v.el, restart: () => renewAudio(v) });
  v.script = scriptPane({ audio: () => v.audio, el: v.el, open: v.el.querySelector('.fa-open'), tracks: () => v.files.map(pathOf), tell: toast,
    playAt: (path, at) => { const n = v.files.findIndex((f) => pathOf(f) === path); if (n >= 0) playTrack(n, at); } });
  v.bar = playBar({ audio: () => v.audio, el: v.el });
  v.cc = captions({ audio: () => v.audio, el: v.el, onLines: (lines) => addLineList(v, lines, v.audio, v.el.querySelector('.fa-more')), onHeard: () => v.script.heard() });
  v.album = { name: baseName(dir), art: artUrl };
  v.el.querySelector('.fa-art img')?.addEventListener('error', (ev) => ev.target.remove(), { once: true });
  const on = (act, fn) => v.el.querySelector(`[data-act="${act}"]`)?.addEventListener('click', fn);
  on('close', leaveViewer);
  on('prev', () => { if (v.audio.currentTime > 5 || v.i === 0) v.audio.currentTime = 0; else step(-1); });   // 途中なら、まず曲の頭へ（PC と同じ）
  on('next', () => step(1));
  on('download', () => saveFile(v.files[v.i]));
  bindKeep(v, () => v.files[v.i]);
  bindAudio(v);
  v.el.querySelectorAll('[data-t]').forEach((b) => b.addEventListener('click', () => playTrack(Number(b.dataset.t))));
  if ('mediaSession' in navigator && v.files.length > 1) {
    navigator.mediaSession.setActionHandler('previoustrack', () => step(-1));
    navigator.mediaSession.setActionHandler('nexttrack', () => step(1));
  }
  showTrack();
  // 外出先では、この曲から終わりまでの量を 1 回だけ確かめる
  confirmData('モバイル通信で再生しますか？', v.files.slice(v.i).reduce((n, f) => n + (f.size ?? 0), 0), 'この曲から最後まで聞くの', e).then((ok) => { if (viewer === v) { if (ok) playTrack(v.i); else leaveViewer(); } });
}
/** 再生の部品に、位置を覚える・次の曲へ・今の文を付ける */
function bindAudio(v) {
  keepPosition(v.audio, () => v.files[v.i], () => { const at = v.from; v.from = null; return at; });
  v.audio.addEventListener('ended', () => step(1));   // 同じ audio のまま次の曲へ（iOS は、画面を消していても続けられる）
  v.audio.addEventListener('timeupdate', () => v.script.follow());
  v.bar.bind(); v.cc.bind();
  v.audio.addEventListener('seeked', () => v.script.follow());
  v.audio.addEventListener('play', () => v.sound.playing());
  v.audio.addEventListener('error', () => { if (v.audio.src) v.el.querySelector('.fa-note').textContent = 'この曲はここでは再生できない形式か、読み込めませんでした。「ファイルとして保存」で開いてください。'; });
}
/** 再生の部品を新しいものに替える（音の加工をやめたとき）。続きから鳴らす */
function renewAudio(v) {
  const old = v.audio, { currentTime: at, paused, src } = old;
  v.audio = h('<audio preload="metadata"></audio>');
  old.replaceWith(v.audio);
  old.pause(); old.removeAttribute('src'); old.load();
  bindAudio(v);
  v.audio.addEventListener('loadedmetadata', () => { v.audio.currentTime = at; }, { once: true });
  v.audio.src = src;
  if (!paused) v.audio.play().catch(() => {});
  loadWords(v, v.files[v.i]);
}
function showTrack() {
  const v = viewer, e = v.files[v.i];
  const name = e.name.replace(/\.[^.]+$/, '');
  v.el.querySelector('.fa-title').textContent = name;
  v.el.querySelector('[data-k="count"]').textContent = v.files.length > 1 ? `${v.i + 1} / ${v.files.length}` : '';
  v.el.querySelector('.fa-note').textContent = '';
  const next = v.el.querySelector('[data-act="next"]');
  if (next) next.disabled = v.i === v.files.length - 1;
  v.el.querySelectorAll('[data-t]').forEach((b, i) => { if (i === v.i) b.setAttribute('aria-current', 'true'); else b.removeAttribute('aria-current'); });
  if ('mediaSession' in navigator) navigator.mediaSession.metadata = new MediaMetadata({ title: name, artist: v.album.name, artwork: v.album.art ? [{ src: v.album.art, sizes: '640x640' }] : [] });
}
/** i 番目の曲を鳴らす。from は始める秒（なければ、覚えた所か頭から） */
function playTrack(i, from = null) {
  const v = viewer;
  v.i = i;
  v.from = from;
  showTrack();
  remember(v.files[i]);
  v.audio.src = srcOf(v.files[i]);
  v.audio.play().catch(() => { /* 自動で始められない端末では、再生ボタンを押してもらう */ });
  loadWords(v, v.files[i]);
}
/** この曲の字幕・いっしょに見られる台本・片側だけの音か（端末に保存した曲は、PC に聞けないので、字幕と大きさだけ） */
async function loadWords(v, e) {
  const where = e.src ? null : { root: rootOf(e), path: pathOf(e) };
  v.sound.track(where);
  v.script.moved(where, e.name);
  v.cc.track({ where, url: e.src ? e.subs : `/api/subtitles?${qs({ ...where, v: ver(e) })}` });
  let about = { scripts: where ? null : [], both: false };
  if (where) try { about = await request('GET', `audio?${qs(where)}`); } catch { /* なくても聞ける。台本は、前の曲で分かったものを使う */ }
  if (viewer !== v || v.files[v.i] !== e) return;
  v.sound.saved(about.both);
  v.script.list(about.scripts);
  v.cc.words(about.words);
  if (e.src && e.saved) {
    // 端末に保存した曲：PC につながるなら、字幕を新しくする。ない曲・時刻の粗い曲は、「字幕」で PC に聞き取ってもらえるようにする
    const now = await renewCaption(e.saved.id, e);
    if (!now || viewer !== v || v.files[v.i] !== e || !(now.changed || now.words === 'rough' || now.words === 'none')) return;
    v.cc.track({ where: now.where, url: `/api/subtitles?${qs(now.where)}` });
    v.cc.words(now.words);
  }
}

// ---------- 文字 ----------
async function openText() {
  const v = viewer, e = v.files[v.i];
  v.el.innerHTML = `${viewerTop(e.name)}
    <div class="fv-text" tabindex="0"><p class="note">読み込んでいます…</p></div>
    ${e.src ? '' : `<div class="chrome bottombar"><div class="fv-actions">${keepBtn(e)}<button class="btn" data-act="download">${icon.download(20)}ファイルとして保存（${fmtBytes(e.size)}）</button></div></div>`}`;
  bindKeep(v, () => e);
  v.el.querySelector('[data-act="close"]').addEventListener('click', leaveViewer);
  v.el.querySelector('[data-act="download"]')?.addEventListener('click', () => saveFile(e));
  const box = v.el.querySelector('.fv-text');
  const search = h(`<button class="icon-btn" aria-label="文の中を探す">${icon.search()}</button>`);
  v.el.querySelector('.topbar [data-k="count"]').before(search);
  v.find = finder(v.el, box);
  search.addEventListener('click', () => v.find.toggle());
  try {
    const r = e.src ? await (await fetch(e.src)).json() : await request('GET', `text?${qs({ root: rootOf(e), path: pathOf(e) })}`);
    box.textContent = r.text || '（何も書かれていません）';
    if (r.cut) box.append(h('<p class="note">長いので、初めの 1 MB だけを出しています。</p>'));
  } catch (err) { box.innerHTML = `<div class="fv-msg">${icon.text(48)}<p>${esc(err.message)}</p></div>`; }
}

// ---------- 小さな知らせ ----------
let toastEl = null, toastTimer = 0;
function hideToast() { toastEl?.remove(); toastEl = null; }
export function toast(msg, ms = 3200) {
  hideToast();
  toastEl = h(`<div class="toast note-toast" role="status"><span class="grow">${esc(msg)}</span></div>`);
  document.body.append(toastEl);
  clearTimeout(toastTimer);
  toastTimer = setTimeout(hideToast, ms);
}
