// 即売会のデータ（コミケモードとして作り、2026-12-23 にコミティア・例大祭などほかの催しも。回は ?event= で分ける。2026-12-16 ユーザー希望「MediaShelfGOでもコミケモードを使いたい」）：PC から読む・端末に保存する・変えたことをあとから送る。
// - 一覧・すべてのサークル・配置図・カット・作品の絵を、端末の保存場所（box.js）の「msgo-comike」に API の道のまま入れる（絵は sw.js が返す）。会場で電波がなくても見られる
// - 印（◎○△）・メモ・登録した URL と絵は、まず端末で変えて並びに入れ、つながったときに PC へ送る。小さいので、外出先でもモバイル通信で送る
import { after, net, reconnect, request, store } from './api.js';
import { box, find, namesIn, putIn } from './kept.js';
import { moved } from './moveold.js';
import { offlineSupported } from './offline.js';

const CACHE = 'msgo-comike';

export const comike = {
  board: null,        // 1 回分のお気に入りと作者別の人（circles の並びは 日 → ホール → 場所）
  byId: new Map(),
  all: null,          // すべてのサークル（約 3 万。{ version, rows }）
  files: new Set(),   // 端末に保存してある API の道
  saving: null,       // 保存の進み具合 { done, total }
  lost: new Set(),    // 保存してあるはずなのに、端末から読めなかった絵（次に保存するとき取り直す）
  why: '',            // 読めなかったわけ
};
/** PC に即売会のデータがあるか（つながらないときは、前に聞いた答え） */
export const hasComike = () => store.get('comike', false);
/** 端末に保存したときの記録（回ごと）{ [回]: { at, missed, pictures } }。前の版は、最後に保存した 1 回分 { event, … } だけ */
const savedEvents = () => { const s = store.get('comike.saved', null); return s?.event ? { [s.event]: s } : s ?? {}; };
/** 見ている回の記録（保存していなければ null） */
export const savedInfo = () => savedEvents()[comike.board?.event] ?? null;
/** 端末に保存してある回（保存済みの画面に並べる） */
export const savedList = () => Object.entries(savedEvents()).map(([id, s]) => ({ id, title: s.title ?? id, at: s.at })).sort((a, b) => b.at - a.at);
/** 端末から消した回。家で開いても、裏では保存し直さない（「スマホに保存」を押すと外れる） */
const leftOff = () => store.get('comike.off', []);
const isOff = (event) => leftOff().includes(event);
const setOff = (event, off) => store.set('comike.off', [...leftOff().filter((e) => e !== event), ...(off ? [event] : [])]);
/** 今日（この端末の日付） */
export const todayText = () => { const d = new Date(); return `${d.getFullYear()}-${String(d.getMonth() + 1).padStart(2, '0')}-${String(d.getDate()).padStart(2, '0')}`; };
/** 今日が開催日か（前に読んだ一覧の日付から） */
export const comikeToday = () => hasComike() && store.get('comike.days', []).includes(todayText());
const changed = () => window.dispatchEvent(new CustomEvent('msgo:comike'));

/** 見ている回（道に付ける。端末に保存した分も、回ごとに分かれる） */
const eventQuery = () => `event=${encodeURIComponent(comike.board.event)}`;
export const cutUrl = (c) => `/api/comike/circles/${c.id}/cut?v=${encodeURIComponent(c.cut)}&${eventQuery()}`;
/** 作者のアイコン（作者別と同じもの。face は「作者の番号-版」） */
export const faceUrl = (c) => `/api/comike/faces/${c.face.split('-')[0]}?v=${encodeURIComponent(c.face)}&${eventQuery()}`;
export const workUrl = (c, w) => `/api/comike/circles/${c.id}/works/${w.key}?${eventQuery()}`;
/** PC に入れた絵の、道と一覧の名前（shot は「番号-版」）。sample は、前に「サンプル」として分けて入れた絵の置き場所 */
const SHOTS = { menu: ['menus', 'shots'], new: ['new', 'news'], sample: ['samples', 'samples'] };
/** 見せる種類ごとの置き場所。サンプルは新刊に続ける（2026-12-31 ユーザー希望「新刊とサンプルは一緒にして」） */
const PLACES = { menu: ['menu'], new: ['new', 'sample'], cut: ['cut'] };
export const shotUrls = (c, kind) => PLACES[kind].flatMap((place) => urlsAt(c, place));
const urlsAt = (c, kind) => (c[SHOTS[kind][1]] ?? []).map((shot) => `/api/comike/circles/${c.id}/${SHOTS[kind][0]}/${shot.split('-')[0]}?v=${encodeURIComponent(shot)}&${eventQuery()}`);
/** 会場の地図の絵（PC で入れたもの。shot は「番号-版」） */
const venueUrl = (v) => `/api/comike/venue/${v.shot.split('-')[0]}?v=${encodeURIComponent(v.shot)}&${eventQuery()}`;
/** 会場の地図の、この端末で出せる絵 */
export const venuePictures = () => (comike.board?.venue ?? []).map((v) => ({ ...v, src: venueUrl(v) })).filter((v) => canShow(v.src));
/** 一覧の枠に出す小さい絵（お品書きと新刊は、大きく見るための大きい絵なので、いくつも並べると重い） */
export const smallOf = (url) => `${url}&size=400`;
/** この端末で選んで、まだ PC に届いていない絵。中身は「msgo-comike」に、この道で入れてある（sw.js が、保存した絵と同じように返す） */
const minePath = (p) => `/api/comike/circles/${p.id}/${p.kind === 'cut' ? 'cut' : `${SHOTS[p.kind][0]}/0`}?mine=${p.key}&event=${encodeURIComponent(p.event)}`;
const isMine = (path) => path.includes('?mine=');
export const photosOf = (c, kind) => photos.filter((p) => p.id === c.id && PLACES[kind].includes(p.kind) && p.event === comike.board.event).map(minePath);
/** その絵を出してよいか（外出先では、端末に保存したものだけ。PC から読むと決めたら全部） */
export const canShow = (path) => net.canReadComike || comike.files.has(path);

// ---------- 端末への保存 ----------
async function kept(path) {
  if (!offlineSupported) return null;
  try { return await (await find(CACHE, path))?.json() ?? null; } catch { return null; }
}
/** 道に付いている回（回を選ばずに読んだ一覧には、付いていない） */
const eventOf = (path) => new URLSearchParams(path.split('?')[1] ?? '').get('event') ?? '';
async function keep(path, data, event = eventOf(path)) {
  if (!offlineSupported || isOff(event)) return;
  try {
    await putIn(CACHE, path, data);
    if (isOff(event)) await box.remove(CACHE, path); else comike.files.add(path);   // 入れている間に、その回を消した
  } catch { /* 空きがないなど。保存できないだけで、見ることはできる */ }
}
let listed = false;
async function readFiles(exact = false) {
  if (!offlineSupported || (listed && !exact)) return;
  try {
    const names = await namesIn(CACHE);
    if (exact) comike.files.clear();
    for (const path of names) comike.files.add(path);
    listed = true;
  } catch { /* 次に開いたときに、また読む */ }
}
/** 端末の絵を読めなかった：保存していないことにして、次につながったときに取り直す */
export function lostPicture(src) {
  if (!comike.files.delete(src)) return;
  comike.lost.add(src);
  changed();
}

/** 選んだ回（選んでいなければ空。PC が、これから開かれるいちばん近い回を返す） */
const chosen = () => store.get('comike.event', '');
const boardOf = (event) => `/api/comike?event=${encodeURIComponent(event)}`;
const boardPath = () => (chosen() ? boardOf(chosen()) : '/api/comike');
/** 一覧を端末に入れる。回を選ばずに開いた分は、その回の名前でも入れる（ほかの回を見たあと、会場で選び直しても開ける） */
const keepBoardData = (path, data) => { keep(path, data, data.event); if (path !== boardOf(data.event)) keep(boardOf(data.event), data); };
const allPath = (b) => `/api/comike/all?v=${encodeURIComponent(b.dataVersion)}&${eventQuery()}`;
const mapPath = (b, hall) => `/api/comike/map/${hall}?v=${encodeURIComponent(b.dataVersion)}&${eventQuery()}`;

/** ほかの回に切り替える（このあと loadBoard で読む） */
export function chooseEvent(id) {
  store.set('comike.event', id);
  comike.board = comike.all = null;
  comike.byId = new Map();
}

const SOON = 800;   // 保存した一覧があれば、PC の返事をこれより長く待たない
/** 端末に保存した一覧を、PC に聞かずに出す（すぐ見られるように。このあと loadBoard で新しくする） */
export async function loadKept() {
  const path = boardPath(), [data] = await Promise.all([kept(path), readFiles()]);
  if (data && !comike.board && path === boardPath()) take(data);
  return !!comike.board;
}
/** PC に送り終えた変更の、PC の答え（回とサークルごとに最後の 1 つ。回る順の決め方は id が plan）。それより前に頼んだ一覧が、あとから届くことがある */
const sent = new Map();
const wasSent = (event, id, now) => sent.set(`${event} ${id}`, { at: Date.now(), event, id, now });
/** since：この一覧を頼んだ時刻（端末に保存した分は 0）。そのあとに送り終えた変更は、入っていないかもしれないので当て直す */
function take(data, since = 0) {
  comike.board = data;
  comike.byId = new Map(data.circles.map((c) => [c.id, c]));
  store.set('comike.days', data.days.map((d) => d.date));
  for (const { at, event, id, now } of sent.values()) {
    if (event !== data.event || at < since) continue;
    if (id === 'plan') data.plan = now; else if (now.mark || comike.byId.has(id)) putNow({ ...now });
  }
  for (const p of pending) if (p.event === data.event) applyChange(p);
  applyPlan();
}
/** 一覧を読む。PC に聞けるなら聞き、だめなら（まだ何も出していなければ、返事が遅いときも）端末に保存したもの。どちらもなければ false */
export async function loadBoard() {
  await readFiles();
  let data = null, since = Date.now();
  const path = boardPath();
  comike.why = '';
  if (net.canReadComike) {
    let old = null;
    try {
      const asked = request('GET', path.slice('/api/'.length));
      asked.catch(() => { /* 待つのをやめたあとの失敗 */ });
      data = comike.board ? await asked : await Promise.race([asked, after(SOON, null)]) ?? ((old = await kept(path)) ? null : await asked);
    } catch (e) {
      if (path !== boardPath()) return loadBoard();
      comike.why = e.message;
      if (e.status === 404 && chosen()) { chooseEvent(''); return loadBoard(); }   // PC で消した回
    }
    if (path !== boardPath()) return loadBoard();   // 読んでいる間に、ほかの回へ切り替えた
    if (data) keepBoardData(path, data); else { data = old; since = 0; }
  }
  if (!data && !comike.board) { data = await kept(path); since = 0; }
  if (data) take(data, since);
  return !!comike.board;
}

/** すべてのサークル。端末に保存してあればそれを使う。読めなければ null */
export async function loadAll() {
  const b = comike.board;
  if (!b?.allCount) return null;
  if (comike.all?.version === b.dataVersion) return comike.all;
  let data = await kept(allPath(b));
  if (!data && net.canReadComike) {
    data = await request('GET', allPath(b).slice('/api/'.length));
    keep(allPath(b), data);
  }
  if (!data) return null;
  comike.all = {
    version: b.dataVersion,
    rows: data.rows.map(([id, day, hall, place, name, author, genre, adult, x, originals]) => ({
      id, day, hall: data.halls[hall], place, name, author, genre: data.genres[genre], adult: !!adult, x: x || undefined,
      originals: originals?.map((i) => data.originals[i]),
    })),
  };
  return comike.all;
}

const maps = new Map();
export async function loadMap(hall) {
  const b = comike.board;
  if (!b?.dataVersion) return null;
  const path = mapPath(b, hall);
  if (maps.has(path)) return maps.get(path);
  let data = await kept(path);
  if (!data && net.canReadComike) {
    data = await request('GET', path.slice('/api/'.length));
    keep(path, data);
  }
  if (data) maps.set(path, data);
  return data;
}

/** サークル 1 つ。一覧になければ PC に聞き、聞けなければ「すべてのサークル」の 1 行（作品とリンクなし） */
export async function loadCircle(id) {
  if (comike.byId.has(id)) return comike.byId.get(id);
  if (net.canReadComike) {
    try { return await request('GET', `comike/circles/${id}?${eventQuery()}`); } catch (e) { if (e.status === 404) return null; }
  }
  return (await loadAll())?.rows.find((c) => c.id === id) ?? null;
}

/**
 * 会場で見る分の道：一覧・配置図と、絵（小さい絵を先に。途中でやめても一覧は見られる）。
 * 作品の絵は、新刊の代わりに出す 1 枚だけを、PC がもう持っているものから。まだないものまで頼むと、PC が作品のサイトへまとめて取りに行ってしまう。
 */
function wantedOf(b) {
  const lists = [boardPath(), boardOf(b.event)], pics = [], big = (b.venue ?? []).map(venueUrl);
  if (b.allCount) lists.push(allPath(b));
  if (b.dataVersion) for (const h of b.halls) if (h.map !== false) lists.push(mapPath(b, h.id));
  for (const c of b.circles) {
    if (c.face) pics.push(faceUrl(c));
    if (c.cut) pics.push(cutUrl(c));
    if (!shotUrls(c, 'new').length) { const saved = (c.works ?? []).filter((x) => x.saved), w = saved.find((x) => x.shop) ?? saved[0]; if (w) pics.push(workUrl(c, w)); }
    for (const kind of ['menu', 'new']) for (const url of shotUrls(c, kind)) { pics.push(smallOf(url)); big.push(url); }
  }
  return { lists, pics, big };
}
/** まだ端末に保存していない数と、おおよその大きさ（MB。絵 1 枚の大きさは、縮めたあとのふつうの大きさから） */
export function unsaved() {
  const { lists, pics, big } = wantedOf(comike.board), left = (list) => new Set(list.filter((p) => !comike.files.has(p))).size;
  const [l, p, g] = [left(lists), left(pics), left(big)];
  return { lists: l, pics: p + g, listMb: l ? 1.5 : 0, picMb: p * 0.06 + g * 0.4 };
}
let ended = null;   // 保存が終わったら果たされる約束
/**
 * 会場で見る分を端末に保存する（家にいるとき、コミケモードを開くたびに裏で進む。足りない分だけ取る。端末から消した回は、裏では保存しない）。外出先では、読むと決めたときだけ、絵を除いて保存する。
 * how：「スマホに保存」を押したとき。'all' は外出先でも絵まで、'lists' は絵を除いて。
 */
export async function saveForVenue(how = '') {
  const b = comike.board;
  const pictures = how === 'all' || (how !== 'lists' && (net.place === 'home' || net.wifiHere));
  if (!offlineSupported || comike.saving || !b || !net.online || !(how || pictures || net.comikeHere)) return;
  if (how) setOff(b.event, false); else if (isOff(b.event)) return;
  const now = comike.saving = { event: b.event, done: 0, total: 0, stop: false };
  let missed = 0, finish;
  ended = new Promise((ok) => { finish = ok; });
  try {
    await moved();           // 前の版で入れた分を、取り直さない
    await readFiles(true);   // 前に途中で閉じた分も数える
    for (const p of comike.lost) comike.files.delete(p);
    const { lists, pics, big } = wantedOf(b), want = new Set([...lists, ...(pictures ? [...pics, ...big] : [])]);
    const todo = [...want].filter((p) => !comike.files.has(p));
    comike.saving.total = todo.length;
    if (todo.length) changed();
    const worker = async () => {
      for (let p = todo.shift(); p && !now.stop; p = todo.shift()) {
        try {
          const res = await fetch(p, { credentials: 'same-origin' });
          if (!res.ok) throw new Error(String(res.status));
          await putIn(CACHE, p, res);
          comike.files.add(p);
          comike.lost.delete(p);
        } catch {
          missed++;
          if (!navigator.onLine) return;
        }
        comike.saving.done++;
        if (comike.saving.done % (comike.saving.total < 100 ? 1 : 10) === 0) changed();
      }
    };
    await Promise.all([worker(), worker(), worker(), worker()]);
    if (now.stop) return;
    missed += todo.length;   // 電波が切れて、頼まずにやめた分
    // 前の版の一覧・配置図や、お気に入りから外した人の絵は要らない（ほかの回の分は、そのまま残す）
    const other = (p) => { const e = eventOf(p); return !!e && e !== b.event && (b.events ?? []).some((x) => x.id === e); };
    if (pictures) for (const p of [...comike.files]) if (!want.has(p) && !other(p) && !isMine(p)) { await box.remove(CACHE, p); comike.files.delete(p); }
    const before = savedEvents();
    store.set('comike.saved', { ...before, [b.event]: { at: Date.now(), missed, pictures: pictures || !!before[b.event]?.pictures, title: b.title } });
    try { navigator.storage?.persist?.(); } catch { /* 頼めなくても保存はできる */ }
  } catch { missed++; } finally { comike.saving = null; finish(); changed(); }
  if (comike.board && comike.board !== b) await saveForVenue(comike.board.event === b.event ? how : '');   // 保存している間に切り替えた回か、読み直して増えた絵
}

/**
 * その回を端末から消す（2026-12-31 ユーザー希望「保存したコミケ情報をスマホから削除できるようにしたい」）。まだ PC に送っていない印・メモ・絵は残し、つながったときに送る。
 * 「保存してある」の記録は最後に外す（途中で閉じても、一覧に残り、もう一度消せる）。
 */
export async function dropEvent(event) {
  setOff(event, true);   // 先に：消している間に、開いている画面がまた入れない
  if (comike.saving?.event === event) { comike.saving.stop = true; await ended; }
  await moved();
  const waiting = new Set(photos.map(minePath)), names = await namesIn(CACHE), gone = [];
  for (const p of names) if (!waiting.has(p) && (eventOf(p) || (await kept(p))?.event) === event) gone.push(p);
  // ほかの回も、送っていない絵もなければ、保存場所ごと消す（すぐ終わり、空きもすぐ戻る）
  if (gone.length !== names.length || !(await box.drop(CACHE).then(() => true, () => false))) for (let i = 0; i < gone.length; i += 200) await box.remove(CACHE, gone.slice(i, i + 200));
  if ((await box.oldNames()).has(CACHE)) { const old = await caches.open(CACHE); for (const p of gone) await old.delete(p); }   // 前の版の保存場所から、まだ移せていなかった分
  for (const p of gone) { comike.files.delete(p); comike.lost.delete(p); }
  store.set('comike.saved', Object.fromEntries(Object.entries(savedEvents()).filter(([id]) => id !== event)));
  if (comike.board?.event === event && !net.canReadComike) { comike.board = comike.all = null; comike.byId = new Map(); }   // つながらないのに、消したものを出し続けない
  changed();
}

// ---------- 買えた・買えなかった ----------
// お気に入りの buys に、結果を 1 行で覚える（PC の ComikeResult と同じ決まり）：「✓ 買えた 1500円」「✕ 買えなかった」「〒 委託あり」「✕ 委託なし」「✕ 買わない」。あとで手に入ったら、頭に「✓✕」を付ける。
// 前の版で書いた「買うもの」の行も残っていることがある（1 行に 1 つ。PC の ComikeBuys と同じ決まり）。行の終わりの数が値段で、「C109」「vol 3」を値段と読まないよう、「円」も「¥」もない数は 100 から
const BUY = /^(.*?)([\s:¥\\]*)(\d[\d,]*)\s*(円)?\s*(?:[x×✕*]\s*(\d{1,2})\s*[冊個部枚]?)?$/i;
// 行の頭の「✓」は、買えたもの（持ち物では、用意したもの）。「✕」は買えなかったもの、「〒」は委託があるもの（買うものでは、通販で買うもの）、「✓✕」はあとで手に入ったもの
const untick = (line) => line.replace(/^[✓✔☑✕✖✗✘〒〶\uFE0F \u3000]+/, '');
const isBought = (line) => /^[✓✔☑]/.test(line);
const isSoldOut = (line) => /^[✕✖✗✘]/.test(line) && !isMail(line);
const headOf = (line) => line.slice(0, line.length - untick(line).length);
const isMail = (line) => headOf(line).includes('〒');
const isGot = (line) => isBought(line) && /[✕✖✗✘]/.test(headOf(line));
const linesOf = (text) => (text ?? '').split('\n').map((l) => l.trim()).filter(untick);
const RESULT = /^(?:(買えた)(?:[\s　]+(\d[\d,]{0,9})円)?|買えなかった|(委託あり)|(委託なし)|(買わない))$/;
const isResult = (line) => (isBought(line) || /^[✕✖✗✘]/.test(line) || isMail(line)) && RESULT.test(untick(line));
/** 結果。outcome：'bought'・'missed'・''（まだ）、paid：出した金額（入れていなければ null）、consigned：委託の有無（調べていなければ null）、got：あとで手に入った、skip：もう買わないことにした */
const result = (outcome, paid = null, consigned = null, got = false, skip = false) => ({ outcome, paid, consigned, got, skip });
export const NO_RESULT = result('');
/** 結果の行を読む。なければ、前の版で書いた品物の印から読む */
export function resultOf(text) {
  const lines = linesOf(text), line = lines.filter(isResult).at(-1);
  if (!line) {
    const list = lines.map(itemOf), spent = list.reduce((sum, b) => sum + (b.bought ? (b.price ?? 0) * b.count : 0), 0);
    return list.some((b) => b.bought) ? result('bought', spent || null)
      : list.some((b) => b.mail) ? result('missed', null, true, list.every((b) => b.got || !b.mail))
        : list.some((b) => b.soldOut || b.got) ? result('missed', null, null, list.every((b) => !b.soldOut)) : NO_RESULT;
  }
  const [, bought, yen, yes, no, skip] = RESULT.exec(untick(line));
  return bought ? result('bought', yen ? Number(yen.replaceAll(',', '')) : null) : skip ? result('missed', null, null, false, true) : result('missed', null, yes ? true : no ? false : null, isGot(line));
}
/** この結果にした文。前の版で書いた品物の行は残す（結果を外すときは、その行の印も外す） */
export function withResult(text, { outcome, paid, consigned, got, skip }) {
  const line = outcome === 'bought' ? `✓ 買えた${paid === null ? '' : ` ${paid}円`}`
    : outcome && skip ? '✕ 買わない' : outcome ? `${got ? '✓✕' : consigned ? '' : '✕'}${consigned ? '〒 委託あり' : consigned === null ? ' 買えなかった' : ' 委託なし'}` : '';
  return [...linesOf(text).filter((l) => !isResult(l)).map((l) => (outcome ? l : untick(l))), line].filter(Boolean).join('\n');
}
/** 一覧の行に出す言葉（何も付けていなければ空） */
export const resultText = ({ outcome, paid, consigned, got, skip }) => (outcome === 'bought' ? `買えた　${paid === null ? '金額はまだ' : yen(paid)}`
  : outcome ? `買えなかった${got ? '　入手できた' : skip ? '　買わない' : consigned === null ? '' : consigned ? '　委託あり' : '　委託なし'}` : '');
/** 買えなかったままの（まだ手に入れておらず、買わないとも決めていない）サークルか */
export const isMissing = (c) => { const r = resultOf(c.buys); return r.outcome === 'missed' && !r.got && !r.skip; };
/**
 * 数え方（PC の ComikeTally と同じ。2026-12-31 ユーザー希望「最終的に◎のみを購入意思のあったサークルとして扱いたい」「その日使った値段を合計できるようにしたい」）：
 * 買うつもりだったのは ◎ だけ。◎ のほかで買ったものは「追加」に数え、◎ のほかで買えなかったものは数に入れない。使った額は、印に関係なく全部
 */
export function tallyOf(circles) {
  const t = { must: 0, bought: 0, missed: 0, settled: 0, extra: 0, spent: 0, noPrice: 0 };
  for (const c of circles) {
    const r = resultOf(c.buys), wanted = c.mark === 'must';
    if (wanted) t.must++;
    if (r.outcome === 'bought') { t[wanted ? 'bought' : 'extra']++; t.spent += r.paid ?? 0; if (r.paid === null) t.noPrice++; }
    else if (wanted && r.outcome) t[isMissing(c) ? 'missed' : 'settled']++;
  }
  return { ...t, left: t.must - t.bought - t.missed - t.settled };
}
/** 「◎ 6 のうち 買えた 2・買えなかった 1・まだ 3」「追加で買った 1」「金額を入れていない 1」（ないものは出さない） */
export const noteOf = (t) => [t.must ? `◎ ${t.must} のうち ${[`買えた ${t.bought}`, t.missed ? `買えなかった ${t.missed}` : '', t.left ? `まだ ${t.left}` : ''].filter(Boolean).join('・')}` : '',
  t.extra ? `追加で買った ${t.extra}` : '', t.noPrice ? `金額を入れていない ${t.noPrice}` : ''].filter(Boolean);
/** 振り返りの見出し（この順に並べる。PC の ComikeReview と同じ） */
export const GROUPS = [['mail', '買えなかった　委託あり'], ['unknown', '買えなかった　委託は分からない'], ['nomail', '買えなかった　委託なし'], ['left', '◎ で、まだ付けていない'], ['extra', '追加で買った'],
  ['bought', '◎ で、買えた'], ['got', 'あとで手に入れた'], ['skip', '買わないことにした'], ['other', '◎ のほかで、買えなかった']];
/** どの見出しに入れるか（印も結果もないものは空） */
export function groupOf(c) {
  const r = resultOf(c.buys);
  if (!c.mark) return '';
  if (r.outcome === 'bought') return c.mark === 'must' ? 'bought' : 'extra';
  if (c.mark !== 'must') return r.outcome ? 'other' : '';
  return !r.outcome ? 'left' : r.got ? 'got' : r.skip ? 'skip' : r.consigned ? 'mail' : r.consigned === null ? 'unknown' : 'nomail';
}
/** 前の版で書いた品物を 1 行で（「新刊セット 1,500 円・既刊 ×2 1,000 円」） */
export const oldItems = (text) => linesOf(text).filter((l) => !isResult(l)).map(itemOf).map((b) => [b.name, b.count > 1 ? `×${b.count}` : '', b.price === null ? '' : yen(b.price * b.count)].filter(Boolean).join(' ')).join('・');
/** 委託先：一覧に載っている店の商品のページと、サークル名で探すページ（PC の ComikeResultBox.ShopsOf と同じ） */
export const mailLinks = (c) => [...(c.works ?? []).filter((w) => w.shop).map((w) => [`${w.name}の商品`, w.url]), ...shopSearches(c)];
const shopSearches = (c) => { const q = encodeURIComponent(c.name.trim()); return !q ? [] : [
  ['BOOTH で探す', `https://booth.pm/ja/search/${q}${c.adult ? '?adult=include' : ''}`],
  ['メロンブックスで探す', `https://www.melonbooks.co.jp/search/search.php?mode=search&search_disp=&category_id=0&text_type=circle&name=${q}`],
  ['とらのあなで探す', `https://ecs.toranoana.jp/${c.adult ? 'tora_r' : 'tora'}/ec/app/catalog/list/?searchWord=${q}`]]; };
const itemOf = (l) => ({ ...readBuys(untick(l))[0], bought: isBought(l) && !isMail(l) && !isGot(l), got: isGot(l), soldOut: isSoldOut(l), mail: isMail(l) });
function readBuys(text) {
  return [text].map((line) => {
    const link = /https?:\/\/[^\s　]+/i.exec(line);
    if (link) {
      const rest = `${line.slice(0, link.index).trimEnd()} ${line.slice(link.index + link[0].length).trim()}`.trim();
      return { ...(rest ? readBuys(rest)[0] : { name: link[0].split('/')[2], price: null, count: 1 }), url: link[0] };
    }
    const m = BUY.exec(line.normalize('NFKC'));
    if (!m) return { name: line, price: null, count: 1 };
    const name = m[1].trimEnd(), digits = m[3].replaceAll(',', ''), price = Number(digits);
    const sure = !!m[4] || /[¥\\]/.test(m[2]);
    if (digits.length > 7 || (!sure && (price < 100 || (!m[2] && /[\x00-\x7f]$/.test(name))))) return { name: line, price: null, count: 1 };
    return { name, price, count: Math.max(1, Number(m[5] ?? 1)) };
  });
}
/** 金額の欄の中身（全角・「,」・「円」も読む。金額でなければ null） */
export const yenOf = (text) => { const t = text.normalize('NFKC').replace(/[,円\s]/g, ''); return /^\d{1,8}$/.test(t) ? Number(t) : null; };
export const yen = (n) => `${n.toLocaleString('ja-JP')} 円`;

// ---------- X・pixiv の URL（PC の PostLink・ComikeAccounts と同じ決まり） ----------
const POST = /(?:^|[^\w.-])(?:(?:(?:www|mobile)\.)?(?:x|twitter|fxtwitter|vxtwitter|fixupx)\.com\/(\w{1,20})(?:\/web)?\/status(?:es)?\/(\d{5,20})|(?:(?:www|touch)\.)?ph?ixiv\.net\/(?:[a-z]{2}\/)?(?:artworks\/|i\/|member_illust\.php\?(?:[^\s#"'<>]*?&)?illust_id=)(\d{1,12})(?!\d))/gi;
const PAGE = /(?:^|[^\w.-])(?:(?:www|mobile|touch)\.)?((?:x|twitter)\.com|pixiv\.net)(\/[\w./?=&%~-]+)/gi;
const NOBODY = /^(home|explore|notifications|messages|settings|search|compose|i|intent|hashtag|login|logout|signup|tos|privacy|jobs|about|share|lists|bookmarks|communities|premium|account|jf|download|rules|help)$/i;   // X の、人の名前でない道
/** 文字の中の、投稿・作品（posts）と、X・pixiv のアカウント（同じサイトが 2 つあれば、あとのもの） */
export function linksOf(text) {
  const posts = [...new Set([...text.matchAll(POST)].map(([, user, id, work]) => (work ? `https://www.pixiv.net/artworks/${work}` : `https://x.com/${user}/status/${id}`)))];
  let x = '', pixiv = '';
  for (const [, site, path] of text.matchAll(PAGE)) {
    if (/pixiv/i.test(site)) pixiv = (/^\/(?:[a-z]{2}\/)?users\/(\d+)(?:[/?]|$)/.exec(path) ?? /^\/member\.php\?(?:.*&)?id=(\d+)/.exec(path))?.[1] ?? pixiv;
    else if (!/\/status(es)?\/\d/.test(path)) { const name = /^\/(\w{1,15})(?:[/?]|$)/.exec(path)?.[1]; if (name && !NOBODY.test(name)) x = name; }
  }
  return { posts, x, pixiv };
}
const postKey = (url) => { const p = linksOf(url).posts[0]; return p ? p.split('/').at(-1) + (p.includes('pixiv') ? 'p' : '') : url; };
/** 登録した URL を、サークルの中身に当てる（PC の答えが届くまで、この端末で見せる分） */
function putLinks(c, { posts, x, pixiv }) {
  const links = [...(c.links ?? [])];
  for (const [site, name, url] of [['x', 'X', x && `https://x.com/${x}`], ['pixiv', 'pixiv', pixiv && `https://www.pixiv.net/users/${pixiv}`]]) {
    if (!url) continue;
    const at = links.findIndex((l) => l.site === site);
    if (at >= 0) links[at] = { ...links[at], url }; else links.push({ site, name, url });
  }
  if (x) c.x = x;
  if (links.length) c.links = links;
  const known = new Set((c.menus ?? []).map(postKey)), more = posts.filter((p) => !known.has(postKey(p)));
  if (more.length) c.menus = [...(c.menus ?? []), ...more];
}

// ---------- 印・メモ・買えたか・回った・登録した URL ----------
// 1 件：{ event, id, base・baseBuys: PC が知っているメモと買えたかの記録, mark?: 'must'|'want'|'maybe'|'extra'（追加で買った）|'none', memo?, buys?, visited?, visitedAt?: 押した時刻, links?: 登録した URL（空白区切り）, circle: 一覧にない人の中身, rev }。サークルごとに 1 つにまとめる
let pending = store.get('comike.pending', []);
const persist = () => store.set('comike.pending', pending);
// 端末で選んだ絵：{ event, id, kind, key }（key は絵ごとの名前。PC は、同じ名前のものを 2 度は入れない）
let photos = store.get('comike.photos', []);
const persistPhotos = () => store.set('comike.photos', photos);
export const unsent = () => pending.length + planned.length + photos.length;
/** そのうち、この回の分 */
export const unsentOf = (event) => [...pending, ...planned, ...photos].filter((p) => p.event === event).length;
/** 送ろうとして送れなかった変更の数（つながっていて、これから送るだけの分は数えない） */
export const undelivered = () => (net.online && !stuck ? 0 : unsent());

const HALL = (hall) => { const i = comike.board.halls.findIndex((h) => h.id === hall); return i < 0 ? 99 : i; };
/** 場所を [ブロック, 番号, a・b] に分ける。コミケ以外（「A01a」「む56b」）も読む（PC の ComikePlace と同じ） */
export function placeOf(place) {
  const c = /^([東西南北])(\S)(\d{1,2})(ab|a|b)$/.exec(place);
  if (c) return { area: c[1], block: c[2], number: Number(c[3]), side: c[4] };
  const m = /^([^\s\d]{1,8}?)[-‐‑–—－]?(\d{1,3})(ab|[a-z]|)$/i.exec(place);
  return m ? { area: '', block: m[1], number: Number(m[2]), side: m[3].toLowerCase() } : null;
}
/** 場所を比べるための形（「A-1a」も「A01a」にそろえる） */
export function placeKey(place) {
  const p = placeOf(place);
  return p ? `${p.area}${p.block}${String(p.number).padStart(2, '0')}${p.side}` : place;
}
const cmp = (a, b) => (a < b ? -1 : a > b ? 1 : 0);
/** PC の一覧と同じ並び：日 → ホール → ブロック → 番号 → a・b */
function order(a, b) {
  const p = placeOf(a.place), q = placeOf(b.place);
  return a.day - b.day || HALL(a.hall) - HALL(b.hall) || (p && q ? cmp(p.area + p.block, q.area + q.block) || p.number - q.number || cmp(p.side, q.side) : cmp(a.place, b.place)) || a.id - b.id;
}

/** 送る前の変更を、いま見ている一覧に当てる */
function applyChange(p) {
  let c = comike.byId.get(p.id);
  if (!c) {
    if (!p.circle) return;
    c = { ...p.circle };
    slotIn(c);
  }
  if (p.links) putLinks(c, linksOf(p.links));
  if (p.mark === 'none') { for (const k of ['mark', 'memo', 'buys', 'visited']) delete c[k]; return; }
  if (p.mark && !(p.mark === 'extra' && c.mark)) c.mark = p.mark;   // PC で先に ◎ などを付けていたら、その印を残す（PC も同じ）
  for (const k of ['memo', 'buys', 'visited']) if (p[k] !== undefined) { if (p[k]) c[k] = k === 'visited' ? p.visitedAt ?? 1 : p[k]; else delete c[k]; }
}
/** PC の答えのとおりにする（画面が持っているものを、そのまま書き換える） */
function putNow(now) {
  const old = comike.byId.get(now.id);
  if (old) { for (const k of Object.keys(old)) delete old[k]; Object.assign(old, now); } else slotIn(now);
}
function slotIn(c) {
  const list = comike.board.circles;
  const at = list.findIndex((x) => order(c, x) < 0);
  list.splice(at < 0 ? list.length : at, 0, c);
  comike.byId.set(c.id, c);
}

/**
 * 印（mark：'must'・'want'・'maybe'、null で外す）・メモ（memo）・買えたかの記録（buys）・回った（visited）を変える。すぐ画面に出し、PC へはあとで送る。
 * links は、足す X・pixiv の URL（空白区切り）。
 * お気に入りでない人にメモを書いたら（投稿を登録しても）、○ で入れる。「買えた」を付けたら、「追加で買った」（extra）で入れる。
 * seen は、書き始めたときに欄に出ていた文。PC は、これとの違いだけを今の文に当てる（ComikeTextMerge）。
 */
export function changeCircle(c, change, seen = {}) {
  const now = comike.byId.get(c.id) ?? c;
  const i = pending.findIndex((x) => x.id === c.id && x.event === comike.board.event);
  const p = i >= 0 ? { ...pending[i] } : { event: comike.board.event, id: c.id, base: seen.memo ?? now.memo ?? '', baseBuys: seen.buys ?? now.buys ?? '', rev: 0 };
  if (!comike.byId.has(c.id)) p.circle = c;
  if ('mark' in change) {
    if (change.mark) p.mark = change.mark;
    else { p.mark = 'none'; delete p.memo; delete p.buys; delete p.visited; }
  }
  for (const k of ['memo', 'buys']) if (k in change) p[k] = change[k].trim();
  if ('visited' in change) { p.visited = change.visited; p.visitedAt = change.visited ? Date.now() : undefined; }
  if (change.links) p.links = [p.links, change.links].filter(Boolean).join(' ');
  if (!('mark' in change) && !now.mark && (p.memo || p.buys || p.visited || (change.links && linksOf(change.links).posts.length))) p.mark = resultOf(p.buys).outcome === 'bought' ? 'extra' : 'want';
  p.rev++;
  if (i >= 0) pending[i] = p; else pending.push(p);
  persist();
  applyChange(p);
  keepBoard();
  clearTimeout(sendTimer);
  sendTimer = setTimeout(sendChanges, 400);
  return comike.byId.get(c.id);
}
/** 買えた・買えなかったを付ける。visited を渡さなければ、付けたら回ったことにし、外したら「回った」も外す（PC の SetResult と同じ） */
export function setResult(c, next, visited = null) {
  const now = comike.byId.get(c.id) ?? c, was = resultOf(now.buys).outcome, buys = withResult(now.buys, next);
  if (now.mark === 'extra' && !next.outcome && !buys && !now.memo) return changeCircle(now, { mark: null });   // 「追加で買った」を外したら、入れる前へ戻す
  return put(now, { buys, visited: !!(visited ?? (was === next.outcome ? now.visited : next.outcome)) });
}
/** 記録と「回った」を、この形にする（変わる所だけを送る） */
function put(now, { buys, visited }, change = {}) {
  if (buys !== linesOf(now.buys).join('\n')) change.buys = buys;
  if (visited !== !!now.visited) change.visited = visited;
  return Object.keys(change).length ? changeCircle(now, change) : now;
}
/** 付ける前の形（元に戻すときに putBack へ渡す） */
export const stateOf = (c) => { const now = comike.byId.get(c.id) ?? c; return { mark: now.mark ?? null, buys: linesOf(now.buys).join('\n'), visited: !!now.visited }; };
/** 印・記録・「回った」を、付ける前の形に戻す。お気に入りでなかった人は、お気に入りから外す（そのあとメモを書いていたら、残す） */
export function putBack(c, was) {
  const now = comike.byId.get(c.id) ?? c;
  if (!was.mark && now.mark && !now.memo) return changeCircle(now, { mark: null });
  return put(now, was, was.mark && was.mark !== now.mark ? { mark: was.mark } : {});
}
/** 端末で選んだ絵（JPEG の Blob）を入れる。すぐ画面に出し、PC へはあとで送る。お気に入りでなければ ○ で入れる。端末に置いておけないアドレスでは、その場で送る */
export async function addPhoto(c, kind, blob) {
  const p = { event: comike.board.event, id: c.id, kind, key: Date.now().toString(36) + Math.random().toString(36).slice(2, 10) };
  if (!offlineSupported) { tookPhoto(p, await postPhoto(p, blob)); return; }
  await box.put(CACHE, minePath(p), await blob.arrayBuffer(), { 'Content-Type': 'image/jpeg' });
  photos.push(p);
  persistPhotos();
  if (!(comike.byId.get(c.id) ?? c).mark) changeCircle(c, { mark: 'want' });
  changed();
  clearTimeout(sendTimer);
  sendTimer = setTimeout(sendChanges, 400);
}
const postPhoto = (p, blob) => request('POST', `comike/circles/${p.id}/pictures?kind=${p.kind}&key=${p.key}&event=${encodeURIComponent(p.event)}`, blob);
/** PC に入ったあとのサークルを出す */
function tookPhoto(p, now) {
  wasSent(p.event, p.id, now);
  if (p.event !== comike.board?.event) return;
  putNow({ ...now });
  const later = pending.find((x) => x.id === p.id && x.event === p.event);   // 送っている間に変えた分
  if (later) applyChange(later);
  keepBoard();
}
/** 絵を PC へ送る。送れたら、PC での名前で保存し直す（会場では、送ったあとも PC から読めないため）。あとで送り直すなら false */
async function sendPhotos() {
  for (const p of [...photos]) {
    const blob = await (await find(CACHE, minePath(p)))?.blob();
    let now = null;
    try { if (blob?.size) now = await postPhoto(p, blob); } catch (e) {
      if (e.status !== 400 && e.status !== 404) return false;
      window.dispatchEvent(new CustomEvent('msgo:comike-refused', { detail: e.message }));
    }
    if (now && p.event === comike.board?.event && !isOff(p.event)) {
      const url = p.kind === 'cut' ? cutUrl(now) : urlsAt(now, p.kind).at(-1);   // 足した絵は、その置き場所のいちばん後ろ
      for (const path of url ? (p.kind === 'cut' ? [url] : [url, smallOf(url)]) : []) { await box.put(CACHE, path, await blob.arrayBuffer(), { 'Content-Type': 'image/jpeg' }); comike.files.add(path); }
    }
    photos = photos.filter((x) => x.key !== p.key);
    persistPhotos();
    if (now) tookPhoto(p, now);
    changed();
    await box.remove(CACHE, minePath(p));
  }
  return true;
}
let keepTimer = null, sendTimer = null, sending = false, stuck = false;
/** 端末に保存した一覧も新しくする（続けて変えたら、まとめて 1 回） */
function keepBoard() { clearTimeout(keepTimer); keepTimer = setTimeout(() => { if (comike.board) keepBoardData(boardPath(), comike.board); }, 600); }

/** ためた変更を PC へ送る。つながらなければ残しておく */
export async function sendChanges() {
  if (sending || !unsent()) return;
  sending = true;
  let failed = true;
  try {
    if (!net.online && !(await reconnect())) return;
    for (const { id, event } of [...pending]) {
      const p = pending.find((x) => x.id === id && x.event === event);
      if (!p) continue;
      let now;
      try {
        now = await request('PUT', `comike/circles/${id}?event=${encodeURIComponent(event)}`, { mark: p.mark, memo: p.memo, buys: p.buys, visited: p.visited, visitedAt: p.visitedAt, links: p.links, seenMemo: p.base ?? '', seenBuys: p.baseBuys ?? '' });
      } catch (e) {
        if (e.status !== 400 && e.status !== 404) return;   // つながらない・PC が忙しい：あとで
        now = null;                                          // PC に受け取れない変更（その回のサークルではないなど）は、ためておいても送れない
      }
      if (now) wasSent(event, id, now);
      const later = pending.find((x) => x.id === id && x.event === event);
      // 送っている間にまた変えた：次に送る。見ていた文は、今送ったもの（PC で足された行はまだ見ていないので、PC の答えにすると消してしまう）
      if (later && later.rev !== p.rev) { if (now) { later.base = p.memo ?? p.base; later.baseBuys = p.buys ?? p.baseBuys; persist(); } continue; }
      pending = pending.filter((x) => x !== later);
      persist();
      if (now && event === comike.board?.event) {
        putNow({ ...now });
        keepBoard();
        if (p.mark === 'none' && now.mark) window.dispatchEvent(new CustomEvent('msgo:comike-kept', { detail: now }));
      }
    }
    if (!(await sendPhotos())) return;
    for (const p of [...planned]) {
      let now = null;
      try { now = (await request('PUT', `comike/plan?event=${encodeURIComponent(p.event)}`, { key: p.key, value: p.value })).plan; } catch (e) { if (e.status !== 400 && e.status !== 404) return; }
      planned = planned.filter((x) => x !== p);   // 送っている間にまた変えた分は、別の 1 件になっている
      persistPlan();
      if (now) wasSent(p.event, 'plan', now);
      if (now && p.event === comike.board?.event) { comike.board.plan = now; applyPlan(); keepBoard(); }
    }
    failed = false;
  } finally {
    sending = false;
    stuck = failed;
    changed();
    if (unsent() && net.online) { clearTimeout(sendTimer); sendTimer = setTimeout(sendChanges, 5000); }
  }
}
// 会場の弱い電波では online の知らせが来ないので、見ている間は 1 分ごとに、開き直したときにも送ってみる
window.addEventListener('online', () => setTimeout(sendChanges, 500));
document.addEventListener('visibilitychange', () => { if (document.visibilityState === 'visible') sendChanges(); });
setInterval(() => { if (unsent() && document.visibilityState === 'visible') sendChanges(); }, 60_000);

// ---------- 回る順の決め方（次に行く所・本命を先に。PC の Collecting/ComikePlan.cs と同じ名前） ----------
// 送る前の変更：{ event, key, value }（名前ごとに最後の 1 つ）
let planned = store.get('comike.plan', []);
const persistPlan = () => store.set('comike.plan', planned);
export const planOf = (key) => comike.board?.plan?.[key] ?? '';
function applyPlan() { for (const p of planned) if (p.event === comike.board.event) comike.board.plan = { ...comike.board.plan, [p.key]: p.value }; }
export function setPlan(key, value) {
  const event = comike.board.event;
  planned = [...planned.filter((p) => p.event !== event || p.key !== key), { event, key, value: value.trim() }];
  persistPlan();
  applyPlan();
  keepBoard();
  clearTimeout(sendTimer);
  sendTimer = setTimeout(sendChanges, 700);
}

// ---------- 探す ----------
// 全角・半角と大文字・小文字を区別しない。空白で区切った言葉の全部が、名前・作者・場所・ジャンル・X・原作のどこかにあるもの（PC と同じ）
const keys = new WeakMap();
const norm = (s) => s.normalize('NFKC').toLowerCase();
export const wordsOf = (q) => norm(q).split(/\s+/).filter(Boolean);
export function matches(c, words) {
  if (!words.length) return true;
  let k = keys.get(c);
  if (!k) { k = norm([c.name, c.author, c.place, c.genre, c.x ?? '', ...(c.originals ?? [])].join('\n')); keys.set(c, k); }
  return words.every((w) => k.includes(w));
}
