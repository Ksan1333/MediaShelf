// 即売会の絵を大きく見る（2026-12-26 ユーザー希望「サークルカットと新刊とサンプルとお品書きを見れるようにしたい」）。
// 横のスワイプでそのサークルの絵を順に、終わりまで来たら次のサークルへ。下の「前へ・次へ」は、同じ種類の絵だけをたどる（お品書きだけを次々に見られる）
// 開いた一覧の並びをそのままたどるので、日・ホール・探した言葉の絞り込みがそのまま効く。端末に保存した絵は sw.js が返す。
import { comike, lostPicture, resultOf, resultText } from './comike-data.js';
import { KINDS, MARKS, isPlanned, picturesOf, setMark } from './comike.js';
import { closeResult, openResult } from './comike-result.js';
import { toast } from './files.js';
import { icon } from './icons.js';
import { esc, h } from './main.js';
import { bindPhoto } from './photo.js';
import { pushOver } from './trail.js';

let view = null;

export function closeComikeView() {
  if (!view) return;
  closeResult();
  const v = view;
  view = null;
  v.el.remove();
  document.removeEventListener('keydown', v.onKey);
  v.done?.(v.changed);
}
window.addEventListener('popstate', closeComikeView);
window.addEventListener('msgo:comike-undo', () => { if (view) marks(); });
const leave = () => (history.state?.viewer ? history.back() : closeComikeView());

/** その人の、出せる絵を全部（お品書き → 新刊 → サンプル → カット） */
const allOf = (c) => KINDS.flatMap(([kind]) => picturesOf(c, kind));
const now = () => comike.byId.get(view.list[view.at].id) ?? view.list[view.at];

/**
 * @param list たどるサークル（一覧の並び）
 * @param c 初めに見せるサークル。kind・n はその人の何の何枚目か
 * @param done 閉じたときに呼ぶ（印を変えていれば true）
 */
export function openComikeView(list, c, kind, n = 0, done = null) {
  closeComikeView();
  const pics = allOf(c);
  if (!pics.length) { toast('この端末で出せる絵がありません。'); return; }
  const el = h('<div class="reader fview cview" role="dialog" aria-modal="true" aria-label="絵を大きく見る"></div>');
  view = { el, list, at: Math.max(0, list.findIndex((x) => x.id === c.id)), pics, i: 0, zoom: { s: 1, x: 0, y: 0 }, clear: false, changed: false, foot: 0, done, onKey: null };
  view.i = Math.max(0, view.pics.findIndex((p) => p.kind === kind) + n);
  view.onKey = (e) => {
    if (document.querySelector('.ask')) return;   // 上に出ているシートのキー
    const step = { ArrowLeft: () => go(-1), ArrowRight: () => go(1), ArrowUp: () => jump(-1), ArrowDown: () => jump(1), Escape: leave }[e.key];
    if (step) { e.preventDefault(); step(); }
  };
  document.addEventListener('keydown', view.onKey);
  document.body.append(el);
  pushOver({ viewer: true });
  bindPhoto(view, { image: () => true, step: go, leave });
  el.addEventListener('click', press);
  draw();
}

/** 前後の絵へ。その人の絵が終わったら、絵のある前後のサークルへ */
function go(d) {
  if (!view) return;
  if (view.pics[view.i + d]) { view.i += d; draw(); return; }
  const to = near(d);
  if (to) show(to, d > 0 ? 0 : to.pics.length - 1);
}
/** 前後のサークルの、同じ種類の絵へ */
function jump(d) {
  const kind = view.pics[view.i].kind, to = near(d, kind);
  if (to) show(to, to.pics.findIndex((p) => p.kind === kind));
}
function near(d, kind = null) {
  for (let at = view.at + d; at >= 0 && at < view.list.length; at += d) {
    const c = comike.byId.get(view.list[at].id) ?? view.list[at], pics = allOf(c);
    if (kind ? pics.some((p) => p.kind === kind) : pics.length) return { at, pics };
  }
  return null;
}
function show({ at, pics }, i) { Object.assign(view, { at, pics, i }); draw(); }

async function press(e) {
  const b = e.target.closest('button');
  if (!b || !view) return;
  if (b.dataset.act === 'close') leave();
  else if (b.dataset.act === 'result') { const v = view; openResult(now(), () => { v.changed = true; if (view === v) marks(); }); }
  else if (b.dataset.act === 'clear') { view.clear = true; draw(); }
  else if (b.dataset.go) jump(Number(b.dataset.go));
  else if (b.dataset.kind) { view.i = view.pics.findIndex((p) => p.kind === b.dataset.kind); draw(); }
  else if (b.dataset.mark) {
    const v = view;
    if (await setMark(now(), b.dataset.mark)) v.changed = true;
    if (view === v) marks();
  }
}
function marks() {
  view.el.querySelectorAll('[data-mark]').forEach((b) => b.setAttribute('aria-pressed', String(b.dataset.mark === now().mark)));
  view.el.querySelector('.cv-res').outerHTML = resHtml(now());
}
/** 買えた・買えなかった（押すと、絵の上にシートを出す） */
function resHtml(c) {
  const text = resultText(resultOf(c.buys)) || (c.visited ? '回った' : '');
  return `<button class="cv-res" data-act="result" aria-haspopup="dialog"><span class="grow ellipsis">${text || (isPlanned(c) ? '買えた・買えなかったを付ける' : '追加で買った')}</span>${icon.chevron(16)}</button>`;
}
/** 絵を、上下のバーの間に収める */
function fit() { view?.el.style.setProperty('--foot', `${view.el.querySelector('.bottombar').offsetHeight}px`); }
window.addEventListener('resize', fit);

function draw() {
  const c = now(), pic = view.pics[view.i], el = view.el;
  const same = view.pics.filter((p) => p.kind === pic.kind), hidden = comike.board.blur && pic.adult && !view.clear;
  view.zoom = { s: 1, x: 0, y: 0 };
  el.classList.remove('zoomed');
  const back = near(-1, pic.kind), next = near(1, pic.kind);
  el.innerHTML = `
    <div class="stage fv-stage"><div class="spread fv-photo"><img class="fv-img${hidden ? ' blur' : ''}" src="${esc(pic.src)}" alt="${esc(`${c.name}の${pic.name}`)}" draggable="false"></div>
      ${hidden ? '<button class="btn cv-clear" data-act="clear">R-18 の絵です。見る</button>' : ''}</div>
    <div class="chrome topbar"><button class="icon-btn" data-act="close" aria-label="閉じる">${icon.close()}</button>
      <div class="title">${esc(c.place)}　${esc(c.name)}</div><a class="btn cv-more" href="#/comike/${c.id}">詳しく</a></div>
    <div class="chrome bottombar">
      <div class="seg cv-kinds" role="group" aria-label="絵の種類">${KINDS.map(([kind, name]) => {
    const count = view.pics.filter((p) => p.kind === kind).length;
    return `<button data-kind="${kind}" aria-pressed="${kind === pic.kind}" ${count ? '' : 'disabled'}>${name}${kind === pic.kind && count > 1 ? `<small>${same.indexOf(pic) + 1}/${count}</small>` : count > 1 ? `<small>${count}</small>` : ''}</button>`;
  }).join('')}</div>
      ${pic.badge ? `<p class="note cv-from">${pic.kind === 'new' ? '新刊の絵がまだないので、通販の商品の絵を出しています' : 'サンプルの絵がまだないので、作品の絵を出しています'}（<a href="${esc(pic.url)}" target="_blank" rel="noopener noreferrer">${esc(pic.site)}</a>）</p>` : ''}
      ${resHtml(c)}
      <div class="cv-bar"><button class="icon-btn" data-go="-1" aria-label="前のサークルの${pic.name}" ${back ? '' : 'disabled'}>${icon.back()}</button>
        <div class="cmarks" role="group" aria-label="行きたさ">${Object.entries(MARKS).map(([k, [sign, name]]) => `<button data-mark="${k}" aria-label="${name}"><span class="cmark ${k}">${sign}</span></button>`).join('')}</div>
        <button class="icon-btn" data-go="1" aria-label="次のサークルの${pic.name}" ${next ? '' : 'disabled'}>${icon.chevron()}</button></div></div>`;
  el.querySelector('.fv-img').addEventListener('error', (e) => { lostPicture(pic.src); e.target.replaceWith(h('<div class="fv-msg"><p>この絵を読めませんでした。端末に保存していない絵は、PC につながっているときに見られます。</p></div>')); });
  marks(); fit();
  const ahead = view.pics[view.i + 1] ?? next?.pics.find((p) => p.kind === pic.kind);   // 次の絵を先に読んでおく
  if (ahead) new Image().src = ahead.src;
}
