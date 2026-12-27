// 即売会の準備（2026-12-27 ユーザー希望。とれはんっ！の軍資金・持ち物を参考に）：日ごとの軍資金と、持ち物のチェック。
// PC の即売会の「準備」と同じもの（Collecting/ComikePlan.cs）。つながらない間に変えた分は、ためておいて後で送る（comike-data.js）。
import { comike, isBought, linesOf, planOf, setPlan, spentOf, totalOf, unsent, untick, yen, yenOf } from './comike-data.js';
import { dayText } from './comike.js';
import { icon } from './icons.js';
import { esc, goBack, setScreen } from './main.js';
import { net } from './api.js';

/** 押すと ✓ が付く行（買うものと持ち物） */
export const checkHtml = (i, name, price, done) => `<button class="item ccheck" role="checkbox" aria-checked="${!!done}" data-check="${i}"><span class="cbox">${icon.check(16)}</span><span class="grow">${esc(name)}</span>${price ? `<span class="val">${price}</span>` : ''}</button>`;

export function showPlan() {
  const root = setScreen(`<div class="circle"><div class="top"><button class="back" data-act="back" aria-label="戻る">${icon.back()}</button><h1>準備</h1></div>
    <h2 class="section-title">軍資金</h2>
    <div class="list">${comike.board.days.map(({ day }) => `<label class="item cbudget" data-day="${day}"><span class="cb-in"><b>${esc(dayText(day))}</b><input type="text" inputmode="numeric" maxlength="12" placeholder="0" value="${esc(planOf(`budget:${day}`))}" aria-label="持っていく金額">円</span>
      <span class="note" data-sum></span><span class="note" data-rest></span></label>`).join('')}</div>
    <div class="chead"><h2 class="section-title" data-count></h2><button class="chip" data-act="edit" aria-pressed="false">直す</button></div>
    <div class="list" data-items></div>
    <textarea class="cmemo-box" rows="12" maxlength="10000" aria-label="持ち物（1 行に 1 つ）" hidden></textarea>
    <p class="note" data-sent role="status"></p></div>`);
  const text = root.querySelector('textarea'), edit = root.querySelector('[data-act="edit"]'), items = root.querySelector('[data-items]'), sent = root.querySelector('[data-sent]');
  const state = () => { sent.textContent = unsent() ? (net.online ? 'PC に送っています…' : 'この端末に入れました。PC にはつながったら送ります。') : 'PC に保存しました。'; };
  const save = (key, value) => { if (planOf(key) !== value.trim()) { setPlan(key, value); state(); } };

  const budgets = () => root.querySelectorAll('.cbudget').forEach((el) => {
    const day = Number(el.dataset.day), favs = comike.board.circles.filter((c) => c.mark && c.day === day), sum = (of) => favs.reduce((n, c) => n + of(c), 0);
    const budget = yenOf(el.querySelector('input').value), spent = sum((c) => spentOf(c.buys));
    // 回ったのに買えなかったものは、もう要らない
    const left = sum((c) => (c.visited ? 0 : totalOf(c.buys) - spentOf(c.buys))), rest = budget - spent - left, out = el.querySelector('[data-rest]');
    el.querySelector('[data-sum]').textContent = `これから買うもの ${yen(left)}　使った ${yen(spent)}`;
    out.textContent = budget === null ? '' : rest < 0 ? `${yen(-rest)} 足りません` : `全部買っても ${yen(rest)} 残ります`;
    out.classList.toggle('short', rest < 0);
  });
  const draw = () => {
    const lines = linesOf(planOf('items')), editing = edit.getAttribute('aria-pressed') === 'true';
    root.querySelector('[data-count]').textContent = `持ち物　${lines.filter(isBought).length} / ${lines.length}`;
    items.innerHTML = lines.map((l, i) => checkHtml(i, untick(l), '', isBought(l))).join('');
    items.hidden = editing || !lines.length;
    text.hidden = !editing;
  };
  root.querySelector('[data-act="back"]').addEventListener('click', () => goBack('#/comike'));
  root.querySelectorAll('.cbudget').forEach((el) => el.addEventListener('input', () => { save(`budget:${el.dataset.day}`, String(yenOf(el.querySelector('input').value) ?? '')); budgets(); }));
  items.addEventListener('click', (e) => {
    const b = e.target.closest('[data-check]');
    if (!b) return;
    save('items', linesOf(planOf('items')).map((l, i) => ((i === Number(b.dataset.check)) !== isBought(l) ? `✓ ${untick(l)}` : untick(l))).join('\n'));
    draw();
  });
  edit.addEventListener('click', () => {
    const on = edit.getAttribute('aria-pressed') !== 'true';
    edit.setAttribute('aria-pressed', String(on));
    if (on) text.value = planOf('items'); else save('items', text.value);
    draw();
    if (on) text.focus();
  });
  // 書いてすぐ戻る・ほかのアプリへ移るときも残す
  const keep = () => { if (!text.hidden) save('items', text.value); };
  text.addEventListener('blur', keep);
  window.addEventListener('hashchange', keep, { once: true });
  const onSent = () => { if (!root.isConnected) window.removeEventListener('msgo:comike', onSent); else if (sent.textContent) state(); };
  window.addEventListener('msgo:comike', onSent);
  budgets(); draw();
}
