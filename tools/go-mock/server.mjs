// MediaShelf Go の画面を作るための仮のサーバー（MediaShelf Server ができるまでの代わり）。
// 設計書（Claude のドキュメント「MediaShelf × MediaRelay 統合 設計書」）の 4 章の API を、架空の棚で返す。
// 依存なし。使い方: node tools/go-mock/server.mjs [--port 8766] [--place home|away] [--slow 0] [--code 123456] [--paired]
//   ブラウザーで http://127.0.0.1:8766/ を開く。--place away で「外出先」として返す。
//   --slow <ミリ秒> でページの返事を遅らせる（読み込み中・保存の進み具合の見た目を確かめる）。
//   --wake <回数> で、整理・集めるの初めの何回かを「PC の MediaShelf を起こしています」にする。
//   ペアリングのコードは --code（既定 123456）。--paired でペアリングなしに見られる（画面を撮るとき）。
import { createHash } from 'node:crypto';
import { createServer } from 'node:http';
import { readdir, readFile } from 'node:fs/promises';
import { dirname, extname, join, normalize, resolve } from 'node:path';
import { fileURLToPath } from 'node:url';

import { deskTest, handleDesk, handlePlay, handlePlayUpgrade, isTrashed } from './desk.mjs';
import { handleFiles } from './files.mjs';

const here = dirname(fileURLToPath(import.meta.url));
const webRoot = resolve(here, '../../src/MediaShelf.Server/web');
const args = process.argv.slice(2);
const opt = (name, def) => { const i = args.indexOf(`--${name}`); return i >= 0 ? args[i + 1] : def; };
const port = Number(opt('port', '8766'));
let place = opt('place', 'home');
const pageDown = new Map();   // ページの番号 → 503 を返す残りの回数
let off = [];   // PC の設定で切ってある機能
let gone = [], locked = [];   // PC の棚からなくなった作品（移した・消したなど）と、そのうち鍵付きのコレクションに入れたもの
let asleep = null;   // PC が眠っている間、返さずに待たせている /api/ の要求（眠っていなければ null）
const slow = Number(opt('slow', '0'));
const pairCode = opt('code', '123456');
const openAll = args.includes('--paired');
const tokens = new Map();   // トークン → 端末の名前（本物は SHA-256 だけを DB に置く）

// ---------- 架空の棚 ----------
// 名前はすべて架空。人の名前らしいものは使わない（作者はサークル名の形にする）
const palette = ['#3B5BA9', '#A9473B', '#2F7D5B', '#7A4FB8', '#B8860B', '#2D6E8E', '#8E2D5C', '#4F6B2D', '#6B4F2D', '#2D4F6B'];
const works = new Map();   // id → work
const series = new Map();  // id → { id, title, author, volumes: [workId] }
let seq = 0;
const now = Date.parse('2026-11-30T12:00:00+09:00');
const day = 864e5;

// フォルダー（PC の形「ルートの番号/中の道（\ 区切り）」。2026-12-02 Go のギャラリーをフォルダーでたどる）
const roots = { r1: '架空のマンガ', r2: '架空の同人誌' };
function addWork({ title, author, tags = [], pages = 24, color, seriesId = null, volume = null, label = null, duplicate = false, addedDaysAgo = 10, rtl = true, folder = 'r1/', bundle = null }) {
  const id = `w${++seq}`;
  works.set(id, { id, title, author, tags, pages, color: color ?? palette[seq % palette.length], seriesId, volume, label, duplicate, rtl,
    addedAt: now - addedDaysAgo * day, progress: null, bookmarks: new Set(), folder, bundle });
  return id;
}
function addSeries(title, author, vols, { color, tags = [], pages = 28, addedDaysAgo = 30, folder = null } = {}) {
  const sid = `s${series.size + 1}`;
  const ids = vols.map((v, i) => addWork({ title: `${title} ${v.label}`, author, tags, pages: v.pages ?? pages, color, seriesId: sid, volume: v.n, label: v.label,
    duplicate: !!v.duplicate, addedDaysAgo: addedDaysAgo - i, folder: folder ?? `r1/作者^${author}\\${title}` }));
  series.set(sid, { id: sid, title, author, volumes: ids, color });
  return sid;
}

addSeries('星図の測量士', '灯台工房', [
  { n: 1, label: '第1巻' }, { n: 2, label: '第2巻' }, { n: 3, label: '第3巻' }, { n: 3, label: '第3巻（再録版）', duplicate: true }, { n: 4, label: '第4巻' }, { n: 5, label: '第5巻', pages: 32 },
], { color: '#2D4F8E', tags: ['SF', '旅'] });
addSeries('第七書架の司書', '月面書房', [{ n: 1, label: '上' }, { n: 2, label: '中' }, { n: 3, label: '下' }], { color: '#7A3B2E', tags: ['ファンタジー'] });
addSeries('海辺の自販機', 'しおかぜ堂', [{ n: 1, label: '前編' }, { n: 2, label: '後編' }], { color: '#1F7A7A', tags: ['日常'], addedDaysAgo: 3 });
addSeries('夜行列車アンソロジー', '寝台車組合', [{ n: 1, label: 'vol.1' }, { n: 2, label: 'vol.2' }, { n: 3, label: 'vol.3' }], { color: '#3A2E6B', tags: ['アンソロジー'], addedDaysAgo: 60 });
addSeries('きのこ探偵の事件簿', '森の灯り社', Array.from({ length: 12 }, (_, i) => ({ n: i + 1, label: `${i + 1}巻` })), { color: '#6B4F2D', tags: ['ミステリー'], addedDaysAgo: 90 });
for (const [title, author, tags, days] of [
  ['コーヒーと猫の研究', '湯気の研究会', ['日常'], 1], ['雨の日のロボット', 'ブリキ屋', ['SF'], 5], ['屋上の天文部', '星見サークル', ['青春'], 8],
  ['真夜中のパン屋', 'こむぎ舎', ['日常'], 12], ['灯台守の一年', '灯台工房', ['短編集'], 15], ['砂漠の郵便配達', 'らくだ便', ['旅'], 20],
  ['折り紙の城', '紙ひこうき社', ['ファンタジー'], 25], ['氷河の図書室', '月面書房', ['ファンタジー'], 33], ['商店街の守り神', 'まねき堂', ['日常'], 40],
  ['宇宙港のラーメン', '湯気の研究会', ['SF', 'グルメ'], 45], ['影絵の旅芸人', 'ともしび座', ['旅'], 70], ['小さな発明家たち', 'ブリキ屋', ['青春'], 120],
]) addWork({ title, author, tags, pages: 18 + (title.length * 3) % 20, addedDaysAgo: days, folder: days < 20 ? 'r1/' : days < 60 ? 'r1/短編' : 'r2/夏\\合同誌' });
// まとめた書庫（巻ごとの書庫を 1 つにまとめたもの。ページの API が巻の区切りを返す）
addWork({ title: '架空の長編（全3巻）', author: '灯台工房', tags: ['SF'], pages: 60, addedDaysAgo: 2, folder: 'r2/', color: '#2E5E4E',
  bundle: [{ label: '第1巻', first: 0, count: 20 }, { label: '第2巻', first: 20, count: 22 }, { label: '第3巻', first: 42, count: 18 }] });

// 読みかけ・読了の例
const prog = (id, page, finished, daysAgo) => { works.get(id).progress = { page, finished, updatedAt: now - daysAgo * day }; };
prog('w1', 28, true, 6); prog('w2', 28, true, 4); prog('w3', 12, false, 0.1);
prog('w7', 28, true, 2); prog('w8', 9, false, 1);
prog('w20', 20, false, 3);

// ---------- 見せ方 ----------
const workOf = (id) => works.get(id) ?? null;
const pct = (w) => !w.progress ? 0 : w.progress.finished ? 1 : Math.min(1, (w.progress.page + 1) / w.pages);
const state = (w) => !w.progress ? 'unread' : w.progress.finished ? 'finished' : 'reading';
const workJson = (w) => ({
  type: 'work', id: w.id, title: w.title, author: w.author, tags: w.tags, pages: w.pages, rtl: w.rtl,
  cover: `/api/shelf/works/${w.id}/thumb`, state: state(w), percent: Math.round(pct(w) * 100),
  progress: w.progress ? { page: w.progress.page, finished: w.progress.finished, updatedAt: new Date(w.progress.updatedAt).toISOString() } : null,
  series: w.seriesId ? { id: w.seriesId, title: series.get(w.seriesId).title, label: w.label, volume: w.volume, duplicate: w.duplicate } : null,
  addedAt: new Date(w.addedAt).toISOString(), lastOpenedAt: w.progress ? new Date(w.progress.updatedAt).toISOString() : null,
});
function nextVolume(s) {
  // 続きの巻：読みかけの巻、なければ読了の次の巻、全部読了なら null。重複の巻は飛ばす
  const vols = s.volumes.map(workOf).filter((w) => !w.duplicate);
  const reading = vols.filter((w) => state(w) === 'reading').sort((a, b) => b.progress.updatedAt - a.progress.updatedAt)[0];
  if (reading) return reading;
  let lastDone = -1;
  vols.forEach((w, i) => { if (state(w) === 'finished') lastDone = i; });
  return vols[lastDone + 1] ?? null;
}
function seriesJson(s, full = false) {
  const vols = s.volumes.map(workOf);
  const real = vols.filter((w) => !w.duplicate);
  const opened = vols.filter((w) => w.progress).map((w) => w.progress.updatedAt);
  const done = real.filter((w) => state(w) === 'finished').length;
  const next = nextVolume(s);
  const o = {
    type: 'series', id: s.id, title: s.title, author: s.author, count: real.length, finishedCount: done,
    cover: `/api/shelf/works/${(next ?? vols[0]).id}/thumb`,
    state: done === real.length ? 'finished' : opened.length ? 'reading' : 'unread',
    percent: Math.round(done / real.length * 100),
    lastOpenedAt: opened.length ? new Date(Math.max(...opened)).toISOString() : null,
    addedAt: new Date(Math.max(...vols.map((w) => w.addedAt))).toISOString(),
    next: next ? { id: next.id, label: next.label } : null,
  };
  if (full) o.volumes = vols.map(workJson);
  return o;
}
const splitF = (f) => { const i = f.indexOf('/'); return { root: f.slice(0, i), parts: f.slice(i + 1).split('\\').filter(Boolean) }; };
function inFolder(w, folder, exact) {
  const a = splitF(w.folder), b = splitF(folder);
  if (a.root !== b.root || a.parts.length < b.parts.length || b.parts.some((p, i) => p !== a.parts[i])) return false;
  return !exact || a.parts.length === b.parts.length;
}
function foldersJson(parent) {
  const all = [...works.values()];
  const cmp = (a, b) => a.localeCompare(b, 'ja');
  if (!parent) {
    const by = new Map();
    for (const w of all) { const r = splitF(w.folder).root; by.set(r, (by.get(r) ?? 0) + 1); }
    return { parent: null, path: [], here: 0, folders: [...by].sort((a, b) => cmp(roots[a[0]], roots[b[0]])).map(([r, n]) => ({ id: `${r}/`, name: roots[r], count: n })) };
  }
  const { root, parts } = splitF(parent);
  const path = [{ id: `${root}/`, name: roots[root] }, ...parts.map((p, i) => ({ id: `${root}/${parts.slice(0, i + 1).join('\\')}`, name: p }))];
  const inside = all.filter((w) => inFolder(w, parent, false));
  const by = new Map();
  for (const w of inside) { const ps = splitF(w.folder).parts; if (ps.length > parts.length) by.set(ps[parts.length], (by.get(ps[parts.length]) ?? 0) + 1); }
  return { parent, path, here: inside.filter((w) => splitF(w.folder).parts.length === parts.length).length,
    folders: [...by].sort((a, b) => cmp(a[0], b[0])).map(([n, c]) => ({ id: `${root}/${[...parts, n].join('\\')}`, name: n, count: c })) };
}
function listItems({ q = '', sort = 'recent', group = 'series', filter = 'all', folder = [], exact = '' }) {
  const key = q.trim().toLowerCase();
  const hit = (...xs) => !key || xs.some((x) => String(x).toLowerCase().includes(key));
  const inside = (w) => !folder.length || folder.some((f) => inFolder(w, f, exact === '1'));
  let items = [];
  if (group === 'series') {
    for (const s of series.values()) if (s.volumes.map(workOf).some(inside) && hit(s.title, s.author, ...workOf(s.volumes[0]).tags)) items.push(seriesJson(s));
    for (const w of works.values()) if (!w.seriesId && inside(w) && hit(w.title, w.author, ...w.tags)) items.push(workJson(w));
  } else {
    for (const w of works.values()) if (inside(w) && hit(w.title, w.author, ...w.tags)) items.push(workJson(w));
  }
  if (filter !== 'all') items = items.filter((i) => i.state === filter);
  const t = (x) => (x ? Date.parse(x) : 0);
  if (sort === 'recent') items.sort((a, b) => t(b.lastOpenedAt) - t(a.lastOpenedAt) || t(b.addedAt) - t(a.addedAt));
  else if (sort === 'added') items.sort((a, b) => t(b.addedAt) - t(a.addedAt));
  else if (sort === 'author') items.sort((a, b) => a.author.localeCompare(b.author, 'ja') || a.title.localeCompare(b.title, 'ja'));
  else items.sort((a, b) => a.title.localeCompare(b.title, 'ja'));
  return items;
}

// ---------- 絵（SVG） ----------
const esc = (s) => String(s).replace(/[&<>"]/g, (c) => ({ '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;' })[c]);
function coverSvg(w, size = 320) {
  const W = 300, H = 424;
  const vol = w.label ?? '';
  const title = w.seriesId ? series.get(w.seriesId).title : w.title;
  const lines = title.length > 7 ? [title.slice(0, 7), title.slice(7, 14)] : [title];
  return `<svg xmlns="http://www.w3.org/2000/svg" width="${Math.round(size * W / H)}" height="${size}" viewBox="0 0 ${W} ${H}">
<rect width="${W}" height="${H}" fill="${w.color}"/>
<rect x="18" y="18" width="${W - 36}" height="${H - 36}" fill="none" stroke="#ffffff" stroke-opacity="0.35" stroke-width="2"/>
<circle cx="${W * 0.7}" cy="${H * 0.62}" r="78" fill="#ffffff" fill-opacity="0.12"/>
<circle cx="${W * 0.3}" cy="${H * 0.72}" r="40" fill="#000000" fill-opacity="0.15"/>
${lines.map((l, i) => `<text x="34" y="${92 + i * 44}" font-family="sans-serif" font-size="36" font-weight="700" fill="#ffffff">${esc(l)}</text>`).join('')}
<text x="34" y="${H - 70}" font-family="sans-serif" font-size="${vol.length > 4 ? 26 : 44}" font-weight="700" fill="#ffffff">${esc(vol)}</text>
<text x="34" y="${H - 36}" font-family="sans-serif" font-size="18" fill="#ffffff" fill-opacity="0.85">${esc(w.author)}</text>
</svg>`;
}
function pageSvg(w, n, width) {
  if (n === 0) return coverSvg(w, Math.round((width ?? 1200) * 424 / 300));
  const W = 1200, H = 1700;
  // コマ割りは番号から決める（何度描いても同じ）
  const rows = 2 + (n % 3);
  const gap = 28, top = 70, bottom = 110, side = 70;
  const rh = (H - top - bottom - gap * (rows - 1)) / rows;
  let panels = '';
  for (let r = 0; r < rows; r++) {
    const split = (n + r) % 2 === 0;
    const y = top + r * (rh + gap);
    if (split) {
      const cut = 0.4 + ((n * 7 + r * 3) % 4) * 0.06;
      const w1 = (W - side * 2 - gap) * cut;
      panels += `<rect x="${side}" y="${y}" width="${w1}" height="${rh}" fill="#fafafa" stroke="#111" stroke-width="6"/>`;
      panels += `<rect x="${side + w1 + gap}" y="${y}" width="${W - side * 2 - gap - w1}" height="${rh}" fill="#fafafa" stroke="#111" stroke-width="6"/>`;
    } else {
      panels += `<rect x="${side}" y="${y}" width="${W - side * 2}" height="${rh}" fill="#fafafa" stroke="#111" stroke-width="6"/>`;
    }
    panels += `<ellipse cx="${side + 180 + ((n * 97 + r * 131) % 600)}" cy="${y + rh * 0.6}" rx="90" ry="70" fill="${w.color}" fill-opacity="0.25"/>`;
    panels += `<rect x="${W - side - 230 - ((n * 53 + r * 71) % 300)}" y="${y + 30}" width="170" height="${Math.min(150, rh - 60)}" rx="70" fill="#ffffff" stroke="#111" stroke-width="4"/>`;
  }
  const h = width ? Math.round(width * H / W) : H;
  return `<svg xmlns="http://www.w3.org/2000/svg" width="${width ?? W}" height="${h}" viewBox="0 0 ${W} ${H}">
<rect width="${W}" height="${H}" fill="#ffffff"/>${panels}
<text x="${W / 2}" y="${H - 40}" text-anchor="middle" font-family="sans-serif" font-size="40" fill="#333">${esc(w.label ?? w.title)} ・ ${n + 1} / ${w.pages}</text>
</svg>`;
}

// ---------- HTTP ----------
const types = { '.html': 'text/html; charset=utf-8', '.css': 'text/css; charset=utf-8', '.js': 'text/javascript; charset=utf-8', '.json': 'application/json; charset=utf-8',
  '.webmanifest': 'application/manifest+json', '.svg': 'image/svg+xml', '.png': 'image/png' };
/** 画面のファイルをまとめた shell.js と、版の印（PC の WebAssets.cs と同じ） */
async function shellOf() {
  const names = (await readdir(webRoot, { recursive: true })).map((n) => n.replaceAll('\\', '/')).filter((n) => types[extname(n)]).sort();
  const all = createHash('sha256'), files = {};
  for (const n of names) {
    const body = await readFile(join(webRoot, n));
    all.update(n).update(body);
    if (n !== 'sw.js' && extname(n) !== '.png') files[n] = { head: { 'Content-Type': types[extname(n)] }, text: body.toString('utf8') };
  }
  return { mark: all.digest('hex').slice(0, 16), text: `self.msgoShell = ${JSON.stringify(files)};\n` };
}
const send = (res, code, body, type = 'application/json; charset=utf-8', extra = {}) => {
  res.writeHead(code, { 'Content-Type': type, 'Cache-Control': 'no-store', ...extra });
  res.end(typeof body === 'string' || Buffer.isBuffer(body) ? body : JSON.stringify(body));
};
const readBody = (req) => new Promise((ok) => { let d = ''; req.on('data', (c) => (d += c)); req.on('end', () => { try { ok(d ? JSON.parse(d) : {}); } catch { ok({}); } }); });
const sleep = (ms) => new Promise((r) => setTimeout(r, ms));

createServer(async (req, res) => {
  const url = new URL(req.url, 'http://x');
  const p = url.pathname;
  try {
    if (p === '/api/mock/sleep') { const held = asleep ?? []; asleep = url.searchParams.get('on') === '1' ? held : null; if (!asleep) held.forEach((go) => go()); return send(res, 200, {}); }
    if (asleep && p.startsWith('/api/')) await new Promise((go) => asleep.push(go));
    if (p === '/api/ping') return send(res, 200, { app: 'MediaShelf', version: '0.0.0-mock', serverName: '[PC名]', paused: false });
    if (p === '/api/mock/place' && req.method === 'POST') { place = (await readBody(req)).place === 'away' ? 'away' : 'home'; return send(res, 200, { place }); }
    if (p === '/api/pair' && req.method === 'POST') {
      const b = await readBody(req);
      if (String(b.code ?? '') !== pairCode) return send(res, 400, { error: 'wrong_code', message: 'コードが違います（あと 4 回）' });
      const token = Math.random().toString(36).slice(2) + Math.random().toString(36).slice(2);
      const name = String(b.deviceName ?? '').trim().slice(0, 40) || '名前のない端末';
      tokens.set(token, name);
      return send(res, 200, { token, deviceName: name, serverName: '[PC名]' }, undefined, { 'Set-Cookie': `ms_token=${token}; Path=/; HttpOnly; SameSite=Strict; Max-Age=157680000` });
    }
    const token = /(?:^|;\s*)ms_token=([^;]+)/.exec(req.headers.cookie ?? '')?.[1];
    const device = token && tokens.get(token);
    if (p === '/api/logout' && req.method === 'POST') {
      if (token) tokens.delete(token);
      return send(res, 200, { ok: true }, undefined, { 'Set-Cookie': 'ms_token=; Path=/; HttpOnly; SameSite=Strict; Max-Age=0' });
    }
    if (p.startsWith('/api/') && !device && !openAll) return send(res, 401, { error: 'unauthorized', message: 'ペアリングしてください' });
    if (/^\/api\/comike\/((?:faces|venue)\/\d+$|circles\/\d+\/(new|samples|menus|works)\/)/.test(p)) return send(res, 200, coverSvg([...works.values()][p.length % 7], 640), types['.svg']);   // 即売会の絵（一覧は check.mjs が作る）
    if (await handleFiles(req, res, p, url, send)) return;
    if (p === '/api/mock/desk') return send(res, 200, deskTest(url.searchParams));
    if (await handleDesk(req, res, p, url, send, readBody, Number(opt('wake', '0')))) return;
    if (await handlePlay(req, res, p, url, send)) return;
    if (p === '/api/mock/page-down') { pageDown.set(Number(url.searchParams.get('n')), Number(url.searchParams.get('times'))); return send(res, 200, {}); }
    if (p === '/api/mock/off') { off = url.searchParams.get('keys')?.split(',').filter(Boolean) ?? []; return send(res, 200, {}); }
    if (p === '/api/mock/gone') { const ids = url.searchParams.get('ids')?.split(',').filter(Boolean) ?? []; gone = ids; locked = url.searchParams.get('locked') === '1' ? ids : []; return send(res, 200, {}); }
    if (p === '/api/saved/check') return send(res, 200, { locked: ((await readBody(req)).ids ?? []).filter((id) => id === 'locked' || locked.includes(id)) });
    if (p === '/api/me') return send(res, 200, { off, desk: true, owner: false, deviceName: device || '[端末名]', serverName: '[PC名]', paused: false, version: '0.0.0-mock', tailscale: null, wake: [], place });
    // メディア別（PC のサイドバーの並び）。漫画は棚のフォルダー、ほかは本体（desk.mjs）に聞く
    if (p === '/api/shelf/media') return send(res, 200, [['m2', '漫画', 'manga', ['r1/', 'r2/']], ['m3', '動画', 'video', ['r1/動画']], ['m4', '音声', 'audio', ['r1/音声']], ['m1', 'イラスト', 'image', ['r1/イラスト']], ['m5', 'ゲーム', 'game', ['r1/ゲーム']],
      ['m6', '同人誌', 'manga', ['r2/']]].map(([id, name, kind, folders]) => ({ id, name, kind, folders })));
    const cover = p.match(/^\/api\/shelf\/media\/m(\d)\/thumb$/);
    if (cover) return cover[1] === '5' ? send(res, 404, { error: 'not_found' }) : send(res, 200, coverSvg(works.get(`w${Number(cover[1]) * 3}`), 640), types['.svg']);
    if (p === '/api/shelf/folders') return send(res, 200, foldersJson(url.searchParams.get('parent')));
    if (p === '/api/shelf/works') {
      const items = listItems({ ...Object.fromEntries(url.searchParams), folder: url.searchParams.getAll('folder') }).filter((i) => i.type === 'series' || !isTrashed(i.id));
      const from = Number(url.searchParams.get('offset') ?? 0), to = from + Number(url.searchParams.get('limit') ?? 200);
      return send(res, 200, { items: items.slice(from, to), total: items.length, next: to < items.length ? String(to) : null });
    }
    if (p === '/api/shelf/recent') {
      const w = [...works.values()].filter((x) => x.progress).sort((a, b) => b.progress.updatedAt - a.progress.updatedAt)[0];
      return send(res, 200, w ? workJson(w) : null);
    }
    let m;
    if ((m = p.match(/^\/api\/shelf\/series\/([^/]+)$/))) {
      const s = series.get(m[1]);
      return s ? send(res, 200, seriesJson(s, true)) : send(res, 404, { error: 'not_found' });
    }
    if ((m = p.match(/^\/api\/shelf\/works\/([^/]+)(\/.*)?$/))) {
      const w = gone.includes(m[1]) ? null : workOf(m[1]);
      if (!w) return send(res, 404, { error: 'not_found' });
      const rest = m[2] ?? '';
      if (rest === '') {
        const o = workJson(w);
        o.bookmarks = [...w.bookmarks].sort((a, b) => a - b);
        if (w.seriesId) {
          const vols = series.get(w.seriesId).volumes.map(workOf).filter((x) => !x.duplicate);
          const i = vols.findIndex((x) => x.id === w.id);
          const nx = i >= 0 ? vols[i + 1] : null;
          o.next = nx ? { id: nx.id, label: nx.label, cover: `/api/shelf/works/${nx.id}/thumb` } : null;
          const pv = i > 0 ? vols[i - 1] : null;
          o.prev = pv ? { id: pv.id, label: pv.label, cover: `/api/shelf/works/${pv.id}/thumb` } : null;
        } else { o.next = null; o.prev = null; }
        return send(res, 200, o);
      }
      if (rest === '/package') {
        // オフライン保存の目録（設計書 4.4・8.1）。小さくした形（長い辺 1,800 px・品質 80）のページの URL と大きさ
        const pages = Array.from({ length: w.pages }, (_, n) => ({ n, url: `/api/shelf/works/${w.id}/pages/${n}?w=1800&q=80`, size: 280000 + ((n * 7919) % 120000) }));
        return send(res, 200, { id: w.id, profile: 'compact', version: `${w.addedAt}-${w.pages}`, cover: `/api/shelf/works/${w.id}/thumb`, pages, size: pages.reduce((a, x) => a + x.size, 0) });
      }
      if (rest === '/thumb') return send(res, 200, coverSvg(w, Number(url.searchParams.get('size') ?? 320)), types['.svg'], { 'Cache-Control': 'max-age=3600' });
      if (rest === '/pages') return send(res, 200, { count: w.pages, rtl: w.rtl, names: Array.from({ length: w.pages }, (_, i) => `${String(i + 1).padStart(3, '0')}.jpg`), single: [0],
        ...(w.bundle ? { volumes: w.bundle } : {}) });
      if ((m = rest.match(/^\/pages\/(\d+)$/))) {
        const n = Number(m[1]);
        if (n < 0 || n >= w.pages) return send(res, 404, { error: 'not_found' });
        if (pageDown.get(n) > 0) { pageDown.set(n, pageDown.get(n) - 1); return send(res, 503, { error: 'down' }); }
        if (slow) await sleep(slow);
        const wq = url.searchParams.get('w');
        return send(res, 200, pageSvg(w, n, wq ? Number(wq) : null), types['.svg'], { 'Cache-Control': 'max-age=3600' });
      }
      if (rest === '/progress' && req.method === 'PUT') {
        const b = await readBody(req);
        const page = Math.max(0, Math.min(w.pages - 1, Number(b.page) || 0));
        w.progress = { page, finished: !!b.finished || (page >= w.pages - 1 && b.finished !== false), updatedAt: Date.now() };
        return send(res, 200, workJson(w).progress);
      }
      if ((m = rest.match(/^\/bookmarks\/(\d+)$/))) {
        const n = Number(m[1]);
        if (req.method === 'POST') w.bookmarks.add(n); else if (req.method === 'DELETE') w.bookmarks.delete(n);
        return send(res, 200, [...w.bookmarks].sort((a, b) => a - b));
      }
    }
    if (p.startsWith('/api/')) return send(res, 404, { error: 'not_found' });
    // 画面のファイル
    const rel = normalize(p === '/' ? '/index.html' : p).replace(/^([/\\])+/, '');
    const file = join(webRoot, rel);
    if (!file.startsWith(webRoot)) return send(res, 403, 'forbidden', 'text/plain');
    const made = rel === 'sw.js' || rel === 'shell.js' ? await shellOf() : null;
    const body = !made ? await readFile(file) : Buffer.from(rel === 'shell.js' ? made.text : (await readFile(file, 'utf8')).replaceAll('?v=dev', `?v=${made.mark}`));
    const mark = `W/"${createHash('sha256').update(body).digest('hex').slice(0, 24)}"`;
    const keep = { ETag: mark, 'Cache-Control': 'no-cache' };
    if (req.headers['if-none-match'] === mark) { res.writeHead(304, keep); return res.end(); }
    return send(res, 200, body, types[extname(file)] ?? 'application/octet-stream', keep);
  } catch (e) {
    if (e.code === 'ENOENT') return send(res, 404, 'not found', 'text/plain');
    console.error(e);
    return send(res, 500, { error: 'server' });
  }
}).on('upgrade', (req, socket) => handlePlayUpgrade(req, socket, (r) => openAll || tokens.has(/(?:^|;\s*)ms_token=([^;]+)/.exec(r.headers.cookie ?? '')?.[1]))).listen(port, '127.0.0.1', () => console.log(`MediaShelf Go の仮サーバー: http://127.0.0.1:${port}/ （${place === 'away' ? '外出先' : '家'}）`));
