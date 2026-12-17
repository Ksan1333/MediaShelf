// MediaShelf Go の Service Worker（設計書 8.2）。
// - 画面のファイルは覚えておき、つながらなくても開けるようにする（覚えたものをすぐ返し、裏で新しくする）
// - 保存した作品のページ・表紙は、PC に聞かずに保存したものを返す（家でもデータを使わない）
// - 保存した作品の情報（作品・ページの一覧）は、PC に聞いてだめなら保存したものを返す
// 保存は js/offline.js が「msgo-saved」に /saved/<作品 ID>/... の名前で入れる。
// - コミケモードのカットと作品の絵も、js/comike-data.js が「msgo-comike」に API の道のまま入れたものを先に返す（会場で電波がなくても見られるように）
const SHELL = 'msgo-shell-v11';
const SAVED = 'msgo-saved';
const COMIKE = 'msgo-comike';
const SHELL_FILES = ['./', 'index.html', 'app.css', 'js/main.js', 'js/api.js', 'js/reader.js', 'js/icons.js', 'js/offline.js', 'js/files.js', 'js/sha256.js', 'js/scrollbar.js',
  'js/lazy.js', 'js/desk.js', 'js/desk-collect.js', 'js/comike.js', 'js/comike-data.js', 'js/comike-map.js',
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

self.addEventListener('fetch', (e) => {
  const req = e.request;
  if (req.method !== 'GET') return;
  const url = new URL(req.url);
  if (url.origin !== self.location.origin) return;
  const path = url.pathname;
  if (/^\/api\/comike\/circles\/\d+\/(cut|works\/[0-9a-f]+)$/.test(path)) {
    e.respondWith((async () => (await (await caches.open(COMIKE)).match(path + url.search)) ?? fetch(req))());
    return;
  }
  if (path.startsWith('/api/')) {
    const s = savedKey(decodeURIComponent(path).replace(/\/api\/shelf\/works\/([^/]+)/, (_, id) => `/api/shelf/works/${encodeURIComponent(id)}`));
    if (!s) return;
    e.respondWith((async () => {
      const cache = await caches.open(SAVED);
      if (s.first === 'cache') {
        const hit = await cache.match(s.key);
        if (hit) return hit;
        return fetch(req);
      }
      // PC の MediaShelf が閉じていると、Tailscale の serve は 502 を返す（つながらないのではなく返事が来る）。
      // 5xx も「PC が読めない」とみなして、保存したものを返す（2026-12-02 ユーザー指摘「保存済みなのに作品を読めないと出る」）
      let res;
      try { res = await fetch(req); } catch (err) {
        const hit = await cache.match(s.key);
        if (hit) return hit;
        throw err;
      }
      if (res.status >= 500) {
        const hit = await cache.match(s.key);
        if (hit) return hit;
      }
      return res;
    })());
    return;
  }
  // 画面のファイル：覚えたものを先に返し、裏で新しくする（次に開いたときに新しい版になる）
  e.respondWith((async () => {
    const cache = await caches.open(SHELL);
    const key = req.mode === 'navigate' ? './' : req;
    const hit = await cache.match(key, { ignoreSearch: req.mode === 'navigate' });
    const fresh = fetch(req).then((res) => { if (res.ok) cache.put(key, res.clone()); return res; }).catch(() => null);
    if (hit) { e.waitUntil(fresh); return hit; }
    return (await fresh) ?? new Response('つながっていません', { status: 503, headers: { 'Content-Type': 'text/plain; charset=utf-8' } });
  })());
});
