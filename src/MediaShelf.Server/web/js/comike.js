// MediaShelf Go の即売会（コミケのほか、PC に入れた催しも。2026-12-16 ユーザー希望「MediaShelfGOでもコミケモードを使いたい」）：日・出すもの・ホールで絞る一覧と、サークル 1 つの画面。
// お気に入りの印（◎○△）・メモは PC のコミケモードと同じもの。配置図は comike-map.js、データと端末への保存は comike-data.js。
import { net, reconnect, store } from './api.js';
import { NO_RESULT, canShow, changeCircle, chooseEvent, comike, cutUrl, dropEvent, loadAll, loadBoard, loadCircle, loadKept, lostPicture, mailLinks, matches, noteOf, oldItems, photosOf, planOf, resultOf, resultText, savedInfo, saveForVenue, sendChanges, setResult, shotUrls, smallOf, tallyOf, todayText, undelivered, unsaved, unsent, unsentOf, wordsOf, workUrl, yen, yenOf } from './comike-data.js';
import { closeComikeMap, drawPlace, openComikeMap } from './comike-map.js';
import { showPlan } from './comike-plan.js';
import { showReview } from './comike-review.js';
import { bindRegister, registerHtml } from './comike-register.js';
import { faceHtml, openResult } from './comike-result.js';
import { openComikeView } from './comike-view.js';
import { toast } from './files.js';
import { saveGuide } from './guide.js';
import { icon } from './icons.js';
import { lazyList } from './lazy.js';
import { actionSheet, applyPendingScroll, ask, bindPress, esc, goBack, h, holdScroll, placeTabs, setScreen, swapTo, whyClosed } from './main.js';
import { offlineSupported } from './offline.js';
export { closeComikeMap };

/** 絵の種類（PC と同じ並び） */
export const KINDS = [['menu', 'お品書き'], ['new', '新刊'], ['sample', 'サンプル'], ['cut', 'カット']];
/** 行きたさ（選べるもの）。買うつもりだったのは ◎ だけとして数える */
export const MARKS = { must: ['◎', '本命'], want: ['○', '行きたい'], maybe: ['△', '余裕があれば'] };
/** 出す印（お気に入りに入れていなかったが買ったサークルは、＋） */
const SIGNS = { ...MARKS, extra: ['＋', '追加で買った'] };
/** ◎○△ で入れてあるか（「追加で買った」は、買うつもりではなかった） */
export const isPlanned = (c) => !!MARKS[c.mark];
const SHOWS = [['fav', 'お気に入り'], ['todo', 'まだ回っていない'], ['must', '◎ 本命'], ['want', '○ 行きたい'], ['maybe', '△ 余裕があれば'], ['creator', '作者別の人'], ['all', 'すべてのサークル']];
const PASS = { fav: (c) => !!c.mark, todo: (c) => !!c.mark && !c.visited, must: (c) => c.mark === 'must', want: (c) => c.mark === 'want', maybe: (c) => c.mark === 'maybe', creator: (c) => !!c.creator, all: () => true };

/** 見ているもの（日・出すもの・ホール・絵を並べるかは、この端末が覚える）。genre・original は、ジャンルの一覧で選んだもの（どちらか片方だけ）。before は、寄り道の前の { day, show, hall } */
export const ALL_DAYS = -1;
export const V = { day: 0, show: 'fav', hall: '', pics: true, route: false, ...store.get('comike.view', {}), q: '', searching: false, genre: '', original: '', before: null };
if (!PASS[V.show]) V.show = 'fav';   // 前の版にだけあった絞り込み
const inGenre = (c) => (!V.genre || c.genre === V.genre) && (!V.original || !!c.originals?.includes(V.original));
export const remember = () => { const { day, show, hall } = V.before ?? V; store.set('comike.view', { day, show, hall, pics: V.pics, route: V.route }); };
/** 寄り道：ジャンルを選んだとき・すべてのサークルから探すときは、いっとき「すべてのサークル」を出す */
function lookAround(what) {
  V.before ??= { day: V.day, show: V.show, hall: V.hall };
  Object.assign(V, { show: 'all', hall: '', ...what });
}
/** 寄り道が終わったら（ジャンルも探す言葉もない）、前に見ていた日・出すもの・ホールへ戻す */
function lookBack() {
  if (!V.before || V.genre || V.original || (V.searching && (V.adding || V.q.trim()))) return;
  Object.assign(V, V.before, { before: null, adding: false });
}
/** 振り返りの「追加で買ったサークルを入れる」：一覧へ戻って、すべてのサークルから探せるようにする（開催の途中なら今日の、ほかは全部の日の） */
export function findExtra() {
  lookAround({ day: oneDay() ? V.day : dayNow() ?? ALL_DAYS, q: '', searching: true, genre: '', original: '', adding: true });
  toTop = toSearch = true;
  goBack('#/comike');
  toast('サークルの名前か場所（ア05）で探して、右の ＋ を押してください。', 7000);
}
let dayFor = '', toTop = false, toSearch = false;   // dayFor：日を選んだ日付。toTop・toSearch：次に描く一覧を、上から見せる・探す欄から始める

export async function showComike(id, params) {
  store.set('comike.seen', Date.now());
  if (id === 'map' || id === 'plan' || id === 'review') {
    const ready = comike.board || await loadBoard();
    if (!location.hash.startsWith(`#/comike/${id}`)) return;   // 読んでいる間に、ほかの画面へ移った
    if (!ready) { swapTo('#/comike'); return; }
    chooseDay();
    if (id === 'plan') { showPlan(); return; }
    if (id === 'review') { showReview(); return; }
    openComikeMap(params);
    return;
  }
  if (id === 'genres') await showGenres(); else if (id) await showCircle(Number(id)); else await showList();
}

/** 開催の途中なら、今日が何日目か。今日が休みなら、次の開催日（始まる前と終わったあとは undefined。PC の ComikeEvent.DayFor と同じ） */
export const dayNow = () => { const today = todayText(), days = comike.board.days.filter((d) => d.date); return days[0]?.date <= today ? days.find((d) => d.date >= today)?.day : undefined; };
/** もう終わった日か（回そのものが終わったあとは、どの日も同じなので false） */
export const isPast = (day) => { const today = todayText(), days = comike.board.days.filter((d) => d.date); return days.at(-1)?.date >= today && days.find((d) => d.day === day)?.date < today; };
/** 初めに出す日：開催中なら今日か次の開催日、前に見ていた日、お気に入りのある最初の日 */
function chooseDay() {
  if (dayFor) return;
  dayFor = todayText();
  if (!goToday()) V.day ||= (comike.board.circles.find((c) => c.mark) ?? comike.board.circles[0])?.day || 1;
  if (!comike.board.days.some((d) => d.day === V.day) && (V.day !== ALL_DAYS || oneDay())) V.day = 1;
}
/** 開催の途中なら、今日（か次の開催日）にする（ほかの日のホールは、当てにならないので外す）。寄り道の間は、戻る先だけを替える */
function goToday() {
  const day = dayNow(), to = V.before ?? V;
  if (day && to.day !== day) { Object.assign(to, { day, hall: '' }); remember(); }
  return !!day;
}
// 前の日から開いたままの端末を朝に見たら、その日を出す（使っている途中に日付が変わっただけでは替えない）
document.addEventListener('visibilitychange', () => {
  if (document.visibilityState !== 'visible' || !comike.board || !dayFor || dayFor === todayText()) return;
  dayFor = todayText();
  const day = V.day;
  goToday();
  if (V.day === day && dayNow() === undefined) return;
  if (onList()) drawList(); else if (/^#\/comike\/map/.test(location.hash)) openComikeMap(new URLSearchParams());
});
export const oneDay = () => comike.board.days.length < 2;
/** まだ来ていない日か（日付の分からない回は false） */
export const isComing = (day) => comike.board.days.find((d) => d.day === day)?.date > todayText();
const WEEK = ['日', '月', '火', '水', '木', '金', '土'];
const dateOf = (day) => { const d = comike.board.days.find((x) => x.day === day)?.date; return d ? new Date(`${d}T00:00:00`) : null; };
export const dayText = (day) => { const d = dateOf(day); const date = d ? `${d.getMonth() + 1}/${d.getDate()}（${WEEK[d.getDay()]}）` : ''; return oneDay() ? date : [`${day}日目`, date].filter(Boolean).join('　'); };
/** 配置図のあるホールか（企業ブースにはない） */
export const hasMap = (id) => comike.board.halls.find((h) => h.id === id)?.map !== false;
export const hallName = (id) => comike.board.halls.find((h) => h.id === id)?.name ?? '';
export const hallShort = (id) => hallName(id).replace(/ホール$/, '');

export const markHtml = (c) => (c.mark ? `<span class="cmark ${c.mark}" title="${SIGNS[c.mark][1]}">${SIGNS[c.mark][0]}</span>` : c.creator ? '<span class="cmark known" title="作者別に登録">●</span>' : '');
/**
 * そのサークルの、この種類の絵（この端末で出せるものだけ）。新刊・サンプルがまだなければ、通販の商品・そのほかの作品の絵を 1 枚、badge を付けて代わりに出す（PC の一覧と同じ）
 */
export function picturesOf(c, kind) {
  const name = KINDS.find(([k]) => k === kind)[1];
  const added = photosOf(c, kind).map((src) => ({ kind, name, src, adult: kind !== 'menu' && c.adult }));   // この端末で選んで、まだ PC に届いていない絵
  if (kind === 'cut') return added.length ? added.slice(-1) : c.cut && canShow(cutUrl(c)) ? [{ kind, name, src: cutUrl(c), adult: c.adult }] : [];
  // 片方しか保存していなければ（保存の途中・前の版で保存した分）、あるほうを出す
  const mine = shotUrls(c, kind).map((url) => [url, smallOf(url)].filter(canShow)).filter((x) => x.length).map((x) => ({ kind, name, src: x[0], small: x.at(-1), adult: kind !== 'menu' && c.adult })).concat(added);
  if (mine.length || kind === 'menu') return mine;
  const works = (c.works ?? []).filter((w) => !!w.shop === (kind === 'new') && canShow(workUrl(c, w)));
  const w = works.find((x) => x.saved) ?? works[0];   // PC がもう持っているものを先に
  return w ? [{ kind, name, src: workUrl(c, w), adult: w.adult, badge: kind === 'new' ? '通販' : '作品', url: w.url, site: w.name }] : [];
}
export const picHtml = (pic, extra = '') => `<img src="${esc(pic.small ?? pic.src)}" alt="" decoding="async" ${extra}${comike.board.blur && pic.adult ? ' class="blur"' : ''}>`;
/** 取れなかった絵は外す（下に置いた文字が見える） */
export const bindPics = (root) => root.addEventListener('error', (e) => { if (!e.target.matches?.('img')) return; lostPicture(e.target.getAttribute('src')); e.target.remove(); }, true);

/** 同じ人がほかの日にも出るときの「3日目も」 */
export const daysHtml = (c) => { const days = [...new Set((c.others ?? []).map(([, day]) => day).filter((day) => day !== c.day))]; return days.length ? `<span class="cday">${days.join('・')}日目も</span>` : ''; };

// ---------- 一覧 ----------
/** 行の 3 行目：買えた・買えなかったとメモ。なければ、作者とジャンル */
export const noteHtml = (c) => { const mine = [resultText(resultOf(c.buys)), c.memo].filter(Boolean).join('　'); return mine ? `<span class="cmemo ellipsis">${esc(mine)}</span>` : `<span class="csub ellipsis">${esc([c.author, c.genre].filter(Boolean).join('　'))}</span>`; };
/** 右の丸いボタン：買えた・買えなかったを付けるシートを開く（付けてあれば、その印）。お気に入りでないサークルでは「＋」（追加で買った・◎○△ で入れる） */
export function doneHtml(c) {
  const r = resultOf(c.buys), lost = r.outcome === 'missed' && !r.got, name = !c.mark ? '追加で買った・お気に入りに入れる' : resultText(r) || (c.visited ? '回った' : '買えたかを付ける');
  return `<button class="cdone${lost ? ' lost' : ''}${c.mark ? '' : ' cadd'}"${c.mark ? ` aria-pressed="${!!c.visited || !!r.outcome}"` : ''} aria-haspopup="dialog" aria-label="${name}" title="${name}">${!c.mark ? icon.plus(20) : !lost ? icon.check(20) : r.skip ? icon.minus(20) : r.consigned ? '〒' : icon.close(20)}</button>`;
}
/** 付けたあとの知らせ（had は、付ける前の印） */
export function saidText(c, had) {
  const now = nowOf(c);
  if (!had && now.mark) return now.mark === 'extra' ? `${c.place} を、追加で買ったサークルに入れました` : `${c.place} を ${SIGNS[now.mark][0]} に入れました`;
  if (had && !now.mark) return `${c.place} を、追加で買ったサークルから外しました`;
  return `${c.place}　${resultText(resultOf(now.buys)) || (now.visited ? '回りました' : '付けたものを消しました')}`;
}
let swappedAt = -1e9, closeUndo = null;
/** 押した所に別のボタンが来る操作（行がなくなる・次の所へ移る・○ で入れる）の知らせ。8 秒の間、元に戻せる。戻したら msgo:comike-undo で、開いている画面を描き直す */
export function sayUndo(text, id, undo) {
  const { event } = comike.board;
  swappedAt = performance.now();
  closeUndo = toast(text, 8000, { label: '元に戻す', run: () => {
    if (justSwapped()) return false;
    swappedAt = performance.now();
    if (comike.board?.event === event) Promise.resolve(undo()).then(() => window.dispatchEvent(new CustomEvent('msgo:comike-undo', { detail: id })));
  } });
}
window.addEventListener('msgo:comike-undo', refresh);
/** その直後か。続けて届いたタップで、入れ替わったものを押さないように見る */
export const justSwapped = () => performance.now() - swappedAt < 400;
/** 絵を並べているか（「すべてのサークル」は、絵のデータを持っていないので小さい行のまま） */
const pictured = () => V.pics && V.show !== 'all';
/** 4 種類の絵の枠。種類は、絵の下の札で見分ける。押すと大きく見る。ない種類は、名前だけを薄く出す */
const slotsHtml = (c) => `<span class="cslots">${KINDS.filter(([kind]) => kind !== 'cut' || hasMap(c.hall)).map(([kind, name]) => {
  const list = picturesOf(c, kind), label = list[0]?.badge ?? (list.length > 1 ? `${name} ${list.length}` : name);
  return list.length ? `<button class="cslot" data-kind="${kind}" aria-label="${name}を大きく見る">${picHtml(list[0], 'loading="lazy"')}<b>${label}</b></button>` : `<span class="cslot none">${name}</span>`;
}).join('')}</span>`;
/** 1 行。wide は絵を並べるか、day は場所の前に日を書くか、dim は回った行を淡くするか */
export function rowHtml(c, { wide = pictured(), day = false, dim = true } = {}) {
  return `<div class="crow${wide ? ' pics' : ''}${c.visited && dim ? ' done' : ''}" role="button" tabindex="0" data-id="${c.id}" data-name="${esc(c.place)}">
    ${faceHtml(c)}<span class="grow"><span class="cplace">${markHtml(c)}${day ? `<span class="cday">${c.day}日目</span>` : ''}${esc(c.place)}${day ? '' : daysHtml(c)}</span><span class="cname ellipsis">${esc(c.name)}</span>
      ${noteHtml(c)}</span>
    ${wide ? slotsHtml(c) : ''}${doneHtml(c)}</div>`;
}

async function showList() {
  // 前に読んだ一覧か、端末に保存した一覧があれば、すぐ出してから新しくする
  if (!comike.board) {
    setScreen(`${head()}<p class="note">読み込んでいます…</p>`);
    await loadKept();
    if (!onList()) return;
    if (comike.board) chooseDay();
  }
  if (comike.board) drawList();
  const before = comike.board ? JSON.stringify(comike.board) : '';
  const ok = await loadBoard();
  if (!onList()) return;
  if (!ok) { drawNothing(); return; }
  chooseDay();
  if (JSON.stringify(comike.board) !== before) redraw(!!before);
  else showState();
  saveForVenue().then(saveGuide);
  sendChanges();
}
const onList = () => /^#\/comike(\?|$)/.test(location.hash);
const head = (buttons = '') => `<div class="top"><h1>ギャラリー</h1>${buttons}</div>${placeTabs('comike')}`;

function drawNothing() {
  const away = net.online && !net.canReadComike;
  const el = setScreen(`${head()}<div class="empty">${icon.cloudOff(40)}<h2>${away ? '外出先です' : net.online ? '即売会を読めませんでした' : whyClosed()}</h2>
    <p>${away ? 'この端末には、即売会をまだ保存していません。PC から読むのに約 1.5 MB を使います（一覧・すべてのサークル・配置図）。絵は、見えた分だけ別に読みます。'
      : net.online ? esc(comike.why) : 'この端末には、即売会をまだ保存していません。家の Wi-Fi か Tailscale でつないで一度開くと、会場でも見られます。'}</p>
    <p style="margin-top:16px"><button class="btn ${away ? 'primary' : ''}" data-act="go">${away ? 'モバイル通信で読む' : 'もう一度読む'}</button></p></div>`);
  el.querySelector('[data-act="go"]').addEventListener('click', async () => {
    if (away) net.comikeHere = true; else if (!net.online) await reconnect();
    showList();
  });
}

const when = (ms) => { const d = new Date(ms), t = `${d.getHours()}:${String(d.getMinutes()).padStart(2, '0')}`; return d.toDateString() === new Date().toDateString() ? `今日 ${t}` : `${d.getMonth() + 1}/${d.getDate()} ${t}`; };
/**
 * スマホへの保存（2026-12-29 ユーザー希望「GOでコミケ内容をスマホに保存して置けるようにしたい」。前から家で開くと裏で保存していたが、
 * 小さい字で書いてあるだけで、押す所も、どこまで済んだかも分からなかった）
 */
function saveHtml() {
  const s = comike.saving, info = savedInfo(), row = (mark, text, button = '') => `<div class="saverow">${mark}<span class="grow">${text}</span>${button}</div>`;
  if (!offlineSupported) return row(icon.info(20), 'このアドレスではスマホに保存できません。会場で見るには https://…ts.net のアドレスで開いてください。');
  if (s?.total) return `${row(icon.download(20), 'スマホに保存しています…', `<span class="val">${s.done.toLocaleString()} / ${s.total.toLocaleString()}</span>`)}<div class="prog"><i style="width:${Math.round(s.done / s.total * 100)}%"></i></div><p class="note">終わるまで、この画面を開いたままにしてください。</p>`;
  const { lists, pics } = unsaved(), left = lists + pics;
  if (!left) return row(icon.check(20), `スマホに保存済み${info ? `（${when(info.at)}）` : ''}`, '<button class="link" data-act="drop">端末から消す</button>');
  const what = !info ? '保存しておくと、会場で電波がなくても見られます。' : lists ? `あと ${left.toLocaleString()} 件を保存していません。` : `絵を ${pics.toLocaleString()} 枚、まだ保存していません。`;
  if (!net.online) return row(icon.cloudOff(20), info ? `スマホに保存した ${when(info.at)} の内容です。${what}` : 'スマホにある分だけを出しています。');
  return row(icon.download(20), what, `<button class="btn primary" data-act="save">${info ? '続きを保存' : 'スマホに保存'}</button>`);
}
/** 「スマホに保存」。外出先（モバイル通信かもしれない）では、使う量を出して確かめる */
async function saveNow() {
  if (comike.saving) return;
  if (!net.online && !(await reconnect())) { toast('PC につながりませんでした。'); return; }
  let how = 'all';
  if (net.place !== 'home' && !net.wifiHere) {
    const { lists, pics, listMb, picMb } = unsaved(), mb = (n) => `約 ${n < 10 ? Math.max(0.1, n).toFixed(1) : Math.round(n).toLocaleString()} MB`;
    const r = await ask({ title: 'スマホに保存しますか？', body: `外出先です。${pics ? `絵 ${pics.toLocaleString()} 枚も入れると${mb(listMb + picMb)}` : mb(listMb)}${pics && lists ? `、絵を除くと${mb(listMb)}` : ''}を使います。`, ok: pics ? '絵も保存する' : '保存する', alt: pics && lists ? '絵を除いて保存する' : null });
    if (r === 'cancel') return;
    if (r === 'alt') how = 'lists';
  }
  await saveForVenue(how);
  const { lists, pics } = unsaved(), left = lists + (how === 'all' ? pics : 0);
  toast(left ? `${left.toLocaleString()} 件を保存できませんでした。もう一度「続きを保存」を押してください。` : 'スマホに保存しました。電波がなくても見られます。', 5000);
}
/** 確かめてから、その回を端末から消す（保存済みの画面からも）。消したら true */
export async function askDropEvent(id, title) {
  const left = unsentOf(id);
  const body = `「${title}」の一覧・配置図・絵を、この端末から消します。PC の ◎○△・買えた・メモは残ります。${left ? `まだ PC に送っていない変更 ${left} 件は消さず、つながったときに送ります。` : ''}${net.canReadComike ? '' : '今は PC から読めないので、消すと見られなくなります。'}`;
  if (await ask({ title: '端末から消しますか？', body, ok: '消す' }) !== 'ok') return false;
  await dropEvent(id);
  toast(`「${title}」を端末から消しました。もう自動では保存しません（「スマホに保存」を押すと、また保存します）。`, 6000);
  return true;
}
/** まだ送っていない変更などの知らせ */
function stateText() {
  const parts = [];
  if (comike.lost.size) parts.push(`端末から読めない絵が ${comike.lost.size} 枚ありました（次に家で開くと取り直します）`);
  if (undelivered()) parts.push(`PC にまだ送っていない変更が ${undelivered()} 件あります（つながったら送ります）`);
  return [(comike.board.events ?? []).length > 1 ? '' : comike.board.title ?? comike.board.event, ...parts].filter(Boolean).join('・');
}

/** 新しくした一覧を出す。探す言葉を書いている間は、欄を作り直さない（キーボードが閉じ、変換中の字が消えるため） */
function redraw(keepScroll) {
  const input = document.querySelector('.screen .search input');
  if (!keepScroll || !input || input !== document.activeElement) { drawList(keepScroll); return; }
  refresh();
}
/** 今出ている一覧の中身を新しくする（絵やメニューを開いている間に、一覧が作り直されていることがある） */
function refresh() {
  const root = onList() && document.querySelector('.screen .cdays')?.closest('.wide');
  if (root) { fill(root); showState(); }
}
let drawnSave = '';
function drawList(keepScroll = false) {
  const root = setScreen(`
    ${head(`<button class="icon-btn" data-act="search" aria-label="${V.searching ? '探すのをやめる' : '探す'}">${V.searching ? icon.close() : icon.search()}</button>
      <button class="icon-btn" data-act="pics" aria-label="カット・お品書き・新刊・サンプルを並べる">${icon.image()}</button>
      <button class="icon-btn" data-act="reload" aria-label="PC から読み直す">${icon.reload()}</button>`)}
    <div class="csave" role="status">${drawnSave = saveHtml()}</div>
    <p class="note cstate" role="status">${esc(stateText())}</p>
    ${V.searching ? `<label class="search">${icon.search(20)}<input type="search" placeholder="サークル・作者・場所（ア05）" value="${esc(V.q)}" enterkeyhint="search" autocomplete="off"></label>` : ''}
    ${(comike.board.events ?? []).length > 1 ? `<button class="btn cevent" data-act="event" aria-label="ほかの即売会に切り替える">${esc(comike.board.title ?? comike.board.event)}${icon.chevron(16)}</button>` : ''}
    <div class="cdays" role="group" aria-label="日"${oneDay() ? ' hidden' : ''}></div>
    <div class="cbar"><label class="sort"><span class="sr">出すもの</span><select data-show></select>${icon.chevron(16)}</label>
      ${comike.board.genres ? '<a class="btn" href="#/comike/genres">ジャンル</a>' : ''}
      <a class="btn" href="#/comike/map">${icon.map(20)}配置図</a></div>
    ${V.genre || V.original ? `<div class="chips tight"><button class="chip cgenre" data-act="nogenre" aria-pressed="true" aria-label="${esc(V.genre || V.original)} の絞り込みをやめる"><b class="ellipsis">${V.genre ? 'ジャンル' : '原作'}：${esc(V.genre || V.original)}</b>${icon.close(16)}</button></div>` : ''}
    <div class="chips tight" role="group" aria-label="ホール" data-halls></div>
    <div class="chead"><b class="csum" role="status"></b><a class="chip" href="#/comike/review" aria-label="振り返り（買えなかったもの・追加で買ったもの）">振り返り</a><a class="chip" href="#/comike/plan" aria-label="準備（軍資金と持ち物）">準備</a></div>
    <p class="note ctotal" role="status"></p>
    <div class="body"></div>`, keepScroll);
  root.querySelector('[data-act="search"]').addEventListener('click', () => {
    V.searching = !V.searching;
    V.q = '';
    lookBack();
    drawList();
    if (V.searching) root.ownerDocument.querySelector('.screen .search input')?.focus();
  });
  root.querySelector('[data-act="reload"]').addEventListener('click', reload);
  root.querySelector('.csave').addEventListener('click', (e) => {
    if (e.target.closest('[data-act="save"]')) saveNow();
    if (e.target.closest('[data-act="drop"]')) askDropEvent(comike.board.event, comike.board.title ?? comike.board.event).then((gone) => { if (gone && onList()) showList(); });
  });
  root.querySelector('[data-act="pics"]').addEventListener('click', () => { V.pics = !V.pics; remember(); fill(root); });
  root.querySelector('[data-act="nogenre"]')?.addEventListener('click', () => { V.genre = V.original = ''; lookBack(); drawList(); });
  root.querySelector('[data-act="event"]')?.addEventListener('click', () => actionSheet({ title: '即売会', sub: '見る回を選ぶ' }, comike.board.events.map((e) => ({
    icon: e.id === comike.board.event ? icon.check(20) : '<span style="width:20px"></span>', label: [e.title, e.days, e.missing ? `買えなかった ${e.missing}` : ''].filter(Boolean).join('　'), run: () => switchEvent(e.id),
  }))));
  const input = root.querySelector('.search input');
  if (toSearch) { toSearch = false; input?.focus(); }
  let timer = null;
  input?.addEventListener('input', () => { clearTimeout(timer); timer = setTimeout(() => { V.q = input.value; lookBack(); fill(root); }, 200); });
  root.querySelector('.cdays').addEventListener('click', (e) => { const b = e.target.closest('[data-day]'); if (b) goDay(root, Number(b.dataset.day)); });
  root.querySelector('[data-halls]').addEventListener('click', (e) => { const b = e.target.closest('[data-hall]'); if (b) { V.hall = b.dataset.hall; remember(); fill(root); } });
  root.querySelector('[data-show]').addEventListener('change', (e) => { V.show = e.target.value; remember(); fill(root); });
  const body = root.querySelector('.body');
  // 絵を押したら、行を開かずに大きく見る（長押しは行のメニューのまま）
  const slot = (e) => e.target.closest('.cslot[data-kind], .cdone');
  body.addEventListener('click', (e) => {
    const b = slot(e);
    if (!b) return;
    e.preventDefault(); e.stopImmediatePropagation();
    const row = b.closest('.crow'), id = Number(row.dataset.id), c = nowOf(listed.find((x) => x.id === id)), had = c.mark;
    if (b.matches('.cdone')) {
      if (!justSwapped()) openResult(c, (undo) => {
        const now = nowOf(c), el = body.querySelector(`.crow[data-id="${id}"]`);
        const gone = !PASS[V.show](now);   // 「まだ回っていない」などの一覧からは消える
        if (gone) fill(root); else { if (el) el.outerHTML = rowHtml(now); showTotal(root); }
        if (gone || !had !== !now.mark) sayUndo(saidText(c, had), id, undo);
      });
      return;
    }
    openComikeView(listed, c, b.dataset.kind, 0, (marked) => { if (marked) refresh(); });
  }, true);
  body.addEventListener('keydown', (e) => { if (slot(e)) e.stopImmediatePropagation(); }, true);
  bindPress(body, '.crow', (el) => { location.hash = `#/comike/${el.dataset.id}`; }, (el) => circleMenu(Number(el.dataset.id), refresh));
  bindPics(body);
  body.addEventListener('click', (e) => {
    const b = e.target.closest('[data-day]');
    if (b) goDay(root, Number(b.dataset.day));
    if (e.target.closest('[data-act="everyone"]')) { lookAround({ day: oneDay() ? V.day : ALL_DAYS }); fill(root); root.closest('.screen').scrollTop = 0; }
  });
  fill(root).then(() => { applyPendingScroll(); if (toTop) { toTop = false; root.closest('.screen').scrollTop = 0; } });
}
/** 保存済みの画面から、その回を開く */
export function openSavedEvent(id) {
  if ((comike.board?.event ?? store.get('comike.event', '')) !== id) pickEvent(id);
  location.hash = '#/comike';
}
/** ほかの回へ。読めなければ（外出先で保存していないなど）、読めなかった画面を出す */
function switchEvent(id) {
  if (id === comike.board?.event) return;
  pickEvent(id);
  showList();
}
function pickEvent(id) {
  closeUndo?.();
  chooseEvent(id);
  Object.assign(V, { show: (V.before ?? V).show, day: 0, hall: '', genre: '', original: '', before: null });
  dayFor = '';
  remember();
}
function goDay(root, day) { V.day = day; remember(); fill(root); }

/** その日に使った額と、◎ のうち買えた数など（選んでいる日の全部で、ホールや探す言葉には関わらない） */
function showTotal(root) {
  const favs = comike.board.circles.filter((c) => c.mark && (V.day === ALL_DAYS || c.day === V.day)), t = tallyOf(favs), budget = V.day === ALL_DAYS ? null : yenOf(planOf(`budget:${V.day}`));
  const done = favs.filter((c) => c.visited).length, [must, ...more] = t.must ? noteOf(t) : ['', ...noteOf(t)];
  root.querySelector('.csum').textContent = favs.length ? `使った ${yen(t.spent)}` : '';
  // 狭い画面では、区切りの前で折り返す
  root.querySelector('.ctotal').innerHTML = [must, budget !== null && budget >= t.spent ? `あと ${yen(budget - t.spent)}` : '', ...more, done ? `回った ${done}/${favs.length}` : ''].filter(Boolean).map((x) => `<span>${x}</span>`).join('　');
}
/** いま並べているサークル（大きく見るとき、この順にたどる） */
let listed = [];
/** 印などを変えたあとの、今の中身（「すべてのサークル」の行は、読んだときのまま） */
export const nowOf = (c) => comike.byId.get(c.id) ?? c;
/** 日・ホールの数と、一覧を描く */
async function fill(root) {
  const body = root.querySelector('.body');
  const b = comike.board;
  let source = b.circles;
  if (V.show === 'all') {
    if (!comike.all) body.innerHTML = '<p class="note">すべてのサークルを読み込んでいます…</p>';
    let all = null;
    try { all = await loadAll(); } catch { /* 下で知らせる */ }
    if (!body.isConnected || V.show !== 'all') return;
    source = all ? all.rows.map((c) => comike.byId.get(c.id) ?? c) : [];
  }
  const words = wordsOf(V.searching ? V.q : '');
  const found = source.filter((c) => PASS[V.show](c) && inGenre(c) && matches(c, words));
  const inDay = (c) => V.day === ALL_DAYS || c.day === V.day;
  const perDay = (day) => found.filter((c) => c.day === day).length;
  const days = root.querySelector('.cdays');
  days.classList.remove('short');
  days.innerHTML = `<button class="chip" data-day="${ALL_DAYS}" aria-pressed="${V.day === ALL_DAYS}"><b>すべて</b><span>${found.length.toLocaleString()}</span></button>` + b.days.map(({ day }) => {
    const d = dateOf(day);
    return `<button class="chip${isPast(day) ? ' past' : ''}" data-day="${day}" aria-pressed="${day === V.day}"><b>${day}日目</b><span>${d ? `<i>${d.getDate()}日 </i>${WEEK[d.getDay()]}・` : ''}${perDay(day).toLocaleString()}</span></button>`;
  }).join('');
  days.classList.toggle('short', days.scrollWidth > days.clientWidth);   // 入りきらなければ、「29日」を省いて曜日だけにする
  const today = b.circles.filter((c) => inDay(c) && inGenre(c) && matches(c, words));
  const pics = root.querySelector('[data-act="pics"]');
  pics.setAttribute('aria-pressed', String(pictured()));
  pics.disabled = V.show === 'all';
  root.querySelector('[data-show]').innerHTML = SHOWS.filter(([k]) => k !== 'all' || b.allCount).map(([k, label]) =>
    `<option value="${k}" ${k === V.show ? 'selected' : ''}>${label}${k === 'all' ? '' : `（${today.filter(PASS[k]).length}）`}</option>`).join('');
  const ofDay = found.filter(inDay);
  const halls = b.halls.map((h) => ({ ...h, list: ofDay.filter((c) => c.hall === h.id) })).filter((h) => h.list.length);
  const hall = halls.some((h) => h.id === V.hall) ? V.hall : '';
  root.querySelector('[data-halls]').innerHTML = halls.length < 2 ? '' : `<button class="chip" data-hall="" aria-pressed="${!hall}">全ホール</button>${halls.map((h) =>
    `<button class="chip" data-hall="${h.id}" aria-pressed="${h.id === hall}">${esc(hallShort(h.id))}<span>${h.list.length.toLocaleString()}</span></button>`).join('')}`;
  // 「すべて」のときは、日ごとに区切る
  const shown = halls.filter((h) => !hall || h.id === hall).flatMap((h) => (V.day === ALL_DAYS ? b.days.map(({ day }) => ({ ...h, day, name: `${day}日目　${h.name}`, list: h.list.filter((c) => c.day === day) })) : [h]))
    .filter((h) => h.list.length).sort((x, y) => (x.day ?? 0) - (y.day ?? 0));
  listed = shown.flatMap((h) => h.list);
  showTotal(root);
  if (!shown.length) { body.innerHTML = emptyHtml(words.length > 0, b.days.filter((d) => perDay(d.day)), today); bindAllButton(body, root); offerAll(body.querySelector('[data-more]'), words, found); return; }
  holdScroll(() => {
    body.innerHTML = shown.map((h) => `<section><h2 class="chall">${esc(h.name)}<span>${h.list.length.toLocaleString()}</span></h2><div class="crows"></div></section>`).join('');
    body.querySelectorAll('.crows').forEach((el, i) => lazyList(el, shown[i].list.length, (w) => ({ cols: Math.max(1, Math.floor(w / 330)), height: pictured() ? 212 : 88 }), (k) => rowHtml(nowOf(shown[i].list[k]))));
    if (words.length) { const more = h('<div data-more></div>'); body.append(more); offerAll(more, words, found); }
  });
}
/** 探しているのが「すべてのサークル」でなければ、そこから探すボタンを出す。何件あるかは、一覧を読めたら（家か、端末に保存してあれば）足す */
function offerAll(box, words, found) {
  if (!box || !words.length || V.show === 'all' || !comike.board.allCount) return;
  const known = new Set(found.map((c) => c.id));
  const draw = (all) => {
    const n = all?.rows.filter((c) => inGenre(c) && matches(c, words)), more = !n || n.some((c) => !known.has(c.id));
    box.innerHTML = more ? `<p class="celse"><button class="btn" data-act="everyone">${icon.search(20)}すべてのサークルから探す${n ? `（${n.length.toLocaleString()}）` : ''}</button></p>`
      : found.length ? '' : '<p>すべてのサークルにもありません。別の言葉で探してください。</p>';
  };
  draw(comike.all);
  if (!comike.all) loadAll().then((all) => { if (all && box.isConnected) draw(all); }).catch(() => { /* 数を出さないだけ。押せば読み直せる */ });
}
/** favs：その日の、印で絞る前のサークル */
function emptyHtml(searching, days, favs) {
  const other = days.length ? `<p style="margin-top:16px">${days.map((d) => `<button class="btn" data-day="${d.day}" style="margin:0 4px 8px">${d.day}日目を見る</button>`).join('')}</p>` : '';
  if (V.show === 'all' && !comike.all) return `<div class="empty"><h2>この端末に保存していません</h2><p>すべてのサークルの一覧を PC から読みます（約 1.2 MB）。</p><p style="margin-top:16px"><button class="btn primary" data-act="all">${net.online ? '読む' : 'もう一度つなぐ'}</button></p></div>`;
  const what = SHOWS.find(([k]) => k === V.show)[1], when = oneDay() || V.day === ALL_DAYS ? '' : `${V.day}日目の`, done = V.show === 'todo' ? favs.filter(PASS.fav).length : 0;
  if (!searching && done) return `<div class="empty"><h2>${when}お気に入りは、全部回りました</h2><p>${done.toLocaleString()} サークル</p>${other}</div>`;
  return `<div class="empty"><h2>${searching ? `${when}「${esc(what)}」には見つかりませんでした` : `${when}「${esc(what)}」はありません`}</h2>
    ${searching ? (V.show === 'all' ? '<p>別の言葉で探してください。</p>' : '') : '<p>サークルを開いて ◎・○・△ を押すと、お気に入りに入ります。</p>'}${other}${searching ? '<div data-more></div>' : ''}</div>`;
}
function bindAllButton(body, root) {
  body.querySelector('[data-act="all"]')?.addEventListener('click', async () => {
    if (!net.online && !(await reconnect())) { toast('PC につながりませんでした。'); return; }
    net.comikeHere = true;
    fill(root);
  });
}

async function reload() {
  if (!net.online && !(await reconnect())) { toast('PC につながりませんでした。端末に保存した内容を出しています。'); return; }
  if (!net.canReadComike) {
    if ((await ask({ title: 'PC から読み直しますか？', body: '外出先です。一覧を読み直すのに約 0.1 MB を使います。', ok: '読み直す' })) !== 'ok') return;
    net.comikeHere = true;
  }
  const ok = await loadBoard();
  if (!onList()) return;
  if (ok) redraw(true); else drawNothing();
  toast(comike.why ? `読み直せませんでした：${comike.why}` : '読み直しました。');
  saveForVenue();
  sendChanges();
}
function showState() {
  const el = document.querySelector('.cstate');
  if (!el || !comike.board) return;
  el.textContent = stateText();
  const box = document.querySelector('.csave'), html = saveHtml();
  if (box && html !== drawnSave) box.innerHTML = drawnSave = html;
}
window.addEventListener('msgo:comike', showState);
window.addEventListener('msgo:comike-kept', (e) => toast(`「${e.detail.name}」は、PC でメモか買えたかの記録が書き換えられていたので、お気に入りに残しました。`, 6000));

// ---------- 印を変える ----------
/** 印を変える（同じ印をもう一度なら外す）。メモや記録があるときは、外す前に確かめる。変えたら true */
export async function setMark(c, mark) {
  const now = comike.byId.get(c.id) ?? c;
  const next = now.mark === mark ? null : mark;
  const lost = [now.memo && 'メモ', now.buys && '買えたかの記録'].filter(Boolean).join('と');
  if (!next && lost && (await ask({ title: `${now.mark === 'extra' ? '追加で買ったサークル' : 'お気に入り'}から外しますか？`, body: `「${now.name}」の${lost}も消えます。`, ok: '外す' })) !== 'ok') return false;
  changeCircle(now, { mark: next });
  return true;
}
/** 長押しのメニュー */
export async function circleMenu(id, done) {
  const c = await loadCircle(id).catch(() => null);
  if (!c) { toast('サークルを読めませんでした。PC につながるか確かめてください。'); return; }
  const actions = Object.entries(MARKS).filter(([k]) => k !== c.mark).map(([k, [sign, name]]) => ({ icon: `<span class="cmark ${k}">${sign}</span>`, label: name, run: async () => { if (await setMark(c, k)) done(); } }));
  actions.unshift({ icon: isPlanned(c) ? icon.check(20) : icon.plus(20), label: isPlanned(c) ? '買えた・買えなかった' : '追加で買った', val: resultText(resultOf(c.buys)) || (c.visited ? '回った' : ''), run: () => openResult(c, done) });
  if (c.mark) actions.push({ icon: icon.close(20), label: isPlanned(c) ? 'お気に入りから外す' : '追加で買ったサークルから外す', run: async () => { if (await setMark(c, c.mark)) done(); } });
  if (hasMap(c.hall)) actions.push({ icon: icon.map(20), label: '地図で見る', run: () => { location.hash = `#/comike/map?c=${id}`; } });
  for (const l of c.links ?? []) actions.push({ icon: icon.link(20), label: l.name, run: () => window.open(l.url, '_blank', 'noopener,noreferrer') });
  actionSheet({ title: `${c.place}　${c.name}`, sub: [c.author, c.genre].filter(Boolean).join('　') }, actions);
}

// ---------- ジャンル・原作の一覧（2026-12-23 ユーザー希望「コミケをジャンルで一覧表示」） ----------
const B = { by: 'genre', q: '' };
/** 名前ごとに数える（PC の ComikeGenres と同じ数え方。原作がいくつもあるサークルは、それぞれに数える） */
function countBy(rows, namesOf) {
  const days = comike.board.days.length, map = new Map();
  for (const c of rows) for (const name of new Set(namesOf(c))) {
    if (!name) continue;
    let g = map.get(name);
    if (!g) map.set(name, g = { name, count: 0, fav: 0, days: new Array(days).fill(0), halls: new Set() });
    g.count++;
    if (c.day >= 1 && c.day <= days) g.days[c.day - 1]++;
    g.halls.add(c.hall);
    if (comike.byId.get(c.id)?.mark) g.fav++;
  }
  return [...map.values()].map((g) => ({ ...g, day: g.days.indexOf(Math.max(...g.days)) + 1 })).sort((a, b) => b.count - a.count || (a.name < b.name ? -1 : 1));
}
async function showGenres() {
  const here = () => /^#\/comike\/genres/.test(location.hash);
  const top = `<div class="top"><a class="back" href="#/comike" aria-label="戻る">${icon.back()}</a><h1>ジャンル</h1></div>`;
  if (!comike.all) setScreen(`${top}<p class="note">読み込んでいます…</p>`);
  if (!comike.board && !(await loadBoard())) { if (here()) swapTo('#/comike'); return; }
  chooseDay();
  const all = await loadAll().catch(() => null);
  if (!here()) return;
  if (!all) {
    const el = setScreen(`${top}<div class="empty"><h2>この端末に保存していません</h2><p>${net.canReadComike ? 'PC から、すべてのサークルを読めませんでした。' : 'すべてのサークルの一覧を PC から読みます（約 1.2 MB）。'}</p><p style="margin-top:16px"><button class="btn primary" data-act="go">読む</button></p></div>`);
    el.querySelector('[data-act="go"]').addEventListener('click', async () => {
      if (!net.online && !(await reconnect())) { toast('PC につながりませんでした。'); return; }
      net.comikeHere = true;
      showGenres();
    });
    return;
  }
  const lists = { genre: countBy(all.rows, (c) => [c.genre]), original: countBy(all.rows, (c) => c.originals ?? []) };
  if (!lists[B.by].length) B.by = lists.genre.length ? 'genre' : 'original';
  const root = setScreen(`${top}
    <div class="seg places" role="group" aria-label="分け方">${[['genre', 'ジャンル'], ['original', '原作']].map(([k, name]) => `<button data-by="${k}" ${lists[k].length ? '' : 'disabled'}>${name} ${lists[k].length.toLocaleString()}</button>`).join('')}</div>
    <label class="search">${icon.search(20)}<input type="search" placeholder="ジャンルや原作の名前" value="${esc(B.q)}" enterkeyhint="search" autocomplete="off"></label>
    <div class="body"></div>`);
  const body = root.querySelector('.body'), input = root.querySelector('.search input');
  const detail = (g) => (g.days.filter(Boolean).length > 1 ? g.days.map((n, i) => (n ? `${i + 1}日目 ${n.toLocaleString()}` : '')).filter(Boolean).join('・')
    : comike.board.halls.filter((h) => g.halls.has(h.id)).map((h) => hallShort(h.id)).join('・'));
  const draw = () => {
    root.querySelectorAll('[data-by]').forEach((b) => b.setAttribute('aria-pressed', String(b.dataset.by === B.by)));
    const list = lists[B.by], words = wordsOf(B.q), most = list[0]?.count || 1;
    const found = list.filter((g) => { const n = wordsOf(g.name).join(' '); return words.every((w) => n.includes(w)); });
    const item = (g) => `<button class="item cg" data-name="${esc(g.name)}"><span class="grow"><b>${esc(g.name)}</b><span class="note">${esc(detail(g))}</span><i style="width:${Math.max(1, Math.round(g.count / most * 100))}%"></i></span><span class="n">${g.count.toLocaleString()}${g.fav ? `<span class="f">★ ${g.fav.toLocaleString()}</span>` : ''}</span>${icon.chevron(16)}</button>`;
    // ジャンルは 1 日にまとまって置かれるので、日で分ける。原作はどの日にもいるので、多い順に並べる
    const groups = B.by === 'original' || oneDay() ? [['', found]] : comike.board.days.map(({ day }) => [dayText(day), found.filter((g) => g.day === day)]);
    const written = all.rows.filter((c) => c.originals?.length).length;
    body.innerHTML = !found.length ? `<div class="empty"><h2>見つかりませんでした</h2><p>「${esc(B.q.trim())}」の入った${B.by === 'genre' ? 'ジャンル' : '原作'}はありません。</p></div>`
      : `${B.by === 'original' ? `<p class="note">原作が書いてあるのは、${all.rows.length.toLocaleString()} サークルのうち ${written.toLocaleString()} です。</p>` : ''}${groups.filter(([, l]) => l.length).map(([title, l]) => `${title ? `<h2 class="section-title">${esc(title)}</h2>` : ''}<div class="list">${l.map(item).join('')}</div>`).join('')}`;
  };
  root.querySelector('.seg').addEventListener('click', (e) => { const b = e.target.closest('[data-by]'); if (b && !b.disabled) { B.by = b.dataset.by; draw(); } });
  let timer = 0;
  input.addEventListener('input', () => { clearTimeout(timer); timer = setTimeout(() => { B.q = input.value; draw(); }, 200); });
  body.addEventListener('click', (e) => {
    const g = lists[B.by].find((x) => x.name === e.target.closest('.cg')?.dataset.name);
    if (!g) return;
    // 選んだら、すべてのサークルから、全部のホールを並べる。いくつもの日にいるものは「すべて」の日で出す（PC と同じ）。×でやめたら、選ぶ前の一覧に戻る
    lookAround({ day: g.days.filter(Boolean).length > 1 ? ALL_DAYS : g.day, q: '', searching: false, genre: B.by === 'genre' ? g.name : '', original: B.by === 'original' ? g.name : '' });
    toTop = true;
    goBack('#/comike');
  });
  draw();
  applyPendingScroll();
}

// ---------- サークル 1 つ ----------
async function showCircle(id) {
  // 一覧・配置図のどちらから来ても、来た所へ戻る
  const page = (html) => { const el = setScreen(`<div class="circle"><div class="top"><button class="back" data-act="back" aria-label="戻る">${icon.back()}</button><h1 class="sr">サークル</h1></div>${html}</div>`); el.querySelector('[data-act="back"]').addEventListener('click', () => goBack('#/comike')); return el; };
  if (!comike.board) {
    page('<p class="note">読み込んでいます…</p>');
    if (!(await loadBoard())) { if (location.hash === `#/comike/${id}`) swapTo('#/comike'); return; }
    chooseDay();
  }
  let c;
  try { c = await loadCircle(id); } catch (e) {
    if (location.hash !== `#/comike/${id}`) return;
    page(`<div class="empty"><h2>サークルを読めませんでした</h2><p>${esc(e.status ? e.message : 'PC につながりませんでした。')}</p><p style="margin-top:16px"><button class="btn" data-act="again">もう一度読み込む</button></p></div>`).querySelector('[data-act="again"]').addEventListener('click', () => showCircle(id));
    return;
  }
  if (location.hash !== `#/comike/${id}`) return;
  if (!c) { page('<div class="empty"><h2>サークルが見つかりません</h2><p>PC の一覧が新しくなったのかもしれません。</p></div>'); return; }
  const kinds = KINDS.filter(([kind]) => kind !== 'cut' || hasMap(c.hall));
  // 入れた絵（一覧の枠に代わりに出す、通販・作品の絵は並べない）。種類で分けずに同じ大きさで続けて並べ、種類は札で見分ける
  const shots = () => {
    const list = kinds.flatMap(([kind]) => picturesOf(c, kind).filter((p) => !p.badge).map((p, n) => ({ ...p, n })));
    return list.length ? `<h2 class="section-title">絵</h2><div class="cshots">${list.map((p) => `<button class="cshot" data-kind="${p.kind}" data-n="${p.n}" aria-label="${p.name}を大きく見る">${picHtml({ ...p, small: null }, 'loading="lazy"')}<b>${p.name}</b></button>`).join('')}</div>` : '';
  };
  const out = (url, text) => `<a class="chip" href="${esc(url)}" target="_blank" rel="noopener noreferrer">${esc(text)}</a>`;
  const toggle = (what, on, text) => `<button class="chip" ${what} aria-pressed="${on}">${text}</button>`;
  const root = page(`
    <div class="chero">${faceHtml(c)}
      <div class="info"><div class="meta">${esc([dayText(c.day), hallName(c.hall)].filter(Boolean).join('　'))}</div><div class="cplace">${esc(c.place)}</div></div></div>
    <h2 class="cname">${esc(c.name)}</h2>
    <div class="sub">${esc([c.author, c.genre].filter(Boolean).join('　'))}${c.adult ? '　R-18' : ''}</div>
    ${c.originals?.length ? `<div class="sub">原作：${esc(c.originals.join('、'))}</div>` : ''}
    <div class="cmarks" role="group" aria-label="行きたさ">${Object.entries(MARKS).map(([k, [sign, name]]) => `<button data-mark="${k}"><span class="cmark ${k}">${sign}</span>${name}</button>`).join('')}</div>
    <div class="cres" data-part="result"></div>
    <div data-part="others"></div>
    ${hasMap(c.hall) ? `<a class="cwhere" href="#/comike/map?c=${c.id}" aria-label="配置図を開く"><canvas></canvas><span class="btn">${icon.map(20)}配置図を開く</span></a>` : ''}
    <label><span class="section-title">メモ</span><textarea class="cmemo-box" rows="2" maxlength="10000" placeholder="待ち合わせ・部数の制限など">${esc(c.memo ?? '')}</textarea></label>
    <p class="note" data-sent role="status"></p>
    <div data-part="shots"></div>
    <div data-part="links"></div>
    ${registerHtml(kinds)}
    ${c.links ? '' : '<p class="note">つながるときに開くと、この人のリンクも出ます。</p>'}`);
  let cur = c, timer = null;
  /** ほかの日の場所を入れるときの印（この人と同じ。入れていなければ ○） */
  const pick = () => (isPlanned(cur) ? cur.mark : 'want');
  /** 変わる所。同じなら描き直さない（絵がちらつくため） */
  const parts = {
    // 買えた・買えなかった・回った。買えたら金額、買えなかったら委託の有無と店。お気に入りに入れていなかった人は「追加で買った」だけ
    result: () => {
      const r = resultOf(cur.buys), missed = r.outcome === 'missed', seek = missed && !r.got && !r.skip && r.consigned !== false, old = oldItems(cur.buys), planned = isPlanned(cur);
      return `<div class="cres-top${planned ? '' : ' one'}" role="group" aria-label="買えたか"><button data-act="bought" aria-pressed="${r.outcome === 'bought'}">${planned ? `${icon.check(20)}買えた` : `${icon.plus(20)}追加で買った`}</button>${planned ? `<button data-act="missed" aria-pressed="${missed}">${icon.close(20)}買えなかった</button><button data-act="visit" aria-pressed="${!!cur.visited}">回った</button>` : ''}</div>
        ${r.outcome === 'bought' ? `<button class="cres-row" data-act="paid"><span class="grow">出した金額</span><b>${r.paid === null ? '入れる' : yen(r.paid)}</b>${icon.chevron(16)}</button>` : ''}
        ${missed ? `<div class="cres-row"><span class="grow">委託は</span>${toggle('data-consigned="yes"', r.consigned === true, 'ある')}${toggle('data-consigned="no"', r.consigned === false, 'ない')}</div>
          <div class="cres-row"><span class="grow">あとは</span>${toggle('data-act="skip"', r.skip, '買わない')}${toggle('data-act="got"', r.got, '入手できた')}</div>` : ''}
        ${seek ? `<p class="note">${(c.works ?? []).some((w) => w.shop) ? '店に、このサークルの商品が載っています（新刊かどうかは、開いて確かめてください）。' : '一覧には、店の商品が載っていません。店で探せます。'}</p><div class="chips wrap">${mailLinks(c).map(([name, url]) => out(url, name)).join('')}</div>` : ''}
        ${old ? `<p class="note">前に書いた買うもの：${esc(old)}</p>` : ''}`;
    },
    // 同じ人の、ほかの日・ほかの場所。まだ入れていなければ、この人と同じ印で入れられる
    others: () => (c.others?.length ? `<h2 class="section-title">この人のほかの場所</h2><div class="list">${c.others.map(([other, day, place]) => {
      const o = comike.byId.get(other);
      return `<div class="cother"><a class="item" href="#/comike/${other}"><span class="grow">${esc([dayText(day), place].filter(Boolean).join('　'))}</span>${o?.mark ? markHtml(o) : ''}${icon.chevron(16)}</a>${o?.mark ? '' : `<button class="chip" data-other="${other}">${MARKS[pick()][0]} で入れる</button>`}</div>`;
    }).join('')}</div>` : ''),
    shots,
    links: () => { const all = [...(c.creatorKey ? [`<a class="chip" href="#/authors?${esc(new URLSearchParams({ a: c.creatorKey, n: c.creator }))}">作者別で見る</a>`] : []), ...(c.links ?? []).map((l) => out(l.url, l.name)), ...(c.menus ?? []).map((u, i, list) => out(u, list.length > 1 ? `告知の投稿 ${i + 1}` : '告知の投稿'))];
      return all.length ? `<h2 class="section-title">この人のページ</h2><div class="chips wrap">${all.join('')}</div>` : ''; },
  }, drawn = {};
  const drawParts = () => {
    c = comike.byId.get(id) ?? c;
    for (const [name, html] of Object.entries(parts)) { const now = html(); if (now !== drawn[name]) root.querySelector(`[data-part="${name}"]`).innerHTML = drawn[name] = now; }
  };
  const memo = root.querySelector('textarea'), sent = root.querySelector('[data-sent]');
  const plain = (text) => (text ?? '').replaceAll('\r\n', '\n').trim();   // PC で書いた文の改行
  let seen = plain(c.memo);   // 欄に出した文（PC の答えで c の中身が変わっても、書いた分だけを見分ける）
  const fit = () => { memo.style.height = 'auto'; memo.style.height = `${memo.scrollHeight + 2}px`; };
  const state = () => { sent.textContent = unsent() ? (net.online ? 'PC に送っています…' : 'この端末に入れました。PC にはつながったら送ります。') : 'PC に保存しました。'; };
  /** 今の中身を出す（PC で書き足したメモも。書いている途中の欄は、そのまま） */
  const renew = () => {
    cur = comike.byId.get(id) ?? cur;
    const now = plain(cur.memo);
    if (now !== seen && memo.value.trim() === seen) { memo.value = seen = now; fit(); }
    root.querySelectorAll('[data-mark]').forEach((b) => b.setAttribute('aria-pressed', String(b.dataset.mark === cur.mark)));
    drawParts();
  };
  const show = () => { if (root.isConnected) { renew(); state(); } };
  const saveMemo = () => {
    clearTimeout(timer);
    if (memo.value.trim() === seen) return;
    const was = seen;
    seen = memo.value.trim();
    changeCircle(cur, { memo: memo.value }, { memo: was });
    show();
  };
  root.addEventListener('click', async (e) => {
    const pic = e.target.closest('[data-kind]'), b = e.target.closest('.cres button, .cmarks button, [data-other]');
    if (pic) { openComikeView([c], c, pic.dataset.kind, Number(pic.dataset.n ?? 0), show); return; }
    if (!b) return;
    saveMemo();
    const r = resultOf(cur.buys), { act, mark, consigned, other } = b.dataset;
    if (mark) { if (!(await setMark(cur, mark))) return; }
    else if (other) { await addOther(Number(other), b); return; }
    else if (act === 'bought') { if (r.outcome !== 'bought') { setResult(cur, { ...NO_RESULT, outcome: 'bought' }); show(); } openResult(cur, show, { paid: r.outcome !== 'bought' }); return; }
    else if (act === 'paid') { openResult(cur, show, { paid: true }); return; }
    else if (act === 'missed') setResult(cur, r.outcome === 'missed' ? NO_RESULT : { ...NO_RESULT, outcome: 'missed' });
    else if (act === 'visit') changeCircle(cur, { visited: !cur.visited });
    else if (act === 'got') setResult(cur, { ...r, got: !r.got, skip: false });
    else if (act === 'skip') setResult(cur, { ...NO_RESULT, outcome: 'missed', skip: !r.skip });
    else if (consigned) setResult(cur, { ...r, skip: false, consigned: b.getAttribute('aria-pressed') === 'true' ? null : consigned === 'yes' });
    show();
  });
  /** ほかの日の場所を、この人と同じ印で入れる */
  async function addOther(other, button) {
    button.disabled = true;
    const o = comike.byId.get(other) ?? await loadCircle(other).catch(() => null);
    if (!o) { button.disabled = false; toast('その場所を読めませんでした。PC につながるか確かめてください。'); return; }
    changeCircle(o, { mark: pick() });
    show();
    sayUndo(`${o.place} を ${MARKS[pick()][0]} に入れました`, id, () => { const now = comike.byId.get(other); return now?.mark && setMark(now, now.mark); });
  }
  memo.addEventListener('input', () => { fit(); clearTimeout(timer); timer = setTimeout(saveMemo, 900); });
  memo.addEventListener('blur', saveMemo);
  // 書いてすぐ戻る・ほかのアプリへ移るときも、書いた分を残す（iOS は、欄から離れた知らせを出さないことがある）
  window.addEventListener('hashchange', saveMemo, { once: true });
  const onHide = () => { if (!root.isConnected) document.removeEventListener('visibilitychange', onHide); else saveMemo(); };
  document.addEventListener('visibilitychange', onHide);
  bindPics(root);
  bindRegister(root, kinds, () => comike.byId.get(id) ?? cur, show);
  const onSent = () => { if (!root.isConnected) window.removeEventListener('msgo:comike', onSent); else if (sent.textContent) show(); };
  window.addEventListener('msgo:comike', onSent);
  const onUndo = (e) => { if (!root.isConnected) window.removeEventListener('msgo:comike-undo', onUndo); else if (e.detail === id) show(); };
  window.addEventListener('msgo:comike-undo', onUndo);
  renew(); fit();
  applyPendingScroll();
  const where = root.querySelector('.cwhere');
  if (where) drawPlace(where, c);
}
