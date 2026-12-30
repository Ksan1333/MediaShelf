// 即売会の振り返り（2026-12-31 ユーザー希望「買えなかったやつについては後から振り返りできるようにしたい」「その日使った値段を合計できるようにしたい」）：
// 日ごとに使った額と、買えなかったもの → 追加で買ったもの → 買えたもの の一覧。見出しと数え方は PC の振り返りと同じ（comike-data.js の tallyOf・groupOf）。
import { GROUPS, comike, groupOf, noteOf, tallyOf, yen } from './comike-data.js';
import { bindPics, circleMenu, dayText, findExtra, isComing, justSwapped, nowOf, oneDay, rowHtml, saidText, sayUndo } from './comike.js';
import { openResult } from './comike-result.js';
import { icon } from './icons.js';
import { lazyList } from './lazy.js';
import { applyPendingScroll, bindPress, esc, goBack, holdScroll, setScreen } from './main.js';

/** notes の 1 つが 1 行（長ければ「・」のあとで折り返す） */
const sumHtml = (title, spent, notes) => `<div class="item csumrow"><b class="grow">${title}</b><b class="n">${yen(spent)}</b>${notes.map((x) => `<span class="note">${x.split(/(?<=・)/).map((p) => `<span>${p}</span>`).join('')}</span>`).join('')}</div>`;

export function showReview() {
  const root = setScreen(`<div class="circle"><div class="top"><button class="back" data-act="back" aria-label="戻る">${icon.back()}</button><h1>振り返り</h1></div>
    <div class="list csums" role="status"></div><div class="body"></div></div>`);
  const sums = root.querySelector('.csums'), body = root.querySelector('.body');
  let drawn = '';
  const draw = () => {
    const favs = comike.board.circles.filter((c) => c.mark);
    const days = comike.board.days.map(({ day }) => [day, tallyOf(favs.filter((c) => c.day === day))]).filter(([, t]) => t.must || t.extra || t.spent);
    sums.innerHTML = days.map(([day, t]) => sumHtml(esc(dayText(day)) || '使った額', t.spent, isComing(day) ? [`◎ ${t.must}（これから）`] : noteOf(t))).join('')
      + (days.length > 1 ? sumHtml('合計', days.reduce((n, [, t]) => n + t.spent, 0), []) : '');
    sums.hidden = !days.length;
    // まだ来ていない日の ◎ は、「まだ付けていない」に出さない
    const lists = GROUPS.map(([key, title]) => ({ key, title, list: favs.filter((c) => groupOf(c) === key && !(key === 'left' && isComing(c.day))) })).filter((g) => g.list.length || g.key === 'extra');
    const shape = lists.map((g) => g.key + g.list.map((c) => `${c.id}${c.mark}${c.buys}${c.memo}`)).join();
    if (shape === drawn) return;   // 同じなら描き直さない（アイコンがちらつくため）
    drawn = shape;
    body.innerHTML = lists.map(({ key, title, list }) => `<section><h2 class="chall">${title}<span>${list.length}</span></h2>${key === 'extra' && comike.board.allCount ? `<p><button class="btn block" data-act="extra">${icon.plus(20)}追加で買ったサークルを入れる</button></p>` : ''}<div class="crows"></div></section>`).join('');
    body.querySelectorAll('.crows').forEach((el, i) => lazyList(el, lists[i].list.length, (w) => ({ cols: Math.max(1, Math.floor(w / 330)), height: 88 }), (k) => rowHtml(nowOf(lists[i].list[k]), { wide: false, day: !oneDay(), dim: false })));
  };
  const again = () => { if (root.isConnected) holdScroll(draw); };
  const circleOf = (el) => comike.byId.get(Number(el.closest('.crow').dataset.id));
  root.querySelector('[data-act="back"]').addEventListener('click', () => goBack('#/comike'));
  body.addEventListener('click', (e) => {
    if (e.target.closest('[data-act="extra"]')) { findExtra(); return; }
    const b = e.target.closest('.cdone');
    if (!b) return;
    e.preventDefault(); e.stopImmediatePropagation();   // 行を開かない
    if (justSwapped()) return;
    const c = circleOf(b), had = c.mark;
    openResult(c, (undo) => { again(); sayUndo(saidText(c, had), c.id, undo); });
  }, true);
  body.addEventListener('keydown', (e) => { if (e.target.closest('.cdone, .btn')) e.stopImmediatePropagation(); }, true);
  bindPress(body, '.crow', (el) => { location.hash = `#/comike/${el.dataset.id}`; }, (el) => circleMenu(Number(el.dataset.id), again));
  bindPics(body);
  for (const name of ['msgo:comike-undo', 'msgo:comike']) {   // 元に戻した・PC の答えが届いた
    const on = () => { if (root.isConnected) again(); else window.removeEventListener(name, on); };
    window.addEventListener(name, on);
  }
  draw();
  applyPendingScroll();
}
