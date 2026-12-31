// 端末の保存場所から読む（場所の決まりは box.js。Service Worker と同じものを使う）。
// 端末に入れたものは、電波があると PC から取り直せてしまうので、読めなくなっていても気付かない（2026-12-27 ユーザー指摘「本当にオフラインだと画像が読み込まれないし、読み込みが遅い。保存済みなのに」）。
import './box.js';

export const box = self.msgoBox;
/** 入っているもの（Response）。なければ undefined */
export const { find } = box;
const pathOf = (r) => { const u = new URL(r.url); return u.pathname + u.search; };
/** 前の版の保存場所に入っているものの名前 */
export async function oldNamesIn(place) {
  if (!(await box.oldNames()).has(place)) return [];
  return (await (await caches.open(place)).keys()).map(pathOf);
}
/** 入っているものの名前（API の道）を全部。移している途中なら、前の版の保存場所の分も */
export const namesIn = async (place) => [...new Set([...await box.keys(place), ...await oldNamesIn(place)])];
/** 入れる。中身は Response（PC の返事）か、文字や JSON にするもの */
export async function putIn(place, key, what, head = {}) {
  const res = what instanceof Response ? what : new Response(typeof what === 'string' ? what : JSON.stringify(what), { headers: { 'Content-Type': 'application/json' } });
  await box.put(place, key, await res.arrayBuffer(), { 'Content-Type': res.headers.get('Content-Type') ?? '', ...head });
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
  const place = src && tried.get(img) !== src && window.isSecureContext ? placeOf(src) : null;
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
