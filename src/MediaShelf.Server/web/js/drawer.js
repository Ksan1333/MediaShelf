// サイドバー（2026-12-17 ユーザー希望「右にスワイプすることで引き出せるサイドバー」）。中身は PC 版のサイドバーと同じ分け方。
// いちばん上の画面では、どこからでも右へ払うと指について出てくる。左上のボタンでも出せる。ビューアや配置図は .screen の外にあるので効かない。
// その下の画面（← のある画面）では、右へ払うと親の画面へ戻る（2026-12-18 ユーザー希望。iPhone の端からのスワイプと同じ行き先。trail.js）。
import { isOff } from './api.js';
import { icon } from './icons.js';
import { currentPlace, goBack, h, swallowNextClick } from './main.js';

const GROUPS = [
  ['ライブラリ', [['media', 'メディア別', '#/gallery', 'gallery'], ['authors', '作者別', '#/authors', 'person'], ['collections', 'コレクション', '#/collections', 'layers'], ['saved', '保存済み', '#/saved', 'download'], ['files', 'PC の公開フォルダー', '#/files', 'folder']]],
  ['集める', [['collect', 'サイト・ダウンロード', '#/desk/collect', 'globe'], ['inbox', '新着の整理', '#/desk', 'inbox']]],
  ['作る', [['create', '生成', '#/create', 'pencil'], ['results', '生成結果', '#/create/results', 'image']]],
  ['イベント', [['comike', '即売会', '#/comike', 'map'], ['guide', 'お役立ち情報', '#/guide', 'info']]],   // PC のサイドバーと同じ分け方（2026-12-23）
  ['ツール', [['transfer', '写真・動画を PC へ送る', '#/transfer', 'upload']]],
  ['', [['settings', '設定', '#/settings', 'settings']]],
];

let el = null, open = 0, from = null, old = false;

// 切った機能の行は出さない（「新着の整理」はいつもある）
const FEATURE = { collect: 'collect', create: 'create', results: 'create', comike: 'comike', guide: 'comike', collections: 'collections' };
const groups = () => GROUPS.map(([name, list]) => [name, list.filter(([key]) => !isOff(FEATURE[key]))]).filter(([, list]) => list.length);
window.addEventListener('msgo:features', () => { old = true; });

function build() {
  el = h(`<div class="drawer" role="dialog" aria-modal="true" aria-label="サイドバー"><div class="shade"></div><nav class="panel"><div class="dhead">MediaShelf</div>${groups().map(([name, list]) =>
    `${name ? `<h2>${name}</h2>` : '<hr>'}${list.map(([key, label, href, i]) => `<a href="${href}" data-place="${key}">${icon[i](20)}<span class="grow">${label}</span></a>`).join('')}`).join('')}</nav></div>`);
  el.querySelector('.shade').addEventListener('click', closeDrawer);
  el.addEventListener('click', (e) => { if (e.target.closest('a')) closeDrawer(); });
  document.body.append(el);
  follow(el, () => true);   // 出ているときは、左へ払うと引っ込む
}
function put(value, slide) {
  open = value;
  el.classList.toggle('slide', slide);
  el.style.setProperty('--open', value);
}
const onKey = (e) => { if (e.key === 'Escape') closeDrawer(); };
function settle(value) {
  put(value, true);
  for (const x of document.querySelectorAll('.app > .screen, .app > .nav')) x.inert = value === 1;
  document.removeEventListener('keydown', onKey);
  if (value === 1) document.addEventListener('keydown', onKey);
  else setTimeout(() => { if (open === 0) el.classList.remove('on'); }, 220);
}
function show() {
  if (el && old && !open) { el.remove(); el = null; }   // 使う機能が変わった
  old &&= !!el;
  if (!el) build();
  const cur = currentPlace();
  el.querySelectorAll('a').forEach((a) => { if (a.dataset.place === cur) a.setAttribute('aria-current', 'page'); else a.removeAttribute('aria-current'); });
  el.classList.add('on');
}
export function openDrawer() {
  from = document.activeElement;
  show();
  el.getBoundingClientRect();   // 閉じた位置を一度描いてから動かす
  settle(1);
  el.querySelector('a[aria-current], a').focus({ preventScroll: true });
}
export function closeDrawer() {
  if (!el || !open) return;
  settle(0);
  from?.focus?.({ preventScroll: true });
  from = null;
}

/** 横に動かせる部品（チップの列・スライダーなど）の上では、その部品に任せる */
function ownsSideways(x, root) {
  for (; x && x !== root; x = x.parentElement) {
    if (x.matches('input, textarea, select, audio, video, .selbar, .jstage')) return true;
    if (x.scrollWidth > x.clientWidth + 1 && /auto|scroll/.test(getComputedStyle(x).overflowX)) return true;
  }
  return false;
}
/** 指についてサイドバーを動かす。縦に動かし始めたら、ふつうのスクロールに任せる（CSS の touch-action: pan-y） */
function follow(area, isOpen, may = () => true) {
  let start = null, drag = false;
  area.addEventListener('pointerdown', (e) => {
    start = e.pointerType !== 'mouse' && e.isPrimary && may() && !ownsSideways(e.target, area) ? { x: e.clientX, y: e.clientY, t: performance.now(), open: isOpen() ? 1 : 0 } : null;
    drag = false;
  });
  area.addEventListener('pointermove', (e) => {
    if (!start || !e.isPrimary) return;
    const dx = e.clientX - start.x, dy = e.clientY - start.y;
    if (!drag) {
      if (Math.hypot(dx, dy) < 12) return;
      if (Math.abs(dx) < Math.abs(dy) * 1.5 || (start.open ? dx > 0 : dx < 0)) { start = null; return; }
      drag = true;
      start.x = e.clientX;   // 決まった所から動かし始める（飛ばない）
      try { area.setPointerCapture(e.pointerId); } catch { /* もう離れている */ }
      if (!start.open) from = document.activeElement;
      show();
      return;
    }
    put(Math.min(1, Math.max(0, start.open + (e.clientX - start.x) / el.querySelector('.panel').offsetWidth)), false);
  });
  const end = (e) => {
    const was = start;
    start = null;
    if (!was || !drag) return;
    drag = false;
    swallowNextClick();
    const speed = (e.clientX - was.x) / Math.max(1, performance.now() - was.t);   // 速く払ったら、途中でもその向きへ
    settle(e.type === 'pointercancel' ? was.open : Math.abs(speed) > 0.35 ? (speed > 0 ? 1 : 0) : open > 0.4 ? 1 : 0);
  };
  area.addEventListener('pointerup', end);
  area.addEventListener('pointercancel', end);
}
/** ← のある画面：右へ払うと親へ。払っている間は、左の端に印を出す */
function pullBack(area, backOf) {
  const FAR = 72;
  const mark = h(`<div class="pull" aria-hidden="true">${icon.back(22)}</div>`);
  document.body.append(mark);
  let start = null, dx = 0;
  const show = (v) => { mark.style.setProperty('--pull', Math.min(1, v / FAR)); mark.classList.toggle('far', v >= FAR); };
  area.addEventListener('pointerdown', (e) => {
    start = e.pointerType !== 'mouse' && e.isPrimary && backOf() && !ownsSideways(e.target, area) ? { x: e.clientX, y: e.clientY, drag: false } : null;
    dx = 0;
  });
  area.addEventListener('pointermove', (e) => {
    if (!start || !e.isPrimary) return;
    dx = e.clientX - start.x;
    const dy = e.clientY - start.y;
    if (!start.drag) {
      if (Math.hypot(dx, dy) < 12) return;
      if (dx < Math.abs(dy) * 1.5) { start = null; return; }
      start.drag = true;
      try { area.setPointerCapture(e.pointerId); } catch { /* もう離れている */ }
    }
    show(Math.max(0, dx));
  });
  const end = (e) => {
    const was = start;
    start = null;
    show(0);
    if (!was?.drag) return;
    swallowNextClick();
    if (e.type === 'pointerup' && dx >= FAR) goBack(backOf()?.getAttribute('href') ?? '#/gallery');   // 端からのスワイプは iOS が取るので、pointercancel が来る（2 回は戻らない）
  };
  area.addEventListener('pointerup', end);
  area.addEventListener('pointercancel', end);
}
export function bindDrawer(screen) {
  const backOf = () => screen.querySelector('.top .back');
  follow(screen, () => false, () => !backOf());
  pullBack(screen, backOf);
}
window.addEventListener('hashchange', closeDrawer);
