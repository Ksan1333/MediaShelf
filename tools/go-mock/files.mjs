// MediaShelf Go の仮サーバー：転送（PC のフォルダー）の API。MediaRelay の API と同じ道・同じ中身（設計書 4 章）を、架空のフォルダーで返す。
// 本物の写真や名前は使わない（フォルダー・ファイルの名前は架空、画像は SVG で描いた絵）。
import { createHash } from 'node:crypto';
import fs from 'node:fs';

const T0 = Date.parse('2026-11-30T12:00:00+09:00');
const day = 864e5;
const colors = ['#5B8DB8', '#D98E5A', '#6BAA75', '#B57BB0', '#C9A23F', '#4F9C9C', '#C76B6B', '#7C83C9'];

const roots = [
  { id: 1, name: '写真', writable: true, tree: new Map() },
  { id: 2, name: 'スキャン', writable: false, tree: new Map() },
];
// tree：フォルダーの相対パス（'' が直下）→ Map(名前 → 項目)
const dir = (root, path) => {
  if (!root.tree.has(path)) root.tree.set(path, new Map());
  return root.tree.get(path);
};
function addDir(root, parent, name, daysAgo) {
  dir(root, parent).set(name, { name, kind: 'dir', modified: T0 - daysAgo * day });
  dir(root, parent ? `${parent}/${name}` : name);
}
function addFile(root, path, name, { kind = 'image', size, daysAgo = 3, taken = true, color } = {}) {
  const modified = T0 - daysAgo * day;
  dir(root, path).set(name, {
    name, kind, size: size ?? (kind === 'video' ? 48e6 + name.length * 1e6 : 2.4e6 + name.length * 7e4), modified, created: modified,
    taken: taken && kind !== 'file' ? modified - 3600e3 : null, takenSource: taken && kind !== 'file' ? 'exif' : null,
    mime: kind === 'image' ? 'image/jpeg' : kind === 'video' ? 'video/mp4' : name.endsWith('.pdf') ? 'application/pdf' : 'text/plain',
    color: color ?? colors[(name.length + path.length) % colors.length],
  });
}
{
  const [r1, r2] = roots;
  dir(r1, ''); dir(r2, '');
  addDir(r1, '', '2026-08 海辺の旅', 110);
  for (let i = 1; i <= 16; i++) addFile(r1, '2026-08 海辺の旅', `IMG_${String(2100 + i).padStart(4, '0')}.JPG`, { daysAgo: 110 - i * 0.05, color: colors[i % colors.length] });
  addFile(r1, '2026-08 海辺の旅', 'IMG_2117.MOV', { kind: 'video', daysAgo: 109 });
  addFile(r1, '2026-08 海辺の旅', 'IMG_2118.HEIC', { daysAgo: 109 });
  addDir(r1, '2026-08 海辺の旅', '連写', 110);
  for (let i = 1; i <= 4; i++) addFile(r1, '2026-08 海辺の旅/連写', `BURST_${i}.JPG`, { daysAgo: 110 });
  addDir(r1, '', '2026-10 秋の公園', 45);
  for (let i = 1; i <= 9; i++) addFile(r1, '2026-10 秋の公園', `DSC0${300 + i}.JPG`, { daysAgo: 45 - i * 0.1, color: colors[(i + 3) % colors.length] });
  addDir(r1, '', 'スマホから', 2);
  addFile(r1, '', '撮り方のメモ.txt', { kind: 'file', size: 1800, daysAgo: 20 });
  addDir(r2, '', '説明書', 60);
  addFile(r2, '説明書', '電気ケトル.pdf', { kind: 'file', size: 820e3, daysAgo: 60 });
  addFile(r2, '説明書', '掃除機.pdf', { kind: 'file', size: 1.4e6, daysAgo: 58 });
  for (let i = 1; i <= 6; i++) addFile(r2, '', `scan_${String(i).padStart(3, '0')}.png`, { daysAgo: 30 - i, color: '#9AA3B2' });
}

const rootJson = (r) => ({ id: r.id, name: r.name, writable: r.writable });
/** 整理の作品の仮の公開フォルダー（本物はサーバーの WorkPlaces）。ファイルの作品は、場所が空の 1 つだけ */
const workRoots = new Map();
export function addWorkRoot(name, kind, layout = '') {
  const id = 2 ** 52 + workRoots.size;
  const root = { id, name, writable: false, tree: new Map() };
  const audio = (path, n) => { addFile(root, path, n, { kind: 'file', size: 4.2e6 }); dir(root, path).get(n).open = 'audio'; dir(root, path).get(n).mime = 'audio/mpeg'; };
  if (layout === 'audio') {   // 音声の作品によくある形：直下に絵と説明、曲は wav・mp3 の下のフォルダー
    addFile(root, '', '架空のジャケット.png', { color: colors[2] }); addFile(root, '', '架空の台本.txt', { kind: 'file' }); addFile(root, '', '架空の説明.txt', { kind: 'file' }); for (const n of Object.keys(LONG)) addFile(root, '', n, { kind: 'file' });
    addDir(root, '', 'wav', 3); addDir(root, '', 'mp3', 3);
    for (const n of ['02_架空の二曲目', '01_架空の一曲目', '03_架空の三曲目']) { audio('wav', `${n}.wav`); audio('mp3', `${n}.mp3`); }
    addDir(root, '', 'おまけ', 1); audio('おまけ', '架空のおまけ.wav');   // wav しかない曲
  } else if (layout === 'game') {
    addFile(root, '', '架空のゲーム.exe', { kind: 'file' }); addDir(root, '', 'data', 3);
  } else if (kind === 'dir') { dir(root, ''); for (let i = 1; i <= 5; i++) addFile(root, '', `架空の絵 ${i}.png`, { daysAgo: i, color: colors[i] }); addFile(root, '', '架空のあとがき.txt', { kind: 'file' }); dir(root, '').get('架空のあとがき.txt').open = 'text'; }
  else { addFile(root, '', name, { kind, color: colors[workRoots.size % colors.length] }); dir(root, '').set('', dir(root, '').get(name)); }
  workRoots.set(id, root);
  return id;
}
const BIG = Buffer.alloc(20 * 1024 * 1024 + 123);
for (let i = 0; i + 4 <= BIG.length; i += 4) BIG.writeUInt32LE(i, i);
const findRoot = (id) => roots.find((r) => r.id === Number(id)) ?? workRoots.get(Number(id));
const kindOf = (name) => (/\.(jpe?g|png|heic|heif|gif|webp)$/i.test(name) ? 'image' : /\.(mov|mp4|m4v)$/i.test(name) ? 'video' : 'file');
const split = (path) => { const i = path.lastIndexOf('/'); return i < 0 ? ['', path] : [path.slice(0, i), path.slice(i + 1)]; };
const entryOf = (root, path) => { const [d, n] = split(path); return root.tree.get(d)?.get(n) ?? null; };

function photoSvg(e, w, label = true) {
  const h = Math.round(w * 0.75);
  const c = e.color ?? '#7C83C9';
  return `<svg xmlns="http://www.w3.org/2000/svg" width="${w}" height="${h}" viewBox="0 0 400 300">
<rect width="400" height="300" fill="${c}"/><rect y="170" width="400" height="130" fill="#000" opacity="0.12"/>
<circle cx="300" cy="80" r="38" fill="#fff" opacity="0.55"/><path d="M0 230 110 140 190 210 260 160 400 250 400 300 0 300z" fill="#fff" opacity="0.28"/>
${label ? `<text x="20" y="282" font-family="sans-serif" font-size="22" fill="#fff" opacity="0.9">${e.name.replace(/[<&]/g, '')}</text>` : ''}</svg>`;
}

// 曲の中身：60 秒の本物の音（8 kHz・ステレオ。左だけに小さな音）。台本を送る・途中から鳴らす・片側の音を確かめる
const TONE = (() => {
  const rate = 8000, n = rate * 60, b = Buffer.alloc(44 + n * 4);
  b.write('RIFF', 0); b.writeUInt32LE(36 + n * 4, 4); b.write('WAVEfmt ', 8); b.writeUInt32LE(16, 16); b.writeUInt16LE(1, 20); b.writeUInt16LE(2, 22);
  b.writeUInt32LE(rate, 24); b.writeUInt32LE(rate * 4, 28); b.writeUInt16LE(4, 32); b.writeUInt16LE(16, 34); b.write('data', 36); b.writeUInt32LE(n * 4, 40);
  for (let i = 0; i < n; i++) b.writeInt16LE(Math.round(Math.sin(i * 2 * Math.PI * 330 / rate) * 3000), 44 + i * 4);
  return b;
})();
// 台本：2 秒に 1 行ずつ読む。ト書きと空の行には時刻がない
const SCRIPT = ['架空の台本「島の朗読」', '', '（波の音）', ...Array.from({ length: 28 }, (_, i) => `${i + 1} 行目。架空の島の${['朝', '昼', '夕方', '夜'][i % 4]}の話を読みます`), '', '（終わり）'];
// 2 曲分が入った台本と、曲ごとに分かれた台本（名前は曲と違う）。行の頭の番号の曲が、2 秒に 1 行ずつ読む
const told = (n) => Array.from({ length: 24 }, (_, i) => `${n} 曲目の ${i + 1} 行目。架空の灯台の話を読みます`);
const LONG = { '架空の通し.txt': ['架空の通し台本', ...told(1), '（曲の変わり目）', ...told(2)], '架空の語り 一.txt': told(1), '架空の語り 二.txt': told(2) };
const readBy = (lines, track) => { const n = Number(/(\d+)_[^/]*$/.exec(track)?.[1]), mine = lines.map((l) => (l.startsWith(`${n} 曲目`) ? (parseInt(l.slice(l.indexOf('の ') + 2), 10) - 1) * 2 + 1 : null)); return mine.some((s) => s != null) ? mine : null; };
const heard = new Set(), hearing = new Map();   // 聞き取った曲・聞き取りの様子
const wordsOf = (path) => (path.includes('01_') || heard.has(path) ? 'heard' : path.includes('03_') ? 'silent' : 'none');
const bothSides = new Set();   // 「両方から出す」にした作品（番号）
let uploadDown = 0;      // 503 を返す残りの回数
const ups = new Map();   // 受信の途中：id → { root, dir, name, size, sha256, modified, buf }
const lite = new Map();
const played = new Map();   // 動画・音声の続きから
const raw = (req) => new Promise((ok) => { const a = []; req.on('data', (c) => a.push(c)); req.on('end', () => ok(Buffer.concat(a))); });
const json = async (req) => { try { const b = await raw(req); return b.length ? JSON.parse(b.toString('utf8')) : {}; } catch { return {}; } };
const sha = (b) => createHash('sha256').update(b).digest('hex');
const uniqueName = (folder, name) => {
  if (!folder.has(name)) return name;
  const dot = name.lastIndexOf('.');
  const stem = dot > 0 ? name.slice(0, dot) : name, ext = dot > 0 ? name.slice(dot) : '';
  for (let n = 2; ; n++) if (!folder.has(`${stem} (${n})${ext}`)) return `${stem} (${n})${ext}`;
};
// 受け取ったファイルの中身（SHA-256 で同じものを見つける）
const contents = new Map();  // `${root}:${path}` → sha256

/** 転送の API を返したら true */
export async function handleFiles(req, res, p, url, send) {
  const q = url.searchParams;
  if (p === '/api/roots') return send(res, 200, { roots: roots.map(rootJson) }), true;
  if (p === '/api/list') {
    const r = findRoot(q.get('root'));
    const path = q.get('path') ?? '';
    if (!r) return send(res, 404, { error: 'not_found', message: '公開フォルダーが見つかりません（PCで外された可能性があります）' }), true;
    const folder = r.tree.get(path);
    if (!folder) return send(res, 404, { error: 'not_found', message: 'フォルダーが見つかりません' }), true;
    const entries = [...folder.values()].map(({ color, data, ...e }) => e);
    return send(res, 200, { root: rootJson(r), path, entries }), true;
  }
  if (p === '/api/audio') {
    const r = findRoot(q.get('root'));
    const scripts = [...(r?.tree.get('')?.values() ?? [])].filter((e) => /\.(txt|srt|lrc)$/i.test(e.name)).map((e) => ({ path: e.name, name: e.name }));
    return send(res, 200, { scripts, both: bothSides.has(q.get('root')), words: wordsOf(q.get('path') ?? '') }), true;
  }
  if (p === '/api/audio/hear') {   // 聞き取り：1 回目は「PC を起こしています」、そのあと 2 回で終わる
    const b = await json(req), h = hearing.get(b.path) ?? { asked: 0, left: 2 };
    hearing.set(b.path, h);
    if (h.asked++ === 0) return send(res, 409, { error: 'desk_starting', message: 'PC の MediaShelf を起こしています' }), true;
    if (h.left > 0) return send(res, 200, { hearing: true, part: h.left-- === 2 ? null : 0.45, paused: false }), true;
    heard.add(b.path);
    return send(res, 200, { hearing: false, part: null, paused: false }), true;
  }
  if (p === '/api/audio/script/others') {
    const path = q.get('path') ?? '', folder = path.slice(0, path.lastIndexOf('/') + 1), lines = LONG[q.get('script')];
    const tracks = [...(findRoot(q.get('root'))?.tree.get(folder.slice(0, -1))?.values() ?? [])].filter((e) => e.open === 'audio' && folder + e.name !== path)
      .map((e) => ({ path: folder + e.name, starts: lines && readBy(lines, e.name)?.flatMap((s, i) => (s == null ? [] : [[s, i]])) })).filter((t) => t.starts);
    return send(res, 200, { tracks }), true;
  }
  if (p === '/api/audio/script' && LONG[q.get('script')]) {
    let script = q.get('script');
    if (q.get('best') && !readBy(LONG[script], q.get('path'))) script = Object.keys(LONG).findLast((n) => readBy(LONG[n], q.get('path'))) ?? script;
    const starts = readBy(LONG[script], q.get('path'));
    return send(res, 200, { lines: LONG[script], starts, why: starts ? null : 'no_match', cut: false, script }), true;
  }
  if (p === '/api/audio/script') {   // 1 曲目だけ、台本と言葉が合う
    const timed = (q.get('path') ?? '').includes('01_') && q.get('script') === '架空の台本.txt';
    return send(res, 200, { lines: SCRIPT, starts: timed ? SCRIPT.map((l) => (/^\d+ 行目/.test(l) ? (parseInt(l, 10) - 1) * 2 : null)) : null, why: timed ? null : 'no_words', cut: false }), true;
  }
  if (p === '/api/audio/side' && req.method === 'POST') { const b = await json(req); bothSides[b.both ? 'add' : 'delete'](String(b.root)); return send(res, 200, { saved: true }), true; }
  if (p === '/api/audio/side') return send(res, 200, { side: (q.get('path') ?? '').includes('03_') ? null : 'left' }), true;
  if (p === '/api/subtitles' && (q.get('path') ?? '').endsWith('IMG_2117.MOV')) {   // 文字に起こした動画の見本
    return send(res, 200, 'WEBVTT\n\n00:00:00.000 --> 00:00:01.000\n波の音が聞こえます\n\n00:00:01.000 --> 00:00:02.000\nもうすぐ日が沈みます\n\n', 'text/vtt; charset=utf-8'), true;
  }
  if (p === '/api/subtitles') {   // 文字に起こした曲の見本（1 曲目だけ。ほかは起こしていない）
    if (heard.has(q.get('path') ?? '')) return send(res, 200, 'WEBVTT\n\n00:00:00.000 --> 00:10:00.000\n聞き取ったばかりの、架空の文です\n\n', 'text/vtt; charset=utf-8'), true;
    if (!(q.get('path') ?? '').endsWith('01_架空の一曲目.mp3')) return send(res, 404, { error: 'no_subtitles', message: '文字に起こしていません' }), true;
    return send(res, 200, 'WEBVTT\n\n00:00:00.000 --> 00:00:30.000\n今日は架空の島に来ています\n\n00:00:30.000 --> 00:00:33.000\n&lt;波の音&gt; 朝 &amp; 夕方\n\n00:00:40.000 --> 00:00:50.000\nとても長い字幕の見本です。画面の幅に入りきらないときは、2 行に分けて、いちばん下の帯の上に出します\n\n', 'text/vtt; charset=utf-8'), true;
  }
  if (p === '/api/thumb' || p === '/api/preview' || p === '/api/file') {
    const r = findRoot(q.get('root'));
    const e = r && entryOf(r, q.get('path') ?? '');
    if (!e || e.kind === 'dir') return send(res, 404, { error: 'not_found', message: 'ファイルが見つかりません' }), true;
    const extra = q.get('dl') ? { 'Content-Disposition': `attachment; filename*=UTF-8''${encodeURIComponent(e.name)}` } : {};
    if (p === '/api/file' && e.open === 'audio') {
      const m = /^bytes=(\d+)-(\d*)$/.exec(req.headers.range ?? ''), from = m ? Number(m[1]) : 0, to = m && m[2] ? Math.min(TONE.length - 1, Number(m[2])) : TONE.length - 1;
      return send(res, m ? 206 : 200, TONE.subarray(from, to + 1), 'audio/wav', { ...extra, 'Accept-Ranges': 'bytes', ...(m ? { 'Content-Range': `bytes ${from}-${to}/${TONE.length}` } : {}) }), true;
    }
    if (p === '/api/file' && e.kind === 'file') return send(res, 200, `架空のファイル：${e.name}\n`, 'text/plain; charset=utf-8', extra), true;
    // 作品の動画は 20 MB（中身は番号の並び）。8 MB ずつの保存と、途中からの再生の範囲を確かめる
    // 確かめる側が ffmpeg で作った 90 秒の本物の動画（字幕の一覧と続きからを確かめる。ffmpeg がなければ、ほかと同じ再生できない中身）
    const sample = p === '/api/file' && e.name === 'IMG_2117.MOV' && process.env.MSGO_SAMPLE_MP4 && fs.existsSync(process.env.MSGO_SAMPLE_MP4) ? fs.readFileSync(process.env.MSGO_SAMPLE_MP4) : null;
    if (sample || p === '/api/file' && e.kind === 'video' && workRoots.has(Number(q.get('root')))) {
      const body = sample ?? BIG;
      const m = /^bytes=(\d+)-(\d*)$/.exec(req.headers.range ?? '');
      if (!m) return send(res, 200, body, 'video/mp4', { ...extra, 'Accept-Ranges': 'bytes' }), true;
      const from = Number(m[1]), to = Math.min(body.length - 1, m[2] ? Number(m[2]) : body.length - 1);
      return send(res, 206, body.subarray(from, to + 1), 'video/mp4', { ...extra, 'Accept-Ranges': 'bytes', 'Content-Range': `bytes ${from}-${to}/${body.length}` }), true;
    }
    if (p === '/api/file' && e.kind === 'video') return send(res, 200, Buffer.alloc(16), 'video/mp4', extra), true;   // 再生できない中身（画面の「再生できない」を確かめる）
    if (p === '/api/file' && e.data) return send(res, 200, e.data, e.mime || 'application/octet-stream', extra), true;
    const w = p === '/api/thumb' ? Number(q.get('size') ?? 320) : p === '/api/preview' ? Number(q.get('size') ?? 1600) : 1600;
    return send(res, 200, photoSvg(e, w, p !== '/api/thumb'), 'image/svg+xml', extra), true;
  }
  if (p === '/api/book') return send(res, 200, { id: 'w3' }), true;
  if (p === '/api/playback') {   // 動画・音声の続きから（本物と同じく、新しいほうを残す）
    const b = req.method === 'PUT' ? await json(req) : Object.fromEntries(q), k = `${b.work ?? b.root}|${b.path}`, kept = played.get(k);
    if (req.method === 'GET') return send(res, 200, { position: kept?.position ?? null, ago: kept ? Date.now() - kept.at : null }), true;
    const at = Date.now() - (b.sentAt - b.clientTime);
    if (!kept || kept.at < at) played.set(k, { position: b.finished ? 0 : b.position, at });
    return send(res, 200, { known: true }), true;
  }
  if (p === '/api/text') return send(res, 200, { name: '', text: '架空の文章です。', cut: false }), true;
  if (p === '/api/zip' && req.method === 'POST') {
    await raw(req);
    // 中身のない ZIP（終わりの印だけ。22 バイト）
    const eocd = Buffer.from([0x50, 0x4b, 0x05, 0x06, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0]);
    return send(res, 200, eocd, 'application/zip', { 'Content-Disposition': `attachment; filename*=UTF-8''${encodeURIComponent('MediaShelf.zip')}` }), true;
  }
  if (p === '/api/lite' && req.method === 'POST') {
    const b = await json(req);
    const k = `${b.root}:${b.path}`;
    const n = (lite.get(k) ?? 0) + 1;
    lite.set(k, n);
    if (/\.wav$/.test(b.path)) return send(res, 200, n >= 2 ? { status: 'ready', size: BIG.length } : { status: 'working', progress: 0.5 }), true;
    return send(res, 200, n >= 3 ? { status: 'ready' } : { status: 'working', progress: n * 0.3 }), true;
  }
  if (p === '/api/lite' && /\.wav$/.test(q.get('path') ?? '')) {   // PC が小さくした曲（中身は番号の並び。8 MB ずつ 3 つに分かれる）
    const [from, to] = /^bytes=(\d+)-(\d+)$/.exec(req.headers.range ?? 'bytes=0-0').slice(1).map(Number), end = Math.min(to, BIG.length - 1);
    return send(res, 206, BIG.subarray(from, end + 1), 'audio/mp4', { 'Accept-Ranges': 'bytes', 'Content-Range': `bytes ${from}-${end}/${BIG.length}` }), true;
  }
  if (p === '/api/lite') return send(res, 200, Buffer.alloc(16), 'video/mp4'), true;
  if (p === '/api/folder' && req.method === 'POST') {
    const b = await json(req);
    const r = findRoot(b.root);
    if (!r?.writable) return send(res, 403, { error: 'forbidden', message: 'この公開フォルダーには作れません（PCで「スマホから保存できる」をオンにしてください）' }), true;
    const name = String(b.name ?? '').trim();
    if (!name || /[\\/:*?"<>|]/.test(name) || name.startsWith('.')) return send(res, 400, { error: 'bad_request', message: `「${name}」はフォルダーの名前に使えません（\\ / : * ? " < > | や、. で始まる名前は使えません）` }), true;
    const parent = r.tree.get(b.dir ?? '');
    if (!parent) return send(res, 400, { error: 'bad_request', message: '作る場所がフォルダーではありません' }), true;
    const rel = b.dir ? `${b.dir}/${name}` : name;
    if (parent.get(name)?.kind === 'dir') return send(res, 200, { status: 'exists', name, path: rel }), true;
    if (parent.has(name)) return send(res, 409, { error: 'file_exists', message: `同じ名前のファイル「${name}」があります` }), true;
    addDir(r, b.dir ?? '', name, 0);
    return send(res, 200, { status: 'created', name, path: rel }), true;
  }
  if (p === '/api/upload/init' && req.method === 'POST') {
    const b = await json(req);
    const r = findRoot(b.root);
    if (!r?.writable) return send(res, 403, { error: 'forbidden', message: 'この公開フォルダーには保存できません' }), true;
    const folder = r.tree.get(b.dir ?? '');
    if (!folder) return send(res, 400, { error: 'bad_request', message: '保存する場所がフォルダーではありません' }), true;
    for (const [k, v] of contents) if (v === b.sha256 && k.startsWith(`${r.id}:${b.dir ?? ''}/`)) return send(res, 200, { status: 'exists', name: k.slice(k.lastIndexOf('/') + 1), path: k.slice(k.indexOf(':') + 2) }), true;
    for (const [id, u] of ups) if (u.sha256 === b.sha256 && u.root === r.id) return send(res, 200, { status: 'resume', id, offset: u.buf.length, chunkSize: 256 * 1024 }), true;
    const id = Math.random().toString(36).slice(2);
    ups.set(id, { root: r.id, dir: b.dir ?? '', name: String(b.name), size: Number(b.size), sha256: b.sha256, modified: Number(b.modified) || Date.now(), buf: Buffer.alloc(0) });
    return send(res, 200, { status: 'new', id, offset: 0, chunkSize: 256 * 1024 }), true;
  }
  let m;
  if (p === '/api/mock/upload-down') { uploadDown = 2; return send(res, 200, {}), true; }
  if ((m = p.match(/^\/api\/upload\/([^/]+)$/)) && req.method === 'PATCH') {
    if (uploadDown > 0) { uploadDown--; await raw(req); return send(res, 503, { error: 'down' }), true; }   // PC の MediaShelf が開き直している
    const u = ups.get(m[1]);
    if (!u) return send(res, 404, { error: 'not_found', message: '受信が見つかりません' }), true;
    const range = /bytes (\d+)-(\d+)\/(\d+)/.exec(req.headers['content-range'] ?? '');
    const body = await raw(req);
    if (!range || Number(range[1]) !== u.buf.length) return send(res, 409, { error: 'offset_mismatch', message: `${u.buf.length} バイト目から送ってください`, offset: u.buf.length }), true;
    u.buf = Buffer.concat([u.buf, body]);
    return send(res, 200, { offset: u.buf.length }), true;
  }
  if ((m = p.match(/^\/api\/upload\/([^/]+)\/complete$/)) && req.method === 'POST') {
    await raw(req);
    const u = ups.get(m[1]);
    if (!u) return send(res, 404, { error: 'not_found', message: '受信が見つかりません' }), true;
    if (u.buf.length !== u.size) return send(res, 409, { error: 'incomplete', message: 'まだ全部受け取っていません', offset: u.buf.length }), true;
    if (sha(u.buf) !== u.sha256) { ups.delete(m[1]); return send(res, 400, { error: 'hash_mismatch', message: '受け取った中身が違いました。もう一度送ってください' }), true; }
    const r = findRoot(u.root);
    const folder = r.tree.get(u.dir);
    const name = uniqueName(folder, u.name);
    const kind = kindOf(name);
    // 日時は送られた更新日時のまま（本物は撮影日時もファイルの中から読む）
    folder.set(name, { name, kind, size: u.size, modified: u.modified, created: u.modified, taken: kind === 'file' ? null : u.modified, takenSource: kind === 'file' ? null : 'file',
      mime: kind === 'image' ? 'image/jpeg' : kind === 'video' ? 'video/mp4' : 'application/octet-stream', data: u.buf, color: '#6BAA75' });
    contents.set(`${r.id}:${u.dir}/${name}`, u.sha256);
    ups.delete(m[1]);
    return send(res, 200, { status: 'saved', name, path: u.dir ? `${u.dir}/${name}` : name }), true;
  }
  return false;
}
