// 仕分け（2027-01-02 ユーザー「未評価のものですが、Tinder みたいに左右スワイプではじけるようにするのはどうでしょう？」）。
// まだ★を付けていない絵を 1 枚ずつ出し、左へ払うと「いまいち」、右へ払うと「いいね」、ボタンで「除外」「よい！」。付ける★は PC が決める（ResultJudge）。
import { desk, isTurn, newTurn, problem, readPages, say, STARTING, thumb } from './desk.js';
import { openWork } from './files.js';
import { icon } from './icons.js';
import { esc, h, setScreen, swallowNextClick } from './main.js';

const FAR = 90;   // これだけ横へ払うと、放したときに付く
const WORDS = { out: '除外', soso: 'いまいち', good: 'いいね', great: 'よい！' };
const AWAY = { out: [0, 1], soso: [-1, 0], good: [1, 0], great: [0, -1] };
const calm = () => matchMedia('(prefers-reduced-motion: reduce)').matches;
const large = (w) => `${thumb(w)}&big=1`;

export async function showJudge(hidden) {
  const t = newTurn();
  const el = setScreen(`<div class="judge"><div class="top"><a class="back" href="#/create/results" aria-label="生成結果へ戻る">${icon.back()}</a><h1>仕分け</h1><span class="note" data-left role="status"></span></div>
    <div class="jstage" data-stage><p class="note">読み込んでいます…</p></div>
    <p class="jhint" data-hint hidden><button data-level="soso">← いまいち</button><button data-level="good">いいね →</button></p>
    <div class="jbtns" data-btns hidden><button class="btn" data-level="out">${icon.close(20)}除外</button><button class="btn jundo" data-undo disabled aria-label="1 つ戻す">${icon.undo(22)}</button><button class="btn primary" data-level="great">${icon.heart(20)}よい！</button></div></div>`);
  const stage = el.querySelector('[data-stage]'), undo = el.querySelector('[data-undo]');
  const seen = new Set(), done = [];   // seen：もう出したもの（PC に届く前に続きを読んでも、2 回出さない）
  let queue = [], left = 0, more = true, reading = null, sending = Promise.resolve();

  async function read() {
    const { r, items } = await readPages('create-results', { unrated: true }, { want: 60, waiting: () => { if (isTurn(t) && !queue.length) stage.innerHTML = STARTING; }, alive: () => isTurn(t) });
    const fresh = items.filter((w) => !seen.has(w.id));
    fresh.forEach((w) => seen.add(w.id));
    queue.push(...fresh);
    more = fresh.length > 0 && r.total > items.length;
    return r;
  }
  const readMore = () => { reading ??= sending.then(read).catch(() => { more = false; }).finally(() => { reading = null; if (isTurn(t) && !stage.querySelector('.jcard')) draw(); }); };

  const card = (w, top) => h(`<div class="jcard${top ? ' top-card' : ''}" data-id="${esc(w.id)}" ${top ? `role="button" tabindex="0" aria-label="${esc(w.title)}（押すと大きく見る）"` : 'aria-hidden="true"'}><img src="${esc(large(w))}" alt="" draggable="false"><b class="jstamp"></b></div>`);
  function draw() {
    el.querySelector('[data-left]').textContent = left ? `残り ${left.toLocaleString()} 枚` : '';
    for (const x of ['[data-hint]', '[data-btns]']) el.querySelector(x).hidden = !queue.length && !done.length;
    el.querySelectorAll('[data-level]').forEach((b) => { b.disabled = !queue.length; });
    undo.disabled = !done.length;
    if (!queue.length) {
      const sum = Object.entries(WORDS).map(([k, l]) => [l, done.filter((d) => d.level === k).length]).filter(([, n]) => n).map(([l, n]) => `${l} ${n} 枚`).join('・');
      stage.innerHTML = reading ? '<p class="note">続きを読み込んでいます…</p>' : `<div class="empty">${icon.check(40)}<h2>全部仕分けました</h2><p>${sum || 'まだ★を付けていない絵はありません。'}</p></div>`;
      return;
    }
    // 後ろの 1 枚はそのまま前へ出す（絵を読み直さない）
    const have = new Map([...stage.querySelectorAll('.jcard:not(.leaving)')].map((x) => [x.dataset.id, x]));
    const want = queue.slice(0, 2).reverse().map((w, i, all) => { const top = i === all.length - 1, x = have.get(w.id); return x && x.classList.contains('top-card') === top ? x : top && x ? raise(x, w) : card(w, top); });
    for (const x of [...stage.children]) if (!x.classList?.contains('leaving') && !want.includes(x)) x.remove();
    want.forEach((x) => stage.append(x));
    stage.querySelectorAll('.leaving').forEach((x) => stage.append(x));
    if (queue.length < 15 && more) readMore();
  }
  const raise = (x, w) => { x.classList.add('top-card'); x.removeAttribute('aria-hidden'); x.setAttribute('role', 'button'); x.tabIndex = 0; x.setAttribute('aria-label', `${w.title}（押すと大きく見る）`); return x; };
  const topCard = () => stage.querySelector('.top-card:not(.leaving)');
  /** 指についてずらして傾け、放すと付くものを出す */
  function pose(x, dx, settle = false) {
    x.style.transition = settle && !calm() ? 'transform 180ms ease-out' : 'none';
    x.style.transform = dx ? `translateX(${dx}px) rotate(${Math.max(-12, Math.min(12, dx / 22))}deg)` : '';
    const s = x.querySelector('.jstamp');
    s.textContent = WORDS[dx < 0 ? 'soso' : 'good'];
    s.style.opacity = Math.max(0, Math.min(1, (Math.abs(dx) - 20) / (FAR - 20)));
  }
  function leaveCard(x, level) {
    const [sx, sy] = AWAY[level], s = x.querySelector('.jstamp');
    s.textContent = WORDS[level]; s.style.opacity = 1;
    if (calm()) { x.remove(); return; }
    x.classList.add('leaving');
    x.style.transition = 'transform 260ms ease-in, opacity 260ms ease-in';
    x.style.transform = `translate(${sx * innerWidth}px, ${sy * innerHeight * 0.7}px) rotate(${sx * 18}deg)`;
    x.style.opacity = 0;
    setTimeout(() => x.remove(), 280);
  }
  function judge(level) {
    const w = queue[0], x = topCard();
    if (!w || !x) return;
    queue.shift(); left = Math.max(0, left - 1);
    const mark = { w, level };
    done.push(mark);
    leaveCard(x, level);
    draw();
    send(w, level, () => { const at = done.indexOf(mark); if (at >= 0) done.splice(at, 1); queue.unshift(w); left++; });
  }
  /** 付けた順に PC へ送る。届かなければ、その絵を戻して知らせる */
  function send(w, level, back) {
    sending = sending.then(() => desk('create-judge', { id: w.id, level })).catch((e) => { if (!isTurn(t)) return; back(); draw(); say(`評価を保存できませんでした：${e.message}`); });
  }
  el.addEventListener('click', (e) => {
    const b = e.target.closest('[data-level], [data-undo]');
    if (!b || b.disabled) return;
    if (b.dataset.level) { judge(b.dataset.level); return; }
    const last = done.pop();
    queue.unshift(last.w); left++;
    draw();
    send(last.w, 'undo', () => { queue = queue.filter((w) => w !== last.w); left--; done.push(last); });
  });
  const open = () => { const w = queue[0]; if (w?.file) openWork(w, [w]); else say('PC にファイルが見つかりません。移したか、消したのかもしれません。'); };
  let from = null;
  stage.addEventListener('pointerdown', (e) => {
    const x = e.target.closest('.top-card');
    if (!x || x.classList.contains('leaving') || !e.isPrimary || e.button > 0) return;
    from = { x, id: e.pointerId, at: e.clientX, y: e.clientY, t: performance.now(), moved: false };
    try { stage.setPointerCapture(e.pointerId); } catch { /* もう離れている */ }
  });
  stage.addEventListener('pointermove', (e) => {
    if (!from || e.pointerId !== from.id) return;
    const dx = e.clientX - from.at;
    from.moved ||= Math.hypot(dx, e.clientY - from.y) > 10;
    if (from.moved) pose(from.x, dx);
  });
  const end = (e) => {
    const was = from;
    if (!was || e.pointerId !== was.id) return;
    from = null;
    const dx = e.clientX - was.at, quick = Math.abs(dx) > 40 && Math.abs(dx) / Math.max(1, performance.now() - was.t) > 0.6;   // 速く払ったら、短くても付ける
    if (was.moved) swallowNextClick();
    if (e.type === 'pointerup' && was.moved && (Math.abs(dx) >= FAR || quick)) judge(dx < 0 ? 'soso' : 'good');
    else { pose(was.x, 0, true); if (e.type === 'pointerup' && !was.moved) { swallowNextClick(); open(); } }
  };
  stage.addEventListener('pointerup', end);
  stage.addEventListener('pointercancel', end);
  el.addEventListener('keydown', (e) => {
    const level = { ArrowLeft: 'soso', ArrowRight: 'good', ArrowUp: 'great', ArrowDown: 'out' }[e.key];
    if (level) { e.preventDefault(); judge(level); } else if (e.key === 'Enter' && e.target.closest('.top-card')) open();
  });

  try {
    const r = await read();
    if (!isTurn(t)) return;
    if (r.hidden) { stage.innerHTML = hidden; return; }
    left = r.total;
    stage.innerHTML = '';
    draw();
  } catch (e) {
    if (!isTurn(t)) return;
    stage.innerHTML = problem(e.message);
    stage.querySelector('[data-act="again"]').addEventListener('click', () => showJudge(hidden));
  }
}
