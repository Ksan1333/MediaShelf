// MediaShelf Go の Service Worker（設計書 8.2）。
// - 画面のファイルは、PC が 1 つにまとめた shell.js で受け取り、メモリから返す。起動に、PC の返事も端末の保存場所も要らない（2026-12-31）
// - 保存した作品のページ・表紙と、即売会・お役立ち情報の絵は、PC に聞かずに端末のものを返す（会場で電波がなくても見られ、家でもデータを使わない）
// 端末の保存場所（IndexedDB）の決まりは js/box.js。入れるのは js/offline.js・js/comike-data.js・js/guide.js
importScripts('js/box.js?v=dev', 'shell.js?v=dev');   // dev は、PC が画面のファイル全部から作った版の印に置き換えて渡す（WebAssets.cs）。どれかが変わると、まとめて新しくなる

const box = self.msgoBox;
const SAVED = 'msgo-saved', COMIKE = 'msgo-comike', GUIDE = 'msgo-guide';
const MEDIA = 'msgo-media';   // メディア別の絵。起動したとき、PC の返事を待たずに出す（js/main.js の showMedia）

self.addEventListener('install', (e) => e.waitUntil(self.skipWaiting()));
self.addEventListener('activate', (e) => e.waitUntil(self.clients.claim()));

/** 画面のファイル（文字のもの）。アイコンの PNG などは入っていないので、PC に聞く */
function shell(name) {
  const f = self.msgoShell[name];
  return f && new Response(f.text, { headers: f.head });
}

const never = new Promise(() => { /* 待たない */ });
/** 端末にあればそれを、なければ PC から。前の版の保存場所は、残っている間は答えが遅いことがあるので、少し待ってから PC にも聞き、先に届いたほうを返す */
async function keptOr(place, key, req) {
  const hit = await box.get(place, key).catch(() => undefined);
  if (hit) return box.reply(hit);
  const old = box.old(place, key), first = await Promise.race([old, new Promise((r) => { setTimeout(r, 300); })]);
  if (first) return first;
  const asked = fetch(req);
  asked.catch(() => { /* 下で扱う */ });
  try {
    const res = await Promise.race([old.then((r) => r ?? never), asked]);
    return res.status >= 500 ? await old ?? res : res;
  } catch (e) {
    const last = await old;
    if (last) return last;
    throw e;
  }
}

// 動画・音声などの保存（2026-12-17）：js/offline.js が 8 MB ずつのかけら（/saved/<作品 ID>/f/<番号>/<何個目>）で入れてある。
// 再生は「何バイト目から」で頼んでくるので、その範囲だけをかけらから順に返す（全部をメモリに載せない）
// 再生中は、同じかけらの中を何度にも分けて頼んでくるので、最後に読んだかけらを 1 つ覚えておく
let lastPiece = { name: '', data: null };
async function pieceOf(path, size, n) {
  const name = `${path}/${n}?${size}`, key = `${path}/${n}`;
  if (lastPiece.name === name) return lastPiece.data;
  const data = (await box.get(SAVED, key).catch(() => undefined))?.data ?? await (await box.old(SAVED, key))?.arrayBuffer();
  if (data) lastPiece = { name, data };
  return data;
}
async function savedFile(req, url) {
  const q = url.searchParams, size = Number(q.get('size')), part = Number(q.get('part'));
  const headers = { 'Content-Type': q.get('type') || 'application/octet-stream', 'Accept-Ranges': 'bytes', 'X-Content-Type-Options': 'nosniff' };
  const m = /^bytes=(\d*)-(\d*)$/.exec(req.headers.get('range') ?? '');
  const ranged = !!m && !!(m[1] || m[2]);
  let from = 0, to = size - 1;
  if (ranged && m[1] === '') from = Math.max(0, size - Number(m[2]));
  else if (ranged) { from = Number(m[1]); if (m[2] !== '') to = Math.min(to, Number(m[2])); }
  if (!(size > 0) || !(part > 0) || from > to) return new Response(null, { status: ranged ? 416 : 404, headers: { 'Content-Range': `bytes */${size || 0}` } });
  const read = (n) => pieceOf(url.pathname, size, n);
  let n = Math.floor(from / part), data = await read(n), at = from;
  if (!data) return new Response('保存したものが見つかりません', { status: 404, headers: { 'Content-Type': 'text/plain; charset=utf-8' } });
  const body = new ReadableStream({
    async pull(c) {
      if (at > to) { c.close(); return; }
      if (Math.floor(at / part) !== n) { n = Math.floor(at / part); data = await read(n); }
      const start = at - n * part, end = Math.min(data?.byteLength ?? 0, start + 1048576, to - n * part + 1);
      if (end <= start) { c.error(new Error('保存したものが欠けています')); return; }
      c.enqueue(new Uint8Array(data.slice(start, end)));
      at += end - start;
    },
  }, { highWaterMark: 1 });
  return new Response(body, { status: ranged ? 206 : 200, headers: { ...headers, 'Content-Length': String(to - from + 1), ...(ranged ? { 'Content-Range': `bytes ${from}-${to}/${size}` } : {}) } });
}

self.addEventListener('fetch', (e) => {
  const req = e.request;
  if (req.method !== 'GET') return;
  const url = new URL(req.url);
  if (url.origin !== self.location.origin) return;
  const path = url.pathname;
  let m;
  if (/^\/api\/comike\/((?:faces|venue)\/\d+|circles\/\d+\/(cut|works\/[0-9a-f]+|(menus|new|samples)\/\d+))$/.test(path)) { e.respondWith(keptOr(COMIKE, path + url.search, req)); return; }
  if (path.startsWith('/api/guide/pictures/')) { e.respondWith(keptOr(GUIDE, path, req)); return; }
  if ((m = /^\/api\/shelf\/works\/([^/]+)\/(?:thumb|pages\/(\d+))$/.exec(path))) {
    e.respondWith(keptOr(SAVED, `/saved/${encodeURIComponent(decodeURIComponent(m[1]))}/${m[2] ? `page/${m[2]}` : 'thumb'}`, req));
    return;
  }
  if (path === '/api/desk/thumb') { e.respondWith(keptOr(SAVED, `/saved/${encodeURIComponent(url.searchParams.get('id') ?? '')}/thumb`, req)); return; }
  if (/^\/api\/shelf\/media\/[^/]+\/thumb$/.test(path)) {   // ?kept：前に出した絵だけ（PC に聞かない）
    e.respondWith((async () => {
      if (url.search === '?kept') { const hit = await box.get(MEDIA, path).catch(() => undefined); return hit ? box.reply(hit) : new Response(null, { status: 404 }); }
      const res = await fetch(req);
      if (res.ok) { const copy = res.clone(); e.waitUntil(copy.arrayBuffer().then((data) => box.put(MEDIA, path, data, { 'Content-Type': copy.headers.get('Content-Type') ?? '' })).catch(() => { /* 次に出したとき */ })); }
      return res;
    })());
    return;
  }
  if (/^\/saved\/[^/]+\/f\/\d+$/.test(path)) { e.respondWith(savedFile(req, url)); return; }
  if (/^\/saved\/[^/]+\/(thumb|s\/\d+)$/.test(path)) {   // 絵と、起こした文の字幕（2026-12-21）
    e.respondWith(box.find(SAVED, path).then((hit) => hit ?? new Response(null, { status: 404 })));
    return;
  }
  if (path.startsWith('/api/')) return;
  const file = shell(req.mode === 'navigate' ? 'index.html' : path.slice(1));
  if (file) e.respondWith(file);
});
