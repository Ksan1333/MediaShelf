// 集める・作るの結果を、頼んだ端末に送る（2026-12-17 ユーザー希望「集めるや作るは PC の中で実行する形式で、その結果をスマホに送る」）。
// この端末から頼んだ分を覚えておき、PC でできあがったら、オフライン保存の並びに足す。iOS の Web は裏で動けないので、画面を開いている間だけ。
// モバイル通信では送らない（家か、「今は Wi-Fi」を押したときだけ）。
import { net, store } from './api.js';
import { desk, findWorks, readPages } from './desk.js';
import { toast } from './files.js';
import { enqueue, enqueueMedia, offlineSupported, queue, saved } from './offline.js';
import { onShelf } from './saved.js';

const DAY = 864e5;
const wanted = () => store.get('wanted', []).filter((w) => Date.now() - w.asked < DAY);   // 1 日たっても届かないものは、あきらめる
const keep = (list) => store.set('wanted', list);
const same = (a, b) => a.type === b.type && a.source === b.source && a.id === b.id;
export const deliver = { get on() { return store.get('deliver', true); }, set on(v) { store.set('deliver', v); } };

/** 設定・集める・作るの画面に出す切り替え */
export const deliverRow = () => (offlineSupported ? `<div class="list" style="margin-top:16px"><button type="button" class="item" style="width:100%;text-align:left" data-deliver role="switch" aria-checked="${deliver.on}"><span class="grow">できたものを、この端末にも保存</span><span class="val">${deliver.on ? 'オン' : 'オフ'}</span></button></div>
  <p class="note" style="margin:8px 4px 0">この端末から頼んだものだけを、家の Wi-Fi にいて、この画面を開いている間に保存します。</p>` : '');
export function bindDeliver(root) {
  root.querySelector('[data-deliver]')?.addEventListener('click', (e) => {
    deliver.on = !deliver.on;
    e.currentTarget.setAttribute('aria-checked', deliver.on);
    e.currentTarget.querySelector('.val').textContent = deliver.on ? 'オン' : 'オフ';
    plan(500);
  });
}

/** 頼んだ：{ type: 'create', at }（at は PC の時計）か { type: 'collect', source, id } */
export function want(item) {
  if (!deliver.on || !offlineSupported) return;
  const old = wanted(), before = old.find((w) => same(w, item));
  // 作るは、まだ受け取っていない前の分があれば、その時刻から受け取る
  keep([...old.filter((w) => w !== before), { ...item, ...(item.type === 'create' ? { at: Math.min(item.at, before?.at ?? item.at) } : {}), asked: Date.now() }]);
  plan(8000);
}
export function unwant(source, id) { keep(wanted().filter((w) => w.type !== 'collect' || w.source !== source || w.id !== id)); }

let timer = 0, checking = false;
function plan(ms) { clearTimeout(timer); if (wanted().length) timer = setTimeout(check, ms); }
export const startDelivery = () => plan(3000);

let told = '';   // 同じ理由を、聞くたびに知らせない
/** 受け取れなかったものがあれば false（次に聞いたときに、残りを受け取る） */
async function take(items) {
  let n = 0;
  for (const w of items) {
    if (!w.file || saved.has(w.id) || queue.get(w.id)) continue;
    try { if (w.kind === 'manga' && await onShelf(w)) { await enqueue(w); n++; } else if (await enqueueMedia(w, { light: w.kind === 'audio' })) n++; } catch (e) { if (e.message !== told) toast(told = e.message); return false; }   // 上限など：次も同じ理由で入らない
  }
  if (n) told = '';
  if (n) toast(`PC でできた ${n} 件を、この端末に保存します。`);
  return true;
}

async function check() {
  if (checking) return;
  checking = true;
  const done = [];
  try {
    if (!deliver.on || document.visibilityState !== 'visible' || !net.canUseDesk || (net.place !== 'home' && !net.wifiHere)) return;
    const list = wanted(), made = list.find((w) => w.type === 'create'), asked = list.filter((w) => w.type === 'collect');
    if (made) {
      const now = await desk('create');
      const all = await take((await readPages('create-results', { since: made.at }, { want: Infinity })).items);   // 一度に届くのは 60 件まで
      // 準備・生成・予約が残っていなければ、受け取り終わり（始まった直後の空きを終わりと間違えないよう、少し待つ）
      if (all && !now.run.active && !now.queue && Date.now() - made.asked > 15000) done.push(made);
    }
    if (asked.length) {
      const jobs = await desk('jobs');
      const arrived = [...jobs.arrived], since = Math.min(...asked.map((w) => w.asked)) - 36e5;   // PC の時計とのずれは 1 時間まで見る
      // 届いた一覧は新しい順に 60 件ずつ。まとめて頼むと、先に届いたものが 2 つ目から後ろへ回る
      for (let r = jobs; r.arrived.length && arrived.length < r.total && new Date(r.arrived.at(-1).at) > since && asked.some((w) => !arrived.some((a) => a.source === w.source && a.id === w.id));) {
        r = await desk('jobs', { offset: arrived.length });
        arrived.push(...r.arrived);
      }
      const got = asked.map((w) => [w, arrived.find((a) => a.source === w.source && a.id === w.id)?.work]).filter(([, work]) => work);
      const all = !got.length || await take(await findWorks(got.map(([, work]) => work)));
      done.push(...(all ? got.map(([w]) => w) : []), ...asked.filter((w) => jobs.problems.some((j) => j.source === w.source && j.id === w.id)));
    }
  } catch { /* 次に聞いたときに */ } finally {
    // 聞いている間に頼み直されたものは残す
    keep(wanted().filter((w) => !done.some((d) => same(d, w) && d.asked === w.asked)));
    checking = false;
    plan(20000);
  }
}
document.addEventListener('visibilitychange', () => { if (document.visibilityState === 'visible') plan(1500); });
