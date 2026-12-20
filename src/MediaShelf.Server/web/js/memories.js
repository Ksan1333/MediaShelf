// ギャラリーのいちばん上の「○年前の今日」（2026-12-20）。カメラで撮った写真と動画から、PC のサーバーが選ぶ（MediaShelf の本体は起こさない）。
// PC で「写真の流れ」を切っているとき・今日の分がないときは、何も出さない。「×」は、この端末で今日だけ隠す。
import { isOff, request, store } from './api.js';
import { dropBroken, kindIcon, openWorkById } from './desk.js';
import { openWork } from './files.js';
import { icon } from './icons.js';
import { bindPress, esc, h } from './main.js';

const FRESH = 10 * 60000;
const today = () => new Date().toLocaleDateString('sv-SE');
let last = null;   // { day, at, data }（画面を行き来するたびに読み直さない）

const tile = (w) => `<div class="mem" role="button" tabindex="0" data-id="${esc(w.id)}" aria-label="${w.year}年の${w.kind === 'video' ? '動画' : '写真'} ${esc(w.title)}">
  <span class="dpic"><span class="ph">${kindIcon(w.kind)}</span><img src="/api/shelf/memories/${encodeURIComponent(w.id)}/thumb?v=${encodeURIComponent(w.v)}" alt="" loading="lazy" decoding="async" draggable="false">
    ${w.kind === 'video' ? `<span class="dplay">${icon.play(16)}</span>` : ''}<span class="dmarks">${w.year}年</span></span></div>`;

/** before の前に帯を出す。alive は、まだその画面にいるか */
export async function showMemories(before, alive) {
  if (isOff('photos') || store.get('memories.hidden', '') === today()) return;
  const draw = () => {
    if (!alive()) return;
    before.parentElement.querySelector('.memories')?.remove();
    const { data } = last;
    if (!data?.items.length) return;
    const el = h(`<section class="memories"><div class="mem-head"><h2>${esc(data.title)}</h2><button class="icon-btn" data-act="hide" aria-label="今日は出さない">${icon.close(20)}</button></div><div class="mem-row">${data.items.map(tile).join('')}</div></section>`);
    before.before(el);
    dropBroken(el);
    const workOf = (x) => data.items.find((w) => w.id === x.dataset.id);
    bindPress(el, '.mem', (x) => openWork(workOf(x), data.items), (x) => openWorkById(x.dataset.id, () => { last.at = 0; showMemories(before, alive); }));
    el.querySelector('[data-act="hide"]').addEventListener('click', () => { store.set('memories.hidden', today()); el.remove(); });
  };
  if (last?.day === today()) { draw(); if (Date.now() - last.at < FRESH) return; }
  let data;
  try { data = await request('GET', 'shelf/memories'); } catch { return; }   // 前の版の PC・つながらない：帯を出さないだけ
  const same = last?.day === today() && JSON.stringify(last.data) === JSON.stringify(data);
  last = { day: today(), at: Date.now(), data };
  if (!same) draw();
}
