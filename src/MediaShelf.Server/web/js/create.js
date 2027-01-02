// 作る（2026-12-17 ユーザー希望「集めるや作るは PC の中で実行する形式で、その結果をスマホに送る」）。
// #/create 頼む・進み具合・できたばかりの絵、#/create/results 生成結果。考えるのも生成するのも PC。
// 生成の画面は PC と同じ点の形（flow.js）で、点を押すとその値の窓が開く（2027-01-02）。値は PC の「生成」と同じ（2026-12-22 ユーザー「GOからも同じ操作ができるようにしてほしい」）。説明の文も PC から届いたものを出す。
import { bindDeliver, deliverRow, want } from './deliver.js';
import { desk, dropBroken, isTurn, kindIcon, newTurn, problem, readPages, ready, say, sheet, STARTING, thumb } from './desk.js';
import { openWork } from './files.js';
import { flowBoard } from './flow.js';
import { icon } from './icons.js';
import { showJudge } from './judge.js';
import { actionSheet, applyPendingScroll, ask, bindPress, esc, markSlot, setScreen } from './main.js';
import { offlineAction } from './saved.js';

const F = { draft: null };   // 書きかけ（ほかの画面へ行っても残す）
let R = { kind: '', items: [], next: 0 };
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
    ...(w.kind === 'image' && w.prompt ? [{ icon: icon.pencil(20), label: 'このプロンプトで、もう一度作る', run: again }, { icon: icon.text(20), label: 'プロンプトを保存', run: () => keepSheet({ id: w.id }) }] : []),
  ]);
}

/** 名前を付けて PC に保存する（書いているプロンプトは text と base、できた絵は id） */
function keepSheet(what) {
  const { el, close } = sheet('プロンプトを保存', `<form class="pair-form"><label>あとで見つけやすい名前<input maxlength="100" autocomplete="off"></label>
    <div class="btns" style="margin-top:0"><button class="btn primary block">保存</button><button type="button" class="btn block plain-btn" data-close>やめる</button></div></form>`);
  const input = el.querySelector('input');
  el.querySelector('form').addEventListener('submit', async (e) => {
    e.preventDefault();
    const name = input.value.trim();
    if (!name) return;
    close();
    try { say((await desk('create-keep', { ...what, name })).message); } catch (err) { await ask({ title: '保存できませんでした', body: err.message, cancel: '閉じる' }); }
  });
  input.focus();
}
/** 保存したプロンプトから選ぶ */
async function recipeSheet(use) {
  const { el, close } = sheet('保存したプロンプト', `<div data-list><p class="note">読み込んでいます…</p></div><button class="btn block plain-btn" data-close style="margin-top:10px">閉じる</button>`);
  const box = el.querySelector('[data-list]');
  let r;
  try { r = await desk('create-recipes', {}, { waiting: () => { box.innerHTML = STARTING; }, alive: () => el.isConnected }); } catch (e) { box.innerHTML = `<p class="err">${esc(e.message)}</p>`; return; }
  box.innerHTML = r.hidden ? '<p class="note" style="margin:0 4px">「R18 の作品を出さない」にしている間は、保存したプロンプトをスマホに出しません。</p>'
    : r.items.length ? `<div class="list">${r.items.map((x, i) => `<button class="item" style="width:100%;text-align:left" data-i="${i}"><span class="grow" style="min-width:0">${esc(x.name)}<span class="note ellipsis" style="display:block">${esc(x.body)}</span></span></button>`).join('')}</div>`
    : '<p class="note" style="margin:0 4px">まだありません。プロンプトの上の「保存」か、できた絵を長押しして保存できます。</p>';
  box.querySelectorAll('[data-i]').forEach((b) => b.addEventListener('click', () => {
    const x = r.items[Number(b.dataset.i)];
    close(); use(x);
    desk('create-recipes', { use: x.id }).catch(() => { /* 数えられなくても使える */ });
  }));
}

export function showCreate(sub) {
  const results = sub === 'results', judge = sub === 'judge';
  if (!ready(top(judge ? '仕分け' : results ? '生成結果' : '作る'), () => showCreate(sub))) return;
  if (judge) showJudge(HIDDEN); else if (results) showResults(); else showForm();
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
  const { models, llm, form: last, choices: C } = now;
  const f = F.draft = { ...last, ...(F.draft ?? {}) };
  f.set = { ...last.set, ...(f.set ?? {}) };
  if (!llm) f.tags = true;
  if (!models.some((m) => m.name === f.checkpoint)) f.checkpoint = last.checkpoint;
  const seg = (key, list) => `<span class="seg" role="group">${list.map(([k, l]) => `<button type="button" data-seg="${key}" data-v="${k}" aria-pressed="${String(f[key]) === String(k)}">${l}</button>`).join('')}</span>`;
  // 点ごとの欄。ふだんはしまっておき、点を押したときに下の窓へ移す（書いたものも、押したときの動きもそのまま）
  body.innerHTML = `<div class="flow" data-flow></div>
    <button class="btn primary block" type="button" data-go></button>${deliverRow()}<div data-made></div>
    <div data-home hidden><div class="cform">
      <section data-part="prompt">${llm ? `<div class="field"><span>書き方</span>${seg('tags', [[false, '文で書く'], [true, 'タグで書く']])}</div>` : ''}
        <div class="field"><div class="phead"><span data-label></span><button type="button" class="btn" data-act="recipes">保存したもの</button><button type="button" class="btn" data-act="keep">保存</button></div>
          <textarea maxlength="2000" rows="5" aria-label="プロンプト"></textarea></div><div data-set="tools"></div></section>
      <section data-part="model"><label>モデル<select data-model>${models.map((m) => `<option value="${esc(m.name)}" ${m.name === f.checkpoint ? 'selected' : ''}>${esc(m.title)}</option>`).join('')}</select><small>${esc(C.help.model)}</small></label></section>
      <section data-part="lora"><div class="list"><button type="button" class="item" style="width:100%;text-align:left" data-loras role="switch" aria-checked="${f.useLoras}"><span class="grow">PC で選んでいる LoRA も使う<span class="note" style="display:block">${esc(last.loras.join('、'))}</span></span><span class="val">${f.useLoras ? 'オン' : 'オフ'}</span></button></div></section>
      <section data-part="negative" data-set="negative"></section>
      <section data-part="shape"><div class="field"><span>向き</span>${seg('orientation', SHAPES)}</div><div data-set="shape"></div></section>
      <section data-part="finish" data-set="finish"></section>
      <section data-part="values" data-set="values"></section>
      <section data-part="way"><div class="field"><span>枚数</span>${seg('count', [...new Set([1, 2, 4, 8, Number(f.count)])].sort((a, b) => a - b).map((n) => [n, `${n} 枚`]))}</div>
        <div class="field"><span>品質</span>${seg('gate', GATES)}<small>${esc(C.help.gate)}</small></div></section>
    </div></div>`;
  const form = body.querySelector('.cform'), home = body.querySelector('[data-home]'), text = form.querySelector('textarea'), go = body.querySelector('[data-go]');
  const drawSet = bindSet(form, f, C, last.pcSet, () => fitModel());
  let made = [];
  const putBack = () => home.append(form);
  const openNode = (id) => {
    if (id === 'goal') { location.hash = '#/create/results'; return; }
    form.querySelectorAll('[data-part]').forEach((x) => { x.hidden = x.dataset.part !== id; });
    const { el: box } = sheet(nodes.find((n) => n.id === id).title, '<div data-in></div><button class="btn block" data-close style="margin-top:20px">できた</button>', () => { putBack(); fit(); });
    box.querySelector('[data-in]').append(form);
    if (id === 'prompt' && !f.text) text.focus();
  };
  const cut = (x) => { const one = x.trim().replace(/\s+/g, ' '); return one.length > 30 ? `${one.slice(0, 29)}…` : one; };
  const dead = () => f.set.base === 'z_image' || f.set.cfg <= 1;   // ネガティブの効かないモデル
  const nodes = [
    { id: 'prompt', layer: 0, title: 'プロンプト', icon: icon.pencil(22), to: ['shape', 'finish'], value: () => cut(f.text) || 'まだ書いていません', care: () => !f.text.trim() },
    { id: 'model', layer: 0, title: 'モデル', icon: icon.layers(22), to: ['finish', 'values'], value: () => models.find((m) => m.name === f.checkpoint)?.title ?? '選んでください', care: () => !f.checkpoint },
    ...(last.loras.length ? [{ id: 'lora', layer: 0, title: 'LoRA', icon: icon.star(22), to: ['values'], value: () => (f.useLoras ? last.loras[0] + (last.loras.length > 1 ? ` ほか ${last.loras.length - 1}` : '') : '使わない'), on: () => f.useLoras }] : []),
    { id: 'negative', layer: 0, title: 'ネガティブ', icon: icon.minus(22), to: ['values', 'way'], on: () => !dead(),
      value: () => { const n = f.set.presets.length + (f.set.negative.trim() ? 1 : 0); return dead() ? '効きません' : f.set.ownNegative.trim() ? '自分で書いたもの' : n ? `自動＋${n}` : '自動'; } },
    { id: 'shape', layer: 1, title: '構図と大きさ', icon: icon.layout(22), to: ['goal'], value: () => (f.set.width && f.set.height ? `${f.set.width} × ${f.set.height}` : SHAPES.find(([k]) => k === f.orientation)?.[1] ?? '') },
    { id: 'finish', layer: 1, title: '仕上げ', icon: icon.image(22), to: ['goal'], on: () => f.set.hires || f.set.upscale || f.set.clip,
      value: () => [f.set.hires ? `高解像度化 ×${f.set.hiresScale}` : '', f.set.upscale ? 'アップスケール' : '', f.set.clip ? '動画にも' : ''].filter(Boolean).join('・') || 'なし' },
    { id: 'values', layer: 1, title: '生成の値', icon: icon.settings(22), to: ['goal'], value: () => `${f.set.steps} 回・CFG ${f.set.cfg}${f.set.seed ? '・シード固定' : ''}` },
    { id: 'way', layer: 1, title: '枚数と品質', icon: icon.pages(22), to: ['goal'], value: () => `${f.count} 枚・${GATES.find(([k]) => k === f.gate)?.[1] ?? ''}` },
    { id: 'goal', layer: 2, goal: true, icon: icon.image(38) },
  ];
  const board = flowBoard(body.querySelector('[data-flow]'), nodes, () => {
    const r = now.run;
    return { title: r.active ? r.title : '生成結果', value: r.active ? r.message || r.step || '' : 'できたものを見る', part: r.active ? r.fraction / 100 : null, picture: r.adopted > 0 && made[0] ? thumb(made[0]) : null };
  }, openNode);
  let fitting = 0;
  /** モデルに合うおすすめの値を PC に聞く（調べられなければ今の値のまま。始めるときに PC がもう一度合わせる） */
  async function fitModel() {
    const mine = ++fitting, model = f.checkpoint;
    fit();
    try {
      const r = await desk('create-fit', { checkpoint: model, base: f.set.base });
      if (mine === fitting && f.checkpoint === model) { Object.assign(f.set, r, { width: 0, height: 0 }); if (isTurn(t)) drawSet(); }
    } catch (err) { if (mine === fitting && isTurn(t)) say(err.message); }
    if (mine === fitting) { fitting = 0; if (isTurn(t)) fit(); }
  }
  text.value = f.text;
  const fit = () => {
    form.querySelector('[data-label]').textContent = f.tags ? 'プロンプト（英語のタグを、カンマで区切って）' : '作りたい絵';
    text.placeholder = f.tags ? 'lighthouse, night sky, beach' : '例：夜の海辺で、灯台を見上げる後ろ姿';
    go.textContent = now.run.active ? `予約に入れる（${f.count} 枚）` : `生成する（${f.count} 枚）`;
    go.disabled = !f.text.trim() || !f.checkpoint || fitting > 0;
    form.querySelector('[data-act="keep"]').hidden = !f.tags;   // 文は、PC がプロンプトに直してから残す（できた絵を長押し）
    board.refresh();
  };
  text.addEventListener('input', () => { f.text = text.value; fit(); });
  form.querySelector('[data-model]').addEventListener('change', (e) => { f.checkpoint = e.target.value; fitModel(); });
  form.querySelector('[data-act="keep"]').addEventListener('click', () => { if (!f.text.trim()) { say('プロンプトを書いてから保存してください'); return; } keepSheet({ text: f.text, base: f.set.base }); putBack(); });
  form.querySelector('[data-act="recipes"]').addEventListener('click', () => { recipeSheet((x) => {
    [f.text, f.tags] = [x.body, true];
    text.value = f.text;
    form.querySelectorAll('[data-seg="tags"]').forEach((b) => b.setAttribute('aria-pressed', b.dataset.v === 'true'));
    fit(); openNode('prompt'); say(`「${x.name}」を入れました`);
  }); putBack(); });
  form.addEventListener('click', (e) => {
    const b = e.target.closest('[data-seg]'), l = e.target.closest('[data-loras]');
    if (b) {
      const { seg: key, v } = b.dataset;
      f[key] = key === 'tags' ? v === 'true' : key === 'count' ? Number(v) : v;
      form.querySelectorAll(`[data-seg="${key}"]`).forEach((x) => x.setAttribute('aria-pressed', x === b));
      if (key === 'orientation' && f.set.width) { f.set.width = f.set.height = 0; drawSet(); }   // 手で決めた大きさは、向きを変えるとやめる（PC と同じ）
      fit();
    }
    if (l) { f.useLoras = !f.useLoras; l.setAttribute('aria-checked', f.useLoras); l.querySelector('.val').textContent = f.useLoras ? 'オン' : 'オフ'; }
  });
  go.addEventListener('click', async () => {
    go.disabled = true;
    try {
      const { text: words, tags, checkpoint, orientation, count, gate, useLoras, set } = f;
      const r = await desk('create-start', { text: words, tags, checkpoint, orientation, count, gate, useLoras, set });
      want({ type: 'create', at: r.at });
      say(r.message);
      if (!isTurn(t)) return;
      await look();
      document.querySelector('.screen').scrollTop = 0;
    } catch (err) { await ask({ title: '生成できませんでした', body: err.message, cancel: '閉じる' }); }
    fit();
  });
  bindDeliver(body);
  if (f.checkpoint && f.set.for !== f.checkpoint) fitModel();

  // ---- 進み具合とできたばかりの絵 ----
  let madeHtml = null, runHtml = null;
  const madeBox = body.querySelector('[data-made]');
  bindTiles(madeBox, () => made);
  async function loadMade() {
    const r = await desk('create-results');
    if (!isTurn(t)) return;
    made = r.items.slice(0, 12);
    const html = r.hidden ? HIDDEN : made.length ? `<div class="files-head" style="margin-top:20px"><h2 class="section-title" style="margin:0;flex:1">できた絵</h2><a class="link" href="#/create/results">全部見る</a></div><div class="dgrid">${made.map(tileHtml).join('')}</div>` : '';
    if (html !== madeHtml) madeBox.innerHTML = madeHtml = html;
    board.refresh();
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

/** 仕上げ・ネガティブ・生成の値など（data-set の欄）。値は f.set に入れる。描き直す関数を返す */
function bindSet(form, f, C, pcSet, fitModel) {
  const boxes = [...form.querySelectorAll('[data-set]')], s = () => f.set, H = C.help;
  const note = (text) => (text ? `<small>${esc(text)}</small>` : '');
  const num = (key, label, help, min, max, step = 1) => `<label class="nline"><span>${label}</span><input type="number" inputmode="decimal" data-k="${key}" min="${min}" max="${max}" step="${step}" value="${esc(s()[key])}">${note(help)}</label>`;
  const txt = (key, label, hint, help = '', off = false) => `<label>${label}<input class="plain-input" data-k="${key}" maxlength="2000" autocomplete="off" autocapitalize="off" placeholder="${esc(hint)}" value="${esc(s()[key])}" ${off ? 'disabled' : ''}>${note(help)}</label>`;
  const pick = (key, label, list, help) => `<label>${label}<select data-k="${key}">${(list.some((o) => o.v === s()[key]) || !s()[key] ? list : [{ v: s()[key], t: s()[key] }, ...list]).map((o) => `<option value="${esc(o.v)}" ${o.v === s()[key] ? 'selected' : ''}>${esc(o.name ?? o.t)}</option>`).join('')}</select>${note(help)}</label>`;
  const sw = (key, label, help) => `<div class="list"><button type="button" class="item" style="width:100%;text-align:left" data-sw="${key}" role="switch" aria-checked="${s()[key]}"><span class="grow">${label}<span class="note" style="display:block">${esc(help)}</span></span><span class="val">${s()[key] ? 'オン' : 'オフ'}</span></button></div>`;
  const named = (list) => list.map((o) => ({ ...o, name: o.v }));
  const about = (key, list) => { const o = list.find((x) => x.v === s()[key]); return H[key] + (o ? `${o.v}：${o.t}` : '分からなければ、おすすめの設定のままにします。'); };
  const panels = {
    finish: () => `${sw('hires', '高解像度化（拡大して、もう一度描き込む）', H.hires)}
      ${s().hires ? num('hiresScale', '倍率', H.hiresScale, 1, 4, 0.1) + num('hiresDenoise', '2 回目の強さ', H.hiresDenoise, 0, 1, 0.05) + num('hiresSteps', '2 回目のステップ', H.hiresSteps, 0, 150) + pick('upscaler', '拡大のしかた', C.upscalers, H.upscaler) : ''}
      ${sw('upscale', `採用したらアップスケールもする（×${C.upscaleFactor}）`, H.upscale)}
      ${sw('clip', '採用した画像を動画にもする', H.clip)}
      ${s().clip ? txt('motion', '動画にするときの動き', 'The camera slowly pushes in.', '空なら、画像を見て PC の LLM が考えます。') : ''}`,
    tools: () => txt('keyTags', '必ず写っていてほしいもの', 'umbrella, cat', '品質チェックで確かめます。英語のタグをカンマで区切ります。'),
    negative: () => {
      const why = s().base === 'z_image' ? H.negativeUnused : s().cfg <= 1 ? H.negativeCfg1 : '';
      return `${why ? `<p class="note" style="margin:0">${esc(why)}</p>` : ''}<div class="field"><span>ネガティブに足す（入れたくないもの）</span><div class="chips wrap" style="padding:0">${C.presets.map((p, i) => `<button type="button" class="chip" data-preset="${i}" aria-pressed="${s().presets.includes(p)}" ${why ? 'disabled' : ''}>${esc(p)}</button>`).join('')}</div></div>
      ${txt('negative', '足す語', 'カンマで区切って書きます', '', !!why)}${txt('ownNegative', 'ネガティブを自分で全部書く', '空なら、ベースモデルに合わせて自動で入れます', '書くと、上のものは使いません。', !!why)}`;
    },
    values: () => `<div class="cbtns"><button type="button" class="btn" data-act="fit">おすすめの設定にする</button><button type="button" class="btn" data-act="pc">PC の設定にそろえる</button></div>
      ${pick('base', 'ベースモデル', C.bases, H.base)}
      ${num('steps', 'ステップ数', H.steps, 1, 150)}${num('cfg', 'CFG', H.cfg, 1, 30, 0.1)}${num('clipSkip', 'Clip skip', H.clipSkip, 1, 12)}
      ${pick('sampler', 'サンプラー', named(C.samplers), about('sampler', C.samplers))}${pick('scheduler', 'スケジューラー', named(C.schedulers), about('scheduler', C.schedulers))}
      <label>シード<input class="plain-input" inputmode="numeric" data-k="seed" maxlength="20" autocomplete="off" placeholder="毎回新しく" value="${esc(s().seed)}">${note(`空なら毎回新しく。同じ番号なら同じ絵になります。${H.seed}`)}</label>`,
    shape: () => `<div class="field"><span>大きさ（幅 × 高さ）</span><div class="cbtns size"><input type="number" class="plain-input" inputmode="numeric" data-k="width" min="64" max="4096" step="8" placeholder="自動" aria-label="幅" value="${s().width || ''}">×<input type="number" class="plain-input" inputmode="numeric" data-k="height" min="64" max="4096" step="8" placeholder="自動" aria-label="高さ" value="${s().height || ''}"></div>${note(`空なら、モデルと向きに合う大きさにします。${H.size}`)}</div>`,
  };
  const draw = () => boxes.forEach((b) => { b.innerHTML = panels[b.dataset.set](); });
  form.addEventListener('click', (e) => {
    const b = e.target.closest('[data-sw], [data-preset], [data-act="fit"], [data-act="pc"]');
    if (!b) return;
    const { sw: key, preset, act } = b.dataset;
    if (key) s()[key] = !s()[key];
    else if (preset !== undefined) { const p = C.presets[preset]; s().presets = s().presets.includes(p) ? s().presets.filter((x) => x !== p) : [...s().presets, p]; }
    else if (act === 'fit') { fitModel(); return; }
    else { f.set = { ...pcSet }; if (f.set.for !== f.checkpoint) fitModel(); say('PC の「生成」の画面の設定にそろえました'); }
    draw();
    form.querySelector(key ? `[data-sw="${key}"]` : preset !== undefined ? `[data-preset="${preset}"]` : '[data-none]')?.focus({ preventScroll: true });
  });
  form.addEventListener('change', (e) => {
    const { k } = e.target.dataset;
    if (!k) return;
    if (e.target.type === 'number') {
      const n = e.target.value === '' ? NaN : Number(e.target.value), size = k === 'width' || k === 'height';
      if (Number.isFinite(n)) s()[k] = Math.min(Number(e.target.max), Math.max(Number(e.target.min), n));
      else if (size) s()[k] = 0;
      e.target.value = size ? s()[k] || '' : s()[k];
    } else s()[k] = e.target.value;
    if (k === 'base') s().width = s().height = 0;
    if (e.target.matches('select')) draw();   // 選んだものの説明に替える
  });
  form.addEventListener('input', (e) => { if (e.target.matches('input.plain-input:not([type="number"])')) s()[e.target.dataset.k] = e.target.value; });
  draw();
  return draw;
}

async function showResults() {
  const t = newTurn();
  const el = setScreen(`${top('生成結果')}<div class="chips tight">${[['', '絵'], ['clip', '動画']].map(([k, l]) => `<button class="chip" data-kind="${k}" aria-pressed="${k === R.kind}">${l}</button>`).join('')}</div>
    <div data-body><p class="note">読み込んでいます…</p></div>`, true);
  const body = el.querySelector('[data-body]');
  el.querySelectorAll('[data-kind]').forEach((b) => b.addEventListener('click', () => { R = { kind: b.dataset.kind, items: [], next: 0 }; showResults(); }));
  async function load(more = false) {
    const want = more ? R.items.length + 60 : Math.max(60, R.items.length);
    let r, items, next;
    try {
      ({ r, items, next } = await readPages('create-results', { kind: R.kind }, { ...(more ? R : {}), want, waiting: () => { if (isTurn(t)) body.innerHTML = STARTING; }, alive: () => isTurn(t) }));
    } catch (e) {
      if (!isTurn(t)) return;
      body.innerHTML = problem(e.message);
      body.querySelector('[data-act="again"]').addEventListener('click', () => showResults());
      return;
    }
    if (!isTurn(t)) return;
    R.items = items; R.next = next;
    const left = r.total - next;
    const sortOut = r.unrated > 0 ? `<a class="btn primary jgo" href="#/create/judge">${icon.heart(20)}未評価の ${r.unrated.toLocaleString()} 枚を仕分ける</a>` : '';
    body.innerHTML = r.hidden ? HIDDEN : r.total ? `${sortOut}<p class="note" style="margin:0 4px 12px">${r.total.toLocaleString()} 件</p><div class="dgrid">${items.map(tileHtml).join('')}</div>${left > 0 ? `<p style="text-align:center;margin:20px 0"><button class="btn" data-act="next">続きを出す（あと ${left.toLocaleString()} 件）</button></p>` : ''}`
      : `<div class="empty">${icon.image(40)}<h2>${R.kind ? '動画' : '絵'}はまだありません</h2><p>${R.kind ? '動画は、PC の「作る › 生成」で作れます。' : '「作る」で頼むと、ここに並びます。'}</p></div>`;
    body.querySelector('[data-act="next"]')?.addEventListener('click', () => load(true));
    const grid = body.querySelector('.dgrid');
    if (grid) bindTiles(grid, () => R.items);
    if (!more) applyPendingScroll();
  }
  await load();
}
