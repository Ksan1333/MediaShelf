// 作る（2026-12-17 ユーザー希望「集めるや作るは PC の中で実行する形式で、その結果をスマホに送る」）。
// #/create 頼む・進み具合・できたばかりの絵、#/create/results 生成結果。考えるのも生成するのも PC。ここでは、作りたい絵・モデル・向き・枚数・品質だけを決める。
import { bindDeliver, deliverRow, want } from './deliver.js';
import { desk, dropBroken, isTurn, kindIcon, newTurn, problem, ready, say, STARTING, thumb } from './desk.js';
import { openWork } from './files.js';
import { icon } from './icons.js';
import { actionSheet, applyPendingScroll, ask, bindPress, esc, markSlot, setScreen } from './main.js';
import { offlineAction } from './saved.js';

const F = { draft: null };   // 書きかけ（ほかの画面へ行っても残す）
let R = { kind: '', items: [], total: 0 };
const SHAPES = [['portrait', '縦長'], ['landscape', '横長'], ['square', '正方形']];
const GATES = [['strict', '厳しめ'], ['standard', '標準'], ['lenient', 'ゆるめ']];
const top = (title) => `<div class="top"><h1>${title}</h1></div>`;
const HIDDEN = '<p class="note" style="margin:16px 4px">「R18 の作品を出さない」にしている間は、できた絵をスマホに出しません（生成した絵には年齢区分がないため）。PC の「ツール › スマホから見る」で変えられます。</p>';

const tileHtml = (w) => `<div class="dwork" role="button" tabindex="0" data-id="${esc(w.id)}" aria-label="${esc(w.title)}"><span class="dpic"><span class="ph">${kindIcon(w.kind)}</span><img src="${esc(thumb(w))}" alt="" loading="lazy" decoding="async" draggable="false">${markSlot(w.id)}</span>
  <span class="t">${esc(w.title)}</span><span class="a">${esc(w.author ?? '')}</span></div>`;
/** 押すと開く、長押しで操作（ほかの一覧と同じ） */
function bindTiles(box, items) {
  const of = (x) => items().find((w) => w.id === x.dataset.id);
  dropBroken(box);
  bindPress(box, '.dwork', (x) => { const w = of(x); if (w.file) openWork(w, items()); else say('PC にファイルが見つかりません。移したか、消したのかもしれません。'); }, (x) => menu(of(x)));
}
function menu(w) {
  const again = () => { F.draft = { ...(F.draft ?? {}), text: w.prompt, tags: true }; if (location.hash === '#/create') showCreate(''); else location.hash = '#/create'; };
  actionSheet({ title: w.title, sub: w.author ?? '' }, [
    ...offlineAction([w]),
    { icon: icon.text(20), label: 'プロンプトを見る', run: () => ask({ title: 'プロンプト', body: w.prompt || '（何も書かれていません）', cancel: '閉じる' }) },
    ...(w.kind === 'image' && w.prompt ? [{ icon: icon.pencil(20), label: 'このプロンプトで、もう一度作る', run: again }] : []),
  ]);
}

export function showCreate(sub) {
  const results = sub === 'results';
  if (!ready(top(results ? '生成結果' : '作る'), () => showCreate(sub))) return;
  if (results) showResults(); else showForm();
}

async function showForm() {
  const t = newTurn();
  const el = setScreen(`${top('作る')}<div data-run></div><div data-body><p class="note">読み込んでいます…</p></div>`, true);
  const body = el.querySelector('[data-body]'), runBox = el.querySelector('[data-run]');
  let now;
  try { now = await desk('create', { form: true }, { waiting: () => { if (isTurn(t)) body.innerHTML = STARTING; }, alive: () => isTurn(t) }); } catch (e) {
    if (!isTurn(t)) return;
    body.innerHTML = problem(e.message);
    body.querySelector('[data-act="again"]').addEventListener('click', () => showCreate(''));
    return;
  }
  if (!isTurn(t)) return;
  if (now.why) { body.innerHTML = `<div class="empty">${icon.pencil(40)}<h2>PC で準備が要ります</h2><p>${esc(now.why)}</p></div>`; return; }
  const { models, llm, form: last } = now;
  const f = F.draft = { ...last, ...(F.draft ?? {}) };
  if (!llm) f.tags = true;
  if (!models.some((m) => m.name === f.checkpoint)) f.checkpoint = last.checkpoint;
  const seg = (key, list) => `<span class="seg" role="group">${list.map(([k, l]) => `<button type="button" data-seg="${key}" data-v="${k}" aria-pressed="${String(f[key]) === String(k)}">${l}</button>`).join('')}</span>`;
  body.innerHTML = `<form class="cform">
      ${llm ? `<div class="field"><span>書き方</span>${seg('tags', [[false, '文で書く'], [true, 'タグで書く']])}</div>` : ''}
      <label><span data-label></span><textarea maxlength="2000" rows="4"></textarea></label>
      <label>モデル<select>${models.map((m) => `<option value="${esc(m.name)}" ${m.name === f.checkpoint ? 'selected' : ''}>${esc(m.title)}</option>`).join('')}</select></label>
      <div class="field"><span>向き</span>${seg('orientation', SHAPES)}</div>
      <div class="field"><span>枚数</span>${seg('count', [...new Set([1, 2, 4, 8, Number(f.count)])].sort((a, b) => a - b).map((n) => [n, `${n} 枚`]))}</div>
      <details><summary>${icon.chevron(16)}ほかの設定</summary><div class="in">
        <div class="field"><span>品質（崩れた絵を自動で除く強さ）</span>${seg('gate', GATES)}</div>
        ${last.loras.length ? `<div class="list"><button type="button" class="item" style="width:100%;text-align:left" data-loras role="switch" aria-checked="${f.useLoras}"><span class="grow">PC で選んでいる LoRA も使う<span class="note" style="display:block">${esc(last.loras.join('、'))}</span></span><span class="val">${f.useLoras ? 'オン' : 'オフ'}</span></button></div>` : ''}
        <p class="note" style="margin:0 4px">ステップ数などは、PC の「生成」の画面の前回の設定を使います。</p></div></details>
      <button class="btn primary block" type="submit"></button>
    </form>${deliverRow()}<div data-made></div>`;
  const form = body.querySelector('form'), text = form.querySelector('textarea'), go = form.querySelector('[type="submit"]');
  text.value = f.text;
  const fit = () => {
    form.querySelector('[data-label]').textContent = f.tags ? 'プロンプト（英語のタグを、カンマで区切って）' : '作りたい絵';
    text.placeholder = f.tags ? 'lighthouse, night sky, beach' : '例：夜の海辺で、灯台を見上げる後ろ姿';
    go.textContent = now.run.active ? `予約に入れる（${f.count} 枚）` : `生成する（${f.count} 枚）`;
    go.disabled = !f.text.trim() || !f.checkpoint;
  };
  text.addEventListener('input', () => { f.text = text.value; fit(); });
  form.querySelector('select').addEventListener('change', (e) => { f.checkpoint = e.target.value; });
  form.addEventListener('click', (e) => {
    const b = e.target.closest('[data-seg]'), l = e.target.closest('[data-loras]');
    if (b) {
      const { seg: key, v } = b.dataset;
      f[key] = key === 'tags' ? v === 'true' : key === 'count' ? Number(v) : v;
      form.querySelectorAll(`[data-seg="${key}"]`).forEach((x) => x.setAttribute('aria-pressed', x === b));
      fit();
    }
    if (l) { f.useLoras = !f.useLoras; l.setAttribute('aria-checked', f.useLoras); l.querySelector('.val').textContent = f.useLoras ? 'オン' : 'オフ'; }
  });
  form.addEventListener('submit', async (e) => {
    e.preventDefault();
    go.disabled = true;
    try {
      const { text: words, tags, checkpoint, orientation, count, gate, useLoras } = f;
      const r = await desk('create-start', { text: words, tags, checkpoint, orientation, count, gate, useLoras });
      want({ type: 'create', at: r.at });
      say(r.message);
      if (!isTurn(t)) return;
      await look();
      document.querySelector('.screen').scrollTop = 0;
    } catch (err) { await ask({ title: '生成できませんでした', body: err.message, cancel: '閉じる' }); }
    fit();
  });
  bindDeliver(body);

  // ---- 進み具合とできたばかりの絵 ----
  let madeHtml = null, runHtml = null, made = [];
  const madeBox = body.querySelector('[data-made]');
  bindTiles(madeBox, () => made);
  async function loadMade() {
    const r = await desk('create-results');
    if (!isTurn(t)) return;
    made = r.items.slice(0, 12);
    const html = r.hidden ? HIDDEN : made.length ? `<div class="files-head" style="margin-top:20px"><h2 class="section-title" style="margin:0;flex:1">できた絵</h2><a class="link" href="#/create/results">全部見る</a></div><div class="dgrid">${made.map(tileHtml).join('')}</div>` : '';
    if (html !== madeHtml) madeBox.innerHTML = madeHtml = html;
  }
  function drawRun() {
    const r = now.run;
    const html = r.active ? `<div class="runbox" role="status"><b>${esc(r.title)}</b><span class="note">${esc(r.message || r.step || '')}</span><div class="prog"><i style="width:${r.fraction}%"></i></div>
        <div class="btns"><span class="note">${now.queue ? `このあとの予約 ${now.queue} 件` : ''}</span><button class="btn" data-act="stop">止める</button></div></div>`
      : now.problem ? `<div class="banner" style="margin-bottom:16px"><div class="grow">前の生成はできませんでした。${esc(now.problem)}</div></div>` : '';
    if (html !== runHtml) runBox.innerHTML = runHtml = html;
  }
  runBox.addEventListener('click', async (e) => {
    if (!e.target.closest('[data-act="stop"]')) return;
    if (await ask({ title: '生成を止めますか？', body: 'ここまでにできた絵は、PC に残ります。', ok: '止める' }) !== 'ok') return;
    try { say((await desk('create-stop')).message); } catch (err) { say(err.message); }
    look();
  });
  async function look() {
    const before = now;
    try { now = await desk('create'); } catch { return; }
    if (!isTurn(t)) return;
    drawRun(); fit();
    if (before.run.adopted !== now.run.adopted || before.run.active !== now.run.active) await loadMade().catch(() => { /* 次に聞いたときに */ });
  }
  drawRun(); fit();
  await loadMade().catch(() => { /* 出せなくても、頼むことはできる */ });
  applyPendingScroll();
  while (isTurn(t)) {
    await new Promise((r) => setTimeout(r, now.run.active ? 3000 : 12000));
    if (isTurn(t) && document.visibilityState === 'visible') await look();
  }
}

async function showResults() {
  const t = newTurn();
  const el = setScreen(`${top('生成結果')}<div class="chips tight">${[['', '絵'], ['clip', '動画']].map(([k, l]) => `<button class="chip" data-kind="${k}" aria-pressed="${k === R.kind}">${l}</button>`).join('')}</div>
    <div data-body><p class="note">読み込んでいます…</p></div>`, true);
  const body = el.querySelector('[data-body]');
  el.querySelectorAll('[data-kind]').forEach((b) => b.addEventListener('click', () => { R = { kind: b.dataset.kind, items: [], total: 0 }; showResults(); }));
  async function load(more = false) {
    const want = more ? R.items.length + 60 : Math.max(60, R.items.length);
    let items = more ? R.items : [], r;
    try {
      do {
        r = await desk('create-results', { kind: R.kind, offset: items.length }, { waiting: () => { if (isTurn(t)) body.innerHTML = STARTING; }, alive: () => isTurn(t) });
        items = [...items, ...r.items];
      } while (items.length < want && items.length < r.total && r.items.length);
    } catch (e) {
      if (!isTurn(t)) return;
      body.innerHTML = problem(e.message);
      body.querySelector('[data-act="again"]').addEventListener('click', () => showResults());
      return;
    }
    if (!isTurn(t)) return;
    R.items = items; R.total = r.total;
    const left = r.total - items.length;
    body.innerHTML = r.hidden ? HIDDEN : r.total ? `<p class="note" style="margin:0 4px 12px">${r.total.toLocaleString()} 件</p><div class="dgrid">${items.map(tileHtml).join('')}</div>${left > 0 ? `<p style="text-align:center;margin:20px 0"><button class="btn" data-act="next">続きを出す（あと ${left.toLocaleString()} 件）</button></p>` : ''}`
      : `<div class="empty">${icon.image(40)}<h2>${R.kind ? '動画' : '絵'}はまだありません</h2><p>${R.kind ? '動画は、PC の「作る › 生成」で作れます。' : '「作る」で頼むと、ここに並びます。'}</p></div>`;
    body.querySelector('[data-act="next"]')?.addEventListener('click', () => load(true));
    const grid = body.querySelector('.dgrid');
    if (grid) bindTiles(grid, () => R.items);
    if (!more) applyPendingScroll();
  }
  await load();
}
