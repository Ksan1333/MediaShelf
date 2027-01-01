// 会場の地図の絵（ホールの間の通り方・入場の列など。PC の配置図の「会場の地図」で入れたもの）を大きく見る（2027-01-01）。
// 配置図の右上と、ホールを回り終わったときのカードから開く。指の操作は、ほかの絵と同じ（photo.js）。
import { lostPicture, venuePictures } from './comike-data.js';
import { icon } from './icons.js';
import { esc, h } from './main.js';
import { bindPhoto } from './photo.js';
import { pushOver } from './trail.js';

let view = null;

function close() {
  if (!view) return;
  view.el.remove();
  document.removeEventListener('keydown', view.onKey, true);
  view = null;
}
window.addEventListener('popstate', close);
const leave = () => (history.state?.viewer ? history.back() : close());

export function openVenue() {
  close();
  const pics = venuePictures();
  if (!pics.length) return;
  const el = h('<div class="reader fview cview" role="dialog" aria-modal="true" aria-label="会場の地図"></div>');
  view = { el, pics, i: 0, zoom: { s: 1, x: 0, y: 0 }, foot: 0, onKey: null };
  view.onKey = (e) => {   // 下の配置図のキー（Esc で閉じる）より先に受ける
    const step = { ArrowLeft: () => go(-1), ArrowRight: () => go(1), Escape: leave }[e.key];
    if (step) { e.preventDefault(); e.stopImmediatePropagation(); step(); }
  };
  document.addEventListener('keydown', view.onKey, true);
  document.body.append(el);
  pushOver({ viewer: true });
  bindPhoto(view, { image: () => true, step: go, leave });
  el.addEventListener('click', (e) => {
    const b = e.target.closest('button');
    if (b?.dataset.act === 'close') leave(); else if (b?.dataset.go) go(Number(b.dataset.go));
  });
  draw();
}

function go(d) { if (view?.pics[view.i + d]) { view.i += d; draw(); } }

function draw() {
  const { el, pics, i } = view, pic = pics[i], at = new Date(pic.at);
  const when = `${at.getMonth() + 1}/${at.getDate()} ${at.getHours()}:${String(at.getMinutes()).padStart(2, '0')}`;
  view.zoom = { s: 1, x: 0, y: 0 };
  el.classList.remove('zoomed');
  el.innerHTML = `
    <div class="stage fv-stage"><div class="spread fv-photo"><img class="fv-img" src="${esc(pic.src)}" alt="会場の地図 ${i + 1}" draggable="false"></div></div>
    <div class="chrome topbar"><button class="icon-btn" data-act="close" aria-label="閉じる">${icon.close()}</button><div class="title">会場の地図${pics.length > 1 ? `　${i + 1} / ${pics.length}` : ''}</div></div>
    <div class="chrome bottombar"><div class="cv-bar"><button class="icon-btn" data-go="-1" aria-label="前の絵" ${i ? '' : 'disabled'}>${icon.back()}</button>
      <p class="note cv-when">${pic.url ? `${when} の<a href="${esc(pic.url)}" target="_blank" rel="noopener noreferrer">投稿</a>` : `${when} に入れた画像`}。通り方は変わることがあります</p>
      <button class="icon-btn" data-go="1" aria-label="次の絵" ${i + 1 < pics.length ? '' : 'disabled'}>${icon.chevron()}</button></div></div>`;
  el.querySelector('.fv-img').addEventListener('error', (e) => { lostPicture(pic.src); e.target.replaceWith(h('<div class="fv-msg"><p>この絵を読めませんでした。端末に保存していない絵は、PC につながっているときに見られます。</p></div>')); });
  el.style.setProperty('--foot', `${el.querySelector('.bottombar').offsetHeight}px`);
  if (pics[i + 1]) new Image().src = pics[i + 1].src;   // 次の絵を先に読んでおく
}
