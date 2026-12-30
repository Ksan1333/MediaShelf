// MediaShelf Go の Service Worker（設計書 8.2）。
// - 画面のファイルは覚えておき、つながらなくても開けるようにする（新しい版は、この sw.js が変わったときにまとめて入れ直す）
// - 保存した作品のページ・表紙は、PC に聞かずに保存したものを返す（家でもデータを使わない）
// - 保存した作品の情報（作品・ページの一覧）は、PC に聞いてだめなら保存したものを返す
// 保存は js/offline.js が「msgo-saved」に /saved/<作品 ID>/... の名前で入れる。
// - コミケモードのカットと作品の絵も、js/comike-data.js が「msgo-comike」に API の道のまま入れたものを先に返す（会場で電波がなくても見られるように）
const SHELL = 'msgo-shell-dev';   // PC が、画面のファイル全部から作った版の印に置き換えて渡す（WebAssets.cs）。どれかが変わると、まとめて入れ直す
const SAVED = 'msgo-saved';
const COMIKE = 'msgo-comike';
const GUIDE = 'msgo-guide';   // お役立ち情報（js/guide.js が入れる）
const MEDIA = 'msgo-media';   // メディア別の絵。起動したとき、PC の返事を待たずに出す（js/main.js の showMedia）
const SHELL_FILES = ['./', 'index.html', 'app.css', 'js/main.js', 'js/api.js', 'js/kept.js', 'js/reader.js', 'js/icons.js', 'js/offline.js', 'js/files.js', 'js/sha256.js', 'js/scrollbar.js',
  'js/theme.js', 'js/early.js', 'js/trail.js', 'js/drawer.js', 'js/saved.js', 'js/authors.js', 'js/collections.js', 'js/create.js', 'js/deliver.js', 'js/play.js',
  'js/lazy.js', 'js/desk.js', 'js/desk-collect.js', 'js/comike.js', 'js/comike-data.js', 'js/comike-map.js', 'js/comike-route.js', 'js/comike-plan.js', 'js/comike-register.js', 'js/comike-result.js', 'js/comike-review.js', 'js/comike-view.js', 'js/photo.js', 'js/guide.js', 'js/listen.js', 'js/playbar.js', 'js/lightaudio.js',
  'manifest.webmanifest', 'icon.svg', 'apple-touch-icon.png', 'icon-192.png', 'icon-512.png'];

self.addEventListener('install', (e) => {
  e.waitUntil(caches.open(SHELL).then((c) => c.addAll(SHELL_FILES)).then(() => self.skipWaiting()));
});
self.addEventListener('activate', (e) => {
  e.waitUntil((async () => {
    for (const k of await caches.keys()) if (k.startsWith('msgo-shell-') && k !== SHELL) await caches.delete(k);
    await self.clients.claim();
  })());
});

// 保存場所は、開いたら持ったままにする。見つからなければ、開き直してもう一度だけ探す（わけは js/kept.js）
const held = new Map();
async function find(name, key, options) {
  const old = held.get(name);
  try { const hit = await old?.match(key, options); if (hit) return hit; } catch { /* 閉じられていた */ }
  try {
    const cache = await caches.open(name), hit = await cache.match(key, options);
    if (hit || !old) held.set(name, cache);
    return hit;
  } catch { return undefined; }
}

const savedKey = (path) => {
  let m = path.match(/^\/api\/shelf\/works\/([^/]+)\/pages\/(\d+)$/);
  if (m) return { key: `/saved/${m[1]}/page/${m[2]}`, first: 'cache' };
  m = path.match(/^\/api\/shelf\/works\/([^/]+)\/thumb$/);
  if (m) return { key: `/saved/${m[1]}/thumb`, first: 'cache' };
  m = path.match(/^\/api\/shelf\/works\/([^/]+)\/pages$/);
  if (m) return { key: `/saved/${m[1]}/pages`, first: 'network' };
  m = path.match(/^\/api\/shelf\/works\/([^/]+)$/);
  if (m) return { key: `/saved/${m[1]}/work`, first: 'network' };
  return null;
};

// 動画・音声などの保存（2026-12-17）：js/offline.js が 8 MB ずつのかけら（/saved/<作品 ID>/f/<番号>/<何個目>）で入れてある。
// 再生は「何バイト目から」で頼んでくるので、その範囲だけをかけらから順に返す（全部をメモリに載せない）
async function savedFile(req, url) {
  const q = url.searchParams, size = Number(q.get('size')), part = Number(q.get('part'));
  const headers = { 'Content-Type': q.get('type') || 'application/octet-stream', 'Accept-Ranges': 'bytes', 'X-Content-Type-Options': 'nosniff' };
  const m = /^bytes=(\d*)-(\d*)$/.exec(req.headers.get('range') ?? '');
  const ranged = !!m && !!(m[1] || m[2]);
  let from = 0, to = size - 1;
  if (ranged && m[1] === '') from = Math.max(0, size - Number(m[2]));
  else if (ranged) { from = Number(m[1]); if (m[2] !== '') to = Math.min(to, Number(m[2])); }
  if (!(size > 0) || !(part > 0) || from > to) return new Response(null, { status: ranged ? 416 : 404, headers: { 'Content-Range': `bytes */${size || 0}` } });
  const read = async (n) => (await find(SAVED, `${url.pathname}/${n}`))?.blob();
  let n = Math.floor(from / part), blob = await read(n), at = from;
  if (!blob) return new Response('保存したものが見つかりません', { status: 404, headers: { 'Content-Type': 'text/plain; charset=utf-8' } });
  const body = new ReadableStream({
    async pull(c) {
      if (at > to) { c.close(); return; }
      if (Math.floor(at / part) !== n) { n = Math.floor(at / part); blob = await read(n); }
      const start = at - n * part, end = Math.min(blob?.size ?? 0, start + 1048576, to - n * part + 1);
      if (end <= start) { c.error(new Error('保存したものが欠けています')); return; }
      c.enqueue(new Uint8Array(await blob.slice(start, end).arrayBuffer()));
      at += end - start;
    },
  }, { highWaterMark: 1 });
  return new Response(body, { status: ranged ? 206 : 200, headers: { ...headers, 'Content-Length': String(to - from + 1), ...(ranged ? { 'Content-Range': `bytes ${from}-${to}/${size}` } : {}) } });
}
const savedThumb = (id) => find(SAVED, `/saved/${encodeURIComponent(id)}/thumb`);

self.addEventListener('fetch', (e) => {
  const req = e.request;
  if (req.method !== 'GET') return;
  const url = new URL(req.url);
  if (url.origin !== self.location.origin) return;
  const path = url.pathname;
  if (/^\/api\/comike\/(faces\/\d+|circles\/\d+\/(cut|works\/[0-9a-f]+|(menus|new|samples)\/\d+))$/.test(path)) {
    e.respondWith((async () => (await find(COMIKE, path + url.search)) ?? fetch(req))());
    return;
  }
  if (/^\/api\/shelf\/media\/[^/]+\/thumb$/.test(path)) {   // ?kept：前に出した絵だけ（PC に聞かない）
    e.respondWith((async () => {
      if (url.search === '?kept') return (await (await caches.open(MEDIA)).match(path)) ?? new Response(null, { status: 404 });
      const res = await fetch(req);
      if (res.ok) { const copy = res.clone(); e.waitUntil(caches.open(MEDIA).then((c) => c.put(path, copy)).catch(() => { /* 次に出したとき */ })); }
      return res;
    })());
    return;
  }
  if (path.startsWith('/api/guide/pictures/')) {
    e.respondWith((async () => (await find(GUIDE, path)) ?? fetch(req))());
    return;
  }
  if (/^\/saved\/[^/]+\/f\/\d+$/.test(path)) { e.respondWith(savedFile(req, url)); return; }
  if (/^\/saved\/[^/]+\/(thumb|s\/\d+)$/.test(path)) {   // 絵と、起こした文の字幕（2026-12-21）
    e.respondWith((async () => (await find(SAVED, path)) ?? new Response(null, { status: 404 }))());
    return;
  }
  if (path === '/api/desk/thumb') {   // 保存した作品の絵は、PC に聞かない
    e.respondWith((async () => (await savedThumb(url.searchParams.get('id') ?? '')) ?? fetch(req))());
    return;
  }
  if (path.startsWith('/api/')) {
    const s = savedKey(decodeURIComponent(path).replace(/\/api\/shelf\/works\/([^/]+)/, (_, id) => `/api/shelf/works/${encodeURIComponent(id)}`));
    if (!s) return;
    e.respondWith((async () => {
      if (s.first === 'cache') {
        const hit = await find(SAVED, s.key);
        if (hit) return hit;
        return fetch(req);
      }
      // PC の MediaShelf が閉じていると、Tailscale の serve は 502 を返す（つながらないのではなく返事が来る）。
      // 5xx も「PC が読めない」とみなして、保存したものを返す（2026-12-02 ユーザー指摘「保存済みなのに作品を読めないと出る」）
      let res;
      try { res = await fetch(req); } catch (err) {
        const hit = await find(SAVED, s.key);
        if (hit) return hit;
        throw err;
      }
      if (res.status >= 500) {
        const hit = await find(SAVED, s.key);
        if (hit) return hit;
      }
      return res;
    })());
    return;
  }
  // 画面のファイル：覚えたものを返し、PC には聞かない。前は起動のたびに約 40 件を確かめに行き、「PC につながるか」の問い合わせが後ろに回っていた（2026-12-29）
  e.respondWith((async () => {
    const key = req.mode === 'navigate' ? './' : req;
    const hit = await find(SHELL, key, { ignoreSearch: req.mode === 'navigate' });
    if (hit) return hit;
    try {
      const res = await fetch(req);
      if (res.ok) { const copy = res.clone(); e.waitUntil(caches.open(SHELL).then((c) => c.put(key, copy))); }
      return res;
    } catch { /* 下へ */ }
    return new Response('つながっていません', { status: 503, headers: { 'Content-Type': 'text/plain; charset=utf-8' } });
  })());
});
