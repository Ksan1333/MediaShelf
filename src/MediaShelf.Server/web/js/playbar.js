// MediaShelf Go の音声の画面の下に置く、再生の帯と字幕（2026-12-24 ユーザー「音声バーの操作がしづらいので、自前で UI を用意するとか」）。
// ブラウザーの <audio controls> は、つまみが細く、10 秒戻る・前後の曲・字幕がないので使わない。鳴らすのは同じ <audio>（画面を消しても続く）。
// 字幕は、PC の音声の画面と同じ順（字幕のファイル → 台本の文に聞き取りの時刻を付けたもの → 聞き取った文）。なければ「字幕」を押すと PC が聞き取る。
import { request, store } from './api.js';
import { icon } from './icons.js';
import { actionSheet, h } from './main.js';

const STEP = 10;
const SPEEDS = [0.75, 1, 1.25, 1.5, 1.75, 2];
const sleep = (ms) => new Promise((r) => setTimeout(r, ms));
const clamp = (v, low, high) => Math.min(high, Math.max(low, v));
/** 秒を 1:02:03・4:05 の形に */
export const clock = (s) => { const t = Math.max(0, Math.floor(s ?? 0)), hours = Math.floor(t / 3600), m = Math.floor(t / 60) % 60, x = String(t % 60).padStart(2, '0'); return hours ? `${hours}:${String(m).padStart(2, '0')}:${x}` : `${m}:${x}`; };
const speedName = (v) => `${v}×`;

// ---------- 字幕の文 ----------
const vttTime = (t) => t.split(':').reduce((s, x) => s * 60 + Number(x), 0);
const plain = (t) => t.replace(/&lt;/g, '<').replace(/&gt;/g, '>').replace(/&nbsp;/g, ' ').replace(/&amp;/g, '&');
export function parseVtt(text) {
  return text.replace(/\r/g, '').split(/\n\n+/).flatMap((block) => {
    const m = block.match(/^([\d:.]+) --> ([\d:.]+)[^\n]*\n([\s\S]*)$/m);
    return m && m[3].trim() ? [{ from: vttTime(m[1]), to: vttTime(m[2]), text: plain(m[3].trim()) }] : [];
  }).sort((a, b) => a.from - b.from);
}
/** t 秒に出す文の番号（なければ -1）。重なっていれば、あとから始まったもの（PC の ScriptCaptions.At と同じ） */
export function lineAt(lines, t) {
  let lo = 0, hi = lines.length;
  while (lo < hi) { const mid = (lo + hi) >> 1; if (lines[mid].from <= t) lo = mid + 1; else hi = mid; }
  return lo && t < lines[lo - 1].to ? lo - 1 : -1;
}

/** 帯の骨組み。many は曲が 2 つ以上あるか */
export const barHtml = (many) => `<section class="pb${many ? '' : ' one'}" aria-label="再生">
  <p class="note fa-note" role="status"></p>
  <p class="fa-line" aria-live="off" hidden></p>
  <div class="pb-seek" role="slider" tabindex="0" aria-label="再生の位置" aria-valuemin="0" aria-valuemax="0" aria-valuenow="0" aria-disabled="true">
    <span class="pb-track"><i class="pb-fill"></i></span><span class="pb-knob"></span><span class="pb-tip" hidden></span></div>
  <div class="pb-time"><span class="pb-now">0:00</span><span class="pb-wait" role="status"></span><span class="pb-all"></span></div>
  <div class="pb-row">
    <button type="button" class="pb-small" data-p="speed" aria-label="再生の速さ">1×</button>
    ${many ? `<button type="button" class="pb-btn" data-act="prev" aria-label="前の曲">${icon.trackPrev(26)}</button>` : ''}
    <button type="button" class="pb-btn" data-p="back" aria-label="${STEP} 秒戻る">${icon.jumpBack(32)}</button>
    <button type="button" class="pb-play" data-p="play" aria-label="再生">${icon.playOn(34)}</button>
    <button type="button" class="pb-btn" data-p="fwd" aria-label="${STEP} 秒進む">${icon.jumpOn(32)}</button>
    ${many ? `<button type="button" class="pb-btn" data-act="next" aria-label="次の曲">${icon.trackNext(26)}</button>` : ''}
    <button type="button" class="pb-small" data-p="cc" aria-pressed="false">字幕</button></div></section>`;

/**
 * 再生の帯を動かす。audio は今の <audio>（音の加工をやめると作り直されるので、そのたびに bind を呼ぶ）。
 * @param {{ audio: () => HTMLAudioElement, el: HTMLElement }} o
 */
export function playBar({ audio, el }) {
  const bar = el.querySelector('.pb'), seek = bar.querySelector('.pb-seek'), fill = bar.querySelector('.pb-fill'), knob = bar.querySelector('.pb-knob'), tip = bar.querySelector('.pb-tip');
  const now = bar.querySelector('.pb-now'), all = bar.querySelector('.pb-all'), wait = bar.querySelector('.pb-wait'), play = bar.querySelector('[data-p="play"]'), speed = bar.querySelector('[data-p="speed"]');
  let rate = SPEEDS.includes(store.get('audio.rate', 1)) ? store.get('audio.rate', 1) : 1;
  let drag = null, waitTimer = 0;   // drag：指で動かしている間の位置（秒）。離すまで曲は動かさない（動かすたびに PC へ取りに行かないように）
  const length = () => (Number.isFinite(audio().duration) && audio().duration > 0 ? audio().duration : 0);
  const draw = () => {
    const total = length(), at = drag ?? audio().currentTime, part = total ? clamp(at / total, 0, 1) : 0;
    fill.style.width = knob.style.left = `${part * 100}%`;
    now.textContent = clock(at);
    all.textContent = total ? clock(total) : '';
    seek.setAttribute('aria-disabled', String(!total));
    seek.setAttribute('aria-valuemax', String(Math.round(total)));
    seek.setAttribute('aria-valuenow', String(Math.round(at)));
    seek.setAttribute('aria-valuetext', `${clock(at)} / ${clock(total)}`);
    tip.hidden = drag == null;
    if (drag != null) { tip.textContent = clock(at); tip.style.left = `clamp(28px, ${part * 100}%, calc(100% - 28px))`; }
  };
  const drawPlay = () => {
    const on = !audio().paused;
    play.innerHTML = on ? icon.pauseOn(34) : icon.playOn(34);
    play.setAttribute('aria-label', on ? '一時停止' : '再生');
  };
  const setWait = (on) => { clearTimeout(waitTimer); if (!on) wait.textContent = ''; else waitTimer = setTimeout(() => { wait.textContent = '読み込んでいます…'; }, 400); };   // HDD が回り出すまで数秒かかることがある
  const tellPhone = () => {   // 画面を消したときの操作（ロック画面）の位置
    if (!('mediaSession' in navigator) || !navigator.mediaSession.setPositionState) return;
    try { navigator.mediaSession.setPositionState(length() ? { duration: length(), position: clamp(audio().currentTime, 0, length()), playbackRate: audio().playbackRate || 1 } : undefined); } catch { /* 出せなくても聞ける */ }
  };
  const go = (at) => { if (length()) { audio().currentTime = clamp(at, 0, Math.max(0, length() - 0.2)); draw(); } };
  const jump = (d) => go(audio().currentTime + d);
  const toggle = () => { if (audio().paused) audio().play().catch(() => {}); else audio().pause(); };

  const place = (e) => { const b = seek.getBoundingClientRect(); return clamp((e.clientX - b.left) / b.width, 0, 1) * length(); };
  let finger = null;
  seek.addEventListener('pointerdown', (e) => {
    if (e.button > 0 || finger != null || !length()) return;
    e.preventDefault();
    finger = e.pointerId;
    try { seek.setPointerCapture(finger); } catch { /* 指がもうない */ }
    seek.classList.add('on');
    drag = place(e);
    draw();
  });
  seek.addEventListener('pointermove', (e) => { if (e.pointerId === finger) { drag = place(e); draw(); } });
  const drop = (e) => {
    if (e.pointerId !== finger) return;
    const at = e.type === 'pointerup' ? place(e) : null;
    finger = drag = null;
    seek.classList.remove('on');
    if (at != null) go(at); else draw();
  };
  seek.addEventListener('pointerup', drop);
  seek.addEventListener('pointercancel', drop);
  const keys = (e) => {
    const move = { ArrowLeft: -STEP, ArrowRight: STEP, ArrowDown: -STEP, ArrowUp: STEP, PageDown: -60, PageUp: 60 }[e.key];
    if (move) jump(move); else if (e.key === 'Home') go(0); else if (e.key === 'End') go(length()); else return false;
    e.preventDefault(); e.stopPropagation();
    return true;
  };
  seek.addEventListener('keydown', keys);
  bar.addEventListener('click', (e) => {
    const act = e.target.closest('[data-p]')?.dataset.p;
    if (act === 'play') toggle();
    else if (act === 'back') jump(-STEP);
    else if (act === 'fwd') jump(STEP);
    else if (act === 'speed') actionSheet({ title: '再生の速さ' }, SPEEDS.map((v) => ({ label: speedName(v), val: v === rate ? '今の速さ' : '', run: () => { rate = v; store.set('audio.rate', v); applyRate(); } })));
  });
  const applyRate = () => {
    const a = audio();
    a.defaultPlaybackRate = a.playbackRate = rate;   // 曲を替えると、既定の速さに戻る
    speed.textContent = speedName(rate);
    speed.classList.toggle('on', rate !== 1);
  };
  const volume = el.querySelector('.pb-vol input');   // マウスの PC だけに出る
  volume.value = store.get('audio.volume', 100);
  volume.addEventListener('input', () => { audio().volume = volume.value / 100; });
  volume.addEventListener('change', () => store.set('audio.volume', Number(volume.value)));
  if ('mediaSession' in navigator) {
    const set = (name, run) => { try { navigator.mediaSession.setActionHandler(name, run); } catch { /* その操作のないブラウザー */ } };
    set('seekto', (d) => { if (d.seekTime != null) go(d.seekTime); });
    if (bar.classList.contains('one')) { set('seekbackward', () => jump(-STEP)); set('seekforward', () => jump(STEP)); }   // 曲が 2 つ以上なら、ロック画面には前後の曲を出す
  }
  return {
    toggle, jump,
    bind() {
      const a = audio();
      for (const t of ['timeupdate', 'durationchange', 'seeked', 'emptied', 'loadedmetadata']) a.addEventListener(t, draw);
      for (const t of ['play', 'pause', 'ended', 'emptied']) a.addEventListener(t, drawPlay);
      for (const t of ['loadedmetadata', 'seeked', 'play', 'pause', 'ratechange']) a.addEventListener(t, tellPhone);
      for (const t of ['waiting', 'seeking']) a.addEventListener(t, () => setWait(true));
      for (const t of ['playing', 'seeked', 'canplay', 'pause', 'error', 'emptied']) a.addEventListener(t, () => setWait(false));
      a.addEventListener('loadstart', () => { if (a.src) setWait(true); });
      a.addEventListener('loadedmetadata', applyRate);
      a.volume = volume.value / 100;
      applyRate(); draw(); drawPlay();
    },
    close() {
      clearTimeout(waitTimer);
      if ('mediaSession' in navigator) for (const name of ['seekto', 'seekbackward', 'seekforward']) try { navigator.mediaSession.setActionHandler(name, null); } catch { /* なかった */ }
    },
  };
}

// ---------- 字幕 ----------
/** PC に頼む。PC の MediaShelf を起こしている間は、頼み直す（90 秒まで） */
async function askPc(body, alive) {
  for (const until = Date.now() + 90000; ;) {
    try { return await request('POST', 'audio/hear', body); } catch (e) {
      if (e.code !== 'desk_starting' || !alive()) throw e;
      if (Date.now() > until) throw new Error('PC の MediaShelf が起きませんでした。PC で MediaShelf を開いてください。');
      await sleep(2000);
    }
  }
}
/**
 * 帯の上の 2 行に、今の文を出す。はじめ（show）は、もう字幕がある曲だけに出す。「字幕」を押すと hear になり、ない曲は PC に聞き取ってもらう。もう一度押すと off。
 * 時刻の粗い前の聞き取り（rough）は、出しながら 1 回だけ聞き取り直してもらい、終わったら入れ替える（PC の音声の画面と同じ）。
 * @param {{ audio: () => HTMLAudioElement, el: HTMLElement, onLines: (lines: object[]) => void, onHeard: () => void }} o   onHeard は、PC の聞き取りが終わったとき
 */
export function captions({ audio, el, onLines, onHeard }) {
  const band = el.querySelector('.fa-line'), button = el.querySelector('[data-p="cc"]');
  let mode = ['show', 'hear', 'off'].includes(store.get('audio.cc', 'show')) ? store.get('audio.cc', 'show') : 'show';
  let lines = [], note = '', words = '', source = null, version = 0, closed = false, timer = 0;
  const asked = new Set();   // この画面で、もう頼んだ曲（うまくいかない曲を、何度も頼まない）
  const draw = () => {
    band.hidden = mode === 'off' || !(lines.length || note || mode === 'hear');
    const at = lines.length ? lineAt(lines, audio().currentTime + 0.15) : -1, text = lines.length ? lines[at]?.text ?? '' : note;
    if (band.textContent !== text) band.textContent = text;
    band.classList.toggle('told', !lines.length);
    band.classList.toggle('long', text.length > 38);
    button.setAttribute('aria-pressed', String(!band.hidden));
  };
  const read = async (from) => {
    if (!from.url) return [];
    try { const r = await fetch(from.url, { credentials: 'same-origin', cache: 'no-store' }); return r.ok ? parseVtt(await r.text()) : []; } catch { return []; }   // 字幕がなくても聞ける
  };
  const show = (found) => { lines = found; onLines(lines); draw(); };
  const hear = async () => {
    const mine = version, from = source, isRough = lines.length > 0, still = () => version === mine && !closed;
    if (!from?.where || asked.has(from.key)) return;
    asked.add(from.key);
    const say = (text) => { if (still() && !isRough) { note = text; draw(); } };
    say('PC に聞き取りを頼んでいます…');
    try {
      let r = await askPc({ ...from.where, start: true }, still);
      for (let missed = 0; r.hearing && still();) {
        say(r.part != null ? `PC が聞き取っています… ${Math.round(r.part * 100)}%` : r.paused ? '画像の生成が終わったら、聞き取ります…' : '聞き取りの順番を待っています…');
        await sleep(2000);
        if (!still()) break;
        try { r = await askPc({ ...from.where, start: false }, still); missed = 0; } catch (e) { if (e.status === 401 || ++missed > 15) throw e; }   // 電波が一瞬切れただけなら、聞き直す
      }
      if (!still()) { asked.delete(from.key); return; }   // ほかの曲へ移った：戻ってきたら、続きの様子を聞く
      const found = await read(from);
      if (!still()) return;
      if (found.length) { note = ''; show(found); onHeard(); } else say('この曲からは、言葉を聞き取れませんでした');
    } catch (e) { say(e.message); }
  };
  const need = () => {
    if (mode === 'off' || !source) return;
    if (!source.where) { note = mode === 'hear' && !lines.length ? 'この曲の字幕は、この端末に入っていません' : ''; draw(); return; }
    if (words === 'rough' || (mode === 'hear' && words === 'none')) hear();
    else if (words === 'silent') { note = mode === 'hear' ? 'この曲には、聞き取れる言葉がありませんでした' : ''; draw(); }
  };
  button.addEventListener('click', () => {
    mode = mode === 'off' || band.hidden ? 'hear' : 'off';
    store.set('audio.cc', mode);
    if (mode === 'hear' && source && !lines.length) asked.delete(source.key);
    draw(); need();
  });
  const tick = () => { clearInterval(timer); if (!closed && !audio().paused) timer = setInterval(draw, 100); draw(); };   // timeupdate だけだと、最大 0.25 秒遅れる
  return {
    bind() { for (const t of ['play', 'pause', 'ended', 'seeked', 'timeupdate']) audio().addEventListener(t, t === 'timeupdate' ? draw : tick); },
    /** 曲が変わった。url は字幕、where は PC の中の場所（{ root, path }。端末に保存した曲は null） */
    async track({ url, where }) {
      const mine = ++version;
      source = { url, where, key: where ? `${where.root}|${where.path}` : '' };
      [note, words] = ['', ''];
      show([]);
      const found = await read(source);
      if (version !== mine || closed) return;
      if (found.length || !where) show(found);
      if (words || !where) need();
    },
    /** PC にある字幕の元（none・file・heard・rough・silent） */
    words(kind) { words = kind ?? ''; need(); },
    close() { closed = true; version++; clearInterval(timer); },
  };
}
