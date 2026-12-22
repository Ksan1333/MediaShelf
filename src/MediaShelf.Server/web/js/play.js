// Go の中でゲームを遊ぶ（2026-12-18 ユーザー「SunshineとMoonlightはなくして、アプリで完結するようにしてほしい」。ADR 0022）。
// PC とは WebSocket 1 本（/api/play/ws）でつなぐ。PC はゲームの窓だけを撮った絵（JPEG）と、ゲームの音だけ（PCM）を送り、Go はボタン・タップ・文字を送る。
// 1 本にまとめたので、押す・離すが入れ替わって届かない（2026-12-18 ユーザー「ボタンがなんかイメージしてる通り効かなかったりする」）。
// 絵は届いたら裏で読み終えてからキャンバスに描き替え（前の絵が消えない）、描いたら PC に知らせる（返事を見て PC が絵の大きさ・質を回線に合わせる）。
// キーは押している間 0.5 秒おきに押し直しを送る。PC は押し直しが 1.5 秒届かないと離す（回線が切れても押しっぱなしにならない）。
import { desk } from './desk.js';
import { icon } from './icons.js';
import { actionSheet, ask, esc, h } from './main.js';

const sleep = (ms) => new Promise((r) => setTimeout(r, ms));
/** 指を離すまで、その要素で受け取る（指がもうなければ何もしない） */
const capture = (el, e) => { try { el.setPointerCapture(e.pointerId); } catch { /* 指がもうない */ } };

/** 押せるキー（PC の PlayKeys と同じ）と、ボタンに書く名前 */
const KEY_NAMES = {
  up: '↑', down: '↓', left: '←', right: '→', shift: 'Shift', ctrl: 'Ctrl', alt: 'Alt', enter: 'Enter', esc: 'Esc', space: 'Space', tab: 'Tab',
  backspace: 'BS', pageup: 'PgUp', pagedown: 'PgDn', home: 'Home', end: 'End', insert: 'Ins', delete: 'Del',
  ...Object.fromEntries([...'abcdefghijklmnopqrstuvwxyz'].map((c) => [c, c.toUpperCase()])),
  ...Object.fromEntries([...'0123456789'].map((c) => [c, c])),
  ...Object.fromEntries(Array.from({ length: 12 }, (_, i) => [`f${i + 1}`, `F${i + 1}`])),
};

/** 作った道具ごとのはじめのボタン（決定・戻る・小さいボタン）。PC が道具を見分けて教える（play-setup） */
export const PRESETS = {
  mv: { name: 'RPGツクール MV・MZ', a: 'z', b: 'x', small: ['shift', 'q', 'w', 'esc'] },
  rgss: { name: 'RPGツクール XP・VX・VX Ace', a: 'z', b: 'x', small: ['shift', 'a', 's', 'd', 'q', 'w'] },
  wolf: { name: 'WOLF RPG エディター', a: 'z', b: 'x', small: ['shift', 'esc', 'enter', 'space'] },
  tyrano: { name: 'ティラノスクリプト', a: 'enter', b: 'esc', small: ['space', 'ctrl'] },
  unity: { name: 'Unity', a: 'z', b: 'x', small: ['space', 'enter', 'esc', 'shift'] },
  flash: { name: 'Flash', a: 'z', b: 'x', small: ['space', 'enter', 'shift', 'esc'] },
  other: { name: 'そのほか', a: 'z', b: 'x', small: ['shift', 'esc', 'enter', 'space'] },
};

// ---------- 音 ----------
let audioCtx = null;
/** 押したその場で音の部品を起こす（iPhone は、押した操作の中でないと音を出させない）。ゲームを押したときにも呼ぶ */
export function primeAudio() {
  try {
    if (navigator.audioSession) navigator.audioSession.type = 'playback';   // iPhone のマナーモードでも鳴らす
    audioCtx ??= new (window.AudioContext || window.webkitAudioContext)();
    if (audioCtx.state !== 'running') audioCtx.resume().catch(() => {});
  } catch { audioCtx = null; }
  return audioCtx;
}

/** ゲームを遊ぶ画面を開く（PC で起動を頼んだあとに呼ぶ） */
let closeLast = null;
export function openPlayer(w) {
  closeLast?.();   // 前のゲームの接続も閉じる（外すだけだと、裏でつなぎ直し続ける）
  const el = h(`<div class="player" role="dialog" aria-label="${esc(w.title)}">
    <div class="pl-top"><button class="pl-btn" data-act="close" aria-label="閉じる">${icon.close(20)}</button>
      <div class="pl-title">${esc(w.title)}</div>
      <button class="pl-btn" data-act="text" aria-label="文字を打つ" aria-pressed="false"><b style="font-size:17px">あ</b></button>
      <button class="pl-btn" data-act="sound" aria-label="音" aria-pressed="true">${icon.music(20)}</button>
      <button class="pl-btn" data-act="pad" aria-label="ボタンを隠す" aria-pressed="true">${icon.game(20)}</button>
      <button class="pl-btn" data-act="menu" aria-label="ほかの操作">${icon.menu(20)}</button></div>
    <div class="pl-stage"><canvas class="pl-screen" width="0" height="0"></canvas>
      <div class="pl-msg" role="status"><p class="pl-say">PC でゲームを読み込んでいます…</p><button class="pl-restart" data-act="restart" hidden>起動し直す</button></div></div>
    <form class="pl-type" hidden><input type="text" enterkeyhint="send" autocomplete="off" autocapitalize="off" spellcheck="false" maxlength="200" placeholder="ゲームに打つ文字">
      <button type="button" class="pl-tkey" data-tkey="backspace" aria-label="1 文字消す">⌫</button><button type="button" class="pl-tkey" data-tkey="enter" aria-label="Enter">⏎</button><button type="submit" class="pl-send">送る</button></form>
    <div class="pl-pad">
      <div class="pl-dpad" aria-label="十字ボタン"><span class="pl-arrow pl-up">▲</span><span class="pl-arrow pl-left">◀</span><span class="pl-arrow pl-right">▶</span><span class="pl-arrow pl-down">▼</span></div>
      <div class="pl-small"></div>
      <div class="pl-acts"></div>
    </div></div>`);
  document.body.append(el);
  const img = el.querySelector('.pl-screen');
  const ctx = img.getContext('2d');
  const msg = el.querySelector('.pl-msg');
  const sayEl = el.querySelector('.pl-say');
  const restartBtn = el.querySelector('[data-act="restart"]');
  let open = true, shown = false, ws = null, hasWindow = false, locked = false, frontWarn = 0, start = null, soundOn = true;
  const say = (text, { restart = false } = {}) => { sayEl.textContent = text; msg.hidden = !text; restartBtn.hidden = !restart; };
  primeAudio();

  // ---------- 送る ----------
  const send = (obj) => { if (ws?.readyState === 1) ws.send(JSON.stringify(obj)); };
  const held = new Map();   // キー → 押し直しのタイマー
  const latched = new Set();   // 「固定」で押したままにしたキー
  const press = (key) => {
    if (held.has(key)) return;
    send({ t: 'in', keys: [{ key, down: true }] });
    held.set(key, setInterval(() => send({ t: 'in', keys: [{ key, down: true }] }), 500));
  };
  const release = (key) => {
    if (!held.has(key)) return;
    clearInterval(held.get(key));
    held.delete(key);
    send({ t: 'in', keys: [{ key, down: false }] });
  };
  const releaseAll = () => {
    for (const key of [...held.keys()]) release(key);
    latched.clear();
    el.querySelectorAll('.pl-key.lock, .pl-arrow.on').forEach((b) => b.classList.remove('lock', 'on'));
  };

  // ---------- ボタン ----------
  let pad = { ...PRESETS.other }, armed = false;
  /** ボタン 1 つ：押している間押す。「固定」のあとに押したボタンは、もう一度押すまで押したままにする（ツクールのダッシュなど） */
  const bindKey = (b, key) => {
    b.addEventListener('pointerdown', (e) => {
      e.preventDefault();
      primeAudio();
      capture(b, e);
      if (armed || latched.has(key)) {
        if (latched.has(key)) { latched.delete(key); b.classList.remove('lock', 'on'); release(key); } else { latched.add(key); b.classList.add('lock', 'on'); press(key); }
        armed = false;
        el.querySelector('[data-act="latch"]')?.classList.remove('on');
        return;
      }
      b.classList.add('on');
      press(key);
    });
    const up = () => { if (latched.has(key)) return; b.classList.remove('on'); release(key); };
    for (const t of ['pointerup', 'pointercancel', 'lostpointercapture']) b.addEventListener(t, up);
    b.addEventListener('contextmenu', (e) => e.preventDefault());
  };
  const renderPad = () => {
    releaseAll();
    const small = el.querySelector('.pl-small'), acts = el.querySelector('.pl-acts');
    small.innerHTML = pad.small.map((k) => `<button class="pl-key" data-key="${esc(k)}">${esc(KEY_NAMES[k] ?? k)}</button>`).join('')
      + '<button class="pl-key pl-latch" data-act="latch" aria-label="次に押すボタンを押したままにする">固定</button>';
    acts.innerHTML = `<button class="pl-key pl-act pl-b" data-key="${esc(pad.b)}" aria-label="戻る（${esc(KEY_NAMES[pad.b] ?? pad.b)}）">戻る</button>`
      + `<button class="pl-key pl-act pl-a" data-key="${esc(pad.a)}" aria-label="決定（${esc(KEY_NAMES[pad.a] ?? pad.a)}）">決定</button>`;
    el.querySelectorAll('.pl-small [data-key], .pl-acts [data-key]').forEach((b) => bindKey(b, b.dataset.key));
    el.querySelector('[data-act="latch"]').addEventListener('click', (e) => { armed = !armed; e.currentTarget.classList.toggle('on', armed); });
  };
  renderPad();

  // 十字：指の場所で向きを決める（滑らせれば向きが変わる。斜めは 2 つ押す）
  const dpad = el.querySelector('.pl-dpad');
  let dpadKeys = new Set(), dpadPointer = null;
  const dpadAt = (e) => {
    const r = dpad.getBoundingClientRect();
    const [x, y] = [(e.clientX - r.left) / r.width - 0.5, (e.clientY - r.top) / r.height - 0.5];
    const keys = new Set();
    if (Math.hypot(x, y) < 0.12) return keys;   // 真ん中は押さない
    const a = Math.atan2(y, x) * 180 / Math.PI;   // 右が 0、下が 90
    if (a > -67.5 && a < 67.5) keys.add('right');
    if (a > 112.5 || a < -112.5) keys.add('left');
    if (a > 22.5 && a < 157.5) keys.add('down');
    if (a < -22.5 && a > -157.5) keys.add('up');
    return keys;
  };
  const dpadSet = (keys) => {
    for (const k of dpadKeys) if (!keys.has(k)) release(k);
    for (const k of keys) if (!dpadKeys.has(k)) press(k);
    dpadKeys = keys;
    for (const k of ['up', 'down', 'left', 'right']) dpad.querySelector(`.pl-${k}`).classList.toggle('on', keys.has(k));
  };
  dpad.addEventListener('pointerdown', (e) => { e.preventDefault(); primeAudio(); if (dpadPointer != null) return; dpadPointer = e.pointerId; capture(dpad, e); dpadSet(dpadAt(e)); });
  dpad.addEventListener('pointermove', (e) => { if (e.pointerId === dpadPointer) dpadSet(dpadAt(e)); });
  const dpadUp = (e) => { if (e.pointerId !== dpadPointer) return; dpadPointer = null; dpadSet(new Set()); };
  for (const t of ['pointerup', 'pointercancel', 'lostpointercapture']) dpad.addEventListener(t, dpadUp);
  dpad.addEventListener('contextmenu', (e) => e.preventDefault());

  // 絵のタップ：映っている絵の中の場所（0〜1）を左クリックとして送る。押したままなぞるとドラッグ
  /** 指の場所（絵の中の割合）。絵の外なら null、なぞっている間（edge）は、いちばん近い端 */
  const spot = (e, edge = false) => {
    const r = img.getBoundingClientRect();
    if (!img.width || !r.width) return null;
    const scale = Math.min(r.width / img.width, r.height / img.height);
    const [cw, ch] = [img.width * scale, img.height * scale];
    const [x, y] = [(e.clientX - r.left - (r.width - cw) / 2) / cw, (e.clientY - r.top - (r.height - ch) / 2) / ch];
    if (edge) return { x: Math.min(1, Math.max(0, x)), y: Math.min(1, Math.max(0, y)) };
    return x < 0 || y < 0 || x > 1 || y > 1 ? null : { x, y };
  };
  let dragging = false, lastMove = 0, lastSpot = null;
  img.addEventListener('pointerdown', (e) => {
    const p = spot(e);
    if (!p) return;
    e.preventDefault();
    primeAudio();
    capture(img, e);
    dragging = true;
    lastSpot = p;
    send({ t: 'in', pointer: { act: 'down', ...p } });
  });
  img.addEventListener('pointermove', (e) => {
    if (!dragging || Date.now() - lastMove < 40) return;
    const p = spot(e, true);
    if (p) { lastMove = Date.now(); lastSpot = p; send({ t: 'in', pointer: { act: 'move', ...p } }); }
  });
  const up = (e) => {
    if (!dragging) return;
    dragging = false;
    // 絵の外で離したら端で離す。指が取り上げられた（pointercancel）ときの場所はあてにならないので、最後の場所で離す
    const p = (e.type === 'pointerup' && spot(e, true)) || lastSpot;
    send({ t: 'in', pointer: { act: 'up', ...p } });
  };
  img.addEventListener('pointerup', up);
  img.addEventListener('pointercancel', up);

  // ---------- 文字を打つ ----------
  const typeBar = el.querySelector('.pl-type');
  const typeBox = typeBar.querySelector('input');
  el.querySelector('[data-act="text"]').addEventListener('click', (e) => {
    typeBar.hidden = !typeBar.hidden;
    e.currentTarget.setAttribute('aria-pressed', String(!typeBar.hidden));
    if (!typeBar.hidden) typeBox.focus();
  });
  typeBar.addEventListener('submit', (e) => {
    e.preventDefault();
    if (ws?.readyState !== 1) return;   // つながり直すまで、打った文字を残す
    if (typeBox.value) send({ t: 'in', text: typeBox.value });
    typeBox.value = '';
  });
  typeBar.querySelectorAll('[data-tkey]').forEach((b) => b.addEventListener('click', () => {
    send({ t: 'in', keys: [{ key: b.dataset.tkey, down: true }] });
    send({ t: 'in', keys: [{ key: b.dataset.tkey, down: false }] });
  }));

  // ---------- 音 ----------
  let nextAt = 0, audioChunks = 0;
  const playPcm = (buf) => {
    el.dataset.audio = String(++audioChunks);
    const a = audioCtx;
    if (!a || !soundOn) return;
    const frames = (buf.byteLength - 1) >> 2;
    if (!frames) return;
    const pcm = new DataView(buf, 1);
    const out = a.createBuffer(2, frames, 24000);
    const l = out.getChannelData(0), r = out.getChannelData(1);
    for (let i = 0; i < frames; i++) { l[i] = pcm.getInt16(i * 4, true) / 32768; r[i] = pcm.getInt16(i * 4 + 2, true) / 32768; }
    const src = a.createBufferSource();
    src.buffer = out;
    src.connect(a.destination);
    const now = a.currentTime;
    // 少しためてから鳴らす（届く間隔のゆらぎを吸う）。遅れが 0.4 秒を超えたら詰め直す
    if (nextAt < now + 0.03 || nextAt > now + 0.4) nextAt = now + 0.12;
    src.start(nextAt);
    nextAt += out.duration;
  };
  el.querySelector('[data-act="sound"]').addEventListener('click', (e) => {
    soundOn = !soundOn;
    e.currentTarget.setAttribute('aria-pressed', String(soundOn));
    if (soundOn) primeAudio();
    send({ t: 'audio', on: soundOn });
  });

  // ---------- 絵 ----------
  let drawing = false, pending = null;
  /** 届いた絵を裏で読み終えてから描き替える（読む間も前の絵が残るので、ちらつかない）。読む間に届いた絵は、いちばん新しいものだけ描く */
  const draw = async (seq, bytes) => {
    if (drawing) { if (pending) send({ t: 'ack', seq: pending.seq }); pending = { seq, bytes }; return; }
    drawing = true;
    const url = URL.createObjectURL(new Blob([bytes], { type: 'image/jpeg' }));
    try {
      const pic = new Image();
      pic.src = url;
      await pic.decode();
      if (!open) return;
      if (img.width !== pic.naturalWidth || img.height !== pic.naturalHeight) [img.width, img.height] = [pic.naturalWidth, pic.naturalHeight];
      ctx.drawImage(pic, 0, 0);
      shown = true;
      status();
    } catch { /* 読めない絵は捨てて、前の絵のまま */ } finally {
      URL.revokeObjectURL(url);
      drawing = false;
      send({ t: 'ack', seq });
      if (pending) { const next = pending; pending = null; draw(next.seq, next.bytes); }
    }
  };

  // ---------- 様子を出す ----------
  let loading = null, fails = 0;
  const startHint = () => (start ? `前は${start < 60 ? ` ${start} 秒` : `約 ${Math.round(start / 60)} 分`}で窓が出ました` : '外付けのドライブのゲームは 1 分ほどかかります');
  function status() {
    if (locked) return say('PC がロックされています。PC でロックを解くと遊べます');
    if (Date.now() < frontWarn) return say('PC でゲームの窓を前に出せませんでした。PC でゲームの窓を一度押してください');
    if (hasWindow) return say('');
    if (shown) say('ゲームの窓が見えません。窓が開き直すのを待っています');
  }
  /** 窓が出るまで、本体に様子を聞く（読み込み中の秒数・終わった・遅い） */
  const watchLoading = () => {
    if (loading) return;
    loading = (async () => {
      while (open && !hasWindow) {
        const s = await desk('play-state', { ids: [w.id] }).catch(() => null);
        if (!open || hasWindow) break;
        if (locked) status();
        else if (s?.state === 'exited' || s?.state === 'none') say(shown ? 'ゲームが終わりました' : 'ゲームの窓が出る前に終わりました。PC で一度起動して、エラーが出ていないか見てください', { restart: true });
        else if (s?.state === 'slow') say('3 分たっても窓が出ません。PC の画面で何か聞かれているか、止まっているのかもしれません', { restart: true });
        else say(`PC でゲームを読み込んでいます…（${s?.seconds ?? 0} 秒）${startHint()}`, { restart: (s?.seconds ?? 0) >= 90 });
        await sleep(1500);
      }
      loading = null;
    })();
  };

  // ---------- つなぐ ----------
  const side = () => {
    const stage = el.querySelector('.pl-stage');
    return Math.min(1920, Math.max(320, Math.round(Math.max(stage.clientWidth, stage.clientHeight) * (window.devicePixelRatio || 1))));
  };
  const connect = () => {
    if (!open || (ws && ws.readyState <= 1)) return;
    const s = new WebSocket(`${location.protocol === 'https:' ? 'wss' : 'ws'}://${location.host}/api/play/ws?id=${encodeURIComponent(w.id)}`);
    s.binaryType = 'arraybuffer';
    ws = s;
    s.onopen = () => { fails = 0; s.send(JSON.stringify({ t: 'hello', side: side(), audio: soundOn })); status(); };
    s.onmessage = (e) => {
      if (typeof e.data === 'string') {
        let m;
        try { m = JSON.parse(e.data); } catch { return; }
        if (m.t === 'state') {
          [hasWindow, locked] = [!!m.window, !!m.locked];
          el.dataset.level = String(m.level ?? 0);
          if (!hasWindow && !locked) watchLoading();
          status();
        } else if (m.t === 'warn' && m.code === 'front') { frontWarn = Date.now() + 4000; status(); setTimeout(status, 4100); }
        return;
      }
      const kind = new Uint8Array(e.data, 0, 1)[0];
      if (kind === 1) { hasWindow = true; draw(new DataView(e.data).getInt32(1, true), new Uint8Array(e.data, 5)); } else if (kind === 2) playPcm(e.data);
    };
    s.onclose = () => {
      if (ws !== s) return;
      ws = null;
      releaseAll();   // 「固定」の印も外す（PC の側は、切れたときに全部離している）
      dpadKeys = new Set();
      if (!open) return;
      fails++;
      // 一瞬切れただけなら、前の絵のまま黙ってつなぎ直す（3 回続けば知らせる）
      if (!shown || fails >= 3) say('PC につながりません。PC が眠っていないか、MediaShelf が動いているかを見てください');
      setTimeout(connect, Math.min(5000, 500 * fails));
    };
  };
  connect();
  const onResize = () => send({ t: 'side', side: side() });
  window.addEventListener('resize', onResize);

  // ---------- 作品ごとのボタン・前にかかった時間 ----------
  let engine = 'other';
  desk('play-setup', { ids: [w.id] }).then((r) => {
    if (!open) return;
    engine = PRESETS[r.engine] ? r.engine : 'other';
    start = r.start ?? null;
    pad = r.keys ?? { ...PRESETS[engine] };
    renderPad();
  }).catch(() => {});

  // ---------- 閉じる・隠す・ほかの操作 ----------
  const close = () => {
    open = false;
    releaseAll();
    try { ws?.close(); } catch { /* もう閉じた */ }
    window.removeEventListener('resize', onResize);
    document.removeEventListener('visibilitychange', onHide);
    el.remove();
    if (closeLast === close) closeLast = null;
  };
  closeLast = close;
  const onHide = () => {
    if (document.hidden) releaseAll();
    else { primeAudio(); connect(); }
  };
  document.addEventListener('visibilitychange', onHide);
  el.querySelector('[data-act="close"]').addEventListener('click', close);
  el.querySelector('[data-act="pad"]').addEventListener('click', (e) => {
    const on = el.classList.toggle('no-pad');
    e.currentTarget.setAttribute('aria-pressed', String(!on));
  });
  const restart = async () => {
    say('ゲームを終わらせて、起動し直しています…');
    [hasWindow, shown] = [false, false];
    [img.width, img.height] = [0, 0];
    try { await desk('play-restart', { ids: [w.id] }); } catch (e) { say(e.message, { restart: true }); return; }
    watchLoading();
  };
  restartBtn.addEventListener('click', restart);
  const stop = async () => {
    const yes = await ask({ title: 'ゲームを終わりますか？', body: 'PC のゲームの窓に「閉じて」と頼みます。セーブしていないところは消えるかもしれません。', ok: '終わる' });
    if (yes !== 'ok') return;
    try { await desk('play-stop', { ids: [w.id] }); } catch (e) { say(e.message); return; }
    for (let i = 0; i < 10 && open; i++) {
      await sleep(500);
      const s = await desk('play-state', { ids: [w.id] }).catch(() => null);
      if (s?.state === 'exited' || s?.state === 'none') { close(); return; }
    }
    if (!open) return;
    const force = await ask({ title: 'まだ終わっていません', body: 'ゲームが終わる前に何か聞いているのかもしれません。PC で答えるか、強制的に終わらせてください（セーブしていないところは消えます）。', ok: '強制的に終わらせる', cancel: '待つ' });
    if (force !== 'ok' || !open) return;
    try { await desk('play-stop', { ids: [w.id], force: true }); close(); } catch (e) { say(e.message); }
  };
  el.querySelector('[data-act="menu"]').addEventListener('click', () => actionSheet({ title: w.title, sub: PRESETS[engine].name }, [
    { icon: icon.game(20), label: 'ボタンを変える', run: () => editPad() },
    { icon: icon.reload(20), label: '起動し直す', run: async () => {
      if (await ask({ title: '起動し直しますか？', body: '今のゲームを終わらせてから、もう一度起動します。セーブしていないところは消えます。', ok: '起動し直す' }) === 'ok' && open) restart();
    } },
    { icon: icon.close(20), label: 'ゲームを終わる', danger: true, run: stop },
  ]));

  /** この作品のボタンを変える（決定・戻る・小さいボタン。PC に覚える） */
  const editPad = () => {
    const opts = (sel) => Object.entries(KEY_NAMES).map(([k, n]) => `<option value="${k}"${k === sel ? ' selected' : ''}>${esc(n)}</option>`).join('');
    const sheet = h(`<div class="ask pl-edit" role="dialog" aria-modal="true" aria-label="ボタンを変える"><form class="sheet">
      <h2 class="pl-edit-title">ボタンを変える</h2><p class="sub">この作品だけに使います（はじめは ${esc(PRESETS[engine].name)} の並び）</p>
      <div class="pl-fields"><label class="pl-field"><span>決定</span><select name="a">${opts(pad.a)}</select></label>
      <label class="pl-field"><span>戻る</span><select name="b">${opts(pad.b)}</select></label></div>
      <p class="sub">小さいボタン（8 つまで）</p>
      <div class="pl-chips">${Object.entries(KEY_NAMES).filter(([k]) => !['up', 'down', 'left', 'right'].includes(k)).map(([k, n]) => `<label class="pl-chip"><input type="checkbox" value="${k}"${pad.small.includes(k) ? ' checked' : ''}><span>${esc(n)}</span></label>`).join('')}</div>
      <div class="pl-edit-btns"><button type="button" class="btn plain-btn" data-r="reset">はじめに戻す</button><span class="grow"></span><button type="button" class="btn plain-btn" data-r="cancel">やめる</button><button type="submit" class="btn primary">決める</button></div>
    </form></div>`);
    const form = sheet.querySelector('form');
    const boxes = [...sheet.querySelectorAll('.pl-chip input')];
    boxes.forEach((b) => b.addEventListener('change', () => { if (boxes.filter((x) => x.checked).length > 8) b.checked = false; }));
    const done = () => sheet.remove();
    sheet.addEventListener('click', (e) => { if (e.target === sheet) done(); });
    sheet.querySelector('[data-r="cancel"]').addEventListener('click', done);
    sheet.querySelector('[data-r="reset"]').addEventListener('click', async () => {
      pad = { ...PRESETS[engine] };
      renderPad();
      done();
      await desk('play-keys', { ids: [w.id], keys: null }).catch(() => {});
    });
    form.addEventListener('submit', async (e) => {
      e.preventDefault();
      pad = { a: form.a.value, b: form.b.value, small: boxes.filter((x) => x.checked).map((x) => x.value) };
      renderPad();
      done();
      await desk('play-keys', { ids: [w.id], keys: { a: pad.a, b: pad.b, small: pad.small } }).catch((err) => say(err.message));
    });
    document.body.append(sheet);
  };
  return el;
}
