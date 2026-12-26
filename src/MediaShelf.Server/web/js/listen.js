// MediaShelf Go の音声の画面の部品（2026-12-23）：文の中を探す・台本を再生に合わせて送る・音を大きくする・片側だけの音を両方から出す。
// 台本と言葉の照らし合わせと、片側だけの音かを調べるのは PC（/api/audio…）。PC の音声の画面と同じ部品を使うので、結果も同じになる。
// 音の加工は再生のときだけで、ファイルは変えない。使うまでは、ふつうの <audio> のまま鳴らす（iPhone は、加工すると画面を消したときに止まることがある）。
import { request, store } from './api.js';
import { icon } from './icons.js';
import { actionSheet, esc, h } from './main.js';

const sleep = (ms) => new Promise((r) => setTimeout(r, ms));
const query = (o) => new URLSearchParams(o).toString();

// ---------- 文の中を探す ----------
const MOST = 1000;
/** 大文字と小文字・全角と半角の英数字・ひらがなとカタカナを同じにする（長さは変えない。PC の ContentPane.Fold と同じ） */
export const fold = (text) => text.replace(/[ァ-ヶ！-～　A-Z\u00C0-\u04FF]/g, (c) => {
  if (c >= 'ァ' && c <= 'ヶ') return String.fromCharCode(c.charCodeAt(0) - 0x60);
  if (c >= '！' && c <= '～') return String.fromCharCode(c.charCodeAt(0) - 0xFEE0).toLowerCase();
  if (c === '　') return ' ';
  const low = c.toLowerCase();
  return low.length === 1 ? low : c;
});
const canPaint = typeof Highlight === 'function' && !!globalThis.CSS?.highlights;

/** box の文の中を探す帯。host の頭に付ける。toggle で出し入れし、文を入れ替えたら refresh を呼ぶ */
export function finder(host, box, onJump = () => {}) {
  const bar = h(`<form class="findbar" role="search" hidden><input type="search" placeholder="文の中を探す" aria-label="文の中を探す" enterkeyhint="search" autocomplete="off">
    <span class="fd-count" role="status"></span>
    <button type="button" class="icon-btn fd-up" data-f="-1" aria-label="前の見つかった所">${icon.chevron(20)}</button><button type="button" class="icon-btn fd-down" data-f="1" aria-label="次の見つかった所">${icon.chevron(20)}</button>
    <button type="button" class="icon-btn" data-f="close" aria-label="探すのをやめる">${icon.close(20)}</button></form>`);
  host.prepend(bar);
  const input = bar.querySelector('input'), count = bar.querySelector('.fd-count');
  let found = [], at = -1;
  const paint = () => {
    if (canPaint) {
      CSS.highlights.set('msgo-find', new Highlight(...found));
      CSS.highlights.set('msgo-find-now', new Highlight(...(at >= 0 ? [found[at]] : [])));
    }
    count.textContent = !input.value.trim() ? '' : found.length ? `${(at + 1).toLocaleString()} / ${found.length.toLocaleString()}${found.length === MOST ? '+' : ''}` : '見つかりません';
    bar.querySelectorAll('[data-f="-1"], [data-f="1"]').forEach((b) => { b.disabled = found.length < 2; });
  };
  const jump = () => {
    if (at < 0) return;
    const r = found[at].getBoundingClientRect(), b = box.getBoundingClientRect();
    onJump();
    box.scrollTop += r.top - b.top - box.clientHeight * 0.35;
    if (!canPaint) { const s = getSelection(); s.removeAllRanges(); s.addRange(found[at]); }   // 色を付けられないブラウザーは、選んだ形で見せる
  };
  const look = ({ move = true } = {}) => {
    const words = fold(input.value.trim());
    found = [];
    if (words) {
      const walk = document.createTreeWalker(box, NodeFilter.SHOW_TEXT);
      for (let n = walk.nextNode(); n && found.length < MOST; n = walk.nextNode()) {
        const text = fold(n.data);
        for (let i = text.indexOf(words); i >= 0 && found.length < MOST; i = text.indexOf(words, i + words.length)) {
          const r = document.createRange();
          r.setStart(n, i); r.setEnd(n, i + words.length);
          found.push(r);
        }
      }
    }
    // 今見えている所から下を先に
    const top = box.getBoundingClientRect().top;
    at = found.length ? Math.max(0, found.findIndex((r) => r.getBoundingClientRect().bottom >= top)) : -1;
    paint();
    if (move) jump();
  };
  const step = (d) => { if (found.length) { at = (at + d + found.length) % found.length; paint(); jump(); } };
  const close = () => { bar.hidden = true; input.value = ''; found = []; at = -1; paint(); };
  let timer = 0;
  input.addEventListener('input', () => { clearTimeout(timer); timer = setTimeout(look, 160); });
  input.addEventListener('keydown', (e) => { if (e.key === 'Escape') { e.stopPropagation(); close(); } });
  bar.addEventListener('submit', (e) => { e.preventDefault(); if (found.length) step(1); else look(); });
  bar.addEventListener('click', (e) => { const f = e.target.closest('[data-f]')?.dataset.f; if (f === 'close') close(); else if (f) step(Number(f)); });
  return { close, refresh: () => { if (!bar.hidden) look({ move: false }); }, toggle: () => { if (bar.hidden) { bar.hidden = false; input.focus(); paint(); } else close(); } };
}

// ---------- 音を大きくする・両方から出す ----------
/** 音の大きさ（PC の音量の 100〜200 と同じ。200 で 12 dB 大きい） */
export const LEVELS = [[100, '標準'], [150, '大きめ'], [200, '最大']];
/** source の音を加工して to へ流す。外すときに呼ぶものを返す（割れないように、大きくするときは頭を抑える） */
export function chain(ctx, source, to, { level = 100, both = false }) {
  const out = ctx.createGain(), made = [out];
  out.gain.value = 10 ** (Math.max(0, level - 100) / 100 * 12 / 20);
  if (both) {   // 左右を足して、1 つの音にする（鳴っていない側は無音なので、大きさは変わらない）
    const split = ctx.createChannelSplitter(2), mix = ctx.createGain();
    mix.channelCount = 1; mix.channelCountMode = 'explicit';
    source.connect(split); split.connect(mix, 0); split.connect(mix, 1); mix.connect(out);
    made.push(split, mix);
  } else source.connect(out);
  if (level > 100) {
    const limit = ctx.createDynamicsCompressor();
    limit.threshold.value = -1; limit.knee.value = 0; limit.ratio.value = 20; limit.attack.value = 0.003; limit.release.value = 0.05;
    const trim = ctx.createGain();
    trim.gain.value = 0.9;   // 抑える部品は、そのあと少し大きくして返す（1 を超えて割れる）ので、その分を戻す
    out.connect(limit); limit.connect(trim); trim.connect(to);
    made.push(limit, trim);
  } else out.connect(to);
  return () => { source.disconnect(); made.forEach((n) => n.disconnect()); };
}

let ctx = null;
/** 押したその場で音の部品を起こす（iPhone は、押した操作の中でないと起こせない） */
function wake() {
  try {
    if (navigator.audioSession) navigator.audioSession.type = 'playback';   // iPhone のマナーモードでも鳴らす
    ctx ??= new (window.AudioContext || window.webkitAudioContext)();
    if (ctx.state !== 'running') ctx.resume().catch(() => {});
  } catch { ctx = null; }
}
/** 前に音を大きくした・両方から出したことがあれば、曲を押したときに用意しておく */
export const wakeIfUsed = () => { if (store.get('audio.fx', false)) wake(); };
const isAwake = async () => {
  wake();
  for (let i = 0; ctx && ctx.state !== 'running' && i < 12; i++) await sleep(40);
  return ctx?.state === 'running';
};

/**
 * 音の大きさと、片側だけの音。restart は、加工をすっかりやめるときに、再生の部品を作り直すもの（一度加工につないだ <audio> は外せない）。
 * @param {{ audio: () => HTMLAudioElement, el: HTMLElement, restart: () => void }} o
 */
export function soundTools({ audio, el, restart }) {
  const levels = el.querySelector('.fa-level'), side = el.querySelector('.fa-side'), hint = el.querySelector('.fa-hint');
  let level = LEVELS.some(([l]) => l === store.get('audio.level', 100)) ? store.get('audio.level', 100) : 100;
  let only = null, both = false, source = null, drop = null, looking = null, track = null, closed = false, tap = null, chosen = false;
  const wants = () => ({ level, both: both && !!only });
  const draw = () => {
    levels.querySelectorAll('button').forEach((b) => b.setAttribute('aria-pressed', String(Number(b.dataset.level) === level)));
    side.hidden = !only;
    side.classList.toggle('on', both);
    if (only) {
      const name = only === 'left' ? '左' : '右';
      side.querySelector('span').textContent = both ? `${name}だけの音を、両方から出しています` : `${name}からしか音が出ていません`;
      side.querySelector('button').textContent = both ? '片側に戻す' : '両方から出す';
    }
  };
  const say = (text) => { hint.textContent = text; };
  const apply = async () => {
    const want = wants(), fx = want.level > 100 || want.both;
    if (!fx) {
      say('');
      if (source && level <= 100 && !both) { drop?.(); source = drop = null; restart(); }   // もう使わない：ふつうの再生に戻す
      else if (source) { drop?.(); drop = chain(ctx, source, ctx.destination, want); }
      return;
    }
    store.set('audio.fx', true);
    if (!await isAwake()) {
      if (closed) return;
      say('画面を一度押すと、音の直しが効きます。');
      if (!tap) { tap = () => { tap = null; apply(); }; document.addEventListener('click', tap, { once: true, capture: true }); }
      return;
    }
    if (closed) return;
    source ??= ctx.createMediaElementSource(audio());
    drop?.();
    drop = chain(ctx, source, ctx.destination, wants());
    say('画面を消すと音が止まるときは、「標準」と「片側に戻す」でふつうの再生に戻してください。');
  };
  levels.addEventListener('click', (e) => {
    const b = e.target.closest('[data-level]');
    if (!b) return;
    level = Number(b.dataset.level);
    store.set('audio.level', level);
    draw(); apply();
  });
  side.querySelector('button').addEventListener('click', () => {
    both = !both; chosen = true;
    draw(); apply();
    if (track) request('POST', 'audio/side', { ...track, both }).catch(() => { /* 覚えられなくても、今は効いている */ });
  });
  draw();
  return {
    /** 曲が変わった。where は PC の中の場所（{ root, path }。端末に保存したものなら null）、saved は「両方から出す」作品か */
    async track(where) {
      looking?.abort();
      const mine = looking = new AbortController();
      if (track?.root !== where?.root || track?.path !== where?.path) chosen = false;
      track = where; only = null;
      draw();
      apply();
      if (!where) return;
      try {
        const r = await fetch(`/api/audio/side?${query(where)}`, { credentials: 'same-origin', signal: mine.signal });
        if (!r.ok) return;
        const found = (await r.json()).side;
        if (mine.signal.aborted || closed || !found) return;
        only = found;
        draw(); apply();
      } catch { /* 調べられなくても聞ける */ }
    },
    /** PC が覚えている「両方から出す」。この曲で押したあとなら使わない（押す前の値が、遅れて届くことがある） */
    saved(on) { if (chosen) return; both = on; draw(); if (only) apply(); },
    /** 再生を始めた：眠っていれば起こす（電話のあとなど） */
    playing() { if (source) wake(); },
    close() { closed = true; looking?.abort(); if (tap) document.removeEventListener('click', tap, { capture: true }); drop?.(); source = drop = null; ctx?.suspend().catch(() => {}); },
  };
}

// ---------- 台本 ----------
const WHY = {
  no_words: 'この曲に字幕も文字起こしもないので、再生に合わせて送れません。下の「字幕」を押して PC が聞き取ると、送れるようになります。',
  no_match: '今の曲の言葉と合わないので、再生に合わせて送れません。',
  other_track: 'ほかの曲の字幕なので、再生に合わせて送れません。',
};
const isTimed = (name) => /\.(srt|vtt|lrc|ass|ssa)$/i.test(name);
/** 曲と同じ名前の文のファイルか（「01 はじまり.mp3」と「01 はじまり.txt」「01 はじまり.ja.srt」「01 はじまり.mp3.vtt」。PC の TimedText.BelongsTo と同じ） */
export function belongsTo(script, track) {
  const file = track.toLowerCase(), bare = file.replace(/\.[^.]+$/, ''), name = script.toLowerCase().replace(/\.[^.]+$/, ''), plain = name.replace(/[._-](ja|jp|jpn|en|eng|zh|chs|cht|ko)(-[a-z]{2,4})?$/, '');
  return [name, plain].some((n) => n && (n === bare || n === file));
}
/** はじめに開く台本：曲と同じ名前 → 名前が台本らしいもの → 1 つ目 */
export function likelyScript(scripts, trackName) {
  return scripts.find((s) => belongsTo(s.name, trackName)) ?? scripts.find((s) => /台本|シナリオ|脚本|セリフ|script|scenario/i.test(s.name)) ?? scripts[0] ?? null;
}

const NEAR = 12;   // 時刻の分からない行（ト書きなど）を押したら、これだけ近くの、分かる行から鳴らす
/**
 * 台本の欄。el の .fa-script に出し、開いている間は el に reading を付ける。
 * tracks は並んでいる曲の場所（曲の順）、playAt(path, 秒) はその曲のその所へ移る（1 つの台本に何曲分も入っている作品で、ほかの曲の行を押したとき）、tell は短い知らせ
 */
export function scriptPane({ audio, el, open: openBtn, tracks, playAt, tell }) {
  const pane = el.querySelector('.fa-script'), box = pane.querySelector('.fs-box'), name = pane.querySelector('.fs-name'), why = pane.querySelector('.fs-why'), back = pane.querySelector('.fs-back');
  let where = null, trackName = '', before = null, scripts = [], chosen = null, picked = false, version = 0;
  let shown = null, asked = null, reason = '';   // 出している台本・ほかの曲の行を聞いた台本・送れないわけ
  let times = new Map(), owner = new Map();      // 曲の場所 → その曲が読む [秒, 行]／行 → それを読む { path, at }
  let order = [], now = -1, held = false;        // held：自分で送った。「今の行へ」か、行を押すまで、勝手に動かさない（2026-12-26 ユーザー指摘「scroll したのに、選択されてるセリフまで飛んでしまう」。前は 6 秒で戻していた）
  const hold = () => { held = true; back.hidden = !order.length; };
  const find = finder(pane.querySelector('.fs-find'), box, hold);
  const isOpen = () => !pane.hidden, keyOf = (s) => `${where.root}|${s.path}`;
  const line = (i) => box.querySelector(`[data-l="${i}"]`);
  const toNow = () => { const p = line(now); if (p) box.scrollTop += p.getBoundingClientRect().top - box.getBoundingClientRect().top - box.clientHeight * 0.35; };
  const letGo = () => { held = false; back.hidden = true; };
  const follow = () => {
    if (!isOpen() || !order.length) return;
    const t = audio().currentTime + 0.15;
    let lo = 0, hi = order.length;
    while (lo < hi) { const mid = (lo + hi) >> 1; if (order[mid][0] <= t) lo = mid + 1; else hi = mid; }
    const next = lo ? order[lo - 1][1] : -1;
    if (next === now) return;
    line(now)?.classList.remove('now');
    now = next;
    line(now)?.classList.add('now');
    if (!held) toNow();
  };
  /** 今の曲の時刻に切り替え、押すと飛べる行に印を付ける（何曲もが読む行は、今の曲に近い曲のもの） */
  const use = () => {
    line(now)?.classList.remove('now');
    now = -1;
    order = times.get(where?.path) ?? [];
    const all = tracks(), far = (path) => Math.abs(all.indexOf(path) - all.indexOf(where?.path));
    owner = new Map();
    for (const [path, list] of [...times].filter(([p]) => p === where?.path || all.includes(p)).sort((a, b) => far(a[0]) - far(b[0]))) for (const [at, i] of list) if (!owner.has(i)) owner.set(i, { path, at });
    box.querySelectorAll('[data-l]').forEach((p, i) => p.classList.toggle('at', owner.has(i)));
    el.classList.toggle('follows', order.length > 0);
    back.hidden = !held || !order.length;
    follow();
  };
  const load = async (exact = false) => {
    if (!where || !chosen) return;
    const mine = ++version;
    name.textContent = chosen.name;
    if (shown === keyOf(chosen) && times.has(where.path)) { why.textContent = ''; use(); return; }   // 次の曲の分も、もう分かっている
    if (shown !== keyOf(chosen)) { box.innerHTML = '<p class="note">読み込んでいます…</p>'; why.textContent = ''; }
    let r;
    try { r = await request('GET', `audio/script?${query({ ...where, script: chosen.path, ...(exact ? {} : { best: 1 }) })}`); } catch (e) {
      if (mine !== version) return;
      if (shown === keyOf(chosen)) { why.textContent = e.message; return; }   // 次の曲で電波が切れた：読んでいる台本は残す
      box.innerHTML = `<p class="note">${esc(e.message)}</p>`;
      shown = null; times = new Map(); use();
      return;
    }
    if (mine !== version) return;
    if (r.script && r.script !== chosen.path) chosen = scripts.find((s) => s.path === r.script) ?? chosen;   // 今の曲に合う台本を、PC が選び直した
    name.textContent = chosen.name;
    if (shown !== keyOf(chosen) || box.childElementCount !== r.lines.length) {   // 次の曲も同じ台本なら、見ている所を動かさない
      box.innerHTML = r.lines.map((l, i) => `<p data-l="${i}">${esc(l) || '&nbsp;'}</p>`).join('');
      box.scrollTop = 0;
      shown = keyOf(chosen); times = new Map(); letGo();
    }
    const list = (r.starts ?? []).flatMap((s, i) => (s == null ? [] : [[s, i]])).sort((a, b) => a[0] - b[0] || a[1] - b[1]);
    if (list.length) times.set(where.path, list); else times.delete(where.path);
    reason = list.length ? '' : r.why ?? '';
    why.textContent = [WHY[reason] ?? '', r.cut ? '長いので、初めの 1 MB だけを出しています。' : ''].filter(Boolean).join(' ');
    use();
    find.refresh();
    others();
  };
  /** 1 つの台本に何曲分も入っている作品：ほかの曲が読む行も、後から聞いて押せるようにする */
  const others = async () => {
    const key = shown;
    if (asked === key || isTimed(chosen.name) || tracks().length < 2) return;
    asked = key;
    try {
      const r = await request('GET', `audio/script/others?${query({ ...where, script: chosen.path })}`);
      if (shown !== key) return;
      for (const t of r.tracks) if (!times.has(t.path)) times.set(t.path, t.starts);
      use();
    } catch { if (asked === key) asked = null; }   // 今の曲の行だけは押せる。次の曲で聞き直す
  };
  box.addEventListener('wheel', hold, { passive: true });
  box.addEventListener('touchmove', hold, { passive: true });
  box.addEventListener('keydown', (e) => { if (['ArrowUp', 'ArrowDown', 'PageUp', 'PageDown', 'Home', 'End'].includes(e.key)) hold(); });
  box.addEventListener('pointerdown', (e) => { if (e.target === box && e.offsetX >= box.clientWidth) hold(); });   // スクロールバーをつかんだ（PC）
  back.addEventListener('click', () => { letGo(); toNow(); });
  box.addEventListener('click', (e) => {
    const p = e.target.closest('[data-l]'), chosenText = getSelection();
    if (!p || (!chosenText.isCollapsed && box.contains(chosenText.anchorNode))) return;   // 文を選んでいるときは飛ばない
    const i = Number(p.dataset.l);
    let hit = null;
    for (let d = 0; d <= NEAR && !hit; d++) hit = owner.get(i - d);
    for (let d = 1; d <= NEAR && !hit; d++) hit = owner.get(i + d);
    if (!hit) { if (p.textContent.trim()) tell(reason === 'no_words' ? 'この曲はまだ聞き取っていないので、飛べません。「字幕」を押すと、PC が聞き取ります。' : 'この行を話している時刻が分からないので、飛べません。'); return; }
    letGo();
    if (hit.path !== where.path) { playAt(hit.path, hit.at + 0.01); return; }
    audio().currentTime = hit.at + 0.01;
    audio().play().catch(() => {});
    follow();
  });
  const show = (on) => {
    pane.hidden = !on;
    el.classList.toggle('reading', on);
    openBtn.setAttribute('aria-pressed', String(on));
    if (on) { load(); return; }
    find.close(); version++;
    [shown, asked, order, now] = [null, null, [], -1];
    times = new Map(); letGo();
    el.classList.remove('follows');
  };
  openBtn.addEventListener('click', () => show(pane.hidden));
  pane.addEventListener('click', (e) => {
    const act = e.target.closest('[data-s]')?.dataset.s;
    if (act === 'close') show(false);
    else if (act === 'find') find.toggle();
    else if (act === 'pick') actionSheet({ title: '台本・字幕を選ぶ' }, scripts.map((s) => ({ icon: icon.text(22), label: s.name, val: s === chosen ? '表示中' : '', run: () => { chosen = s; picked = true; load(true); } })));
  });
  return {
    follow,
    /** 曲が変わったので、前の曲の時刻で送る・飛ぶのをやめる（文のファイルの一覧は、あとから list で届く） */
    moved(place, title) {
      before = where?.path === place?.path ? null : trackName;
      version++;
      [where, trackName] = [place, title];
      use();
    },
    /** 曲と一緒に見られる文のファイル（[{ path, name }]）。PC に聞けなければ null（前の一覧のまま） */
    list(found) {
      scripts = found ?? scripts;
      openBtn.hidden = !scripts.length;
      pane.querySelector('[data-s="pick"]').disabled = scripts.length < 2;
      const kept = chosen && scripts.find((s) => s.path === chosen.path), own = scripts.find((s) => belongsTo(s.name, trackName));
      const ofLast = before != null && kept && (isTimed(kept.name) || belongsTo(kept.name, before));   // 前の曲だけのもの。選び直す
      chosen = kept && !ofLast && (picked || before == null || !own) ? kept : likelyScript(scripts, trackName);
      if (!scripts.length) { if (isOpen()) show(false); } else if (isOpen()) load();
    },
    /** 聞き取りが終わった：送れなかった曲なら、合わせ直す */
    heard() { if (isOpen() && !order.length) load(); },
    close() { version++; find.close(); },
  };
}
/** 音声の画面に入れる、音と台本の部品の骨組み */
export const toolsHtml = () => `
  <div class="fa-side" role="status" hidden><span class="grow"></span><button class="btn" type="button"></button></div>
  <div class="fa-tools"><span class="fa-label">音量</span><div class="seg fa-level" role="group" aria-label="音の大きさ">${LEVELS.map(([l, n]) => `<button type="button" data-level="${l}" aria-pressed="false">${n}</button>`).join('')}</div>
    <label class="pb-vol"><span class="fa-label">この端末の音量</span><input class="slider" type="range" min="0" max="100" value="100" aria-label="この端末の音の大きさ"></label>
    <button class="btn fa-open" type="button" aria-pressed="false" hidden>${icon.text(20)}台本</button></div>
  <p class="note fa-hint" role="status"></p>
  <section class="fa-script" aria-label="台本" hidden>
    <div class="fs-head"><button type="button" class="fs-pick" data-s="pick"><span class="fs-name"></span>${icon.chevron(16)}</button>
      <button type="button" class="icon-btn" data-s="find" aria-label="文の中を探す">${icon.search(20)}</button><button type="button" class="icon-btn" data-s="close" aria-label="台本を閉じる">${icon.close(20)}</button></div>
    <div class="fs-find"></div><p class="note fs-why" role="status"></p>
    <div class="fs-box" tabindex="0"></div><button type="button" class="btn fs-back" hidden>今の行へ</button></section>`;
