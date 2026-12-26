// オフライン保存（設計書 8 章）。漫画は 1 巻ずつ、PC が小さくしたページを Cache Storage に入れる。動画・音声・画像などは下の「漫画のほか」。
// - 入れる名前は /saved/<作品 ID>/page/<番号>・/thumb・/work・/pages（sw.js が同じ名前で返す）
// - 何を保存したかはこの端末の localStorage に覚える（作品の名前・巻・大きさ・保存した日時）
// - 途中で止まっても、入れ終えたページは飛ばして続きから進める
// - 外出先（モバイル通信かもしれない）では、使う量を出して確かめてから始める（9.1）
import { api, net, request, store } from './api.js';
import { findWorks } from './desk.js';
import { isHeavy, lightFiles, lightSize } from './lightaudio.js';

const CACHE = 'msgo-saved';
const MB = 1024 * 1024;
export const fmtSize = (b) => (b >= 1024 * MB ? `${(b / 1024 / MB).toFixed(1)} GB` : `${Math.max(1, Math.round(b / MB))} MB`);

export const offlineSupported = typeof caches !== 'undefined' && 'serviceWorker' in navigator && window.isSecureContext;

export const prefs = {
  get autoNext() { return store.get('autoNext', true); },      // 保存した巻を家で読んだら、次の巻も保存する
  set autoNext(v) { store.set('autoNext', v); },
  get dropFinished() { return store.get('dropFinished', false); }, // 読了したら端末から消す
  set dropFinished(v) { store.set('dropFinished', v); },
  get limitGb() { return store.get('limitGb', 10); },            // 保存の上限（既定 10 GB）
  set limitGb(v) { store.set('limitGb', v); },
};

// ---------- 保存済み ----------
let known = { text: null, all: {} };   // 一覧は 1 冊ごとに「保存済みか」を聞くので、変わっていなければ読み解き直さない（300 冊で 1 秒以上かかっていた。2026-12-26）
export const saved = {
  all() {
    const text = store.text('saved');
    if (text !== known.text) known = { text, all: store.get('saved', {}) };
    return known.all;
  },
  get(id) { return this.all()[id] ?? null; },
  has(id) { return !!this.all()[id]; },
  put(meta) { store.set('saved', { ...this.all(), [meta.id]: meta }); },
  /** 前の版で保存した作品に、探すためのタグを足す（端末に入っている作品の情報から。PC には聞かない） */
  async fillTags(read) {
    for (const m of this.list().filter((x) => !x.tags)) {
      const w = await read(m.id).catch(() => null);
      if (w && this.get(m.id)) this.put({ ...this.get(m.id), tags: w.tags ?? [] });
    }
  },
  drop(id) { const { [id]: _, ...rest } = this.all(); store.set('saved', rest); },
  list() { return Object.values(this.all()).sort((a, b) => Date.parse(b.savedAt) - Date.parse(a.savedAt)); },
  total() { return this.list().reduce((n, m) => n + (m.size || 0), 0); },
};

/** 端末に入れたもの（ページ・かけら・絵）を消す。途中のものも */
async function wipe(id) {
  const cache = await caches.open(CACHE);
  for (const req of await cache.keys()) {
    if (new URL(req.url).pathname.startsWith(`/saved/${encodeURIComponent(id)}/`)) await cache.delete(req);
  }
}
export async function removeSaved(id) {
  const q = queue.get(id);
  if (q) q.state = 'gone';   // 取っている途中なら、次の 1 つを入れる前に止まる
  await wipe(id);
  saved.drop(id);
  queue.items = queue.items.filter((q) => q.id !== id);
  queue.persist();
  changed();
}

/** PC で鍵付きのコレクションに入れた作品を、端末からも消す */
export async function dropLocked() {
  const ids = [...new Set([...saved.list().map((m) => m.id), ...queue.items.map((q) => q.id)])];
  if (!net.online || !ids.length) return;
  for (const id of (await api.lockedOf(ids)).locked) await removeSaved(id);
}

// ---------- 保存の並び ----------
// 1 件：{ id, title, size, total, done, state: 'waiting'|'running'|'wifi'|'error'|'done', error }
export const queue = {
  items: store.get('queue', []).filter((q) => q.state !== 'done').map((q) => ({ ...q, state: q.state === 'running' ? 'waiting' : q.state })),
  persist() { store.set('queue', this.items.filter((q) => q.state !== 'done')); },
  get(id) { return this.items.find((q) => q.id === id) ?? null; },
};

const changed = () => window.dispatchEvent(new CustomEvent('msgo:offline'));

/** PC から保存の目録を取る（大きさを先に知るため） */
export async function packageOf(id) { return api.package(id); }

/** 保存してよいか：端末の空きと上限 */
export async function roomFor(bytes) {
  const limit = prefs.limitGb * 1024 * MB;
  const used = saved.total() + queue.items.filter((q) => q.state !== 'done').reduce((n, q) => n + q.size * (1 - q.done / Math.max(1, q.total)), 0);
  if (used + bytes > limit) return { ok: false, reason: `保存の上限（${prefs.limitGb} GB）を超えます。保存済みの作品を消すか、設定で上限を上げてください。` };
  try {
    const est = await navigator.storage?.estimate?.();
    if (est && est.quota && est.usage != null && est.usage + bytes > est.quota * 0.95) return { ok: false, reason: 'この端末の保存できる量が足りません。保存済みの作品を消してください。' };
  } catch { /* 量が分からなければ進める */ }
  return { ok: true };
}

/** 保存の並びに足す。pkg を渡せば、取り直さない */
export async function enqueue(work, pkg = null, { wifi = false } = {}) {
  if (saved.has(work.id) || queue.get(work.id)) return;
  pkg = pkg ?? await packageOf(work.id);
  queue.items.push({ id: work.id, title: work.title, size: pkg.size, total: pkg.pages.length + 3, done: 0, state: wifi ? 'wifi' : 'waiting' });
  queue.persist();
  try { navigator.storage?.persist?.(); } catch { /* 頼めなくても保存はできる */ }
  changed();
  run();
}

/** 外出先で「Wi-Fi を待つ」にしたものを始める（「今は Wi-Fi」・家に戻ったとき） */
export function resumeWifi() {
  let any = false;
  for (const q of queue.items) if (q.state === 'wifi' || q.state === 'error') { q.state = 'waiting'; any = true; }
  if (any) { queue.persist(); changed(); run(); }
}
export function pauseAll() {
  for (const q of queue.items) if (q.state === 'waiting' || q.state === 'running') q.state = 'wifi';
  queue.persist(); changed();
}

let running = false;
export async function run() {
  if (running || !offlineSupported) return;
  running = true;
  try {
    for (;;) {
      const q = queue.items.find((x) => x.state === 'waiting');
      if (!q) break;
      q.state = 'running'; changed();
      try {
        await (q.media ? saveMedia(q) : saveOne(q));
        q.state = 'done';
      } catch (e) {
        if (q.state === 'running') { q.state = 'error'; q.error = net.online ? (e.message || '保存できませんでした') : 'つながらないので止めました'; }
      }
      queue.persist(); changed();
      if (q.state === 'done' || q.state === 'gone') queue.items = queue.items.filter((x) => x !== q);
      if (q.state === 'gone' && !queue.get(q.id) && !saved.has(q.id)) await wipe(q.id).catch(() => {});   // 消している間に、最後の 1 つが入ったかもしれない
    }
  } finally { running = false; queue.persist(); changed(); }
}

async function saveOne(q) {
  const cache = await caches.open(CACHE);
  const pkg = await packageOf(q.id);
  const base = `/saved/${encodeURIComponent(q.id)}`;
  if (q.version && q.version !== pkg.version) await wipe(q.id);   // 止まっている間に PC の本が変わった：前のページと混ぜない
  q.version = pkg.version;
  queue.persist();
  q.total = pkg.pages.length + 3;
  let done = 0;
  const put = async (key, url) => {
    if (q.state !== 'running') throw new Error('止めました');
    if (!(await cache.match(key))) {
      const res = await fetchAgain(url);
      if (q.state !== 'running') throw new Error('止めました');
      await cache.put(key, res);
    }
    q.done = ++done; changed();
  };
  // ページは 2 枚ずつ並べて取る
  const pages = [...pkg.pages];
  const worker = async () => { for (let p = pages.shift(); p; p = pages.shift()) await put(`${base}/page/${p.n}`, p.url); };
  await Promise.all([worker(), worker()]);
  // 作品の情報と表紙は最後に入れ直す（PC の版が変わっていれば新しいものに）
  for (const [k, u] of [['work', `/api/shelf/works/${encodeURIComponent(q.id)}`], ['pages', `/api/shelf/works/${encodeURIComponent(q.id)}/pages`], ['thumb', pkg.cover]]) {
    stopped(q);
    const res = await fetchAgain(u, { cache: 'no-store' });
    stopped(q);
    await cache.put(`${base}/${k}`, res.clone());
    if (k === 'work') q.work = await res.json();
    q.done = ++done; changed();
  }
  stopped(q);   // 終わり際に「やめる」を押したら、保存済みにしない
  const w = q.work;
  saved.put({ id: q.id, title: w.title, author: w.author, tags: w.tags ?? [], pages: w.pages, size: pkg.size, version: pkg.version, savedAt: new Date().toISOString(),
    cover: `/api/shelf/works/${encodeURIComponent(q.id)}/thumb`, rtl: w.rtl,
    series: w.series ? { id: w.series.id, title: w.series.title, label: w.series.label } : null, addedAt: w.addedAt });
  delete q.work;
}

// ---------- 漫画のほか（動画・音声・画像・フォルダーの作品。2026-12-17） ----------
// 大きいので 8 MB ずつ取って、かけらごとに入れる（/saved/<ID>/f/<番号>/<何個目>）。途中で止まっても、入れ終えたかけらは飛ばす。返すのは sw.js の savedFile。
// ブラウザーが再生できない動画（MKV・AVI など）と「小さくして保存」は、PC が作り直した版（/api/lite）を入れる。
const PART = 8 * MB;
const qs = (o) => new URLSearchParams(Object.entries(o).filter(([, v]) => v != null && v !== '')).toString();
const extOf = (name) => String(name ?? '').toLowerCase().split('.').pop();
const VIDEO = { mp4: 'video/mp4', m4v: 'video/mp4', mov: 'video/mp4', webm: 'video/webm' };
/** この端末がそのまま再生できそうな動画か */
export const isPlayable = (name) => !!VIDEO[extOf(name)] && document.createElement('video').canPlayType(VIDEO[extOf(name)]) !== '';
/** 入れたファイルのアドレス（Service Worker が答える） */
export const savedUrl = (id, f) => `/saved/${encodeURIComponent(id)}/f/${f.i}?${qs({ size: f.stored, part: PART, type: f.type })}`;

/** 音声の作品を保存するときに運ぶ量：全部（full）と、軽い版（light。同じ曲の mp3 があれば wav は運ばず、なければ PC が小さくする） */
export async function soundSizes(w) {
  const q = { state: 'running' };
  const files = await filesOf(w, q).catch(async (e) => {   // 作品の番号は、PC が動いている間だけのもの。変わっていたら聞き直す
    const [now] = e.status && !w.id.startsWith('f:') ? await findWorks([w.id]) : [];
    if (!now?.file) throw e;
    return filesOf(now, q);
  });
  return { full: files.reduce((n, f) => n + f.size, 0), light: lightSize(lightFiles(files)) };
}

/**
 * 保存の並びに足す。w は整理・生成結果の作品（file・size・v）か、公開フォルダーのファイル（id が「f:」で始まり、path を持つ）。もう足してあれば false。
 * light は音声の軽い版だけにする（bytes は運ぶ量の見当。分からなければ、ここで調べる）
 */
export async function enqueueMedia(w, { lite = false, light = false, bytes = null, wifi = false } = {}) {
  if (saved.has(w.id) || queue.get(w.id)) return false;
  const size = bytes ?? (light ? (await soundSizes(w)).light : w.size || 0);
  const room = await roomFor(size);
  if (!room.ok) throw new Error(room.reason);
  if (saved.has(w.id) || queue.get(w.id)) return false;   // 調べている間に、もう一度頼まれた
  const { id, title, author, kind, file, v, added, path } = w;
  queue.items.push({ id, title, size, total: Math.max(1, size), done: 0, state: wifi ? 'wifi' : 'waiting', lite, light, media: { id, title, author, kind, file, size: w.size, v, added, path } });
  queue.persist();
  try { navigator.storage?.persist?.(); } catch { /* 頼めなくても保存はできる */ }
  changed();
  run();
  return true;
}

const stopped = (q) => { if (q.state !== 'running') throw new Error('止めました'); };
const usable = (f) => f.kind === 'image' || f.kind === 'video' || f.open === 'audio' || f.open === 'text';
/** フォルダーの作品の中のファイルを、下のフォルダーまで全部 */
async function filesIn(root, q, path = '', depth = 0) {
  stopped(q);
  const { entries } = await request('GET', `list?${qs({ root, path })}`);
  const out = [];
  for (const e of entries) {
    const p = path ? `${path}/${e.name}` : e.name;
    if (e.kind === 'dir') { if (depth < 6) out.push(...await filesIn(root, q, p, depth + 1)); }
    else if (usable(e)) out.push({ path: p, name: e.name, kind: e.kind, open: e.open, mime: e.mime, size: e.size ?? 0, modified: e.modified });
  }
  return out;
}

/** 作品の中の、保存できるファイル */
const filesOf = async (w, q) => (w.file.kind === 'dir' ? await filesIn(w.file.root, q) : [{ path: w.path ?? '', name: w.file.name, kind: w.file.kind, open: w.file.open, mime: w.file.mime, size: w.size || 0, modified: Date.parse(w.added) || null }].filter(usable));

/** list を、いくつか並べて片付ける。1 つがだめなら、ほかも区切りのよい所でやめ、全部が止まってからその理由を投げる（消した後に、遅れて入れない） */
async function together(groups, work) {
  let broke = null;
  const go = () => { if (broke) throw broke; };
  const lane = async (rest) => { while (rest.length && !broke) { try { await work(rest.shift(), go); } catch (e) { broke ??= e; } } };
  await Promise.all(groups.flatMap(([list, lanes]) => { const rest = [...list]; return Array.from({ length: Math.min(lanes, rest.length) }, () => lane(rest)); }));
  go();
}

async function saveMedia(q) {
  const cache = await caches.open(CACHE);
  const base = `/saved/${encodeURIComponent(q.id)}`;
  let w = q.media;
  const open = w.id.startsWith('f:');   // 公開フォルダーのファイル
  if (!open) {
    // サーバーは開ける作品の番号を動いている間だけ覚えているので、保存のたびに聞き直す
    [w] = await findWorks([q.id]);
    if (!w?.file) throw new Error('PC に作品が見つかりません');
  }
  const root = w.file.root;
  let files = await filesOf(w, q);
  if (q.light) files = lightFiles(files);
  if (!files.length) throw new Error('この端末で開ける写真・動画・音声・文字が入っていません');
  const got = files.map(() => 0), sum = () => got.reduce((n, x) => n + x, 0);
  files.forEach((f, i) => { f.i = i; });
  const remade = (f) => f.kind === 'video' && (q.lite || !isPlayable(f.name)), small = (f) => !!q.light && f.open === 'audio' && isHeavy(f.name);
  const one = async (f, go) => {
    const i = f.i, at = { root, path: f.path };
    const tell = (bytes) => { got[i] = bytes; q.total = Math.max(1, q.light ? lightSize(files) : files.reduce((n, x) => n + (x.stored ?? x.size), 0)); q.done = Math.min(sum(), q.total); changed(); };
    let url = `/api/file?${qs(at)}`;
    f.type = f.mime || 'application/octet-stream';
    if (remade(f)) { await makeLite(q, at, go); url = `/api/lite?${qs(at)}`; f.type = 'video/mp4'; }
    else if (small(f)) { f.stored = await makeLite(q, at, go, 700, () => !sum()); url = `/api/lite?${qs(at)}`; f.type = 'audio/mp4'; }
    else if (f.kind === 'video') f.type = VIDEO[extOf(f.name)];
    else if (f.kind === 'image' && ['heic', 'heif', 'tif', 'tiff', 'dng', 'avif'].includes(extOf(f.name))) { url = `/api/preview?${qs({ ...at, size: 2400 })}`; f.type = 'image/jpeg'; }
    else if (f.open === 'text') { url = `/api/text?${qs(at)}`; f.type = 'application/json'; }
    const put = await savePieces(q, cache, `${base}/f/${i}`, url, tell, encodeURIComponent([f.path, f.size, f.modified ?? '', url.split('?')[0]].join('|')), go);
    f.stored = put.size;
    if (f.kind === 'video' || f.open === 'audio') {   // PC で文字に起こしていれば、字幕も入れる（2026-12-21）
      const sub = await fetch(`/api/subtitles?${qs(at)}`, { credentials: 'same-origin' }).catch(() => null);
      if (sub?.ok) { await cache.put(`${base}/s/${i}`, sub); f.sub = true; }
    }
    if (f.kind !== 'video' && put.type) f.type = put.type;   // PC が返した種類のまま出す
    tell(f.stored);
  };
  // PC は動画を 1 つずつしか作り直さない（別のものを頼むと前をやめる）。曲は 3 つずつ作るので、受け取る 1 つを足して 4 つ並べる
  await together([[files.filter(remade), 1], [files.filter(small), 4], [files.filter((f) => !remade(f) && !small(f)), 3]], one);
  delete q.making;
  stopped(q);
  const before = sum();
  const pic = await fetch(open ? `/api/thumb?${qs({ root, path: w.path, size: 320 })}` : `/api/desk/thumb?${qs({ id: q.id, v: w.v })}`, { credentials: 'same-origin' }).catch(() => null);
  if (pic?.ok) await cache.put(`${base}/thumb`, pic);
  stopped(q);
  await cache.put(`${base}/files`, new Response(JSON.stringify(files), { headers: { 'Content-Type': 'application/json' } }));
  saved.put({ id: q.id, kind: w.kind ?? 'other', title: w.title, author: w.author, tags: w.tags ?? [], v: w.v, root, size: before, savedAt: new Date().toISOString(), addedAt: w.added, single: w.file.kind !== 'dir', count: files.length });
}

/** PC に見られる形へ作り直してもらい、できるまで待つ。できたものの大きさを返す。show が false を返す間は、進み具合を出さない（ほかの曲を受け取っていて、そちらの数字が動く） */
async function makeLite(q, at, go, every = 1500, show = () => true) {
  let size = null;
  for (let missed = 0; ;) {
    stopped(q); go();
    let r;
    try { r = await request('POST', 'lite', at); missed = 0; } catch (e) {   // 何分もかかるので、電波が一瞬切れただけなら聞き直す
      if ((e.status && e.status < 500) || ++missed > 5) throw e;
      await new Promise((res) => setTimeout(res, 3000));
      continue;
    }
    if (r.status === 'ready') { size = r.size ?? null; break; }
    if (r.status === 'failed') throw new Error(r.message || 'PC が作り直せませんでした');
    if (show()) q.making = r.progress != null ? `${Math.round(r.progress * 100)}%` : '…'; else delete q.making;
    changed();
    await new Promise((res) => setTimeout(res, every));
  }
  delete q.making;
  return size;
}

/** 1 つのファイルを、かけらに分けて入れる。入れた大きさと、PC が返した種類を返す。stamp はどのファイルのかけらかの印（止まっている間に中身や並びが変わったら、前のかけらを使わない） */
async function savePieces(q, cache, base, url, tell, stamp, go) {
  const check = () => { stopped(q); go(); };
  const put = (n, blob, size) => { stopped(q); return cache.put(`${base}/${n}`, new Response(blob, { headers: { 'X-Size': String(size), 'X-Type': type, 'X-Stamp': stamp } })); };
  let size = null, type = '', whole = false, have = 0;
  const arrived = (n) => tell(Math.min(size, have += Math.min(PART, size - n * PART)));
  const piece = async (n) => {
    check();
    const hit = await cache.match(`${base}/${n}`);
    if (hit && hit.headers.get('X-Stamp') === stamp) { size = Number(hit.headers.get('X-Size')); type = hit.headers.get('X-Type') ?? ''; arrived(n); return; }
    await slot(async () => {
      check();
      // no-store：かけらは自分で入れるので、ブラウザーの控えには書かせない（同じものを 2 回書いて遅くなる）
      const res = await fetchAgain(url, { headers: { Range: `bytes=${n * PART}-${(n + 1) * PART - 1}`, 'X-MediaShelf-Save': '1' }, cache: 'no-store' });
      if (res.status === 416) { size ??= 0; return; }   // 空のファイル
      type = res.headers.get('Content-Type') ?? '';
      const blob = await res.blob();
      if (res.status === 206) {
        const all = Number(/\/(\d+)$/.exec(res.headers.get('Content-Range') ?? '')?.[1] ?? 0);
        if (!all || (size != null && size !== all) || blob.size !== Math.min(PART, all - n * PART)) throw new Error('途中までしか届きませんでした');
        size = all;
        await put(n, blob, size);
        arrived(n);
      } else {
        // 範囲を付けても全部が返ってきた（小さくした写真・文字など）
        size = blob.size; whole = true;
        for (let k = 0; k * PART < size; k++) await put(k, blob.slice(k * PART, (k + 1) * PART), size);
        tell(size);
      }
    });
  };
  await piece(0);   // 大きさは、1 つ目で分かる
  const rest = Array.from({ length: whole ? 0 : Math.max(0, Math.ceil(size / PART) - 1) }, (_, k) => k + 1);
  await together([[rest, AT_ONCE]], piece);
  return { size: size ?? 0, type };
}
/** 端末全体で、一度に受け取るかけらの数。1 つずつだと、端末に書いている間に通信が空く。増やしすぎるとメモリが足りなくなる（1 つ 8 MB） */
const AT_ONCE = 4;
let using = 0;
const queued = [];
async function slot(work) {
  if (using >= AT_ONCE) await new Promise((go) => queued.push(go)); else using++;
  try { return await work(); } finally { const next = queued.shift(); if (next) next(); else using--; }
}
/** 電波が一瞬切れただけなら、少し待って取り直す */
async function fetchAgain(url, options = {}) {
  for (let i = 0; ; i++) {
    let res = null;
    try { res = await fetch(url, { ...options, credentials: 'same-origin' }); } catch { if (i >= 2) throw new Error('PC につながりません'); }
    if (res?.ok || res?.status === 416) return res;
    if (res && (res.status < 500 || i >= 2)) throw new Error(`PC から ${res.status} が返りました`);
    await new Promise((r) => setTimeout(r, 1500 * (i + 1)));
  }
}

/**
 * 保存した曲の字幕を、PC につながるときに新しくする（あとから文字に起こした・時刻を直したもの）。字幕がそろった曲は、開いている間は聞き直さない。
 * words は、PC にある字幕の元（none・file・heard・rough・silent）。where は PC の中の場所。PC に聞けないか、もう新しければ null
 */
const roots = new Map(), settled = new Set();
export async function renewCaption(id, f) {
  const m = saved.get(id), track = `${id}|${f.i}`, place = `/saved/${encodeURIComponent(id)}/s/${f.i}`;
  if (!m || !net.canReadPc || settled.has(track)) return null;
  try {
    // 公開フォルダーのファイル（f:）でなければ、作品の番号は PC が動いている間だけのものなので聞き直す
    if (!roots.has(id)) roots.set(id, id.startsWith('f:') ? m.root : (await findWorks([id]))[0]?.file?.root);
    const where = { root: roots.get(id), path: f.path };
    if (where.root == null) return null;
    const { words } = await request('GET', `audio?${qs(where)}`), result = { where, words, changed: false };
    if (words !== 'file' && words !== 'heard') return result;
    settled.add(track);
    const res = await fetch(`/api/subtitles?${qs(where)}`, { credentials: 'same-origin', cache: 'no-store' });
    if (!res.ok) return result;
    const cache = await caches.open(CACHE), text = await res.clone().text();
    if (text === await (await cache.match(place))?.text()) return result;
    await cache.put(place, res);
    const files = await savedFiles(id), mine = files.find((x) => x.i === f.i);
    if (mine && !mine.sub) { mine.sub = true; await cache.put(`/saved/${encodeURIComponent(id)}/files`, new Response(JSON.stringify(files), { headers: { 'Content-Type': 'application/json' } })); }
    f.subs = place;
    return { ...result, changed: true };
  } catch { roots.delete(id); return null; }   // PC に聞けなくても、入れてある字幕は出る
}

/** 保存した作品の中のファイルの一覧 */
export async function savedFiles(id) {
  try { return await (await (await caches.open(CACHE)).match(`/saved/${encodeURIComponent(id)}/files`))?.json() ?? []; } catch { return []; }
}

window.addEventListener('msgo:net', () => { if (net.online && net.wifiHere) resumeWifi(); });   // 家に戻ったときは main.js
