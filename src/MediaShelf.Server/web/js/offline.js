// オフライン保存（設計書 8 章）。漫画は 1 巻ずつ、PC が小さくしたページを端末の保存場所（box.js）に入れる。動画・音声・画像などは下の「漫画のほか」。
// - 入れる名前は /saved/<作品 ID>/page/<番号>・/thumb・/work・/pages（sw.js が同じ名前で返す）
// - 何を保存したかはこの端末の localStorage に覚える（作品の名前・巻・大きさ・保存した日時）
// - 途中で止まっても、入れ終えたページは飛ばして続きから進める
// - 外出先（モバイル通信かもしれない）では、使う量を出して確かめてから始める（9.1）
import { api, net, request, store } from './api.js';
import { findWorks } from './desk.js';
import { box, find, putIn } from './kept.js';
import { isHeavy, lightFiles, lightSize } from './lightaudio.js';

const CACHE = 'msgo-saved';
const MB = 1024 * 1024;
export const fmtSize = (b) => (b >= 1024 * MB ? `${(b / 1024 / MB).toFixed(1)} GB` : `${Math.max(1, Math.round(b / MB))} MB`);

export const offlineSupported = typeof indexedDB !== 'undefined' && 'serviceWorker' in navigator && window.isSecureContext;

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

const keyOf = (id) => encodeURIComponent(id);
/** 端末に入れたもの（ページ・かけら・絵）を消す。途中のものも。still が false なら消さない（消している間に頼み直された分を、消さないように） */
async function wipe(id, still = () => !saved.has(id) && !queue.get(id)) {
  if (still()) await box.dropWork(keyOf(id));
}
// 消す途中のもの。端末の保存場所がエラーを返しても（iPhone は、しばらく離れて戻るとあることがある）、覚えておいて次に開いたときに消す
const wipes = { get all() { return store.get('wipes', []); }, set all(ids) { store.set('wipes', ids); } };
async function wipeLater(id) {
  wipes.all = [...new Set([...wipes.all, id])];
  try { await wipe(id); wipes.all = wipes.all.filter((x) => x !== id); } catch { /* 次に開いたとき */ }
}
export async function finishWipes() { if (offlineSupported) for (const id of [...wipes.all, ...halfGone]) await wipeLater(id); }

/** 端末から消す・保存をやめる。一覧からはすぐに外し、中身はそのあとで消す（中身を消せないと、一覧からも消えなかった。2026-12-26 ユーザー指摘「DL が一度できなかったら消せないし、再開できない」） */
export async function removeSaved(id) {
  const q = queue.get(id);
  saved.drop(id);
  queue.items = queue.items.filter((x) => x.id !== id);
  if (q) q.state = 'gone';
  queue.persist();
  if (q && job?.q === q) job.leave();
  changed();
  await wipeLater(id);
}

/** 保存をやめる。欠けた所を取り直しているだけ（もう端末にある作品）なら、並びから外すだけで、端末の分は消さない */
export async function cancelSave(id) {
  if (!saved.has(id)) { await removeSaved(id); return; }
  const q = queue.get(id);
  queue.items = queue.items.filter((x) => x.id !== id);
  if (q) q.state = 'gone';
  queue.persist();
  if (q && job?.q === q) job.leave();
  changed();
}

/** PC で鍵付きのコレクションに入れた作品を、端末からも消す */
export async function dropLocked() {
  const ids = [...new Set([...saved.list().map((m) => m.id), ...queue.items.map((q) => q.id)])];
  if (!net.online || !ids.length) return;
  for (const id of (await api.lockedOf(ids)).locked) await removeSaved(id);
}

// ---------- 保存の並び ----------
const halfGone = store.get('queue', []).filter((q) => q.state === 'gone').map((q) => q.id);   // 4.7.0 までで、消しきれずに行だけが残ったもの
// 1 件：{ id, title, size, total, done, state: 'waiting'|'running'|'wifi'|'error'|'done', error }
export const queue = {
  items: store.get('queue', []).filter((q) => q.state !== 'done' && q.state !== 'gone').map((q) => ({ ...q, state: q.state === 'running' ? 'waiting' : q.state })),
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

/** 保存してあるか、保存の途中か（止まったものは含めない。もう一度頼まれたら続きから取る） */
export const isKept = (id) => saved.has(id) || (!!queue.get(id) && queue.get(id).state !== 'error');
/** 止まったものを、もう一度頼まれた：続きから取る */
export function takeUp(id) { if (queue.get(id)?.state !== 'error') return false; resumeWifi(id); return true; }

/** 保存の並びに足す。pkg を渡せば、取り直さない */
export async function enqueue(work, pkg = null, { wifi = false } = {}) {
  if (saved.has(work.id) || takeUp(work.id) || queue.get(work.id)) return;
  pkg = pkg ?? await packageOf(work.id);
  queue.items.push({ id: work.id, title: work.title, size: pkg.size, total: pkg.pages.length + 3, done: 0, state: wifi ? 'wifi' : 'waiting' });
  queue.persist();
  try { navigator.storage?.persist?.(); } catch { /* 頼めなくても保存はできる */ }
  changed();
  run();
}

/** 端末に入れた漫画の中身が欠けていた：足りないページだけを取り直す（外出先では、家に戻ったとき）。一覧には残し、あるページは読める */
export function resave(m) {
  if (!m.pages || queue.get(m.id)) return;
  queue.items.push({ id: m.id, title: m.title, size: 0, total: m.pages + 3, done: 0, state: net.online && net.place === 'home' ? 'waiting' : 'wifi', version: m.version });
  queue.persist(); changed(); run();
}

/** 「Wi-Fi を待つ」にしたもの・止まったものを始める（「今は Wi-Fi」・家に戻ったとき・「再開」）。only を渡せば、その 1 つだけ */
export function resumeWifi(only = null) {
  let any = false;
  for (const q of queue.items) if ((only == null || q.id === only) && (q.state === 'wifi' || q.state === 'error')) { q.state = 'waiting'; any = true; }
  if (any) { queue.persist(); changed(); run(); }
}
export function pauseAll() {
  for (const q of queue.items) if (q.state === 'waiting' || q.state === 'running') q.state = 'wifi';
  queue.persist(); changed();
  job?.leave();
}

// 今の保存：{ q, signal, leave }。止める・消すときは、PC や端末の返事を待たずに手を離す。
// 前は返事が来ないと「動いている」のままになり、再開を押しても、ほかの作品を頼んでも、開き直すまで始まらなかった
let job = null;
const whyStopped = (e) => (e.name === 'QuotaExceededError' ? '端末の空きが足りません。保存済みの作品を消してから、再開してください' : net.online ? e.message || '保存できませんでした' : 'つながらないので止めました');
function startJob(q) {
  const ctrl = new AbortController();
  let leave;
  const left = new Promise((_, no) => { leave = () => { no(new Error('止めました')); ctrl.abort(); }; });
  left.catch(() => {});
  return { q, signal: ctrl.signal, leave, left };
}
export async function run() {
  if (job || !offlineSupported) return;
  for (let q; (q = queue.items.find((x) => x.state === 'waiting'));) {
    const t = job = startJob(q);
    q.state = 'running';
    delete q.error; delete q.making;
    changed();
    const work = q.media ? saveMedia(t) : saveOne(t);
    // 手を離したあとに、最後の 1 つが入ったかもしれない
    work.catch(() => {}).then(() => { if (q.state === 'gone' && !queue.get(q.id) && !saved.has(q.id)) wipeLater(q.id); });
    try {
      await Promise.race([work, t.left]);
      q.state = 'done';
    } catch (e) {
      if (q.state === 'running') { q.state = 'error'; q.lost = !!e.lost || !net.online; q.error = whyStopped(e); }
    }
    job = null;
    delete q.making;
    if (q.state === 'done') queue.items = queue.items.filter((x) => x !== q);
    queue.persist(); changed();
  }
}
// アプリに戻ってきた：離れている間に電波が切れて止まったものは、続きから取る
document.addEventListener('visibilitychange', () => {
  if (document.visibilityState === 'visible' && net.canReadPc) for (const q of queue.items.filter((x) => x.state === 'error' && x.lost)) resumeWifi(q.id);
});

async function saveOne(t) {
  const { q } = t;
  const pkg = await within(t, packageOf(q.id));
  const id = keyOf(q.id), base = `/saved/${id}`;
  stopped(t);
  if (q.version !== pkg.version) await wipe(q.id, () => !t.signal.aborted);   // 止まっている間に PC の本が変わった・前に消し残した：前のページと混ぜない
  stopped(t);
  q.version = pkg.version;
  queue.persist();
  q.total = pkg.pages.length + 3;
  let done = 0;
  const have = new Set(await box.keys(CACHE, id));
  // ページは 2 枚ずつ並べて取る
  const pages = [...pkg.pages];
  const worker = async () => {
    for (let p = pages.shift(); p; p = pages.shift()) {
      stopped(t);
      if (!have.has(`page/${p.n}`)) await keep(t, `${base}/page/${p.n}`, await fetchAgain(t, p.url));
      stopped(t);
      q.done = ++done; changed();
    }
  };
  await Promise.all([worker(), worker()]);
  await allIn(id, pkg.pages.map((p) => `page/${p.n}`));
  // 表紙と作品の情報は最後に入れ直す（PC の版が変わっていれば新しいものに）。ページの一覧が入ると、端末にある作品として読める（box.js）
  for (const [k, u] of [['thumb', pkg.cover], ['work', `/api/shelf/works/${id}`], ['pages', `/api/shelf/works/${id}/pages`]]) {
    const got = await fetchAgain(t, u, { cache: 'no-store' });
    await keep(t, `${base}/${k}`, got);
    if (k === 'work') q.work = JSON.parse(await got.blob.text());
    q.done = ++done; changed();
  }
  stopped(t);   // 終わり際に「やめる」を押したら、保存済みにしない
  const w = q.work;
  saved.put({ id: q.id, title: w.title, author: w.author, tags: w.tags ?? [], pages: w.pages, size: pkg.size, version: pkg.version, savedAt: saved.get(q.id)?.savedAt ?? new Date().toISOString(),
    cover: `/api/shelf/works/${id}/thumb`, rtl: w.rtl,
    series: w.series ? { id: w.series.id, title: w.series.title, label: w.series.label } : null, addedAt: w.addedAt });
  delete q.work;
}
/** 受け取ったものを端末に入れる。受け取る間に止めた・消したなら、入れない */
async function keep(t, key, { blob, headers }, head = {}) {
  const data = await blob.arrayBuffer();
  stopped(t);
  await box.put(CACHE, key, data, { 'Content-Type': headers.get('Content-Type') ?? '', ...head });
}
/** 全部入ったかを、入れ終えたときに数える（足りないまま「保存済み」にすると、開いたときに初めて分かる） */
async function allIn(id, names) {
  const have = new Set(await box.keys(CACHE, id));
  if (names.some((n) => !have.has(n))) throw new Error('端末に入れた分が足りません。「再開」で続きから取れます');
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
/**
 * PC の漫画の棚に入っていない漫画（新着・スマホから集めたもの）を、絵のファイルのまま保存したものか。読むのは棚の漫画と同じ画面で、ページは looseOf の並び
 * （2026-12-31 ユーザー指摘「保存してるはずなのに、保存してる漫画を読めないときがある」：保存済みから開くと、必ず「読めませんでした」になっていた）
 */
export const isLoose = (m) => !!m && m.kind === 'manga' && !m.pages;
export const looseOf = async (id) => (await savedFiles(id)).filter((f) => f.kind === 'image').sort((a, b) => a.path.localeCompare(b.path, 'ja', { numeric: true }));
/** 入れたファイルのアドレス（Service Worker が答える） */
export const savedUrl = (id, f) => `/saved/${encodeURIComponent(id)}/f/${f.i}?${qs({ size: f.stored, part: PART, type: f.type })}`;

/** 音声の作品を保存するときに運ぶ量：全部（full）と、軽い版（light。同じ曲の mp3 があれば wav は運ばず、なければ PC が小さくする） */
export async function soundSizes(w) {
  const t = { q: { state: 'running' } };
  const files = await filesOf(w, t).catch(async (e) => {   // 作品の番号は、PC が動いている間だけのもの。変わっていたら聞き直す
    const [now] = e.status && !w.id.startsWith('f:') ? await findWorks([w.id]) : [];
    if (!now?.file) throw e;
    return filesOf(now, t);
  });
  return { full: files.reduce((n, f) => n + f.size, 0), light: lightSize(lightFiles(files)) };
}

/**
 * 保存の並びに足す。w は整理・生成結果の作品（file・size・v）か、公開フォルダーのファイル（id が「f:」で始まり、path を持つ）。もう足してあれば false。
 * light は音声の軽い版だけにする（bytes は運ぶ量の見当。分からなければ、ここで調べる）
 */
export async function enqueueMedia(w, { lite = false, light = false, bytes = null, wifi = false } = {}) {
  if (saved.has(w.id) || takeUp(w.id) || queue.get(w.id)) return false;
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

/** 止めた・消したなら、ここでやめる（t は今の保存。もう一度始めたものとは別なので、前の続きが混ざらない） */
const stopped = (t) => { if (t.signal?.aborted || t.q.state !== 'running') throw new Error('止めました'); };
const usable = (f) => f.kind === 'image' || f.kind === 'video' || f.open === 'audio' || f.open === 'text';
/** フォルダーの作品の中のファイルを、下のフォルダーまで全部 */
async function filesIn(root, t, path = '', depth = 0) {
  stopped(t);
  const { entries } = await within(t, request('GET', `list?${qs({ root, path })}`));
  const out = [];
  for (const e of entries) {
    const p = path ? `${path}/${e.name}` : e.name;
    if (e.kind === 'dir') { if (depth < 6) out.push(...await filesIn(root, t, p, depth + 1)); }
    else if (usable(e)) out.push({ path: p, name: e.name, kind: e.kind, open: e.open, mime: e.mime, size: e.size ?? 0, modified: e.modified });
  }
  return out;
}

/** 作品の中の、保存できるファイル */
const filesOf = async (w, t) => (w.file.kind === 'dir' ? await filesIn(w.file.root, t) : [{ path: w.path ?? '', name: w.file.name, kind: w.file.kind, open: w.file.open, mime: w.file.mime, size: w.size || 0, modified: Date.parse(w.added) || null }].filter(usable));

/** list を、いくつか並べて片付ける。1 つがだめなら、ほかも区切りのよい所でやめ、全部が止まってからその理由を投げる（消した後に、遅れて入れない） */
async function together(groups, work) {
  let broke = null;
  const go = () => { if (broke) throw broke; };
  const lane = async (rest) => { while (rest.length && !broke) { try { await work(rest.shift(), go); } catch (e) { broke ??= e; } } };
  await Promise.all(groups.flatMap(([list, lanes]) => { const rest = [...list]; return Array.from({ length: Math.min(lanes, rest.length) }, () => lane(rest)); }));
  go();
}

async function saveMedia(t) {
  const { q } = t;
  const id = keyOf(q.id), base = `/saved/${id}`;
  let w = q.media;
  const open = w.id.startsWith('f:');   // 公開フォルダーのファイル
  if (!open) {
    // サーバーは開ける作品の番号を動いている間だけ覚えているので、保存のたびに聞き直す
    [w] = await within(t, findWorks([q.id]));
    if (!w?.file) throw new Error('PC に作品が見つかりません');
  }
  const root = w.file.root;
  let files = await filesOf(w, t);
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
    if (remade(f)) { await makeLite(t, at, go); url = `/api/lite?${qs(at)}`; f.type = 'video/mp4'; }
    else if (small(f)) { f.stored = await makeLite(t, at, go, 700, () => !sum()); url = `/api/lite?${qs(at)}`; f.type = 'audio/mp4'; }
    else if (f.kind === 'video') f.type = VIDEO[extOf(f.name)];
    else if (f.kind === 'image' && ['heic', 'heif', 'tif', 'tiff', 'dng', 'avif'].includes(extOf(f.name))) { url = `/api/preview?${qs({ ...at, size: 2400 })}`; f.type = 'image/jpeg'; }
    else if (f.open === 'text') { url = `/api/text?${qs(at)}`; f.type = 'application/json'; }
    const put = await savePieces(t, `${base}/f/${i}`, url, tell, encodeURIComponent([f.path, f.size, f.modified ?? '', url.split('?')[0]].join('|')), go);
    f.stored = put.size;
    if (f.kind === 'video' || f.open === 'audio') {   // PC で文字に起こしていれば、字幕も入れる（2026-12-21）
      const sub = await fetchAgain(t, `/api/subtitles?${qs(at)}`).catch(() => null);
      if (sub) { await keep(t, `${base}/s/${i}`, sub); f.sub = true; }
    }
    if (f.kind !== 'video' && put.type) f.type = put.type;   // PC が返した種類のまま出す
    tell(f.stored);
  };
  // PC は動画を 1 つずつしか作り直さない（別のものを頼むと前をやめる）。曲は 3 つずつ作るので、受け取る 1 つを足して 4 つ並べる
  await together([[files.filter(remade), 1], [files.filter(small), 4], [files.filter((f) => !remade(f) && !small(f)), 3]], one);
  delete q.making;
  stopped(t);
  const before = sum();
  const pic = await fetchAgain(t, open ? `/api/thumb?${qs({ root, path: w.path, size: 320 })}` : `/api/desk/thumb?${qs({ id: q.id, v: w.v })}`).catch(() => null);
  stopped(t);
  if (pic) await keep(t, `${base}/thumb`, pic);
  await allIn(id, piecesOf(files));
  stopped(t);
  await putIn(CACHE, `${base}/files`, files);   // これが入ると、端末にある作品になる（box.js）
  stopped(t);
  saved.put({ id: q.id, kind: w.kind ?? 'other', title: w.title, author: w.author, tags: w.tags ?? [], v: w.v, root, size: before, savedAt: new Date().toISOString(), addedAt: w.added, single: w.file.kind !== 'dir', count: files.length });
}

/** PC に見られる形へ作り直してもらい、できるまで待つ。できたものの大きさを返す。show が false を返す間は、進み具合を出さない（ほかの曲を受け取っていて、そちらの数字が動く） */
async function makeLite(t, at, go, every = 1500, show = () => true) {
  const { q } = t;
  let size = null;
  for (let missed = 0; ;) {
    stopped(t); go();
    let r;
    try { r = await within(t, request('POST', 'lite', at)); missed = 0; } catch (e) {   // 何分もかかるので、電波が一瞬切れただけなら聞き直す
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

/** ファイルの一覧から、入っているはずのかけらの名前 */
export const piecesOf = (files) => files.flatMap((f) => Array.from({ length: Math.ceil((f.stored ?? 0) / PART) }, (_, n) => `f/${f.i}/${n}`));

/** 1 つのファイルを、かけらに分けて入れる。入れた大きさと、PC が返した種類を返す。stamp はどのファイルのかけらかの印（止まっている間に中身や並びが変わったら、前のかけらを使わない） */
async function savePieces(t, base, url, tell, stamp, go) {
  const check = () => { stopped(t); go(); };
  const put = async (n, blob, size) => { const data = await blob.arrayBuffer(); stopped(t); await box.put(CACHE, `${base}/${n}`, data, { 'X-Size': String(size), 'X-Type': type, 'X-Stamp': stamp }); };
  let size = null, type = '', whole = false, have = 0;
  const arrived = (n) => tell(Math.min(size, have += Math.min(PART, size - n * PART)));
  const piece = async (n) => {
    check();
    const hit = await box.headOf(CACHE, `${base}/${n}`);
    if (hit?.['X-Stamp'] === stamp) { size = Number(hit['X-Size']); type = hit['X-Type'] ?? ''; arrived(n); return; }
    await slot(async () => {
      check();
      // no-store：かけらは自分で入れるので、ブラウザーの控えには書かせない（同じものを 2 回書いて遅くなる）
      const res = await fetchAgain(t, url, { headers: { Range: `bytes=${n * PART}-${(n + 1) * PART - 1}`, 'X-MediaShelf-Save': '1' }, cache: 'no-store' });
      if (res.status === 416) { size ??= 0; return; }   // 空のファイル
      type = res.headers.get('Content-Type') ?? '';
      const { blob } = res;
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
const QUIET = 30000;   // これだけ何も届かなければ、切れたとみて取り直す（iPhone は、離れて戻ると、返事の来ない通信が残ることがある）
const lost = () => Object.assign(new Error('PC につながりません'), { lost: true });
/** ほかの用事（一覧を聞くなど）の返事を待つ。止めた・何も届かないときは、待つのをやめる */
function within(t, asked, ms = QUIET * 2) {
  if (!t.signal) return asked;
  let timer;
  return Promise.race([asked, t.left, new Promise((_, no) => { timer = setTimeout(() => no(lost()), ms); })]).finally(() => clearTimeout(timer));
}
/** 1 回分を最後まで受け取る。QUIET の間何も届かないか、止めたら、通信ごとやめる */
async function receive(t, url, options) {
  const ctrl = new AbortController(), stop = () => ctrl.abort();
  let timer = setTimeout(stop, QUIET);
  const heard = () => { clearTimeout(timer); timer = setTimeout(stop, QUIET); };
  const cut = new Promise((_, no) => { ctrl.signal.addEventListener('abort', () => no(lost()), { once: true }); });   // 通信をやめても、読みかけが返らないことがある
  cut.catch(() => {});
  t.signal?.addEventListener('abort', stop, { once: true });
  try {
    const res = await Promise.race([fetch(url, { ...options, credentials: 'same-origin', signal: ctrl.signal }), cut]);
    if (!res.ok && res.status !== 416) { res.body?.cancel().catch(() => {}); return { status: res.status }; }
    const parts = [], reader = res.body?.getReader();
    for (let r; reader && !(r = await Promise.race([reader.read(), cut])).done;) { parts.push(r.value); heard(); }
    return { status: res.status, headers: res.headers, blob: new Blob(parts, { type: res.headers.get('Content-Type') ?? '' }) };
  } finally { clearTimeout(timer); t.signal?.removeEventListener('abort', stop); }
}
/** PC から受け取る。電波が一瞬切れただけなら、少し待って取り直す */
async function fetchAgain(t, url, options = {}) {
  for (let i = 0; ; i++) {
    stopped(t);
    let res = null;
    try { res = await receive(t, url, options); } catch { stopped(t); if (i >= 2) throw lost(); }
    if (res?.blob) return res;
    if (res && (res.status < 500 || i >= 2)) throw Object.assign(new Error(`PC から ${res.status} が返りました`), { lost: res.status >= 500 });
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
    const text = await res.clone().text();
    if (text === await (await find(CACHE, place))?.text()) return result;
    await putIn(CACHE, place, res);
    const files = await savedFiles(id), mine = files.find((x) => x.i === f.i);
    if (mine && !mine.sub) { mine.sub = true; await putIn(CACHE, `/saved/${keyOf(id)}/files`, files); }
    f.subs = place;
    return { ...result, changed: true };
  } catch { roots.delete(id); return null; }   // PC に聞けなくても、入れてある字幕は出る
}

/** 保存した作品の中のファイルの一覧 */
export async function savedFiles(id) {
  try { return await (await find(CACHE, `/saved/${encodeURIComponent(id)}/files`))?.json() ?? []; } catch { return []; }
}

window.addEventListener('msgo:net', () => { if (net.online && net.wifiHere) resumeWifi(); });   // 家に戻ったときは main.js
