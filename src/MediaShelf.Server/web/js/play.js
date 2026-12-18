// Go の中でゲームを遊ぶ（2026-12-18 ユーザー「SunshineとMoonlightはなくして、アプリで完結するようにしてほしい」。ADR 0022）。
// PC のサーバーがゲームの窓だけを撮って JPEG で返す（/api/play/frame）。前の絵を出し終えてから次を頼むので、遅い回線でも遅れがたまらない。
// ボタンはキー（十字＝矢印・決定＝Z・戻る＝X など。ツクール・WOLF RPG・ノベルの決まり）、絵のタップはその場所の左クリックとして PC に送る（/api/play/input）。
// キーは押している間 0.5 秒おきに押し直しを送る。PC は押し直しが 1.5 秒届かないと離す（回線が切れても押しっぱなしにならない）。
import { desk } from './desk.js';
import { icon } from './icons.js';
import { esc, h } from './main.js';

const sleep = (ms) => new Promise((r) => setTimeout(r, ms));
/** 指を離すまで、その要素で受け取る（指がもうなければ何もしない） */
const capture = (el, e) => { try { el.setPointerCapture(e.pointerId); } catch { /* 指がもうない */ } };
const PAD = [['up', '▲', '上'], ['left', '◀', '左'], ['right', '▶', '右'], ['down', '▼', '下']];
const ACTS = [['x', '戻る'], ['z', '決定']];
const SMALL = [['shift', 'Shift'], ['esc', 'Esc'], ['enter', 'Enter'], ['space', 'Space']];

/** ゲームを遊ぶ画面を開く（PC で起動を頼んだあとに呼ぶ） */
export function openPlayer(w) {
  document.querySelector('.player')?.remove();
  const el = h(`<div class="player" role="dialog" aria-label="${esc(w.title)}">
    <div class="pl-top"><button class="pl-btn" data-act="close" aria-label="閉じる">${icon.close(20)}</button>
      <div class="pl-title">${esc(w.title)}</div>
      <button class="pl-btn" data-act="pad" aria-label="ボタンを隠す" aria-pressed="true">${icon.game(20)}</button></div>
    <div class="pl-stage"><canvas class="pl-screen" width="0" height="0"></canvas><p class="pl-msg" role="status">PC でゲームを読み込んでいます…</p></div>
    <div class="pl-pad">
      <div class="pl-dpad">${PAD.map(([k, t, l]) => `<button class="pl-key pl-${k}" data-key="${k}" aria-label="${l}">${t}</button>`).join('')}</div>
      <div class="pl-small">${SMALL.map(([k, t]) => `<button class="pl-key" data-key="${k}">${t}</button>`).join('')}</div>
      <div class="pl-acts">${ACTS.map(([k, t]) => `<button class="pl-key pl-act pl-${k}" data-key="${k}">${t}</button>`).join('')}</div>
    </div></div>`);
  document.body.append(el);
  const img = el.querySelector('.pl-screen');
  const msg = el.querySelector('.pl-msg');
  let open = true, shown = false;
  const ctx = img.getContext('2d');
  /** 届いた絵を裏で読み終えてから描き替える（読む間も前の絵が残るので、ちらつかない） */
  const draw = async (blob) => {
    const url = URL.createObjectURL(blob);
    try {
      const pic = new Image();
      pic.src = url;
      await pic.decode();
      if (img.width !== pic.naturalWidth || img.height !== pic.naturalHeight) [img.width, img.height] = [pic.naturalWidth, pic.naturalHeight];
      ctx.drawImage(pic, 0, 0);
      shown = true;
      return true;
    } catch { return false; } finally { URL.revokeObjectURL(url); }
  };
  const say = (text) => { msg.textContent = text; msg.hidden = !text; };

  // ---------- 送る ----------
  const send = (body) => fetch('/api/play/input', { method: 'POST', headers: { 'Content-Type': 'application/json' }, credentials: 'same-origin', body: JSON.stringify({ id: w.id, ...body }) }).catch(() => null);
  const held = new Map();   // キー → 押し直しのタイマー
  const press = (key) => {
    if (held.has(key)) return;
    send({ keys: [{ key, down: true }] });
    held.set(key, setInterval(() => send({ keys: [{ key, down: true }] }), 500));
  };
  const release = (key) => {
    if (!held.has(key)) return;
    clearInterval(held.get(key));
    held.delete(key);
    send({ keys: [{ key, down: false }] });
  };
  el.querySelectorAll('[data-key]').forEach((b) => {
    const key = b.dataset.key;
    b.addEventListener('pointerdown', (e) => { e.preventDefault(); capture(b, e); b.classList.add('on'); press(key); });
    for (const t of ['pointerup', 'pointercancel', 'lostpointercapture']) b.addEventListener(t, () => { b.classList.remove('on'); release(key); });
    b.addEventListener('contextmenu', (e) => e.preventDefault());
  });

  // 絵のタップ：映っている絵の中の場所（0〜1）を左クリックとして送る。押したままなぞるとドラッグ
  const spot = (e) => {
    const r = img.getBoundingClientRect();
    if (!img.width || !r.width) return null;
    const scale = Math.min(r.width / img.width, r.height / img.height);
    const [cw, ch] = [img.width * scale, img.height * scale];
    const [x, y] = [(e.clientX - r.left - (r.width - cw) / 2) / cw, (e.clientY - r.top - (r.height - ch) / 2) / ch];
    return x < 0 || y < 0 || x > 1 || y > 1 ? null : { x, y };
  };
  let dragging = false, lastMove = 0;
  img.addEventListener('pointerdown', (e) => {
    const p = spot(e);
    if (!p) return;
    e.preventDefault();
    capture(img, e);
    dragging = true;
    send({ pointer: { act: 'down', ...p } });
  });
  img.addEventListener('pointermove', (e) => {
    if (!dragging || Date.now() - lastMove < 40) return;
    const p = spot(e);
    if (p) { lastMove = Date.now(); send({ pointer: { act: 'move', ...p } }); }
  });
  const up = (e) => {
    if (!dragging) return;
    dragging = false;
    const p = spot(e) ?? { x: 0.5, y: 0.5 };
    send({ pointer: { act: 'up', ...p } });
  };
  img.addEventListener('pointerup', up);
  img.addEventListener('pointercancel', up);

  // ---------- 閉じる・ボタンを隠す ----------
  const close = () => {
    open = false;
    for (const key of [...held.keys()]) release(key);
    el.remove();
    document.removeEventListener('visibilitychange', onHide);
  };
  const onHide = () => { if (document.hidden) for (const key of [...held.keys()]) release(key); };
  document.addEventListener('visibilitychange', onHide);
  el.querySelector('[data-act="close"]').addEventListener('click', close);
  el.querySelector('[data-act="pad"]').addEventListener('click', (e) => {
    const on = el.classList.toggle('no-pad');
    e.currentTarget.setAttribute('aria-pressed', String(!on));
  });

  // ---------- 絵を取りに行く ----------
  (async () => {
    let after = 0, fails = 0;
    while (open) {
      const stage = el.querySelector('.pl-stage');
      const side = Math.min(1920, Math.max(320, Math.round(Math.max(stage.clientWidth, stage.clientHeight) * (window.devicePixelRatio || 1))));
      let res = null;
      try { res = await fetch(`/api/play/frame?id=${encodeURIComponent(w.id)}&after=${after}&side=${side}`, { credentials: 'same-origin', cache: 'no-store' }); } catch { /* つながらない */ }
      if (!open) break;
      if (res?.status === 200) {
        after = Number(res.headers.get('X-Frame')) || after + 1;
        // 読めなかった絵は捨てて、前の絵のまま次を頼む
        if (await draw(await res.blob().catch(() => new Blob()))) { fails = 0; say(''); }
        continue;
      }
      if (res?.status === 204) { after = Number(res.headers.get('X-Frame')) || after; fails = 0; continue; }
      if (res?.status === 409) {
        // 窓がまだない（読み込み中）か、もうない
        const s = await desk('play-state', { ids: [w.id] }).catch(() => null);
        if (!open) break;
        if (s?.state === 'exited' || s?.state === 'none') { say(shown ? 'ゲームが終わりました' : 'ゲームの窓が出る前に終わりました。PC で一度起動して、エラーが出ていないか見てください'); break; }
        if (s?.state === 'slow') say('3 分たっても窓が出ません。PC の画面で何か聞かれているのかもしれません');
        else say(`PC でゲームを読み込んでいます…（${s?.seconds ?? 0} 秒）外付けのドライブのゲームは 1 分ほどかかります`);
        await sleep(1500);
        continue;
      }
      fails++;
      // 映っているあいだは、一瞬つながらないだけなら前の絵のまま黙って頼み直す（3 回続けば知らせる）
      if (!shown || fails >= 3) say(res ? 'PC から絵を受け取れません' : 'PC につながりません');
      await sleep(Math.min(5000, 600 * fails));
    }
  })();
  return el;
}
