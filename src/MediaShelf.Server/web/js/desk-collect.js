// 集める（2026-12-17 ユーザー回答「GO の中に新着の一覧も出す」）。進み具合と届いたもの・PC が読んだサイトの一覧。
// サイトを開くのも保存するのも PC（PC のログインを使う）。この端末に来るのは、題名と小さな絵だけ。
import { store } from './api.js';
import { bindDeliver, deliverRow, unwant, want } from './deliver.js';
import { collectHead, desk, dropBroken, isTurn, newTurn, openWorkById, problem, say, STARTING } from './desk.js';
import { icon } from './icons.js';
import { actionSheet, applyPendingScroll, ask, bindPress, esc, setScreen } from './main.js';

const pic = (source, id) => `/api/desk/pic?${new URLSearchParams({ source, id })}`;
const siteLink = (source, url = '') => `#/desk/site?${new URLSearchParams({ s: source, ...(url ? { u: url } : {}) })}`;
async function tell(op, args, after) {
  try { say((await desk(op, args)).message); } catch (e) { await ask({ title: 'できませんでした', body: e.message, cancel: '閉じる' }); return false; }
  after?.();
  return true;
}

// ---------- 集めるの画面 ----------
const C = { arrived: [], total: 0 };

export async function showCollect() {
  const t = newTurn();
  const el = setScreen(`${collectHead()}
    <div data-body><p class="note" style="margin-top:16px">読み込んでいます…</p></div>`, true);
  const $ = (s) => el.querySelector(s);
  const body = $('[data-body]');

  let sites, jobs;
  const opts = { waiting: () => { if (isTurn(t)) body.innerHTML = STARTING; }, alive: () => isTurn(t) };
  try { sites = await desk('sites', {}, opts); jobs = await desk('jobs', {}, opts); } catch (e) {
    if (!isTurn(t)) return;
    body.innerHTML = problem(e.message);
    body.querySelector('[data-act="again"]').addEventListener('click', () => showCollect());
    return;
  }
  if (!isTurn(t)) return;
  body.innerHTML = `${sites.sites.length ? `<h2 class="section-title" style="margin-top:20px">サイトの新着を見る</h2><div class="sitegrid">${sites.sites.map((s) => `<a class="btn" href="${siteLink(s.source)}">${esc(s.name)}</a>`).join('')}</div>`
    : '<p class="note" style="margin:16px 4px">「R18 の作品を出さない」にしているので、サイトの一覧は出しません。</p>'}
    ${deliverRow()}<div data-jobs></div><div data-arrived></div>`;
  bindDeliver(body);
  const jobsBox = $('[data-jobs]'), arrivedBox = $('[data-arrived]');
  let jobsHtml = null, arrivedHtml = null;

  const jobHtml = (j, bad) => `<div class="item job" role="button" tabindex="0" data-source="${esc(j.source)}" data-id="${esc(j.id)}" data-bad="${bad ? 1 : ''}"><span class="fthumb">${icon.download(20)}<img src="${esc(pic(j.source, j.id))}" alt="" loading="lazy"></span>
    <span class="grow"><span class="fr-name">${esc(j.title)}</span><span class="note ellipsis" style="display:block">${esc(`${j.site}　${j.text ?? ''}`)}</span>${!bad && j.state === 'saving' && j.percent >= 0 ? `<span class="prog" style="display:block"><i style="width:${j.percent}%"></i></span>` : ''}</span></div>`;
  function draw() {
    const held = jobs.problems.filter((j) => j.state === 'stopped'), failed = jobs.problems.filter((j) => j.state !== 'stopped');
    const html = `${jobs.paused.map((p) => `<div class="banner light" style="margin:16px 0 0">${icon.pause(20)}<div class="grow">${esc(p.name)} の保存を止めています${p.reason ? `（${esc(p.reason)}）` : ''}</div><button class="act" data-resume="${esc(p.source)}">再開</button></div>`).join('')}
      ${jobs.active.length ? `<h2 class="section-title">保存しています（${jobs.active.length}）</h2><div class="list">${jobs.active.map((j) => jobHtml(j, false)).join('')}</div>` : ''}
      ${failed.length ? `<div class="files-head"><h2 class="section-title" style="margin:0;flex:1">取れなかったもの（${failed.length}）</h2><button class="link" data-act="retry-all">全部もう一度</button></div><div class="list">${failed.map((j) => jobHtml(j, true)).join('')}</div>` : ''}
      ${held.length ? `<h2 class="section-title">整理でよく消す作者なので、止めたもの（${held.length}）</h2><div class="list">${held.map((j) => jobHtml(j, true)).join('')}</div>` : ''}`;
    if (html !== jobsHtml) jobsBox.innerHTML = jobsHtml = html;
    const left = C.total - C.arrived.length;
    const got = C.arrived.length ? `<h2 class="section-title">届いたもの</h2><div class="dgrid">${C.arrived.map((a, i) => `<div class="dwork" role="button" tabindex="0" data-i="${i}" aria-label="${esc(a.title)}"><span class="dpic"><span class="ph">${icon.image(26)}</span><img src="${esc(pic(a.source, a.id ?? ''))}" alt="" loading="lazy" decoding="async"></span>
      <span class="t">${esc(a.title)}</span><span class="a">${esc(`${new Date(a.at).toLocaleDateString('ja-JP', { month: 'numeric', day: 'numeric' })} ${a.site}`)}</span></div>`).join('')}</div>${left > 0 ? `<p style="text-align:center;margin:20px 0"><button class="btn" data-act="older">前のものも出す（あと ${left.toLocaleString()} 件）</button></p>` : ''}`
      : `<div class="empty">${icon.download(40)}<h2>届いたものはまだありません</h2><p>サイトの新着から選ぶと、PC が保存します。</p></div>`;
    if (got !== arrivedHtml) arrivedBox.innerHTML = arrivedHtml = got;
  }
  const take = (r) => {
    jobs = r;
    // 続きまで出していたら、その分は残す（新しく届いたものを前に足す）
    const key = (a) => `${a.at}|${a.source}|${a.id}`, known = new Set(r.arrived.map(key)), last = r.arrived.at(-1)?.at ?? '';
    C.arrived = [...r.arrived, ...C.arrived.filter((a) => !known.has(key(a)) && Date.parse(a.at) <= Date.parse(last))];
    C.total = r.total;
    draw();
  };
  async function refresh() {
    try { const r = await desk('jobs'); if (isTurn(t)) take(r); } catch { /* 次に聞いたときに */ }
  }
  take(jobs);
  applyPendingScroll();
  dropBroken(jobsBox); dropBroken(arrivedBox);
  jobsBox.addEventListener('click', (e) => {
    const resume = e.target.closest('[data-resume]');
    if (resume) tell('pause', { source: resume.dataset.resume, on: false }, refresh);
    else if (e.target.closest('[data-act="retry-all"]')) tell('retry-all', {}, refresh);
  });
  const jobMenu = (x) => {
    const { source, id, bad } = x.dataset;
    const j = (bad ? jobs.problems : jobs.active).find((v) => v.source === source && v.id === id);
    if (!j) return;
    const args = { source, id };
    actionSheet({ title: j.title, sub: `${j.site}　${j.text ?? ''}` }, bad ? [
      { icon: icon.reload(20), label: j.state === 'stopped' ? 'それでも保存する' : 'もう一度保存する', run: () => tell('retry', args, refresh) },
      { icon: icon.close(20), label: '一覧から外す', run: () => tell('forget', args, refresh) },
    ] : [
      { icon: icon.close(20), label: '保存を取りやめる', danger: true, run: () => { unwant(source, id); tell('cancel', args, refresh); } },
      { icon: icon.pause(20), label: `${j.site} の保存をすべて止める`, run: () => tell('pause', { source, on: true }, refresh) },
    ]);
  };
  bindPress(jobsBox, '.job', jobMenu, jobMenu);
  const open = (x) => {
    const a = C.arrived[Number(x.dataset.i)];
    if (a.work) openWorkById(a.work, refresh); else say('PC のライブラリに見つかりません。まだ入っていないか、移したか消したあとです。');
  };
  bindPress(arrivedBox, '.dwork', open, open);
  arrivedBox.addEventListener('click', async (e) => {
    const b = e.target.closest('[data-act="older"]');
    if (!b || b.disabled) return;
    b.disabled = true;
    try {
      const r = await desk('jobs', { offset: C.arrived.length });
      if (!isTurn(t)) return;
      const key = (a) => `${a.at}|${a.source}|${a.id}`, known = new Set(C.arrived.map(key));
      C.arrived = [...C.arrived, ...r.arrived.filter((a) => !known.has(key(a)))];
      draw();
    } catch (err) { say(err.message); } finally { b.disabled = false; }
  });
  // 開いている間だけ、様子を聞き続ける（画面が裏にあるときは聞かない）
  while (isTurn(t)) {
    await new Promise((r) => setTimeout(r, jobs.active.length ? 3000 : 15000));
    if (isTurn(t) && document.visibilityState === 'visible') await refresh();
  }
}

// ---------- サイトの一覧 ----------
let site = null;   // { source, from, url, session, items, more, touched }
export function closeSite() { site = null; }

export async function showSite(params) {
  const t = newTurn();
  const source = params.get('s') ?? '', url = params.get('u') ?? '';
  let from = source;   // 作品の提供元（e-hentai の作品は hitomi。PC が答える）
  const hide = store.get('desk.hideSeen', true);
  const el = setScreen(`<div class="top"><a class="back" href="#/desk/collect" aria-label="集めるへ戻る">${icon.back()}</a><h1 class="h-folder" data-name>サイトの新着</h1>
      <button class="icon-btn" data-act="reload" aria-label="はじめから読み直す">${icon.reload()}</button></div>
    <div class="chips tight"><button class="chip" data-hide aria-pressed="${hide}">見たものを隠す</button></div>
    <div data-body><p class="sub desk-wait" role="status">PC がサイトを開いています…</p></div>`, true);
  const $ = (s) => el.querySelector(s);
  const body = $('[data-body]');
  $('[data-hide]').addEventListener('click', () => { store.set('desk.hideSeen', !hide); showSite(params); });
  $('[data-act="reload"]').addEventListener('click', () => { site = null; showSite(params); });
  desk('sites').then((r) => { const n = r.sites.find((s) => s.source === source)?.name; if (n && isTurn(t)) $('[data-name]').textContent = n; }).catch(() => { /* 名前がなくても使える */ });

  const waits = (i) => i.job === 'waiting' || i.job === 'saving';
  const shown = () => site.items.filter((i) => !hide || site.touched.has(i.id) || !(i.seen || i.saved));
  const stateOf = (i) => (i.saved ? ['done', '保存済み'] : waits(i) ? ['wait', '保存します'] : i.job === 'stopped' ? ['bad', '止めました'] : i.job ? ['bad', '取れません'] : i.seen ? ['seen', '確認済み'] : null);
  const tile = (i) => {
    const s = stateOf(i);
    return `<div class="dwork${s ? ` s-${s[0]}` : ''}" role="button" tabindex="0" data-id="${esc(i.id)}" aria-label="${esc(i.title ?? i.id)}${s ? `（${s[1]}）` : ''}"><span class="dpic tall"><span class="ph">${icon.image(26)}</span>${i.picture ? `<img src="${esc(pic(from, i.id))}" alt="" loading="lazy" decoding="async" draggable="false">` : ''}
      ${s ? `<span class="dmarks">${s[0] === 'seen' ? '' : icon.download(13)}${s[1]}</span>` : ''}</span><span class="t">${esc(i.title ?? `ID ${i.id}`)}</span>${i.author || i.posted ? `<span class="a">${esc([i.posted, i.author].filter(Boolean).join('・'))}</span>` : ''}</div>`;
  };
  function draw() {
    const list = shown(), hidden = site.items.length - list.length;
    body.innerHTML = `<p class="note" style="margin:0 4px 12px">${list.length ? '押すと PC に保存を頼みます。もう一度押すと取りやめます。' : ''}${hidden ? `見たもの ${hidden} 件を隠しています。` : ''}</p>
      ${list.length ? `<div class="dgrid two">${list.map(tile).join('')}</div>` : `<div class="empty">${icon.check(40)}<h2>${site.items.length ? 'ここまでは見終わっています' : '作品が見つかりません'}</h2><p>${site.items.length ? (site.more ? '続きを読むと、前のページの作品も出します。' : 'このページの作品は、どれも見終わっています。') : 'サイトにログインが要るか、作りが変わったのかもしれません。PC のサイトの画面で確かめてください。'}</p></div>`}
      <div class="sitebtns">${list.some((i) => !i.seen && !i.saved) ? `<button class="btn primary block" data-act="seen">${icon.check(20)}ここまで確認済みにする</button>` : ''}
      ${site.more ? '<button class="btn block" data-act="more">続きを読む</button>' : ''}</div>`;
    const grid = body.querySelector('.dgrid');
    if (grid) { dropBroken(grid); bindPress(grid, '.dwork', press, menu); }
    body.querySelector('[data-act="more"]')?.addEventListener('click', more);
    body.querySelector('[data-act="seen"]')?.addEventListener('click', async () => {
      const here = site, todo = shown().filter((i) => !i.seen);
      if (!await tell('site-seen', { source: from, ids: todo.map((i) => i.id) })) return;
      for (const i of todo) i.seen = true;
      here.touched.clear();
      if (!isTurn(t)) return;
      draw();
      if (here.more) more();
    });
  }
  const redraw = (i) => { const x = isTurn(t) && [...body.querySelectorAll('.dwork')].find((v) => v.dataset.id === i.id); if (x) x.outerHTML = tile(i); };
  const itemOf = (x) => site.items.find((i) => i.id === x.dataset.id);
  // 頼んでいる間と、返ってきた直後は、同じ作品をもう一度押しても何もしない（2 度押しで、頼んですぐ取りやめてしまう）
  const busy = new Set();
  const once = (work) => async (i) => {
    if (busy.has(i.id)) return;
    busy.add(i.id);
    try { await work(i); } finally { setTimeout(() => busy.delete(i.id), 600); }
  };
  const save = once(async (i) => {
    site?.touched.add(i.id);
    i.job = 'waiting'; redraw(i);
    try {
      const r = await desk('save', { source: from, ids: [i.id] });
      say(r.message);
      i.seen = true;
      if (r.job === 'stopped') i.job = 'stopped'; else want({ type: 'collect', source: from, id: i.id });   // 止めたもの：もう一度押すと、それでも保存する
    } catch (e) { i.job = null; say(e.message); }
    redraw(i);
  });
  const cancel = once(async (i) => {
    try { say((await desk('cancel', { source: from, id: i.id })).message); } catch (e) {
      say(e.message);
      if (!e.status || e.status === 401 || e.status >= 500) return;   // 頼めなかった：保存は続いている
      i.saved = true;   // 「もう終わっています」
    }
    if (!i.saved) unwant(from, i.id);
    i.job = null;
    redraw(i);
  });
  function press(x) {
    const i = itemOf(x);
    if (waits(i)) cancel(i); else if (i.saved) say('もう保存してあります。'); else save(i);
  }
  function menu(x) {
    const i = itemOf(x);
    actionSheet({ title: i.title ?? `ID ${i.id}`, sub: stateOf(i)?.[1] ?? '' }, [
      waits(i) ? { icon: icon.close(20), label: '保存を取りやめる', run: () => cancel(i) } : { icon: icon.download(20), label: i.job === 'stopped' ? 'それでも PC に保存する' : 'PC に保存する', run: () => save(i) },
      ...(i.seen ? [] : [{ icon: icon.check(20), label: '確認済みにする', run: async () => { if (await tell('site-seen', { source: from, ids: [i.id] })) { i.seen = true; if (isTurn(t)) draw(); } } }]),
    ]);
  }
  async function more() {
    const b = body.querySelector('.sitebtns');
    if (b) b.innerHTML = '<p class="sub desk-wait" role="status">PC が続きを読んでいます…</p>';
    const here = site;
    try {
      const r = await desk('site-more', { source, session: here.session });
      // PC はもう先へ進んでいるので、画面を替えていても足しておく（戻ったときに、この分が抜けないように）
      here.items.push(...r.items);
      here.more = r.more;
    } catch (e) { if (!isTurn(t)) return; say(e.message); }   // 「続きを読む」は残す（もう一度押せる）
    if (isTurn(t)) draw();
  }

  if (site && site.source === source && site.url === url) { from = site.from; draw(); applyPendingScroll(); return; }
  try {
    const r = await desk('site-open', { source, url }, { waiting: () => { if (isTurn(t)) body.innerHTML = STARTING; }, alive: () => isTurn(t) });
    if (!isTurn(t)) return;
    from = r.source ?? source;
    site = { source, from, url, session: r.session, items: r.items, more: r.more, touched: new Set() };
    draw();
  } catch (e) {
    if (!isTurn(t)) return;
    body.innerHTML = problem(e.message);
    body.querySelector('[data-act="again"]').addEventListener('click', () => showSite(params));
  }
}
