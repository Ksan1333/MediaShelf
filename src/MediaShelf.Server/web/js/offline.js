// オフライン保存（設計書 8 章）。1 巻ずつ、PC が小さくしたページを Cache Storage に入れる。
// - 入れる名前は /saved/<作品 ID>/page/<番号>・/thumb・/work・/pages（sw.js が同じ名前で返す）
// - 何を保存したかはこの端末の localStorage に覚える（作品の名前・巻・大きさ・保存した日時）
// - 途中で止まっても、入れ終えたページは飛ばして続きから進める
// - 外出先（モバイル通信かもしれない）では、使う量を出して確かめてから始める（9.1）
import { api, net, store } from './api.js';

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
export const saved = {
  all() { return store.get('saved', {}); },
  get(id) { return this.all()[id] ?? null; },
  has(id) { return !!this.all()[id]; },
  put(meta) { const a = this.all(); a[meta.id] = meta; store.set('saved', a); },
  /** 前の版で保存した作品に、探すためのタグを足す（端末に入っている作品の情報から。PC には聞かない） */
  async fillTags(read) {
    for (const m of this.list().filter((x) => !x.tags)) {
      const w = await read(m.id).catch(() => null);
      if (w && this.get(m.id)) this.put({ ...this.get(m.id), tags: w.tags ?? [] });
    }
  },
  drop(id) { const a = this.all(); delete a[id]; store.set('saved', a); },
  list() { return Object.values(this.all()).sort((a, b) => Date.parse(b.savedAt) - Date.parse(a.savedAt)); },
  total() { return this.list().reduce((n, m) => n + (m.size || 0), 0); },
};

export async function removeSaved(id) {
  const cache = await caches.open(CACHE);
  for (const req of await cache.keys()) {
    if (new URL(req.url).pathname.startsWith(`/saved/${encodeURIComponent(id)}/`)) await cache.delete(req);
  }
  saved.drop(id);
  queue.items = queue.items.filter((q) => q.id !== id);
  queue.persist();
  changed();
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
        await saveOne(q);
        q.state = 'done';
      } catch (e) {
        if (q.state === 'running') { q.state = 'error'; q.error = net.online ? (e.message || '保存できませんでした') : 'つながらないので止めました'; }
      }
      queue.persist(); changed();
      if (q.state === 'done') queue.items = queue.items.filter((x) => x !== q);
    }
  } finally { running = false; queue.persist(); changed(); }
}

async function saveOne(q) {
  const cache = await caches.open(CACHE);
  const pkg = await packageOf(q.id);
  const base = `/saved/${encodeURIComponent(q.id)}`;
  q.total = pkg.pages.length + 3;
  let done = 0;
  const put = async (key, url) => {
    if (q.state !== 'running') throw new Error('止めました');
    if (!(await cache.match(key))) {
      const res = await fetch(url, { credentials: 'same-origin' });
      if (!res.ok) throw new Error(`PC から ${res.status} が返りました`);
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
    const res = await fetch(u, { credentials: 'same-origin', cache: 'no-store' });
    if (!res.ok) throw new Error(`PC から ${res.status} が返りました`);
    await cache.put(`${base}/${k}`, res.clone());
    if (k === 'work') q.work = await res.json();
    q.done = ++done; changed();
  }
  const w = q.work;
  saved.put({ id: q.id, title: w.title, author: w.author, tags: w.tags ?? [], pages: w.pages, size: pkg.size, version: pkg.version, savedAt: new Date().toISOString(),
    cover: `/api/shelf/works/${encodeURIComponent(q.id)}/thumb`, rtl: w.rtl,
    series: w.series ? { id: w.series.id, title: w.series.title, label: w.series.label } : null, addedAt: w.addedAt });
  delete q.work;
}

window.addEventListener('online', () => { if (net.place === 'home' || net.wifiHere) resumeWifi(); });
