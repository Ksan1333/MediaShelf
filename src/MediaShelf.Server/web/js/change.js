// PC の作品を変える操作（一覧は desk.js、漫画の棚は main.js）。どれも PC の MediaShelf 本体がする。
// 一覧から出る操作（ごみ箱へ・移す・確認済みなど）は、押したその場で外し、PC へは裏で、押した順に頼む。「元に戻す」も、すぐ元の位置に出す
// （2026-12-31 ユーザー指摘「削除したり移動したり、キャンセルしたときにすぐに一覧やギャラリーに反映されない」。前は、PC が終えてから全部を読み直していた）。
// できなかったら、元の位置に戻して理由を出す。頼みごとには番号（ticket）を付ける：返事が届かずに頼み直しても PC は 2 回せず、終わったかと「元に戻す」は番号で聞ける。
// 一覧へは、msgo:works の知らせで伝える：leave（外す）・back（戻す）・over（PC が終えた）・renew（全部終わったので、裏で読み直す）。
import { reconnect } from './api.js';
import { desk, say } from './desk.js';
import { ask } from './main.js';

const sleep = (ms) => new Promise((r) => setTimeout(r, ms));
const jobs = [];             // この端末からした操作（押した順。「元に戻す」で、あとのものから戻す）
const gone = new Map();      // 外した作品の ID → その操作（PC が終えるまで。途中で読み直しても出さない）
export const coming = new Set();   // 戻している操作（PC が終えるまで。途中で読み直しても消さない）
let line = Promise.resolve();      // PC に届くまでを、押した順に 1 つずつ
let waiting = 0;             // PC がまだ終えていない数
export const isGone = (id) => gone.has(id);
const tell = (kind, job = null) => window.dispatchEvent(new CustomEvent('msgo:works', { detail: { kind, job } }));

/** 番号を付けて頼む。arrived は PC に届いたら、result は終わったら（できなければ投げる）。順番が来る前に job をやめていたら、頼まない */
function send(op, args, job = null) {
  const sent = { ticket: `${Date.now().toString(36)}-${Math.random().toString(36).slice(2)}`, started: false };
  sent.arrived = line.then(() => {
    if (job?.undone) return { message: '' };
    sent.started = true;
    return knock(op, { ...args, ticket: sent.ticket });
  });
  line = sent.arrived.catch(() => { /* 次の操作は続ける */ });
  sent.result = sent.arrived.then((r) => (r.running ? finish(sent.ticket) : r));
  sent.result.catch(() => { /* 見る側が受ける */ });
  return sent;
}

/** 電波が切れて返事が届かなかっただけかもしれないので、同じ番号で頼み直す */
const isCut = (e) => !e.status && (e instanceof TypeError || e instanceof SyntaxError);
/** つなぎ直す。つながったら、「つながっていません」と出ている画面を描き直す（main.js） */
const rejoin = async () => { if (await reconnect().catch(() => false)) window.dispatchEvent(new Event('msgo:net')); };
async function knock(op, args) {
  for (let n = 0; ; n++) {
    try { return await desk(op, args); } catch (e) {
      if (!isCut(e) || n === 3) throw e;
      await sleep(1000 * 2 ** n);
      await rejoin();
    }
  }
}

/** 長い操作（別のドライブへの移動など）が終わるまで、様子を聞く。1 分つながらなければ、あきらめる（PC では続いている） */
async function finish(ticket) {
  for (let missed = 0, n = 0; ; n++) {
    await sleep(n < 10 ? 1000 : 2000);
    let s;
    try { s = await desk('status', { ticket }); missed = 0; } catch (e) {
      if (e.status === 401) throw e;
      if (++missed >= 30) throw Object.assign(new Error('PC につながらなくなりました。頼んだ操作は、PC で続いています。'), { lost: true });
      await rejoin();
      continue;
    }
    if (!s.known) throw Object.assign(new Error('PC の MediaShelf が開き直されました。できたかは、一覧で確かめてください。'), { lost: true });
    if (!s.done) continue;
    if (!s.ok) throw Object.assign(new Error(s.message), { status: 409 });
    return s;
  }
}

const failed = (e) => (e.lost ? say(e.message) : ask({ title: 'できませんでした', body: isCut(e) ? 'PC につながりませんでした。つながってから、もう一度してください。' : e.message, cancel: '閉じる' }));

/** 一覧からは出ない操作（お気に入り・タグなど）。終わったら after。できたら true */
export async function change(op, args, after) {
  const { arrived, result } = send(op, args);
  arrived.then((r) => { if (r.running) say(r.message); }, () => { /* result が投げる */ });
  let r;
  try { r = await result; } catch (e) { failed(e); return false; }
  say(r.message, r.undo ? { label: '元に戻す', run: () => { undo(r.undo, after); } } : null);
  after?.();
  return true;
}
export const undo = (label, after) => change('undo', { label }, after);

const UNDO = '元に戻す';
const release = (job) => { for (const id of job.ids) if (gone.get(id) === job) gone.delete(id); };
const forget = (job) => { const i = jobs.indexOf(job); if (i >= 0) jobs.splice(i, 1); };
const settled = () => { if (--waiting === 0) tell('renew'); };

/** 一覧から外して、裏で PC に頼む。doing は頼んでいる間の知らせ、label は「元に戻す」に添える文（どちらも PC の書き方に合わせる） */
export function take(works, op, args, doing, label) {
  const job = { works, ids: new Set(works.map((w) => w.id)), op, label, undo: null, over: false, undone: false };
  for (const id of job.ids) gone.set(id, job);
  jobs.push(job);
  if (jobs.length > 50) jobs.shift();
  tell('leave', job);
  const note = say(`${doing}…`, { label: UNDO, run: () => { bring(job); } });
  job.sent = send(op, args, job);
  waiting++;
  watch(job, note).finally(settled);
}
async function watch(job, note) {
  try {
    const r = await job.sent.result;
    job.over = true;
    job.undo = r.undo ?? null;
    if (job.undone) return;
    release(job);
    note.change(r.message, job.undo || job.op === 'reviewed');
    tell('over', job);
  } catch (e) {
    forget(job);
    if (job.undone) return;   // もう戻してある
    release(job);
    note.close();
    if (!e.lost) tell('back', job);
    failed(e);
  }
}

/** 外した作品を元の位置に戻して、裏で PC に頼む */
export function bring(job) {
  if (job.undone) return;
  job.undone = true;
  forget(job);
  release(job);
  coming.add(job);
  tell('back', job);
  const note = say('元に戻しています…');
  waiting++;
  reverse(job).then((r) => { note.change(r?.message || '元に戻しました'); }, (e) => { note.close(); failed(e); })
    .finally(() => { coming.delete(job); settled(); });
}
async function reverse(job) {
  if (!job.sent.started) return null;   // まだ頼んでいない（send が頼まずに済ませる）
  try { await job.sent.arrived; } catch { return null; }   // できていなかった
  if (job.op !== 'reviewed') return send('undo', { of: job.sent.ticket }).result;
  await job.sent.result.catch(() => { /* 確かめて、戻す */ });
  return send('unreview', { ids: [...job.ids] }).result;
}

/** 上の「元に戻す」で戻すもの：この端末でいちばんあとにした操作。PC であとからほかの操作をしていれば、PC が覚えているもの（pc はその名前） */
export function nextUndo(pc) {
  const job = jobs.at(-1);
  if (job && (!job.over || job.op === 'reviewed' || job.undo === pc)) return { label: job.label, job };
  return pc ? { label: pc } : null;
}
