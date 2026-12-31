// 前の版が Cache Storage に入れたものを、今の保存場所（box.js）へ移す。移し終えたら、前の保存場所は消す（残っている間は、iPhone で開くのが遅い。わけは box.js）。
// 1 件ずつ「写してから消す」ので、途中で閉じても、どちらかにはある。読むほうは、なければ前の保存場所も見る（box.js の find）。残りは、次に開いたときに続ける。
import { box, find, oldNamesIn, putIn } from './kept.js';
import { offlineSupported, piecesOf, resave, saved } from './offline.js';

const SAVED = 'msgo-saved', NAMES = '/comike/names';   // NAMES：前の版が、即売会の分の名前をまとめておいた所
/** 移し終えていない作品の数（保存済みの画面に出す） */
export const moving = { left: 0 };
const tell = () => window.dispatchEvent(new CustomEvent('msgo:offline'));

/** いくつか並べて片付ける */
const lanes = (list, n, work) => { const rest = [...list]; return Promise.all(Array.from({ length: n }, async () => { while (rest.length) await work(rest.shift()); })); };
/** 2 つの画面で同時に移さない（もう 1 つが移している間は、何もしない） */
const alone = (work) => (navigator.locks ? navigator.locks.request('msgo-move', { ifAvailable: true }, (lock) => (lock ? work() : null)) : work());
const dropOld = async (name) => { await caches.delete(name); box.forgetOld(); };

/** 1 件を写してから、前の場所のものを消す。前の場所になければ、何もしない */
async function moveOne(cache, place, key) {
  if (!(await box.headOf(place, key))) {
    const res = await cache.match(key);
    if (!res) return;
    await putIn(place, key, res, Object.fromEntries(['X-Size', 'X-Type', 'X-Stamp'].filter((n) => res.headers.has(n)).map((n) => [n, res.headers.get(n)])));
  }
  await cache.delete(key);
}

/** 即売会とお役立ち情報（作品より数が少ないので、先に） */
async function moveLists() {
  for (const place of ['msgo-comike', 'msgo-guide']) {
    if (!(await box.oldNames()).has(place)) continue;
    const cache = await caches.open(place), go = (key) => moveOne(cache, place, key);
    // 名前を全部聞くのは遅いので、前の版の覚え書きから先に移し、残りだけを聞く
    await lanes(await cache.match(NAMES).then((r) => r?.json()).catch(() => null) ?? [], 4, go);
    await lanes((await oldNamesIn(place)).filter((key) => key !== NAMES), 4, go);
    await dropOld(place);
  }
}

const baseOf = (m) => `/saved/${encodeURIComponent(m.id)}`;
/** 作品に要るもののうち、まだ今の場所にないもの */
async function lacking(m) {
  const base = baseOf(m), read = async (kind) => { try { return await (await find(SAVED, `${base}/${kind}`))?.json() ?? null; } catch { return null; } };
  const files = await read('files'), pages = files ? null : await read('pages');
  const names = files ? [...piecesOf(files), ...files.filter((f) => f.sub).map((f) => `s/${f.i}`)] : Array.from({ length: pages?.count ?? m.pages ?? 0 }, (_, n) => `page/${n}`);
  const have = new Set(await box.keys(SAVED, encodeURIComponent(m.id))), out = names.filter((n) => !have.has(n));
  for (const kind of files ? ['files'] : ['pages', 'work']) if (!(await box.headOf(SAVED, `${base}/${kind}`))) out.unshift(kind);
  return out;
}
async function moveWork(cache, m) {
  const base = baseOf(m), names = await lacking(m);
  // 「端末にある」の印になる一覧を先に移す：移している間も、まだのページは前の場所から読める
  for (const kind of ['thumb', 'work', 'pages', 'files']) await moveOne(cache, SAVED, `${base}/${kind}`);
  await lanes(names, 3, async (name) => { if (saved.has(m.id)) await moveOne(cache, SAVED, `${base}/${name}`); });
  if (!saved.has(m.id)) { await box.dropWork(encodeURIComponent(m.id)); return true; }   // 移している間に、端末から消した
  return !(await lacking(m)).length;
}
async function moveWorks() {
  if (!(await box.oldNames()).has(SAVED)) return;
  const cache = await caches.open(SAVED), list = saved.list(), holes = [];
  moving.left = list.length;
  tell();
  try { for (const m of list) { if (saved.has(m.id) && !(await moveWork(cache, m))) holes.push(m); moving.left--; tell(); } } finally { moving.left = 0; tell(); }
  // iPhone は、閉じかけのときなどに、あるものを「ない」と答えることがある。残ったものの名前を聞いて、もう一度探す（もう数が少ないので、すぐ終わる）
  const rest = holes.length ? await oldNamesIn(SAVED) : [];
  for (const m of holes) {
    for (const key of rest.filter((k) => k.startsWith(`${baseOf(m)}/`))) await moveOne(cache, SAVED, key);
    if (saved.has(m.id) && (await lacking(m)).length) resave(m);   // 本当に欠けていた：PC から取り直す
  }
  await dropOld(SAVED);   // 保存の途中だった分は捨てる（続きは、始めから取る）
}

let lists = null, all = null;
/** 即売会とお役立ち情報の分を移し終えるまで待つ */
export const moved = () => (lists ??= (offlineSupported ? alone(moveLists) : Promise.resolve()).catch(() => { lists = null; }));
/** 全部を移す（画面を出したあと、裏で）。空きが足りないなどで止まったら、次に開いたときに続ける */
export const moveOld = () => (all ??= moved().then(() => offlineSupported && alone(async () => {
  await moveWorks();
  for (const name of await box.oldNames()) if (name === 'msgo-media' || name.startsWith('msgo-shell-')) await dropOld(name);
})).catch(() => { all = null; }));
