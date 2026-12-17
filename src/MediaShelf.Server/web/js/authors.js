// 作者別（2026-12-17 ユーザー希望「ギャラリー画面のトップバーはメディア別、作者別、コミケモード」）。一覧は PC の本体に聞く。
// #/authors 一覧・#/authors?a=<作者のキー>&n=<名前> その人の作品（並べ方・開く・長押しの操作は、メディアの中と同じ desk.js の showWorks）。
import { store } from './api.js';
import { desk, dropBroken, isTurn, kindIcon, newTurn, problem, ready, showWorks, STARTING, thumb } from './desk.js';
import { icon } from './icons.js';
import { applyPendingScroll, esc, placeTabs, setScreen, viewButton, viewSheet } from './main.js';

const A = { q: '', searching: false, items: [], total: 0, get sort() { return store.get('authors.sort', 'name'); }, set sort(v) { store.set('authors.sort', v); } };
const SORTS = [['name', '名前順'], ['new', '新しく届いた順'], ['count', '作品の多い順']];
const authorLink = (a) => `#/authors?${new URLSearchParams({ a: a.key, n: a.name })}`;

const card = (a) => `<a class="dwork" href="${esc(authorLink(a))}"><span class="dpic"><span class="ph">${a.cover ? kindIcon(a.cover.kind) : icon.person(26)}</span>${a.cover ? `<img src="${esc(thumb(a.cover))}" alt="" loading="lazy" decoding="async" draggable="false">` : ''}</span>
  <span class="t">${esc(a.name)}</span><span class="a">${a.count.toLocaleString()} 件・${esc(a.tmp ? '未登録' : a.media)}</span></a>`;

export async function showAuthors(params, keepScroll = false) {
  if (!ready(`<div class="top"><h1>ギャラリー</h1></div>${placeTabs('authors')}`, () => showAuthors(params))) return;
  if (params.get('a')) { showWorks('author', params); return; }
  const t = newTurn();
  const el = setScreen(`<div class="top"><h1>ギャラリー</h1><button class="icon-btn" data-act="search" aria-label="${A.searching ? '探すのをやめる' : '作者を探す'}">${A.searching ? icon.close() : icon.search()}</button></div>
    ${placeTabs('authors')}
    ${A.searching ? `<label class="search">${icon.search(20)}<input type="search" placeholder="作者の名前で探す" value="${esc(A.q)}" enterkeyhint="search" autocomplete="off"></label>` : ''}
    <div class="files-head"><span class="note" data-count></span>${viewButton(SORTS.find(([k]) => k === A.sort)[1])}</div>
    <div data-body><p class="note">読み込んでいます…</p></div>`, keepScroll);
  const body = el.querySelector('[data-body]');
  const restart = () => { A.items = []; showAuthors(params); };
  el.querySelector('[data-act="view"]').addEventListener('click', () => viewSheet([{ title: '並べ方', list: SORTS, cur: A.sort, pick: (k) => { A.sort = k; restart(); } }]));
  el.querySelector('[data-act="search"]').addEventListener('click', () => { A.searching = !A.searching; A.q = ''; restart(); if (A.searching) document.querySelector('.screen .search input')?.focus(); });
  let typing = 0;
  el.querySelector('.search input')?.addEventListener('input', (e) => { clearTimeout(typing); typing = setTimeout(() => { A.q = e.target.value; A.items = []; load(); }, 350); });

  const draw = () => {
    const left = A.total - A.items.length;
    el.querySelector('[data-count]').textContent = A.total ? `${A.total.toLocaleString()} 人` : '';
    body.innerHTML = A.total ? `<div class="dgrid">${A.items.map(card).join('')}</div>${left > 0 ? `<p style="text-align:center;margin:20px 0"><button class="btn" data-act="next">続きを出す（あと ${left.toLocaleString()} 人）</button></p>` : ''}`
      : `<div class="empty">${icon.person(40)}<h2>${A.q ? '見つかりません' : '作者はまだいません'}</h2><p>${A.q ? '名前の別の部分で探してください。' : '「作者^名前」のフォルダーの作品と、集めるで保存した作者が並びます。'}</p></div>`;
    body.querySelector('[data-act="next"]')?.addEventListener('click', () => load(true));
    if (A.total) dropBroken(body.querySelector('.dgrid'));
  };
  async function load(more = false) {
    const want = more ? A.items.length + 60 : Math.max(60, A.items.length);   // 戻ってきたときは、出していた数だけ読み直す
    const q = A.q;
    let items = more ? A.items : [], r;
    try {
      do {
        r = await desk('authors', { q, sort: A.sort, offset: items.length }, { waiting: () => { if (isTurn(t)) body.innerHTML = STARTING; }, alive: () => isTurn(t) });
        items = [...items, ...r.items];
      } while (items.length < want && items.length < r.total && r.items.length);
    } catch (e) {
      if (!isTurn(t)) return;
      body.innerHTML = problem(e.message);
      body.querySelector('[data-act="again"]').addEventListener('click', () => showAuthors(params));
      return;
    }
    if (!isTurn(t) || q !== A.q) return;
    A.items = items; A.total = r.total;
    draw();
    if (!more) applyPendingScroll();
  }
  await load();
}
