// 画面の道（2026-12-18 ユーザー希望「前の画面に戻るというより、親の画面に戻したい」）。
// 履歴をいつも「いちばん上の画面 → … → 今の画面」の親子の並びに保つ。こうすると、iPhone の端からのスワイプ・画面の ←・ブラウザーの戻るが、どれも親へ戻る。
// いちばん上の画面には戻る先がないので、右へ払う操作をサイドバーに使える（drawer.js）。
// 履歴の 1 つ 1 つに { n: 何番目か, trail: いちばん上から自分までのアドレス } を付けて覚える。
const norm = (hash) => hash || '#/gallery';
let steps = 0, trail = [], swapped = null, moving = false;

/** その画面の親たち（いちばん上から）。空なら、いちばん上の画面。t は前の画面までの道 */
function parentsOf(hash, t, { soleRoot, workFrom }) {
  const [path, query = ''] = hash.slice(2).split('?');
  const parts = path.split('/').filter(Boolean), q = new URLSearchParams(query), last = t.at(-1) ?? '';
  switch (parts[0] ?? 'gallery') {
    case 'gallery': {
      if (q.has('q')) return ['#/gallery'];
      const m = q.get('m');
      if (!m) return [];
      const top = `#/gallery?${new URLSearchParams({ m })}`;
      if (q.has('f')) return last === top || last.startsWith(`${top}&`) ? t : ['#/gallery', top];   // 漫画の棚の親は、たどった道から
      if (!q.get('r')) return ['#/gallery'];
      const names = (q.get('p') ?? '').split('\\');
      return ['#/gallery', top, ...names.slice(1).map((_, i) => `#/gallery?${new URLSearchParams({ m, r: q.get('r'), p: names.slice(0, i + 1).join('\\') })}`)];
    }
    case 'authors': return q.has('a') ? ['#/authors'] : [];
    case 'collections': return q.has('c') ? ['#/collections'] : [];
    case 'saved': return parts[1] ? ['#/saved'] : [];
    case 'comike': return !parts[1] ? [] : last.startsWith('#/comike') ? t : ['#/comike'];
    case 'guide': return parts[1] ? ['#/guide'] : [];
    case 'desk': return parts[1] === 'site' ? ['#/desk/collect'] : [];
    case 'files': {
      if (last.startsWith('#/files') && last.includes('?q=') && !q.has('q')) return t;   // 探した結果から開いたものは、結果へ戻る
      const from = workFrom(Number(parts[1]));   // フォルダーの作品：開く前にいた一覧
      const i = from ? t.indexOf(from) : -1;
      const list = from ? (i >= 0 ? t.slice(0, i + 1) : [...parentsOf(from, [], { soleRoot, workFrom: () => null }), from]) : ['#/files'];
      for (let k = 2; k <= parts.length - (q.has('q') ? 0 : 1); k++) if (from || k > 2 || Number(parts[1]) !== soleRoot()) list.push(`#/${parts.slice(0, k).join('/')}`);
      return list;
    }
    case 'series': case 'vols': return t.length ? t : ['#/gallery'];
    case 'work': case 'read': case 'resume': {   // 隣の巻へ移っても、親は一覧のまま
      const list = last.startsWith(`#/${parts[0]}`) ? t.slice(0, -1) : t;
      return list.length ? list : ['#/gallery'];
    }
    default: return [];
  }
}
/** 公開フォルダーが 1 つだけのときは、#/files がその中を出しているので、同じ画面とみなす */
const alias = (hash, soleRoot) => (soleRoot() && hash === `#/files/${soleRoot()}` ? '#/files' : hash);

const stamp = (n, list) => ({ n, trail: list.slice(0, n) });
/** 履歴を動かし終えるのを待つ。同じアドレスへ動くときは hashchange が来ないので popstate を待つ。どちらも来なければ、少しで切り上げる */
const move = (by, to) => new Promise((done) => {
  const sign = norm(location.hash) === to ? 'popstate' : 'hashchange';
  const end = () => { clearTimeout(timer); window.removeEventListener(sign, end); done(); };
  const timer = setTimeout(end, 400);
  window.addEventListener(sign, end);
  history.go(by);
});

/** 画面が変わったときに呼ぶ。履歴を親子の並びに直す。直すのに時間がかかるときだけ Promise を返す */
export function settleTrail(env) {
  const state = history.state;
  if (state?.trail) { ({ n: steps, trail } = state); swapped = null; return null; }   // 戻った・読み直した
  const at = state?.n ?? swapped ?? steps + 1, before = trail.slice(0, at - 1), hash = alias(norm(location.hash), env.soleRoot);
  swapped = null;
  const parents = parentsOf(hash, before.filter(Boolean), env), seen = parents.indexOf(hash);
  const list = seen >= 0 ? parents.slice(0, seen + 1) : [...parents, hash];
  let same = 0;
  while (same < list.length && same < before.length && list[same] === before[same]) same++;
  const write = (from) => {
    history.replaceState(stamp(from, list), '', list[from - 1]);
    for (let n = from + 1; n <= list.length; n++) history.pushState(stamp(n, list), '', list[n - 1]);
    [steps, trail] = [list.length, list];
  };
  const from = same === at - 1 && list.length >= at ? at : Math.min(Math.max(1, same), list.length);
  if (from === at) { write(at); return null; }
  moving = true;
  return move(from - at, before[from - 1]).then(() => { write(from); moving = false; });
}
export const isMoving = () => moving;
window.addEventListener('popstate', (e) => { if (!moving && e.state?.trail) ({ n: steps, trail } = e.state); });

/** 今の画面のまま、アドレスだけを変える（探す言葉・配置図のホールなど。戻ってきたときに同じ所から始める） */
export function rename(hash) {
  trail = [...trail.slice(0, -1), hash];
  history.replaceState({ ...history.state, trail }, '', hash);
}
/** 今の画面の上に、アドレスの変わらないもの（写真・動画のビューア）を重ねる。戻ると閉じる */
export function pushOver(state) {
  [steps, trail] = [steps + 1, [...trail, null]];
  history.pushState({ ...state, n: steps, trail }, '');
}
/** 今の画面を履歴に残さずに移る。もう同じ画面なら false */
export function swapTo(hash) {
  if (norm(location.hash) === norm(hash)) return;
  swapped = steps;
  location.replace(hash);
}
/** 親の画面へ戻る。直接開かれていて親が履歴になければ fallback へ */
export function goBack(fallback) { if (steps > 1) history.back(); else swapTo(fallback); }
/** 道の途中の画面（パンくず）へ戻る */
export function goUpTo(hash, env) {
  const i = trail.indexOf(alias(hash, env.soleRoot));
  if (i >= 0 && i + 1 < steps) history.go(i + 1 - steps); else swapTo(hash);
}
