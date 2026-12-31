// 保存済み（2026-12-17。下のメニューの「保存済み」）：この端末にオフライン保存した漫画・動画・音声・画像と、保存している途中のもの。PC につながらなくても使える。
// #/saved 一覧・#/saved/<作品 ID> フォルダーの作品（音声作品など）の中の一覧。入れる・消すのは offline.js、開くのは files.js のビューア。
import { api, net, progress } from './api.js';
import { askDropEvent, openSavedEvent } from './comike.js';
import { savedList } from './comike-data.js';
import { kindIcon, KINDS, say } from './desk.js';
import { fmtBytes, openSaved, savedEntries } from './files.js';
import { icon } from './icons.js';
import { actionSheet, applyPendingScroll, ask, awayBanner, bindBanner, bindPress, bindShelf, bookHtml, currentRoute, esc, savedAsItem, setScreen, startSaving } from './main.js';
import { moving } from './moveold.js';
import { cancelSave, enqueueMedia, fmtSize, isPlayable, offlineSupported, pauseAll, prefs, queue, removeSaved, resumeWifi, saved, soundSizes, takeUp } from './offline.js';

const V = { q: '', searching: false, kind: '' };
const kindOf = (m) => m.kind ?? 'manga';   // 種類を覚える前に保存したものは漫画
const ORDER = ['manga', 'video', 'audio', 'image', 'other'];
const nameOf = (k) => (k === 'other' ? 'ほか' : KINDS[k] || 'ほか');
const groupOf = (m) => (ORDER.includes(kindOf(m)) ? kindOf(m) : 'other');
export const thumbOf = (id) => `/saved/${encodeURIComponent(id)}/thumb`;

// ---------- 保存する・消す ----------
/** 保存の途中・止まったものの操作。止まったものは、作品の所からも続きを始められる */
export function queueActions(q) {
  const see = () => { location.hash = '#/saved'; };
  return [q.state === 'error' ? { icon: icon.download(20), label: '止まった保存を再開する', val: pctOf(q), run: () => { resumeWifi(q.id); say('続きから保存します。', { label: '見る', run: see }); } }
    : { icon: icon.download(20), label: q.state === 'wifi' ? stateText(q) : '保存しています', val: pctOf(q), run: see },
  { icon: icon.trash(20), label: saved.has(q.id) ? '取り直すのをやめる' : '保存をやめる（途中の分を消す）', danger: true, run: () => cancelSave(q.id) }];
}
/** 作品の操作のシートに足す行（保存済みなら消す、保存中なら進み具合とやめる、ほかは保存） */
export function offlineAction(works) {
  const one = works.length === 1 ? works[0] : null;
  if (one && saved.has(one.id)) return [{ icon: icon.trash(20), label: 'この端末から消す', val: fmtSize(saved.get(one.id).size), danger: true, run: () => removeAsk(one.id) }];
  const q = one && queue.get(one.id);
  if (q) return queueActions(q);
  const can = works.filter((w) => w.kind === 'manga' || canKeep(w));
  return can.length ? [{ icon: icon.download(20), label: 'オフライン保存（この端末に）', run: () => keepOffline(can) }] : [];
}
const canKeep = (w) => !!w.file && (w.file.kind !== 'file' || ['audio', 'text'].includes(w.file.open));
const isVideo = (w) => w.file?.kind === 'video';
/** 漫画のうち、PC の棚にあるもの（巻として保存する）。棚にない漫画（新着など）のフォルダーは、中の絵をそのまま保存する */
export const onShelf = (w) => api.work(w.id).then(() => true, (e) => { if (e.status && e.status < 500) return false; throw e; });   // つながらないだけなら、棚にないとは決めない

/** 保存を頼む。外出先では使う量を出して確かめ、動画は元のままか小さくするかを選ぶ */
export async function keepOffline(works) {
  if (!offlineSupported) {
    await ask({ title: '保存は使えません', body: 'このアドレスでは保存できません。iPhone では https://…ts.net のアドレスで開き、ホーム画面に追加してから使ってください。', ok: null, cancel: '閉じる' });
    return;
  }
  const again = works.filter((w) => takeUp(w.id)), todo = works.filter((w) => !saved.has(w.id) && !queue.get(w.id));
  if (!todo.length) { say(again.length ? '止まっていた保存を、続きから始めます。' : 'もう保存してあるか、保存の途中です。'); return; }
  const books = [], media = [];
  try {
    for (const w of todo) if (w.kind === 'manga' && await onShelf(w)) books.push(w); else if (canKeep(w)) media.push(w);
  } catch (e) { await ask({ title: '保存できません', body: e.message, cancel: '閉じる' }); return; }
  if (books.length) await startSaving(books);
  if (!media.length) {
    if (todo.length && !books.length) await ask({ title: '保存できません', body: 'この端末で開けない種類のファイルか、まだ PC の棚に入っていない漫画です。漫画は、PC で漫画のフォルダーへ移すと保存できます。', cancel: '閉じる' });
    return;
  }
  let wifi = false, lite = false, light = false;
  const sounds = media.filter((w) => w.kind === 'audio'), bytes = new Map(media.map((w) => [w, w.size || 0]));
  if (sounds.length) {
    const sizes = new Map();
    say('大きさを調べています…');
    try { for (const w of sounds) sizes.set(w, await soundSizes(w)); } catch (e) { await ask({ title: '保存できません', body: e.message, cancel: '閉じる' }); return; }
    const all = (key) => [...sizes.values()].reduce((n, s) => n + s[key], 0);
    if (all('light') < all('full') * 0.9) {   // もう軽いものだけなら、聞かない
      const r = await ask({ title: '音声の保存', body: '軽い版は、同じ曲の mp3 があれば wav を省き、wav しかない曲は PC が小さくして送ります。早く終わり、端末の空きも減りにくくなります。', ok: `軽い版を保存（約 ${fmtBytes(all('light'))}）`, alt: `元のまま全部保存（${fmtBytes(all('full'))}）` });
      if (r === 'cancel') return;
      light = r === 'ok';
    }
    for (const [w, s] of sizes) bytes.set(w, light ? s.light : s.full);
  }
  const size = [...bytes.values()].reduce((n, x) => n + x, 0);
  if (net.place !== 'home' && !net.wifiHere) {
    const r = await ask({ title: 'モバイル通信で保存しますか？', body: `外出先です。保存に約 ${fmtBytes(size)} を使います。モバイル通信なら、その分のデータ量がかかります。`, ok: 'それでも保存', alt: 'Wi-Fi になったら保存' });
    if (r === 'cancel') return;
    wifi = r === 'alt';
  }
  if (media.some((w) => isVideo(w) && isPlayable(w.file.name))) {
    const r = await ask({ title: '動画の画質', body: '小さくして保存すると、PC が作り直します（1 分で約 15 MB）。長い動画ほど待ちます。', ok: `元のまま保存（${fmtBytes(size)}）`, alt: '小さくして保存' });
    if (r === 'cancel') return;
    lite = r === 'alt';
  }
  try {
    for (const w of media) await enqueueMedia(w, { lite, light: light && w.kind === 'audio', bytes: bytes.get(w), wifi });
    say(wifi ? 'Wi-Fi になったら保存します。' : `${media.length === 1 ? `「${media[0].title}」` : `${media.length} 件`}を保存しています。`, { label: '見る', run: () => { location.hash = '#/saved'; } });
  } catch (e) { await ask({ title: '保存できません', body: e.message, cancel: '閉じる' }); }
}
export async function removeAsk(id) {
  const m = saved.get(id);
  if (m && await ask({ title: '端末から消しますか？', body: `「${m.title}」をこの端末から消します。PC の作品${kindOf(m) === 'manga' ? 'と続きから' : ''}は残ります。`, ok: '消す' }) === 'ok') await removeSaved(id);
}

// ---------- 一覧 ----------
const pctOf = (q) => `${Math.min(100, Math.round(q.done / Math.max(1, q.total) * 100))}%`;
const stateText = (q) => ({ waiting: '待っています', running: q.making ? `PC が作り直しています ${q.making}` : pctOf(q), wifi: net.place === 'home' || net.wifiHere ? '止めています' : 'Wi-Fi を待っています', error: `止まりました：${q.error ?? ''}` })[q.state] ?? '';
const isPaused = (q) => q.state === 'wifi' || q.state === 'error';
const active = () => queue.items.filter((q) => q.state !== 'done');
const signature = () => JSON.stringify([active().map((q) => [q.id, q.state === 'waiting' ? 'running' : q.state]), Object.keys(saved.all())]);
let drawn = '';

const tile = (m) => `<div class="dwork" role="button" tabindex="0" data-id="${esc(m.id)}" aria-label="${esc(m.title)}"><span class="dpic"><span class="ph">${kindIcon(kindOf(m))}</span><img src="${esc(thumbOf(m.id))}" alt="" loading="lazy" draggable="false"></span>
  <span class="t">${esc(m.title)}</span><span class="a">${esc([m.author, fmtSize(m.size)].filter(Boolean).join('・'))}</span></div>`;

const movingText = () => (moving.left ? `保存したものを、早く開ける場所へ移しています（残り ${moving.left} 件）。移している間も使えます。` : '');
/** 保存の進み具合が変わった：並びが同じなら、数字と棒だけを直す（絵を読み直さない） */
export function refreshSaved() {
  const note = document.querySelector('[data-moving]');
  if (note) { note.textContent = movingText(); note.hidden = !moving.left; }
  if (signature() !== drawn) {
    // 言葉を打っている間は作り直さない（入力が途切れる）。打ち終わったら直す
    const box = document.activeElement?.matches?.('.screen .search input') ? document.activeElement : null;
    if (!box) { showSaved('', true); return; }
    box.onblur = () => setTimeout(() => { if (currentRoute() === 'saved' && box.isConnected) refreshSaved(); }, 500);
  }
  for (const q of active()) {
    const row = document.querySelector(`.qbox [data-q="${CSS.escape(q.id)}"]`);
    if (!row) continue;
    row.querySelector('.val').textContent = stateText(q);
    row.querySelector('.prog i').style.width = pctOf(q);
  }
}

export async function showSaved(id, keepScroll = false) {
  if (id) { showInside(id); return; }
  const items = active(), all = saved.list(), events = V.searching ? [] : savedList();
  drawn = signature();
  const kinds = ORDER.filter((k) => all.some((m) => groupOf(m) === k));
  if (!kinds.includes(V.kind)) V.kind = '';
  const paused = items.filter(isPaused).length, busy = items.length > paused;
  const root = setScreen(`<div class="top"><h1>保存済み</h1><button class="icon-btn" data-act="search" aria-label="${V.searching ? '探すのをやめる' : '探す'}">${V.searching ? icon.close() : icon.search()}</button></div>
    ${awayBanner()}
    <p class="note" data-moving style="margin:0 4px 12px" ${moving.left ? '' : 'hidden'}>${movingText()}</p>
    ${V.searching ? `<label class="search">${icon.search(20)}<input type="search" placeholder="名前・作者・タグで探す" value="${esc(V.q)}" enterkeyhint="search" autocomplete="off"></label>` : ''}
    ${items.length ? `<div class="qbox"><div class="list">${items.map((q) => `<div class="item col" data-q="${esc(q.id)}"><div class="saverow"><span class="grow ellipsis">${esc(q.title)}</span>
        <button class="icon-btn small" data-cancel="${esc(q.id)}" aria-label="${esc(q.title)}の保存をやめる">${icon.close(18)}</button></div><div class="prog"><i style="width:${pctOf(q)}"></i></div>
        <div class="saverow qstate"><span class="grow val">${esc(stateText(q))}</span>${isPaused(q) ? `<button class="btn" data-again="${esc(q.id)}">再開</button>` : ''}</div></div>`).join('')}</div>
      <div style="display:flex;gap:12px;align-items:center;margin-top:10px">${busy ? '<button class="btn" data-act="pause">止める</button>' : ''}${paused > 1 ? '<button class="btn" data-act="resume">全部再開</button>' : ''}
        <span class="note" style="flex:1">${paused && net.place !== 'home' ? 'モバイル通信でもデータを使って進めます。' : 'この画面を開いている間に進みます。'}</span></div></div>` : ''}
    ${events.length ? `<div class="list" style="margin-bottom:12px">${events.map((e) => `<div class="item"><button class="evrow" data-event="${esc(e.id)}">${icon.map(22)}<span class="grow"><span class="ellipsis">${esc(e.title)}</span><span class="note">即売会　${new Date(e.at).toLocaleDateString('ja-JP', { month: 'numeric', day: 'numeric' })} に保存</span></span></button>
      <button class="icon-btn small" data-drop-event="${esc(e.id)}" aria-label="即売会 ${esc(e.title)} を端末から消す">${icon.trash(20)}</button></div>`).join('')}</div>` : ''}
    ${kinds.length > 1 ? `<div class="chips tight" data-kinds>${['', ...kinds].map((k) => `<button class="chip" data-v="${k}" aria-pressed="${k === V.kind}">${k ? nameOf(k) : 'すべて'}</button>`).join('')}</div>` : ''}
    <div data-body style="margin-top:12px"></div><div data-use></div>
    ${offlineSupported ? '' : '<p class="note" style="margin:10px 4px 0">このアドレスでは保存が使えません。iPhone では https://…ts.net のアドレスで開き、ホーム画面に追加してから使ってください。</p>'}`, keepScroll);
  bindBanner(root);
  root.querySelectorAll('[data-event]').forEach((b) => b.addEventListener('click', () => openSavedEvent(b.dataset.event)));
  root.querySelectorAll('[data-drop-event]').forEach((b) => b.addEventListener('click', async () => {
    const e = events.find((x) => x.id === b.dataset.dropEvent);
    if (await askDropEvent(e.id, e.title) && currentRoute() === 'saved') showSaved('', true);
  }));
  // 1 つ終わると行が詰まる・「止める」と「今すぐ始める」が入れ替わる：描き直した直後に届いた指は、前の行のつもりで押したもの
  const from = Date.now(), calm = (work) => (e) => { if (e.detail === 0 || Date.now() - from > 500) work(); };
  const body = root.querySelector('[data-body]');
  const draw = () => {
    const q = V.searching ? V.q.trim().toLowerCase() : '';
    const hit = all.filter((m) => (!V.kind || groupOf(m) === V.kind) && (!q || [m.title, m.author, m.series?.title, ...(m.tags ?? [])].some((x) => String(x ?? '').toLowerCase().includes(q))));
    const groups = ORDER.map((k) => [k, hit.filter((m) => groupOf(m) === k)]).filter(([, list]) => list.length);
    body.innerHTML = groups.length ? groups.map(([k, list]) => `${groups.length > 1 ? `<h2 class="section-title">${nameOf(k)}</h2>` : ''}${k === 'manga' ? `<div class="shelf">${list.map((m) => bookHtml(savedAsItem(m))).join('')}</div>` : `<div class="dgrid">${list.map(tile).join('')}</div>`}`).join('')
      : all.length ? '<div class="empty"><h2>見つかりません</h2><p>この端末に保存したものの中から探しています。別の言葉で探してください。</p></div>'
        : `<div class="empty">${icon.download(40)}<h2>${events.length ? '作品は、まだ保存していません' : '保存したものはまだありません'}</h2><p>漫画・動画・音声・画像を長押しして「オフライン保存」を押すと、電波のない所でも開けます。</p></div>`;
  };
  draw();
  bindShelf(body);
  body.addEventListener('error', (e) => { if (e.target.matches?.('.dpic img, .cover img')) e.target.remove(); }, true);
  const of = (x) => saved.get(x.dataset.id);
  bindPress(body, '.dwork', (x) => openSaved(of(x)), (x) => {
    const m = of(x);
    actionSheet({ title: m.title, sub: [m.author, nameOf(groupOf(m)), fmtSize(m.size)].filter(Boolean).join('、') }, [{ icon: kindIcon(kindOf(m)), label: '開く', run: () => openSaved(m) }, ...offlineAction([m])]);
  });
  root.querySelector('[data-kinds]')?.addEventListener('click', (e) => { const b = e.target.closest('[data-v]'); if (b) { V.kind = b.dataset.v; showSaved('', true); } });
  root.querySelector('[data-act="search"]').addEventListener('click', () => { V.searching = !V.searching; V.q = ''; showSaved(''); if (V.searching) document.querySelector('.screen .search input')?.focus(); });
  root.querySelector('.search input')?.addEventListener('input', (e) => { V.q = e.target.value; draw(); });
  root.querySelector('[data-act="resume"]')?.addEventListener('click', calm(() => resumeWifi()));
  root.querySelector('[data-act="pause"]')?.addEventListener('click', calm(() => pauseAll()));
  root.querySelectorAll('[data-again]').forEach((b) => b.addEventListener('click', calm(() => resumeWifi(b.dataset.again))));
  root.querySelectorAll('[data-cancel]').forEach((b) => b.addEventListener('click', calm(() => cancelSave(b.dataset.cancel))));
  applyPendingScroll();
  if (!all.length) return;

  const finished = all.filter((m) => kindOf(m) === 'manga' && progress.local(m.id)?.finished);
  const use = root.querySelector('[data-use]');
  use.innerHTML = `<h2 class="section-title">この端末で使っている量</h2><div class="list"><div class="item"><span class="grow">${all.length} 件</span><span class="val">${fmtSize(saved.total())} / 上限 ${prefs.limitGb} GB</span></div>
    <div class="item"><span class="grow">この端末の空き</span><span class="val" data-free>調べています…</span></div>
    ${finished.length ? `<button class="item" style="width:100%;text-align:left" data-drop><span class="grow">読了した ${finished.length} 冊を端末から消す</span><span class="val">${fmtSize(finished.reduce((n, m) => n + m.size, 0))}</span></button>` : ''}</div>`;
  use.querySelector('[data-drop]')?.addEventListener('click', async () => {
    if (await ask({ title: '読了した作品を消しますか？', body: `読了した ${finished.length} 冊をこの端末から消します。PC の作品は残ります。`, ok: '消す' }) !== 'ok') return;
    for (const m of finished) await removeSaved(m.id);
  });
  const est = await navigator.storage?.estimate?.().catch(() => null);
  use.querySelector('[data-free]').textContent = est?.quota ? fmtSize(Math.max(0, est.quota - (est.usage ?? 0))) : '分かりません';
}

// ---------- フォルダーの作品の中 ----------
async function showInside(id) {
  const m = saved.get(id);
  const root = setScreen(`<div class="top"><a class="back" href="#/saved" aria-label="保存済みへ戻る">${icon.back()}</a><h1 class="h-folder">${esc(m?.title ?? '保存済み')}</h1></div><div data-body></div>`);
  const body = root.querySelector('[data-body]');
  const entries = m ? await savedEntries(m) : [];
  if (currentRoute() !== 'saved' || !body.isConnected) return;
  if (!entries.length) { body.innerHTML = '<div class="empty"><h2>見つかりません</h2><p>この端末から消したのかもしれません。</p></div>'; return; }
  // 中のフォルダーごとに見出しを付けて並べる
  const dirs = [...new Set(entries.map((e) => e.dir))];
  body.innerHTML = dirs.map((d) => `${d || dirs.length > 1 ? `<h2 class="section-title">${esc(d || '直下')}</h2>` : ''}<div class="list rows">${entries.map((e, i) => (e.dir !== d ? '' : `<button class="item" style="width:100%;text-align:left" data-i="${i}">${e.open === 'audio' ? icon.music(22) : e.open === 'text' ? icon.text(22) : e.kind === 'video' ? icon.play(22) : icon.image(22)}<span class="grow fr-name">${esc(e.name)}</span><span class="val">${fmtBytes(e.size)}</span></button>`)).join('')}</div>`).join('');
  body.addEventListener('click', (e) => { const b = e.target.closest('[data-i]'); if (b) openSaved(m, entries[Number(b.dataset.i)].path); });
  applyPendingScroll();
}
