// 買えた・買えなかったを付けるシート（2026-12-30 ユーザー希望「かえたか、かえなかったか、かえなかったら委託はあるか、分かるようにしたい」「買ったを押した時に一緒に（金額を）入力する形に」）。
// 一覧と地図の右の丸いボタン・大きく見る画面・詳しい画面のどこからでも同じシートを出す。覚え方は PC と同じ（comike-data.js の resultOf・withResult）。
import { NO_RESULT, canShow, changeCircle, comike, faceUrl, putBack, resultOf, resultText, setResult, stateOf, yenOf } from './comike-data.js';
import { MARKS, isPlanned } from './comike.js';
import { icon } from './icons.js';
import { calmSheet, esc, h } from './main.js';

const PRICES = [500, 1000, 1500, 2000, 3000, 5000];
const FACES = ['#C8442F', '#2E4A62', '#8A6528', '#4F7A5A', '#7A4E8C', '#1F1B16', '#A33A5B', '#2F6FB5'];

/** 作者のアイコン（作者別と同じもの。X・pixiv などから取ったもの）。まだなければ、名前の頭文字の丸（色の決め方は PC の CreatorFace と同じ） */
export function faceHtml(c) {
  const name = (c.creator ?? c.author.split(/[,，、/／]/).map((t) => t.trim()).find(Boolean) ?? c.name).trim(), url = c.face && faceUrl(c);
  let hash = 17;
  for (let i = 0; i < name.length; i++) hash = (Math.imul(hash, 31) + name.charCodeAt(i)) | 0;
  return `<span class="cface" style="background:${FACES[(hash >>> 0) % FACES.length]}" aria-hidden="true">${esc([...name][0] ?? '?')}${url && canShow(url) ? `<img src="${esc(url)}" alt="" decoding="async" loading="lazy">` : ''}</span>`;
}

let drop = null;
/** 出ているシートを閉じる（下の画面が閉じるとき） */
export const closeResult = () => drop?.();

/**
 * お気に入りに入れていなかった人には、「追加で買った」と、◎○△ で入れるボタンを出す（買うつもりではなかったので、「買えなかった」はない。2026-12-31 ユーザー希望「追加で購入したサークルについては登録できるようにしたい」）。
 * @param done 付けたあとに呼ぶ。渡すのは、元に戻す関数
 * @param paid 「買えた」を付けた直後：金額だけを聞く
 */
export function openResult(circle, done, { paid = false } = {}) {
  closeResult();
  const c = comike.byId.get(circle.id) ?? circle, was = stateOf(c), { visited } = c, now = resultOf(c.buys), any = !!now.outcome || !!visited, planned = isPlanned(c);
  const missed = (consigned, skip = false) => ({ ...NO_RESULT, outcome: 'missed', consigned, skip });
  const lost = [['委託あり', missed(true)], ['委託なし', missed(false)], ['分からない', missed(null)], ['買わない', missed(null, true)]];
  const el = h(`<div class="ask" role="dialog" aria-modal="true" aria-label="${esc(c.place)}　${esc(c.name)}"><form class="sheet cres-sheet" novalidate>
    <div class="grab"></div>
    <div class="cres-head">${faceHtml(c)}<div class="grow"><b class="ellipsis">${esc(c.place)}　${esc(c.name)}</b><span class="note">${esc(paid ? 'いくら出しましたか？' : resultText(now) || (visited ? '回った' : c.mark ? 'まだ回っていません' : 'お気に入りに入れていないサークル'))}</span></div></div>
    <h3>${planned ? `${icon.check(20)}買えた` : `${icon.plus(20)}追加で買った`}${paid ? '' : '<span class="note">出した金額を押す</span>'}</h3>
    <div class="cres-yen">${PRICES.map((n) => `<button type="button" class="btn" data-yen="${n}" aria-pressed="${now.paid === n}">${n.toLocaleString()} 円</button>`).join('')}</div>
    <div class="cres-in"><input type="text" inputmode="numeric" enterkeyhint="done" autocomplete="off" maxlength="12" placeholder="ほかの金額" aria-label="出した金額" value="${now.paid === null || PRICES.includes(now.paid) ? '' : now.paid}">円<button class="btn primary">決定</button></div>
    <p class="err" role="alert" hidden>数字で入れてください</p>
    <button type="button" class="btn block" data-act="later" aria-pressed="${!paid && now.outcome === 'bought' && now.paid === null}">金額はあとで</button>
    ${paid || c.mark ? '' : `<h3>お気に入りに入れる</h3>
    <div class="cres-mark">${Object.entries(MARKS).map(([k, [sign, name]]) => `<button type="button" class="btn" data-mark="${k}" aria-label="${sign} ${name}"><span class="cmark ${k}">${sign}</span>${name}</button>`).join('')}</div>`}
    ${paid || !planned ? '' : `<h3>${icon.close(20)}買えなかった</h3>
    <div class="cres-lost">${lost.map(([name, r], i) => `<button type="button" class="btn" data-lost="${i}" aria-pressed="${now.outcome === 'missed' && !now.got && now.skip === r.skip && now.consigned === r.consigned}">${name}</button>`).join('')}</div>`}
    ${paid || !(planned || any) ? '' : `<div class="cres-foot">${planned ? `<button type="button" class="btn" data-act="visit" aria-pressed="${!!visited && !now.outcome}">回っただけ</button>` : ''}${any ? '<button type="button" class="btn" data-act="clear">付けたものを消す</button>' : ''}</div>`}
    <button type="button" class="btn block plain-btn" data-act="close">閉じる</button></form></div>`);
  const close = drop = () => { drop = null; el.remove(); calm(); document.removeEventListener('keydown', onKey, true); };
  const onKey = (e) => { if (e.key === 'Escape') { e.stopImmediatePropagation(); close(); } };
  const calm = calmSheet(el, close);
  /** 付ける。元に戻す関数は、シートを開く前の印・記録・「回った」にする */
  const change = (work) => { close(); work(); done(() => putBack(c, was)); };
  const put = (r, went = null) => change(() => setResult(c, r, went));
  el.addEventListener('click', (e) => {
    const b = e.target.closest('button');
    if (e.target === el || b?.dataset.act === 'close') close();
    else if (b?.dataset.yen) put({ ...NO_RESULT, outcome: 'bought', paid: Number(b.dataset.yen) });
    else if (b?.dataset.act === 'later') put({ ...NO_RESULT, outcome: 'bought' });
    else if (b?.dataset.lost) put(lost[b.dataset.lost][1]);
    else if (b?.dataset.mark) change(() => changeCircle(c, { mark: b.dataset.mark }));
    else if (b?.dataset.act === 'visit') put(NO_RESULT, true);
    else if (b?.dataset.act === 'clear') put(NO_RESULT, false);
  });
  el.querySelector('form').addEventListener('submit', (e) => {
    e.preventDefault();
    const yen = yenOf(el.querySelector('input').value);
    if (yen === null) { el.querySelector('.err').hidden = false; el.querySelector('input').focus(); } else put({ ...NO_RESULT, outcome: 'bought', paid: yen });
  });
  document.addEventListener('keydown', onKey, true);
  document.body.append(el);
}
