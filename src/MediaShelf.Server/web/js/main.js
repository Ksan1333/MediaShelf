// MediaShelf Go：画面の切り替えと、ギャラリー・シリーズ・作品・検索・転送・設定の画面。
// 下のメニューは「ギャラリー／転送／前回開いた作品（真ん中・大きく）／検索／設定」で固定（2026-11-30 ユーザー決定）。
import { api, coverUrl, net, progress, settings, store } from './api.js';
import { icon } from './icons.js';
import { closeReader, openReader } from './reader.js';

const app = document.getElementById('app');
export const esc = (s) => String(s ?? '').replace(/[&<>"']/g, (c) => ({ '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;', "'": '&#39;' })[c]);
const h = (html) => { const t = document.createElement('template'); t.innerHTML = html.trim(); return t.content.firstElementChild; };

const view = { tab: 'pc', sort: 'recent', filter: 'all', query: '' };
let screen = null;     // 今の画面の要素
let recent = null;     // 前回開いた作品

// ---------- 起動 ----------
async function boot() {
  try {
    const me = await api.me();
    net.place = me.place === 'away' ? 'away' : 'home';
  } catch {
    net.online = false;
  }
  app.innerHTML = '';
  screen = h('<main class="screen"></main>');
  app.append(screen, navBar());
  window.addEventListener('hashchange', route);
  route();
  refreshRecent();
}

function navBar() {
  const nav = h(`<nav class="nav" aria-label="メニュー">
    <a href="#/gallery" data-tab="gallery">${icon.gallery()}<span>ギャラリー</span></a>
    <a href="#/transfer" data-tab="transfer">${icon.transfer()}<span>転送</span></a>
    <a href="#/resume" class="center" data-tab="resume" aria-label="前回開いた作品"><span class="pod empty-pod">${icon.book(26)}</span></a>
    <a href="#/search" data-tab="search">${icon.search()}<span>検索</span></a>
    <a href="#/settings" data-tab="settings">${icon.settings()}<span>設定</span></a>
  </nav>`);
  return nav;
}

async function refreshRecent() {
  // 真ん中は「この端末で最後に開いた作品」と PC の最新のうち新しいほう
  const local = store.get('last', null);
  let item = null;
  if (net.canReadPc) {
    try { item = await api.recent(); } catch { /* つながらなければ端末の記録だけ */ }
  }
  if (local && (!item || Date.parse(local.at) > Date.parse(item.lastOpenedAt ?? 0))) {
    try { item = net.canReadPc ? await api.work(local.id) : null; } catch { /* そのまま */ }
  }
  recent = item;
  const pod = document.querySelector('.nav .pod');
  if (!pod) return;
  if (!item) { pod.className = 'pod empty-pod'; pod.innerHTML = icon.book(26); return; }
  const p = progress.local(item.id) ?? item.progress;
  const pct = p ? (p.finished ? 100 : Math.round((p.page + 1) / item.pages * 100)) : 0;
  pod.className = 'pod';
  pod.innerHTML = `<img src="${esc(coverUrl(item.cover))}" alt=""><span class="ring"><i style="width:${pct}%"></i></span>`;
  pod.parentElement.setAttribute('aria-label', `前回開いた作品：${item.title}（${pct}%）`);
}

// ---------- 画面の切り替え ----------
function route() {
  const [, name = 'gallery', id = ''] = location.hash.replace(/^#/, '').split('/');
  const params = new URLSearchParams(location.hash.split('?')[1] ?? '');
  document.querySelectorAll('.nav a').forEach((a) => {
    const on = a.dataset.tab === name || (name !== 'search' && name !== 'transfer' && name !== 'settings' && a.dataset.tab === 'gallery' && name !== 'resume');
    if (on) a.setAttribute('aria-current', 'page'); else a.removeAttribute('aria-current');
  });
  const idClean = decodeURIComponent(id.split('?')[0]);
  if (name !== 'read' && name !== 'resume') closeReader();
  switch (name) {
    case 'series': return showSeries(idClean);
    case 'work': return showWork(idClean);
    case 'read': return startReading(idClean, params.get('p'));
    case 'resume': return resume();
    case 'search': return showSearch();
    case 'transfer': return showTransfer();
    case 'settings': return showSettings();
    default: return showGallery();
  }
}

function setScreen(html) {
  screen.innerHTML = `<div class="wide">${html}</div>`;
  screen.scrollTop = 0;
  return screen.firstElementChild;
}

function awayBanner() {
  if (net.place === 'home' || !net.online) {
    return net.online ? '' : `<div class="banner">${icon.cloudOff(20)}<div class="grow">PC につながっていません。保存済みの作品だけ読めます。</div></div>`;
  }
  if (net.canReadPc) {
    return `<div class="banner light">${icon.wifi(20)}<div class="grow">外出先です。データを少なくするため、表紙とページを小さくして読みます。</div></div>`;
  }
  return `<div class="banner">${icon.cloudOff(20)}<div class="grow">外出先です。モバイル通信を使わないよう、保存済みの作品だけ読めます。</div><button class="act" data-act="wifi">今は Wi-Fi</button></div>`;
}
function bindBanner(root) {
  root.querySelector('[data-act="wifi"]')?.addEventListener('click', () => { net.wifiHere = true; route(); refreshRecent(); });
}

// ---------- ギャラリー ----------
function bookHtml(item) {
  const isSeries = item.type === 'series';
  const href = isSeries ? `#/series/${encodeURIComponent(item.id)}` : `#/work/${encodeURIComponent(item.id)}`;
  const p = !isSeries ? (progress.local(item.id) ?? item.progress) : null;
  const pct = isSeries ? item.percent : p ? (p.finished ? 100 : Math.round((p.page + 1) / item.pages * 100)) : 0;
  const st = isSeries ? item.state : !p ? 'unread' : p.finished ? 'finished' : 'reading';
  const badge = st === 'finished' ? '<span class="state done">読了</span>' : st === 'unread' && Date.now() - Date.parse(item.addedAt) < 7 * 864e5 ? '<span class="state new">新着</span>' : '';
  const sub = isSeries ? `${item.count} 冊${item.finishedCount ? `・${item.finishedCount} 冊読了` : ''}` : item.author;
  return `<a class="book" href="${href}">
    <span class="cover"><img src="${esc(coverUrl(item.cover))}" alt="" loading="lazy">
      ${isSeries ? `<span class="count">${item.count}</span>` : ''}${badge}
      ${st === 'reading' || (isSeries && pct > 0 && pct < 100) ? `<span class="bar"><i style="width:${pct}%"></i></span>` : ''}</span>
    <span class="t">${esc(item.title)}</span><span class="a">${esc(sub)}</span></a>`;
}

async function showGallery() {
  const sorts = [['recent', '最近読んだ順'], ['title', 'タイトル'], ['author', '作者'], ['added', '追加した順']];
  const filters = [['all', 'すべて'], ['unread', '未読'], ['reading', '読書中'], ['finished', '読了']];
  const root = setScreen(`
    <div class="top"><h1>ギャラリー</h1></div>
    ${awayBanner()}
    <div style="display:flex;align-items:center;gap:8px;margin-bottom:12px">
      <div class="seg" role="group" aria-label="見る場所">
        <button data-tab="pc" aria-pressed="${view.tab === 'pc'}">PC の棚</button>
        <button data-tab="saved" aria-pressed="${view.tab === 'saved'}">保存済み</button>
      </div>
      <label class="sort"><span class="sr">並べ替え</span><select data-sort>${sorts.map(([k, l]) => `<option value="${k}" ${view.sort === k ? 'selected' : ''}>${l}</option>`).join('')}</select>${icon.chevron(14)}</label>
    </div>
    <div class="chips" aria-label="絞り込み">${filters.map(([k, l]) => `<button class="chip" data-filter="${k}" aria-pressed="${view.filter === k}">${l}</button>`).join('')}</div>
    <div class="body"></div>`);
  bindBanner(root);
  root.querySelectorAll('[data-tab]').forEach((b) => b.addEventListener('click', () => { view.tab = b.dataset.tab; showGallery(); }));
  root.querySelector('[data-sort]').addEventListener('change', (e) => { view.sort = e.target.value; showGallery(); });
  root.querySelectorAll('[data-filter]').forEach((b) => b.addEventListener('click', () => { view.filter = b.dataset.filter; showGallery(); }));
  const body = root.querySelector('.body');
  if (view.tab === 'saved' || !net.canReadPc) {
    body.innerHTML = `<div class="empty">${icon.book(40)}<h2>保存した作品はまだありません</h2>
      <p>家の Wi-Fi で作品を開いて「保存」を押すと、電波のない所でも読めるようになります（保存は次の段階で使えるようになります）。</p></div>`;
    return;
  }
  body.innerHTML = '<p class="note">読み込んでいます…</p>';
  try {
    const { items } = await api.works({ sort: view.sort, filter: view.filter });
    body.innerHTML = items.length
      ? `<div class="shelf">${items.map(bookHtml).join('')}</div>`
      : `<div class="empty"><h2>該当する作品はありません</h2><p>絞り込みを「すべて」に戻してください。</p></div>`;
  } catch {
    body.innerHTML = '<div class="empty"><h2>PC の棚を読めませんでした</h2><p>PC の MediaShelf Server が動いているか確かめてください。</p></div>';
  }
}

// ---------- シリーズ ----------
async function showSeries(id) {
  const root = setScreen(`<div class="top"><a class="back" href="#/gallery" aria-label="戻る">${icon.back()}</a><h1></h1></div><p class="note">読み込んでいます…</p>`);
  let s;
  try { s = await api.series(id); } catch { root.querySelector('.note').textContent = 'シリーズを読めませんでした。'; return; }
  const next = s.next && s.volumes.find((v) => v.id === s.next.id);
  const nextP = next ? (progress.local(next.id) ?? next.progress) : null;
  const nextText = !next ? '全巻読了' : nextP && !nextP.finished ? `続きを読む：${next.series.label}（${nextP.page + 1} ページ）` : `読む：${next.series.label}`;
  root.innerHTML = `
    <div class="top"><a class="back" href="#/gallery" aria-label="戻る">${icon.back()}</a><h1 class="sr">${esc(s.title)}</h1></div>
    <div class="hero">
      <span class="cover"><img src="${esc(coverUrl(s.cover))}" alt=""></span>
      <div class="info"><h2>${esc(s.title)}</h2><div class="meta">${esc(s.author)}</div>
        <div class="meta">${s.count} 冊・${s.finishedCount} 冊読了</div></div>
    </div>
    <div class="actions">${next ? `<a class="btn primary block" href="#/read/${encodeURIComponent(next.id)}">${icon.book(20)}${esc(nextText)}</a>` : `<span class="btn block">${nextText}</span>`}</div>
    <div class="section-title">巻</div>
    <div class="shelf">${s.volumes.map((v) => volumeHtml(v)).join('')}</div>`;
}
function volumeHtml(v) {
  const p = progress.local(v.id) ?? v.progress;
  const st = !p ? 'unread' : p.finished ? 'finished' : 'reading';
  const pct = p ? (p.finished ? 100 : Math.round((p.page + 1) / v.pages * 100)) : 0;
  return `<a class="book" href="#/work/${encodeURIComponent(v.id)}">
    <span class="cover"><img src="${esc(coverUrl(v.cover))}" alt="" loading="lazy">
      ${st === 'finished' ? '<span class="state done">読了</span>' : ''}${st === 'reading' ? `<span class="bar"><i style="width:${pct}%"></i></span>` : ''}</span>
    <span class="t">${esc(v.series.label)}</span><span class="a ${v.series.duplicate ? 'dup' : ''}">${v.series.duplicate ? '重複（同じ巻がもう 1 冊）' : `${v.pages} ページ`}</span></a>`;
}

// ---------- 作品 ----------
async function showWork(id) {
  const root = setScreen(`<div class="top"><a class="back" href="#/gallery" aria-label="戻る">${icon.back()}</a></div><p class="note">読み込んでいます…</p>`);
  let w;
  try { w = await api.work(id); } catch { root.querySelector('.note').textContent = '作品を読めませんでした。'; return; }
  const back = w.series ? `#/series/${encodeURIComponent(w.series.id)}` : '#/gallery';
  const p = progress.local(w.id) ?? w.progress;
  const reading = p && !p.finished && p.page > 0;
  root.innerHTML = `
    <div class="top"><a class="back" href="${back}" aria-label="戻る">${icon.back()}</a><h1 class="sr">${esc(w.title)}</h1></div>
    <div class="hero">
      <span class="cover"><img src="${esc(coverUrl(w.cover))}" alt=""></span>
      <div class="info"><h2>${esc(w.title)}</h2><div class="meta">${esc(w.author)}</div>
        <div class="meta">${w.pages} ページ${p ? (p.finished ? '・読了' : `・${p.page + 1} ページまで`) : ''}</div>
        <div class="tags">${(w.tags ?? []).map((t) => `<span class="tag">${esc(t)}</span>`).join('')}</div></div>
    </div>
    <div class="actions">
      <a class="btn primary block" href="#/read/${encodeURIComponent(w.id)}">${icon.book(20)}${reading ? `続きから（${p.page + 1} ページ）` : p?.finished ? 'もう一度読む' : '読む'}</a>
      ${reading ? `<a class="btn" href="#/read/${encodeURIComponent(w.id)}?p=0">はじめから</a>` : ''}
    </div>
    ${w.series?.duplicate ? '<p class="note dup">この巻はシリーズの中で番号が重なっています（別の版か、同じものがもう 1 冊）。</p>' : ''}
    ${(w.bookmarks ?? []).length ? `<div class="section-title">しおり</div><div class="list">${w.bookmarks.map((b) => `<a class="item" href="#/read/${encodeURIComponent(w.id)}?p=${b}">${icon.bookmarkOn(20)}<span class="grow">${b + 1} ページ</span>${icon.chevron(18)}</a>`).join('')}</div>` : ''}
    ${w.next ? `<div class="section-title">次の巻</div><div class="list"><a class="item" href="#/work/${encodeURIComponent(w.next.id)}"><span class="grow">${esc(w.next.label)}</span>${icon.chevron(18)}</a></div>` : ''}`;
}

// ---------- 読む ----------
async function startReading(id, pageParam) {
  if (!net.canReadPc) { history.replaceState(null, '', '#/gallery'); showGallery(); return; }
  await openReader(id, { page: pageParam != null ? Number(pageParam) : null, onClose: (w) => {
    refreshRecent();
    // ビューアから戻る：シリーズの巻ならシリーズの画面、そうでなければ作品の画面（続けて読んだ巻でも同じ）
    location.replace(w?.series ? `#/series/${encodeURIComponent(w.series.id)}` : `#/work/${encodeURIComponent(w?.id ?? id)}`);
  }, onNext: (nextId) => { location.replace(`#/read/${encodeURIComponent(nextId)}`); } });
}
async function resume() {
  if (!recent) await refreshRecent();
  if (!recent) { location.replace('#/gallery'); return; }
  if (!net.canReadPc) { location.replace('#/gallery'); return; }
  await openReader(recent.id, { page: null, onClose: () => { refreshRecent(); location.replace('#/gallery'); },
    onNext: (nextId) => location.replace(`#/read/${encodeURIComponent(nextId)}`) });
}

// ---------- 検索 ----------
let searchTimer = null;
function showSearch() {
  const root = setScreen(`
    <div class="top"><h1>検索</h1></div>
    ${awayBanner()}
    <label class="search">${icon.search(20)}<input type="search" placeholder="タイトル・作者・タグ" value="${esc(view.query)}" enterkeyhint="search" autocomplete="off"></label>
    <div class="body"></div>`);
  bindBanner(root);
  const input = root.querySelector('input');
  const body = root.querySelector('.body');
  const run = async () => {
    view.query = input.value;
    if (!view.query.trim()) { body.innerHTML = '<p class="note">作品・シリーズ・作者・タグから探します。</p>'; return; }
    if (!net.canReadPc) { body.innerHTML = '<p class="note">外出先では保存済みの作品の中だけを探します（保存は次の段階で使えるようになります）。</p>'; return; }
    try {
      const { items } = await api.works({ q: view.query, sort: 'title' });
      body.innerHTML = items.length ? `<p class="note" style="margin:0 4px 10px">${items.length} 件</p><div class="shelf">${items.map(bookHtml).join('')}</div>`
        : '<div class="empty"><h2>見つかりませんでした</h2><p>別の言葉で探してください。</p></div>';
    } catch { body.innerHTML = '<p class="note">PC につながりませんでした。</p>'; }
  };
  input.addEventListener('input', () => { clearTimeout(searchTimer); searchTimer = setTimeout(run, 250); });
  run();
  if (!view.query) setTimeout(() => input.focus(), 50);
}

// ---------- 転送 ----------
function showTransfer() {
  setScreen(`
    <div class="top"><h1>転送</h1></div>
    <div class="section-title">オフライン保存</div>
    <div class="list"><div class="item"><span class="grow">保存中の作品はありません</span></div></div>
    <p class="note" style="margin:8px 4px 0">作品の保存（電波のない所で読むため）は次の段階で使えるようになります。モバイル通信のときは、使う量を出してから保存します。</p>
    <div class="section-title">PC のフォルダー</div>
    <div class="list"><div class="item"><span class="grow">PC のフォルダーをたどる・スマホに保存・PC へ送る</span><span class="val">準備中</span></div></div>
    <p class="note" style="margin:8px 4px 0">MediaRelay の転送（撮影日時を変えずにやり取り）を MediaShelf に移したあと、ここに入ります。それまでは MediaRelay を使ってください。</p>`);
}

// ---------- 設定 ----------
async function showSettings() {
  const root = setScreen(`
    <div class="top"><h1>設定</h1></div>
    <div class="section-title">つないでいる PC</div>
    <div class="list">
      <div class="item"><span class="grow">PC</span><span class="val" data-k="pc">確かめています…</span></div>
      <div class="item"><span class="grow">今いる場所</span><span class="val">${net.place === 'home' ? '家' : '外出先'}</span></div>
    </div>
    <div class="section-title">外出先の扱い</div>
    <div class="list">
      ${[['saved', '保存済みだけ読む（モバイル通信を使わない）'], ['free', '制限しない（外でも PC の棚を小さくして読む）']].map(([k, l]) => `
      <button class="item" style="width:100%" data-away="${k}"><span class="grow">${l}</span>${settings.away === k ? '<span style="color:var(--accent-text)">選択中</span>' : ''}</button>`).join('')}
    </div>
    <p class="note" style="margin:8px 4px 0">外の Wi-Fi にいるときは、ギャラリーの上の「今は Wi-Fi」でその場だけ PC の棚を読めます。</p>
    <div class="section-title">読み方の既定</div>
    <div class="list">
      ${[['rtl', '右とじ（日本の漫画）'], ['ltr', '左とじ']].map(([k, l]) => `
      <button class="item" style="width:100%" data-dir="${k}"><span class="grow">${l}</span>${settings.direction === k ? '<span style="color:var(--accent-text)">選択中</span>' : ''}</button>`).join('')}
      <button class="item" style="width:100%" data-spread><span class="grow">横向きのとき見開きにする</span><span class="val">${settings.spread ? 'オン' : 'オフ'}</span></button>
    </div>
    <p class="note" style="margin:16px 4px 0">MediaShelf Go（PC の MediaShelf の棚を、iPhone で読む画面）</p>`);
  root.querySelectorAll('[data-away]').forEach((b) => b.addEventListener('click', () => { settings.away = b.dataset.away; showSettings(); refreshRecent(); }));
  root.querySelectorAll('[data-dir]').forEach((b) => b.addEventListener('click', () => { settings.direction = b.dataset.dir; showSettings(); }));
  root.querySelector('[data-spread]').addEventListener('click', () => { settings.spread = !settings.spread; showSettings(); });
  try {
    const p = await api.ping();
    root.querySelector('[data-k="pc"]').textContent = p.serverName;
  } catch { root.querySelector('[data-k="pc"]').textContent = 'つながっていません'; }
}

boot();
