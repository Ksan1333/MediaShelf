// MediaShelf Go の転送：PC のフォルダーをたどる・写真や動画をスマホに保存する・スマホから PC へ送る。
// MediaRelay の Web の画面（web/app.js の iPhone の画面）を移した（2026-11-30）。API は MediaRelay の道と中身のまま
// （/api/roots・/api/list・/api/thumb・/api/preview・/api/file・/api/zip・/api/lite・/api/folder・/api/upload/...。設計書 4 章）。
// 変えないこと：転送しても撮影日時・作成日時・更新日時が変わらない（送るのは元のバイト列。日時は PC が守る）。
import './sha256.js';
import { net, request, store } from './api.js';
import { icon } from './icons.js';
import { ask, esc, h, setScreen } from './main.js';

const S = {
  roots: null,           // 公開フォルダー（PC で公開したもの）
  loc: null,             // { root, path }
  entries: [],
  loading: false,
  error: null,
  select: false,
  sel: new Set(),
  get sort() { return store.get('files.sort', 'taken'); },
  set sort(v) { store.set('files.sort', v); },
};
/** スマホから PC へ送る分（この画面を開いている間だけ進む。iOS の Web は裏で送れない） */
export const uploads = [];
let pumping = false;
let viewer = null;

const qs = (o) => new URLSearchParams(Object.entries(o).filter(([, v]) => v != null && v !== '')).toString();
const relJoin = (dir, name) => (dir ? `${dir}/${name}` : name);
const parentOf = (p) => (p.includes('/') ? p.slice(0, p.lastIndexOf('/')) : '');
const baseName = (p) => p.slice(p.lastIndexOf('/') + 1);
const rootById = (id) => S.roots?.find((r) => r.id === id) ?? null;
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
export const filesAllowed = () => net.online && (net.canReadPc || net.filesHere === true);
async function allowFiles() {
  if (filesAllowed()) return true;
  if (!net.online) {
    await ask({ title: 'PC につながっていません', body: '家の Wi-Fi か Tailscale でつないでいるときに、PC のフォルダーを開けます。', cancel: '閉じる' });
    return false;
  }
  const r = await ask({ title: 'モバイル通信でフォルダーを開きますか？', body: '外出先です。フォルダーの一覧とサムネイルを読むのにデータを使います（小さくして読みます）。写真や動画を保存・送るときは、その前にもう一度量を出します。', ok: '開く' });
  if (r !== 'ok') return false;
  net.filesHere = true;
  return true;
}
const mobileMaybe = () => net.place !== 'home' && !net.wifiHere;
async function confirmData(title, bytes, what) {
  if (!mobileMaybe()) return true;
  const r = await ask({ title, body: `外出先です。${what}に約 ${fmtBytes(bytes)} を使います。モバイル通信なら、その分のデータ量がかかります。`, ok: 'それでも進める' });
  return r === 'ok';
}

const thumbUrl = (root, path, e, size = 320) => `/api/thumb?${qs({ root, path, size: net.light ? Math.round(size * 0.75) : size, q: net.light ? 70 : null, v: ver(e) })}`;
const ver = (e) => (e ? `${e.modified ?? 0}-${e.size ?? 0}` : null);
const fileUrl = (root, path, extra = {}) => `/api/file?${qs({ root, path, ...extra })}`;
const SAFARI = /^((?!chrome|android|crios|fxios).)*safari/i.test(navigator.userAgent);
function viewUrl(root, e, path, full) {
  if (net.light && !full) return `/api/preview?${qs({ root, path, size: 1600, q: 75, v: ver(e) })}`;
  const ext = e.name.toLowerCase().split('.').pop();
  const convert = ['heic', 'heif', 'avif', 'tif', 'tiff', 'dng'].includes(ext);
  const native = SAFARI && ['heic', 'heif', 'avif'].includes(ext);
  return convert && !native ? `/api/preview?${qs({ root, path })}` : fileUrl(root, path);
}

// ---------- 転送のタブに出す部分 ----------
/** 転送のタブの「PC のフォルダー」と「PC へ送る」。描いたあとで bindTransferSection を呼ぶ */
export function transferSectionHtml() {
  return `<h2 class="section-title">PC のフォルダー</h2>
    <div data-files-roots><div class="list"><div class="item"><span class="grow sub">読み込んでいます…</span></div></div></div>
    <div data-uploads></div>`;
}
export async function bindTransferSection(root) {
  const slot = root.querySelector('[data-files-roots]');
  drawUploads(root);
  if (!net.online) { slot.innerHTML = '<div class="list"><div class="item"><span class="grow">PC につながっていません</span></div></div>'; return; }
  if (!filesAllowed()) {
    slot.innerHTML = `<div class="list"><button class="item" style="width:100%" data-act="allow">${icon.folder(22)}<span class="grow">PC のフォルダーを開く</span>${icon.chevron(18)}</button></div>
      <p class="note" style="margin:8px 4px 0">外出先なので、開く前に確かめます。</p>`;
    slot.querySelector('[data-act="allow"]').addEventListener('click', async () => { if (await allowFiles()) bindTransferSection(root); });
    return;
  }
  try {
    S.roots = (await request('GET', 'roots')).roots;
  } catch (e) {
    slot.innerHTML = `<div class="list"><div class="item"><span class="grow">${esc(e.message)}</span></div></div>`;
    return;
  }
  if (!S.roots.length) { slot.innerHTML = '<div class="list"><div class="item"><span class="grow sub">PC で公開しているフォルダーがありません</span></div></div><p class="note" style="margin:8px 4px 0">PC の MediaShelf の設定（スマホから見る）で、公開するフォルダーを足してください。</p>'; return; }
  slot.innerHTML = `<div class="list">${S.roots.map((r) => `<a class="item" href="${locHash(r.id)}">${icon.folder(22)}<span class="grow ellipsis"><b>${esc(r.name)}</b></span>
    <span class="val">${r.writable ? '見る・送る' : '見るだけ'}</span>${icon.chevron(18)}</a>`).join('')}</div>
    <p class="note" style="margin:8px 4px 0">写真や動画をスマホに保存・PC へ送っても、撮影日時・作成日時・更新日時は変わりません。</p>`;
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
      <span class="note ${u.state === 'failed' ? 'danger' : ''}">${esc(u.msg)}${u.state === 'saved' ? '' : ''}</span></div>`).join('')}</div>
    ${all ? '<button class="btn block" data-act="clear-up" style="margin-top:10px">一覧を消す</button>'
      : '<p class="note" style="margin:8px 4px 0">送るのはこの画面を開いている間だけです。閉じたら、もう一度選び直すと続きから送ります。</p>'}`;
  slot.querySelector('[data-act="clear-up"]')?.addEventListener('click', () => { uploads.length = 0; window.dispatchEvent(new Event('msgo:uploads')); });
}
window.addEventListener('msgo:uploads', () => document.querySelectorAll('[data-uploads]').forEach((el) => drawUploads(el.parentElement)));

// ---------- フォルダーの画面 ----------
function parseFilesHash() {
  const parts = location.hash.replace(/^#\/?/, '').split('?')[0].split('/').filter(Boolean);
  let path = '';
  try { path = parts.slice(2).map(decodeURIComponent).join('/'); } catch { path = ''; }
  return { root: Number(parts[1]), path };
}

export async function showFiles() {
  closeFileViewer();
  const loc = parseFilesHash();
  const same = S.loc && S.loc.root === loc.root && S.loc.path === loc.path;
  if (!same) { S.select = false; S.sel = new Set(); S.entries = []; }
  S.loc = loc;
  if (!filesAllowed()) {
    const el = setScreen(`<div class="top"><a class="back" href="#/transfer" aria-label="転送に戻る">${icon.back()}</a><h1>フォルダー</h1></div>
      <div class="empty">${icon.cloudOff(40)}<h2>${net.online ? '外出先です' : 'PC につながっていません'}</h2>
      <p>${net.online ? 'PC のフォルダーを開くと、一覧とサムネイルを読むのにデータを使います。' : '家の Wi-Fi か Tailscale でつないでいるときに開けます。'}</p>
      ${net.online ? '<p style="margin-top:16px"><button class="btn primary" data-act="allow">開く</button></p>' : ''}</div>`);
    el.querySelector('[data-act="allow"]')?.addEventListener('click', async () => { if (await allowFiles()) showFiles(); });
    return;
  }
  draw();
  S.loading = true; S.error = null;
  try {
    if (!S.roots) S.roots = (await request('GET', 'roots')).roots;
    const r = await request('GET', `list?${qs({ root: loc.root, path: loc.path })}`);
    if (S.loc !== loc) return;
    const i = S.roots.findIndex((x) => x.id === r.root.id);
    if (i >= 0) S.roots[i] = { ...S.roots[i], ...r.root }; else S.roots.push(r.root);
    S.entries = r.entries;
  } catch (e) {
    if (S.loc !== loc) return;
    S.entries = [];
    S.error = e.message;
  }
  S.loading = false;
  draw(same);
}

function visible() {
  const byName = (a, b) => a.name.localeCompare(b.name, 'ja', { numeric: true, sensitivity: 'base' });
  const dirs = S.entries.filter((e) => e.kind === 'dir').sort(byName);
  const files = S.entries.filter((e) => e.kind !== 'dir');
  const when = (e) => e.taken ?? e.modified ?? 0;
  if (S.sort === 'name') files.sort(byName);
  else if (S.sort === 'size') files.sort((a, b) => (b.size ?? 0) - (a.size ?? 0) || byName(a, b));
  else files.sort((a, b) => when(b) - when(a) || byName(a, b));
  return { dirs, files };
}

function draw(keepScroll = false) {
  if (!location.hash.startsWith('#/files/')) return;
  const { root, path } = S.loc;
  const r = rootById(root);
  const { dirs, files } = visible();
  const title = path ? baseName(path) : r?.name ?? 'フォルダー';
  const back = path ? locHash(root, parentOf(path)) : '#/transfer';
  const where = path ? `${r?.name ?? ''} / ${parentOf(path).split('/').filter(Boolean).join(' / ')}`.replace(/ \/ $/, '') : 'PC の公開フォルダー';
  const count = [dirs.length ? `フォルダー ${dirs.length}` : '', files.length ? `ファイル ${files.length}` : ''].filter(Boolean).join('・');
  const writable = !!r?.writable;
  const tile = (e, i) => {
    const on = S.sel.has(e.name);
    const p = relJoin(path, e.name);
    const media = e.kind === 'image' || e.kind === 'video';
    return `<button class="ftile${on ? ' sel' : ''}" data-i="${i}" aria-label="${esc(e.name)}" ${S.select ? `aria-pressed="${on}"` : ''}>
      ${media ? `<img src="${esc(thumbUrl(root, p, e))}" alt="" loading="lazy" decoding="async">` : `<span class="fname">${icon.file(26)}<span>${esc(e.name)}</span></span>`}
      ${e.kind === 'video' ? `<span class="vb">${icon.play(12)}動画</span>` : ''}
      ${S.select ? `<span class="mark">${on ? icon.check(14) : ''}</span>` : ''}</button>`;
  };
  const el = setScreen(`
    <div class="top"><a class="back" href="${back}" aria-label="戻る">${icon.back()}</a><h1 class="ellipsis">${esc(title)}</h1>
      ${dirs.length + files.length ? `<button class="btn plain-btn" data-act="select" style="min-height:44px;padding:0 8px">${S.select ? 'キャンセル' : '選ぶ'}</button>` : ''}</div>
    <p class="sub" style="margin:-8px 0 16px">${esc(where)}${count ? `・${count}` : ''}</p>
    ${net.light ? `<div class="banner light">${icon.wifi(20)}<div class="grow">外出先なので、サムネイルと写真を小さくして読みます。保存・送るのはいつも元のファイルです。</div></div>` : ''}
    ${writable && !S.select ? `<div class="actions factions"><button class="btn primary" data-act="upload">${icon.upload(20)}写真・動画を PC へ送る</button>
      <button class="btn" data-act="mkdir" aria-label="フォルダーを作る" title="フォルダーを作る" style="width:48px;padding:0">${icon.folderPlus(22)}</button></div>` : ''}
    <div data-uploads></div>
    ${S.error ? `<div class="empty"><h2>開けませんでした</h2><p>${esc(S.error)}</p><p style="margin-top:16px"><button class="btn" data-act="reload">もう一度読み込む</button></p></div>` : ''}
    ${dirs.length ? `<div class="list" style="margin-top:8px">${dirs.map((e, i) => `<button class="item" style="width:100%" data-d="${i}">
      ${S.select ? `<span class="check${S.sel.has(e.name) ? ' on' : ''}">${S.sel.has(e.name) ? icon.check(14) : ''}</span>` : ''}${icon.folder(22)}
      <span class="grow ellipsis">${esc(e.name)}</span><span class="val">${fmtDay(e.modified)}</span>${S.select ? '' : icon.chevron(18)}</button>`).join('')}</div>` : ''}
    ${files.length ? `<div class="files-head"><span class="note">${files.length} 個</span>
      <label class="sort"><span class="sr">並べ方</span><select data-act="sort">
        <option value="taken" ${S.sort === 'taken' ? 'selected' : ''}>撮影日の新しい順</option>
        <option value="name" ${S.sort === 'name' ? 'selected' : ''}>名前順</option>
        <option value="size" ${S.sort === 'size' ? 'selected' : ''}>大きい順</option></select>${icon.chevron(16)}</label></div>
      <div class="fgrid">${files.map(tile).join('')}</div>` : ''}
    ${!S.loading && !S.error && !dirs.length && !files.length ? `<div class="empty">${icon.folder(40)}<h2>このフォルダーは空です</h2>${writable ? '<p>「写真・動画を PC へ送る」で、スマホの写真や動画をここに入れられます。右のボタンでフォルダーを作れます。</p>' : ''}</div>` : ''}
    ${S.loading && !S.entries.length ? '<p class="sub" style="text-align:center;padding:32px 0">読み込んでいます…</p>' : ''}
    ${S.select ? `<div style="height:72px"></div><div class="selbar"><span class="grow">${S.sel.size ? `${S.sel.size} 個を選んでいます` : '選んでください'}</span>
      <button class="btn primary" data-act="zip" ${S.sel.size ? '' : 'disabled'}>${icon.download(20)}ZIP で保存</button></div>` : ''}`, keepScroll);
  drawUploads(el);
  el.querySelector('[data-act="select"]')?.addEventListener('click', () => { S.select = !S.select; S.sel = new Set(); draw(true); });
  el.querySelector('[data-act="reload"]')?.addEventListener('click', () => showFiles());
  el.querySelector('[data-act="upload"]')?.addEventListener('click', pickUpload);
  el.querySelector('[data-act="mkdir"]')?.addEventListener('click', makeFolder);
  el.querySelector('[data-act="sort"]')?.addEventListener('change', (e) => { S.sort = e.target.value; draw(true); });
  el.querySelector('[data-act="zip"]')?.addEventListener('click', () => zipSelected());
  const toggle = (name) => { if (S.sel.has(name)) S.sel.delete(name); else S.sel.add(name); draw(true); };
  el.querySelectorAll('[data-d]').forEach((b) => b.addEventListener('click', () => {
    const e = dirs[Number(b.dataset.d)];
    if (S.select) toggle(e.name); else location.hash = locHash(root, relJoin(path, e.name));
  }));
  el.querySelectorAll('[data-i]').forEach((b) => b.addEventListener('click', () => {
    const i = Number(b.dataset.i);
    if (S.select) toggle(files[i].name); else openFileViewer(files, i);
  }));
  el.querySelectorAll('.ftile img').forEach((img) => img.addEventListener('error', () => { img.outerHTML = `<span class="fname">${icon.image(26)}</span>`; }, { once: true }));
}

// ---------- ZIP・ダウンロード・共有 ----------
async function zipSelected() {
  const { root, path } = S.loc;
  const items = S.entries.filter((e) => S.sel.has(e.name));
  if (!items.length) return;
  const files = items.filter((e) => e.kind !== 'dir');
  const bytes = files.reduce((n, e) => n + (e.size ?? 0), 0);
  if (!(await confirmData('モバイル通信で保存しますか？', bytes, `ZIP の保存${items.some((e) => e.kind === 'dir') ? '（フォルダーの中身は別に数えます）' : ''}`))) return;
  const form = h(`<form method="POST" action="/api/zip" style="display:none"><input type="hidden" name="root"><input type="hidden" name="paths"></form>`);
  form.root.value = String(root);
  form.paths.value = JSON.stringify(items.map((e) => relJoin(path, e.name)));
  document.body.append(form);
  form.submit();
  form.remove();
  S.select = false; S.sel = new Set();
  draw(true);
  toast('ZIP を作っています。ダウンロードが始まるまで少し待ってください。');
}
function downloadFile(e, path) {
  const a = h(`<a style="display:none"></a>`);
  a.href = fileUrl(S.loc.root, path, { dl: 1 });
  a.download = e.name;
  document.body.append(a);
  a.click();
  a.remove();
}
async function shareFile(e, path) {
  toast('準備しています…', 60000);
  try {
    const res = await fetch(fileUrl(S.loc.root, path), { credentials: 'same-origin' });
    if (!res.ok) throw new Error(`読み込めませんでした（${res.status}）`);
    const blob = await res.blob();
    // 名前と更新日時は PC のまま。写真アプリの日付は撮影日時（ファイルの中の Exif）になる
    const file = new File([blob], e.name, { type: blob.type || e.mime || 'application/octet-stream', lastModified: e.modified ?? Date.now() });
    hideToast();
    if (!navigator.canShare?.({ files: [file] })) { toast('この端末では共有できません。「ファイルとして保存」を使ってください。'); return; }
    try { await navigator.share({ files: [file] }); } catch (err) {
      // 読み込みに時間がかかると、押したことにならず共有シートが開かない：もう一度押してもらう
      if (err?.name === 'NotAllowedError' && viewer) { viewer.ready = file; drawViewer(); }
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
  if (location.hash.startsWith('#/files/')) showFiles();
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
    let res;
    try {
      res = await fetch(`/api/upload/${encodeURIComponent(init.id)}`, { method: 'PATCH', credentials: 'same-origin', headers: { 'Content-Range': `bytes ${offset}-${end - 1}/${f.size}` }, body: f.slice(offset, end) });
    } catch {
      if (++tries > 5) throw new Error('通信が途切れました。もう一度選ぶと続きから送ります');
      setUp(it, 'send', it.pct, 'つなぎ直しています…');
      await new Promise((r) => setTimeout(r, 1500 * tries));
      continue;
    }
    const data = await res.json().catch(() => ({}));
    if (res.ok) { offset = data.offset; tries = 0; continue; }
    if (res.status === 409 && typeof data.offset === 'number') { offset = data.offset; continue; }
    if (res.status === 400 && typeof data.offset === 'number' && ++tries <= 5) { offset = data.offset; continue; }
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
  const close = () => el.remove();
  el.addEventListener('click', (e) => { if (e.target === el) close(); });
  el.querySelector('[data-r="cancel"]').addEventListener('click', close);
  el.querySelector('form').addEventListener('submit', async (e) => {
    e.preventDefault();
    const name = input.value.trim();
    if (!name) { err.hidden = false; err.textContent = '名前を入れてください。'; return; }
    try {
      const r = await request('POST', 'folder', { root: S.loc.root, dir: S.loc.path, name });
      close();
      location.hash = locHash(S.loc.root, r.path);
    } catch (ex) { err.hidden = false; err.textContent = ex.message; }
  });
  document.body.append(el);
  input.focus();
}

// ---------- 写真・動画を見る ----------
export function closeFileViewer() {
  if (!viewer) return;
  viewer.el.remove();
  document.removeEventListener('keydown', viewer.onKey);
  viewer = null;
}
function openFileViewer(files, i) {
  closeFileViewer();
  const el = h('<div class="reader fview" role="dialog" aria-modal="true"></div>');
  viewer = { files, i, el, full: new Set(), play: null, lite: null, ready: null, onKey: null };
  viewer.onKey = (ev) => {
    if (ev.key === 'Escape') closeFileViewer();
    else if (ev.key === 'ArrowLeft') step(-1);
    else if (ev.key === 'ArrowRight') step(1);
  };
  document.addEventListener('keydown', viewer.onKey);
  document.body.append(el);
  let x0 = null, y0 = null;
  el.addEventListener('touchstart', (ev) => { if (ev.target.closest('.chrome, video')) return; x0 = ev.touches[0].clientX; y0 = ev.touches[0].clientY; }, { passive: true });
  el.addEventListener('touchend', (ev) => {
    if (x0 == null) return;
    const dx = ev.changedTouches[0].clientX - x0, dy = ev.changedTouches[0].clientY - y0;
    x0 = null;
    if (Math.abs(dx) > 60 && Math.abs(dx) > Math.abs(dy)) step(dx < 0 ? 1 : -1);
    else if (dy > 90 && Math.abs(dy) > Math.abs(dx)) closeFileViewer();   // 下へ払うと閉じる
  });
  drawViewer();
}
function step(d) {
  if (!viewer) return;
  const n = viewer.i + d;
  if (n < 0 || n >= viewer.files.length) return;
  Object.assign(viewer, { i: n, play: null, lite: null, ready: null });
  drawViewer();
}
function drawViewer() {
  const v = viewer;
  if (!v) return;
  const e = v.files[v.i];
  const path = relJoin(S.loc.path, e.name);
  const reduced = e.kind === 'image' && net.light && !v.full.has(e.name);
  let stage;
  if (e.kind === 'image') stage = `<img class="fv-img" src="${esc(viewUrl(S.loc.root, e, path, !reduced))}" alt="${esc(e.name)}">`;
  else if (e.kind === 'video' && net.light && !v.play) stage = videoChoice(e, path);
  else if (e.kind === 'video') stage = `<video class="fv-video" controls autoplay playsinline preload="metadata" src="${esc(v.play === 'lite' ? `/api/lite?${qs({ root: S.loc.root, path, v: ver(e) })}` : fileUrl(S.loc.root, path))}"></video>`;
  else stage = `<div class="fv-msg">${icon.file(48)}<p>この種類のファイルはここでは表示できません。</p></div>`;
  const media = e.kind === 'image' || e.kind === 'video';
  const canShare = media && typeof navigator.canShare === 'function';
  v.el.innerHTML = `
    <div class="stage fv-stage">${stage}
      <button class="icon-btn fv-nav prev" data-act="prev" aria-label="前へ" ${v.i === 0 ? 'disabled' : ''}>${icon.back()}</button>
      <button class="icon-btn fv-nav next" data-act="next" aria-label="次へ" ${v.i === v.files.length - 1 ? 'disabled' : ''}>${icon.chevron()}</button></div>
    <div class="chrome topbar"><button class="icon-btn" data-act="close" aria-label="閉じる">${icon.close()}</button>
      <div class="title">${esc(e.name)}</div><span class="note" style="padding-right:8px;font-variant-numeric:tabular-nums">${v.i + 1} / ${v.files.length}</span></div>
    <div class="chrome bottombar">
      <div class="fv-info"><span><b>撮影</b>${fmtDate(e.taken)}</span><span><b>更新</b>${fmtDate(e.modified)}</span><span><b>サイズ</b>${fmtBytes(e.size)}</span></div>
      <div class="fv-actions">
        ${v.ready ? `<button class="btn primary" data-act="share-now">${icon.share(20)}共有シートを開く</button>`
          : canShare ? `<button class="btn primary" data-act="share">${icon.share(20)}${e.kind === 'video' ? 'ビデオに保存' : '写真に保存'}</button>` : ''}
        <button class="btn" data-act="download">${icon.download(20)}ファイルとして保存</button>
        ${reduced ? `<button class="btn plain-btn" data-act="full">元の画質で見る（${fmtBytes(e.size)}）</button>` : ''}
      </div>
      <p class="note fv-hint">${media ? `${canShare ? `「${e.kind === 'video' ? 'ビデオ' : '写真'}に保存」から共有シートの「${e.kind === 'video' ? 'ビデオ' : '画像'}を保存」を選ぶと、写真アプリに入ります。` : ''}写真アプリの日付は撮影日時になります。${reduced ? '表示しているのは縮小版です（保存するのは元の写真）。' : ''}` : '「ファイルとして保存」で、ファイル アプリに入ります。'}</p>
    </div>`;
  const on = (act, fn) => v.el.querySelector(`[data-act="${act}"]`)?.addEventListener('click', fn);
  on('close', closeFileViewer);
  on('prev', () => step(-1));
  on('next', () => step(1));
  on('full', () => { v.full.add(e.name); drawViewer(); });
  on('download', async () => { if (await confirmData('モバイル通信で保存しますか？', e.size, '保存')) downloadFile(e, path); });
  on('share', async () => { if (await confirmData('モバイル通信で保存しますか？', e.size, '保存')) shareFile(e, path); });
  on('share-now', async () => { const f = v.ready; v.ready = null; try { await navigator.share({ files: [f] }); } catch { /* 閉じただけ */ } drawViewer(); });
  on('lite', () => startLite(e, path));
  on('play-full', async () => { if (await confirmData('元の画質で再生しますか？', e.size, '再生')) { v.play = 'full'; drawViewer(); } });
  v.el.querySelector('.fv-img')?.addEventListener('error', (ev) => { ev.target.outerHTML = `<div class="fv-msg">${icon.image(48)}<p>この写真は表示できません（HEIC などは PC に ffmpeg が要ります）。</p></div>`; }, { once: true });
  v.el.querySelector('.fv-video')?.addEventListener('error', (ev) => { ev.target.outerHTML = `<div class="fv-msg">${icon.play(48)}<p>この動画はここでは再生できない形式です。「ファイルとして保存」で開いてください。</p></div>`; }, { once: true });
}

// 外出先の動画：自動で再生せず、低画質版（PC が作る。約 2 Mbps）か元の画質かを選ぶ
function videoChoice(e, path) {
  const lite = viewer.lite;
  const working = lite?.status === 'working';
  const pct = working && lite.progress != null ? ` ${Math.round(lite.progress * 100)}%` : '';
  return `<div class="fv-choice"><img src="${esc(thumbUrl(S.loc.root, path, e, 640))}" alt="">
    <div class="btns"><button class="btn primary" data-act="lite" ${working ? 'disabled' : ''}>${icon.play(18)}${working ? `低画質版を作っています…${pct}` : '低画質で再生（1 分で約 15 MB）'}</button>
    <button class="btn" data-act="play-full">元の画質で再生（${fmtBytes(e.size)}）</button></div>
    <p class="note">${lite?.status === 'failed' ? esc(lite.message) : '外出先では、動画を自動で再生しません。低画質版は PC が作ります（はじめは少し待ちます）。'}</p></div>`;
}
async function startLite(e, path) {
  const v = viewer;
  const still = () => viewer === v && v.files[v.i] === e && v.lite;
  v.lite = { status: 'working', progress: null };
  drawViewer();
  while (still()) {
    let r;
    try { r = await request('POST', 'lite', { root: S.loc.root, path }); } catch (err) { r = { status: 'failed', message: err.message }; }
    if (!still()) return;
    if (r.status === 'ready') { v.lite = null; v.play = 'lite'; drawViewer(); return; }
    if (r.status === 'failed') { v.lite = { status: 'failed', message: r.message || '低画質版を作れませんでした' }; drawViewer(); return; }
    v.lite = { status: 'working', progress: r.progress };
    drawViewer();
    await new Promise((res) => setTimeout(res, 1500));
  }
}

// ---------- 小さな知らせ ----------
let toastEl = null, toastTimer = 0;
function hideToast() { toastEl?.remove(); toastEl = null; }
function toast(msg, ms = 3200) {
  hideToast();
  toastEl = h(`<div class="toast note-toast" role="status"><span class="grow">${esc(msg)}</span></div>`);
  document.body.append(toastEl);
  clearTimeout(toastTimer);
  toastTimer = setTimeout(hideToast, ms);
}
