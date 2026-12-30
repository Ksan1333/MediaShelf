// 端末の保存場所（Cache Storage）から読む（2026-12-27 ユーザー指摘「本当にオフラインだと画像が読み込まれないし、読み込みが遅い。保存済みなのに」）。
// iPhone のブラウザー（WebKit）は、使い終わった保存場所を閉じ、次に開くと、入っているものの名前を全部読み直す（入れた数だけ遅い）。
// 閉じるのと開くのが重なると、入っているのに「ない」と答える。電波があると PC から取り直すので気付かず、つながらないときだけ絵が欠ける。
// そこで、1 度開いたら持ったままにし、見つからなければ開き直してもう一度だけ探す（sw.js の find も同じ）。

const held = new Map();
/** 開いて、持ったままにする */
export async function hold(name) { try { if (!held.has(name)) held.set(name, await caches.open(name)); } catch { /* 使うときに、また開く */ } }

/** 入っているもの。なければ undefined */
export async function find(name, key) {
  const old = held.get(name);
  try { const hit = await old?.match(key); if (hit) return hit; } catch { /* 閉じられていた */ }
  const cache = await caches.open(name), hit = await cache.match(key);
  if (hit || !old) held.set(name, cache);
  return hit;
}
/** 入っているものの名前（API の道）を全部 */
export async function namesIn(name) {
  await hold(name);
  let list = [];
  for (let i = 0; i < 2 && !list.length; i++) list = await (await caches.open(name)).keys();
  return list.map((r) => { const u = new URL(r.url); return u.pathname + u.search; });
}

// ---------- 絵 ----------
/** 絵のアドレスから、[保存場所, 名前]（sw.js と同じ決まり）。端末に入れることのない絵なら null */
function placeOf(src) {
  const u = new URL(src, location.href), p = u.pathname;
  if (u.origin !== location.origin) return null;
  if (/^\/api\/comike\/(circles|faces)\//.test(p)) return ['msgo-comike', p + u.search];
  if (p.startsWith('/api/guide/pictures/')) return ['msgo-guide', p];
  if (p === '/api/desk/thumb') return ['msgo-saved', `/saved/${encodeURIComponent(u.searchParams.get('id') ?? '')}/thumb`];
  if (/^\/saved\/[^/]+\/(thumb|f\/\d+)$/.test(p)) return ['msgo-saved', p.endsWith('/thumb') ? p : `${p}/0`];   // 8 MB までの絵は、かけら 1 つ
  const m = /^\/api\/shelf\/works\/([^/]+)\/(?:thumb|pages\/(\d+))$/.exec(p);
  return m && ['msgo-saved', `/saved/${encodeURIComponent(decodeURIComponent(m[1]))}/${m[2] ? `page/${m[2]}` : 'thumb'}`];
}
// 絵が出なかったら、Service Worker を通さずに保存場所から直接読んでみる。それでもなければ、もとの「読めなかった」に戻す
const tried = new WeakMap();
document.addEventListener('error', async (e) => {
  const img = e.target, src = img instanceof HTMLImageElement ? img.getAttribute('src') : '';
  const place = src && tried.get(img) !== src && typeof caches !== 'undefined' ? placeOf(src) : null;
  if (!place) return;
  e.stopImmediatePropagation();
  tried.set(img, src);
  const blob = await find(...place).then((r) => r?.blob()).catch(() => null);
  if (img.getAttribute('src') !== src) return;   // もう別の絵になった
  if (!blob?.size) { img.dispatchEvent(new Event('error')); return; }
  const url = URL.createObjectURL(blob);
  img.addEventListener('load', () => URL.revokeObjectURL(url), { once: true });
  img.src = url;
}, true);
