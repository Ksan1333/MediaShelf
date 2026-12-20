// コレクション（2026-12-20）。一覧は PC の本体に聞く。鍵付きのものは、PC が返さない。
// #/collections 一覧・#/collections?c=<ID>&n=<名前>&r=<条件で作ったものは 1> その中（並べ方・開く・長押しの操作は desk.js の showWorks）。
import { desk, dropBroken, isTurn, kindIcon, newTurn, problem, ready, showWorks, STARTING, thumb } from './desk.js';
import { icon } from './icons.js';
import { applyPendingScroll, esc, setScreen } from './main.js';

const HEAD = '<div class="top"><h1>コレクション</h1></div>';
const link = (c) => `#/collections?${new URLSearchParams({ c: c.id, n: c.name, ...(c.rule ? { r: '1' } : {}) })}`;
const card = (c) => `<a class="dwork" href="${esc(link(c))}"><span class="dpic"><span class="ph">${c.cover ? kindIcon(c.cover.kind) : icon.layers(26)}</span>${c.cover ? `<img src="${esc(thumb(c.cover))}" alt="" loading="lazy" decoding="async" draggable="false">` : ''}</span>
  <span class="t">${esc(c.name)}</span><span class="a">${esc([`${c.count.toLocaleString()} 件`, c.period].filter(Boolean).join('・'))}</span></a>`;

export async function showCollections(params) {
  if (!ready(HEAD, () => showCollections(params))) return;
  if (params.get('c')) { showWorks('collection', params); return; }
  const t = newTurn();
  const body = setScreen(`${HEAD}<div data-body><p class="note">読み込んでいます…</p></div>`).querySelector('[data-body]');
  let items;
  try { ({ items } = await desk('collections', {}, { waiting: () => { if (isTurn(t)) body.innerHTML = STARTING; }, alive: () => isTurn(t) })); } catch (e) {
    if (!isTurn(t)) return;
    body.innerHTML = problem(e.message);
    body.querySelector('[data-act="again"]').addEventListener('click', () => showCollections(params));
    return;
  }
  if (!isTurn(t)) return;
  body.innerHTML = items.length ? `<div class="dgrid">${items.map(card).join('')}</div>`
    : `<div class="empty">${icon.layers(40)}<h2>コレクションはまだありません</h2><p>作品を長押しして「コレクションに入れる」を選ぶと作れます。鍵付きのものは、PC でだけ見られます。</p></div>`;
  if (items.length) dropBroken(body.querySelector('.dgrid'));
  applyPendingScroll();
}
