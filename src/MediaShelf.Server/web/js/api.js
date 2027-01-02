// PC（MediaShelf Server）とのやり取りと、この端末だけに覚える設定。
// API は設計書の 4 章（/api/shelf/...）。ログインは MediaRelay と同じ Cookie（ペアリングは別の画面）。

import { find } from './kept.js';

const store = {
  /** 覚えた文字のまま（変わったかを見るため） */
  text(key) { try { return localStorage.getItem(`msgo.${key}`); } catch { return null; } },
  get(key, def) {
    try { const v = localStorage.getItem(`msgo.${key}`); return v == null ? def : JSON.parse(v); } catch { return def; }
  },
  set(key, value) {
    try { localStorage.setItem(`msgo.${key}`, JSON.stringify(value)); } catch { /* 覚えられなくても動く */ }
  },
};
export { store };

/** PC の設定で使うことにした印（作品の★と色ラベル・しおり。ふだんは出さない） */
export const marks = {
  get ratings() { return store.get('ratings', false); },
  get bookmarks() { return store.get('bookmarks', false); },
};

/** PC の設定で切ってある機能（'collect'・'create' など） */
export const isOff = (key) => store.get('off', []).includes(key);

export const settings = {
  // 外出先の扱い：'saved'（外出先では保存済みだけ）・'free'（制限しない）
  get away() { return store.get('away', 'saved'); },
  set away(v) { store.set('away', v); },
  // 読む向きの既定（作品が決めていなければ）：'rtl'（右とじ）・'ltr'（左とじ）
  get direction() { return store.get('direction', 'rtl'); },
  set direction(v) { store.set('direction', v); },
  // 横向きで見開き
  get spread() { return store.get('spread', true); },
  set spread(v) { store.set('spread', v); },
};

// 回線の状態。PC が me で返す place（'home'・'away'）と、外の Wi-Fi で押す「今は Wi-Fi」から決める
export const net = {
  place: 'home',
  wifiHere: false,       // 外出先で「今は Wi-Fi」を押した（この起動の間だけ）
  filesHere: false,      // 外出先で、確かめてから PC のフォルダーを開いた（この起動の間だけ）
  deskHere: false,       // 外出先で、確かめてから整理・集めるを PC から読んだ（この起動の間だけ）
  comikeHere: false,     // 外出先で、確かめてからコミケモードを PC から読んだ（この起動の間だけ）
  online: navigator.onLine,
  asking: false,         // 起動して、PC の返事を待っている（その間は online も false）
  /** PC の棚を読んでよいか */
  get canReadPc() {
    if (!this.online) return false;
    if (this.place === 'home') return true;
    return settings.away === 'free' || this.wifiHere;
  },
  /** PC のフォルダーを読んでよいか（外出先では、開くときに確かめる） */
  get canReadFiles() { return this.online && (this.canReadPc || this.filesHere); },
  /** コミケモードを PC から読んでよいか（外出先では、保存したものを使い、押したときだけ読む） */
  get canReadComike() { return this.online && (this.canReadPc || this.comikeHere); },
  /** 整理・集めるを使ってよいか（外出先では、開くときに確かめる） */
  get canUseDesk() { return this.online && (this.canReadPc || this.deskHere); },
  /** 軽くする（外の Wi-Fi）：表紙を小さく、ページを 1,280 px に、先読みを 1 ページに */
  get light() { return this.place !== 'home'; },
};

/**
 * PC が読めなくなった（つながらない、または Tailscale の serve が 502・503・504 を返した＝PC の MediaShelf が閉じている）。
 * 保存済みだけを読む状態にし、画面に知らせる（2026-12-02 ユーザー指摘「保存済みなのに作品を読めないと出る。MediaShelf が閉じてるとダメなんか？」）
 */
function pcDown() {
  if (!net.online) return;
  net.online = false;
  window.dispatchEvent(new CustomEvent('msgo:pcdown'));
}
const downStatus = (s) => s === 502 || s === 503 || s === 504;

/** 待つ間に先へ進むための時計。ms たったら value を返す */
export const after = (ms, value) => new Promise((r) => { setTimeout(r, ms, value); });

/** PC のフォルダーから直接開いた本（棚にない書庫・PDF）。続きからはこの端末だけが覚える */
export const isFileBook = (id) => String(id ?? '').startsWith('file.');

async function call(method, path, body) {
  let res;
  const raw = body instanceof Blob;   // 絵は、そのまま送る
  const early = path === 'me' ? window.msgoMe : null;   // 起動してすぐ聞いておいたもの（js/early.js）
  if (early) window.msgoMe = null;
  try {
    res = await (early ?? fetch(`/api/${path}`, {
      method,
      headers: body && !raw ? { 'Content-Type': 'application/json' } : {},
      body: raw ? body : body ? JSON.stringify(body) : undefined,
      credentials: 'same-origin',
    }));
  } catch (e) {
    pcDown();
    throw e;
  }
  if (downStatus(res.status)) pcDown();
  if (!res.ok) {
    let info = {};
    try { info = await res.json(); } catch { /* JSON でない */ }
    const err = new Error(info.message || `PC から ${res.status} が返りました`);
    err.status = res.status;
    err.code = info.error;
    // ペアリングが切れた（PC で解除された・期限が切れた）：ペアリングの画面へ
    if (res.status === 401 && path !== 'pair') window.dispatchEvent(new CustomEvent('msgo:unauthorized'));
    throw err;
  }
  return res.status === 204 ? null : res.json();
}
/** MediaRelay から引き継いだ API（/api/roots・/api/list など）を呼ぶ。path は /api/ のあと */
export const request = call;
// 外出先で PC の棚を読まないとき、保存した作品の情報は端末の保存から読む（PC に聞かない）
async function fromSaved(id, kind) {
  if (net.canReadPc) return null;
  return readSaved(id, kind);
}
const SOON = 800;   // 保存してある作品は、PC の返事をこれより長く待たない
/** PC に聞いてだめなら（PC が閉じている・つながらない・もうない）か、返事が遅ければ、保存したものを返す。保存していなければ PC の返事を待ち、エラーもそのまま */
async function orSaved(id, kind, ask) {
  const asked = ask();
  try { return (await Promise.race([asked, after(SOON, null)])) ?? (await readSaved(id, kind)) ?? await asked; } catch (e) {
    const hit = await readSaved(id, kind);
    if (hit && await mayRead(id, e)) return hit;
    throw e;
  }
}
/**
 * PC が「ない」と答えた作品も、端末に保存してあれば読める（2026-12-31 ユーザー指摘「保存してるはずなのに、保存してる漫画を読めないときがある」：
 * PC で別のメディアへ移した・消した・ドライブを外した作品は、家にいるときだけ読めなかった）。鍵付きのコレクションに入れたものは出さない（端末からは offline.js の dropLocked が消す）
 */
async function mayRead(id, e) {
  if (!e.status || downStatus(e.status)) return true;
  if (e.status === 401) return false;   // ペアリングが切れた
  try { return !(await api.lockedOf([id])).locked.includes(id); } catch { return false; }
}
async function readSaved(id, kind) {
  if (typeof caches === 'undefined') return null;
  try {
    const r = await find('msgo-saved', `/saved/${encodeURIComponent(id)}/${kind}`);
    return r ? r.json() : null;
  } catch { return null; }
}

export const api = {
  ping: () => call('GET', 'ping'),
  pair: (code, deviceName) => call('POST', 'pair', { code, deviceName }),
  logout: () => call('POST', 'logout'),
  package: (id) => call('GET', `shelf/works/${encodeURIComponent(id)}/package?profile=compact`),
  me: () => call('GET', 'me'),
  // PC のメディア別（公開フォルダーに登録していなくても出る。2026-12-17）。{ id, name, kind, folders }
  media: () => call('GET', 'shelf/media'),
  // folder はいくつも渡せる（どれかの下にある本）
  works: ({ folder = [], ...q } = {}) => call('GET', `shelf/works?${new URLSearchParams([['group', 'series'], ['limit', '1000'], ...Object.entries(q), ...[folder].flat().map((f) => ['folder', f])])}`),
  // PC のライブラリのフォルダー（parent のすぐ下。なければいちばん上＝登録したフォルダー）。2026-12-02 ギャラリーをフォルダーでたどる
  folders: (parent) => call('GET', `shelf/folders${parent ? `?parent=${encodeURIComponent(parent)}` : ''}`),
  series: (id) => call('GET', `shelf/series/${encodeURIComponent(id)}`),
  work: async (id) => (await fromSaved(id, 'work')) ?? orSaved(id, 'work', () => call('GET', `shelf/works/${encodeURIComponent(id)}`)),
  recent: () => call('GET', 'shelf/recent'),
  pages: async (id) => (await fromSaved(id, 'pages')) ?? orSaved(id, 'pages', () => call('GET', `shelf/works/${encodeURIComponent(id)}/pages`)),
  saveProgress: (id, p) => call('PUT', `shelf/works/${encodeURIComponent(id)}/progress`, p),
  bookmark: (id, page, on) => call(on ? 'POST' : 'DELETE', `shelf/works/${encodeURIComponent(id)}/bookmarks/${page}`),
  // 保存したもののうち、PC で鍵付きのコレクションに入った作品（端末から消す）
  lockedOf: (ids) => call('POST', 'saved/check', { ids }),
  // PC のフォルダーの書庫・PDF を本として開くときの { id, page }（棚にあればその作品の ID。1 冊にまとめた作品の中の巻なら、その作品と始めのページ）
  book: (root, path) => call('GET', `book?${new URLSearchParams({ root, path, volume: 1 })}`),
};

const PATIENCE = 6000;   // これだけ待って返事がなければ、つながらないとみる（PC が眠っていると、fetch は 1 分ほど返らない）
let asks = 0, heard = 0;
/**
 * PC にもう一度聞き、つながれば今いる場所（家・外出先）とコミケモードの有無も新しくする。だめなら false（ペアリングが切れていたら投げる）。
 * 返事があきらめた後に届いたら、そこでつながったことにして、msgo:net で画面に知らせる
 */
export async function reconnect() {
  const n = ++asks;
  let late = false;
  const asked = api.me().then((me) => {
    if (n < heard) return true;   // 後から聞いた返事が、もう届いている
    heard = n;
    const before = `${net.online} ${net.place}`;
    welcome(me);
    if (late && before !== `${net.online} ${net.place}`) window.dispatchEvent(new Event('msgo:net'));
    return true;
  }).catch((e) => { if (e.status === 401 && !late) throw e; return false; });
  const met = await Promise.race([asked, after(PATIENCE, null)]);
  if (met === null) { late = true; pcDown(); }
  return !!met;
}
function welcome(me) {
  net.online = true;
  net.place = me.place === 'away' ? 'away' : 'home';
  store.set('comike', !!me.comike);
  store.set('desk', !!me.desk);
  store.set('ratings', !!me.ratings);
  store.set('bookmarks', !!me.bookmarks);
  store.set('off', me.off ?? []);
  window.dispatchEvent(new Event('msgo:features'));
}

/** 表紙の URL（外の Wi-Fi では 240 px・品質 70） */
export function coverUrl(path) {
  if (!path) return '';
  const q = net.light ? 'size=240&q=70' : 'size=320&q=82';
  return `${path}${path.includes('?') ? '&' : '?'}${q}`;
}

/** ページの URL。家では画面の幅に合わせ（最大 2,400 px）、外の Wi-Fi では 1,280 px・品質 70 */
export function pageUrl(workId, n, { zoom = false } = {}) {
  const base = `/api/shelf/works/${encodeURIComponent(workId)}/pages/${n}`;
  if (net.light) return `${base}?w=${zoom ? 1800 : 1280}&q=70`;
  const long = Math.max(window.screen.width, window.screen.height) * Math.min(window.devicePixelRatio || 1, 3);
  return `${base}?w=${Math.min(2400, Math.round(long / 100) * 100)}`;
}

// 続きから：この端末で読んだ位置。PC へは 3 秒まとめて送り、つながらなければためておく
const pending = new Map(store.get('pending', []));
let timer = null;
export const progress = {
  local(id) { return store.get(`p.${id}`, null); },
  /** この端末の記録と、PC から届いた作品の記録のうち、新しいほう（まだ PC に送れていなければ、この端末のもの） */
  of(item) {
    const mine = this.local(item.id), theirs = item.progress;
    return mine && theirs && !pending.has(item.id) && Date.parse(theirs.updatedAt) > Date.parse(mine.updatedAt) ? theirs : mine ?? theirs;
  },
  set(id, page, finished, pages) {
    const v = { page, finished, pages, updatedAt: new Date().toISOString() };
    store.set(`p.${id}`, v);
    store.set('last', { id, at: v.updatedAt });
    if (isFileBook(id)) return;   // PC の棚にない本は、PC には送らない
    pending.set(id, v);
    store.set('pending', [...pending]);
    clearTimeout(timer);
    timer = setTimeout(() => this.flush(), 3000);
  },
  async flush() {
    clearTimeout(timer);
    for (const [id, v] of [...pending]) {
      try {
        // sentAt：PC が端末の時計のずれを直すため（読んだ時刻と送った時刻の差を PC の今から引く。設計書 4.2）
        await api.saveProgress(id, { page: v.page, finished: v.finished, clientTime: v.updatedAt, sentAt: new Date().toISOString() });
      } catch (e) {
        if (!e.status || e.status === 401 || downStatus(e.status)) break;   // つながらない：残りも、次に送る
        if (e.status >= 500) continue;
        // PC が受け取らない（作品がもうないなど）。ためておくと、後ろの作品まで送れなくなるので捨てる
      }
      if (pending.get(id) === v) pending.delete(id);   // 送っている間に読み進めた分は、次に送る
    }
    store.set('pending', [...pending]);
  },
};
// 動画・音声の続きから：この端末で見た所（[秒, 長さ, 見た時刻]。新しいほうから 300 件）。key は「作品の ID か公開フォルダーの番号|場所」。
// 漫画と同じく PC にも残す（2027-01-02 ユーザー指摘「動画もそうですか？」。前はこの端末だけが覚えていた）。12 秒ごとにまとめて送り、つながらなければためておく
const unsent = new Map(store.get('posPending', []));
let posTimer = null;
/** PC に言う場所。公開フォルダーから保存したもの（f:番号:場所）は、そのフォルダーの番号で言う */
function placeOf(key) {
  const i = key.indexOf('|'), owner = key.slice(0, i), root = /^(?:f:)?(\d+)(?::|$)/.exec(owner);
  return { ...(root ? { root: Number(root[1]) } : { work: owner }), path: key.slice(i + 1) };
}
export const playback = {
  of: (key) => new Map(store.get('pos', [])).get(key) ?? null,
  /** at 秒まで見た（finished は終わりまで。次は最初から） */
  set(key, at, length, finished) {
    const now = Date.now();
    store.set('pos', [...store.get('pos', []).filter(([x]) => x !== key), ...(finished ? [] : [[key, [Math.round(at), Math.round(length), now]]])].slice(-300));
    unsent.delete(key);
    unsent.set(key, { ...placeOf(key), position: finished ? 0 : Math.round(at * 1000), finished: !!finished, clientTime: now });
    store.set('posPending', [...unsent].slice(-300));
    posTimer ??= setTimeout(() => this.flush(), 12000);
  },
  /** PC かほかの端末で見た所のほうが新しければ、その秒。なければ null */
  async newer(key) {
    if (!net.online || unsent.has(key)) return null;
    const { position, ago } = await call('GET', `playback?${new URLSearchParams(placeOf(key))}`);
    if (position == null) return null;
    const mine = this.of(key), at = position / 1000;
    if (mine && (mine[2] ? Date.now() - ago <= mine[2] + 2000 : at <= mine[0])) return null;   // 前の版で覚えた所には時刻がないので、先まで見たほう
    return at;
  },
  async flush() {
    clearTimeout(posTimer);
    posTimer = null;
    if (!unsent.size) return;
    for (const [key, v] of [...unsent]) {
      try { await call('PUT', 'playback', { ...v, sentAt: Date.now() }); } catch (e) {
        if (!e.status || e.status === 401 || downStatus(e.status)) break;   // つながらない：次に送る
        if (e.status >= 500) continue;   // PC にもうないもの（404）は、捨てる
      }
      if (unsent.get(key) === v) unsent.delete(key);
    }
    store.set('posPending', [...unsent]);
  },
};
/**
 * つながり直した・しばらくしてアプリに戻ったとき、つながるかと今いる場所（家・外出先）を PC に聞き直す。変わっていれば msgo:net で画面に知らせる
 * （2026-12-23。それまでは開いたときの場所のままで、家で開いて外へ出るとモバイル通信で読み続け、家に戻っても「外出先です」のままだった）
 */
let rechecking = null;
export function recheck() {
  return rechecking ??= (async () => {
    const before = `${net.online} ${net.place}`;
    try { await reconnect(); } catch { /* ペアリングの画面に移る */ }
    if (net.place === 'home') net.wifiHere = net.filesHere = net.deskHere = net.comikeHere = false;   // 「今は Wi-Fi」などは、その外出の間だけ
    if (net.online) { progress.flush(); playback.flush(); }
    if (before !== `${net.online} ${net.place}`) window.dispatchEvent(new Event('msgo:net'));
  })().finally(() => { rechecking = null; });
}
const AWAY = 30000;   // これより短い間なら、場所は変わっていないとみて聞かない
let hiddenAt = 0;
window.addEventListener('online', recheck);
window.addEventListener('offline', () => { net.online = false; });
document.addEventListener('visibilitychange', () => {
  if (document.visibilityState === 'hidden') { hiddenAt = Date.now(); progress.flush(); playback.flush(); }
  else if (!net.online || (hiddenAt && Date.now() - hiddenAt > AWAY)) recheck();
});
