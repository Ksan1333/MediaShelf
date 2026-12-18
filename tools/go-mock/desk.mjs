// 仮のサーバーの「整理・集める」（/api/desk/*）。本物は MediaShelf 本体（src/MediaShelf.App の PhoneDesk）。中身はすべて架空。
import { addWorkRoot } from './files.mjs';
const palette = ['#3B5BA9', '#A9473B', '#2F7D5B', '#7A4FB8', '#B8860B', '#2D6E8E', '#8E2D5C', '#4F6B2D'];
const media = [['m1', 'イラスト'], ['m2', '漫画'], ['m3', '動画'], ['m4', '音声'], ['m5', 'ゲーム']];
const names = ['灯台の朝', '星図の測量士', '海辺の自販機', 'きのこ探偵の事件簿 とても長い題名なので二行で切れるはずの見本', '夜行列車', '第七書架の司書', '屋上の天文部', '雨の観測所'];
const kinds = { m1: 'image', m2: 'manga', m3: 'video', m4: 'audio', m5: 'game' };
// 種類ごとの開き方。ゲームは開けない（file はあるが open がない）、16 個に 1 つはフォルダーの作品
const ways = { m1: ['.png', 'image', null], m2: ['.zip', 'file', 'book'], m3: ['.mp4', 'video', null], m4: ['.mp3', 'file', 'audio'], m5: ['.exe', 'file', null] };
const fileOf = (m, i) => {
  // ゲームの多くと、音声の一部はフォルダーの作品（本物のゲームは、たいていフォルダー）
  if (m === 'm5' && i % 2 === 0 || m === 'm4' && i % 16 === 3) { const name = `架空のフォルダー ${i + 1}`; return { root: addWorkRoot(name, 'dir', m === 'm5' ? 'game' : 'audio'), name, kind: 'dir', open: null, mime: null }; }
  if (i % 16 === 8) return { root: addWorkRoot(`架空のフォルダー ${i + 1}`, 'dir'), name: `架空のフォルダー ${i + 1}`, kind: 'dir', open: null, mime: null };
  const [ext, kind, open] = ways[m], name = `架空の作品 ${i + 1}${ext}`;
  return { root: addWorkRoot(name, kind), name, kind, open, mime: null };
};
let seq = 0;
const played = new Map();
export const playInputs = [];
let playFails = 0;   // /api/mock/play-fail のあと、絵を 2 回しくじる   // /api/play/input で届いたもの（確かめるため）
const work = (m, inbox, folder) => {
  const i = seq++;
  return { file: fileOf(m, i), id: `w${i}`, m, title: `${names[i % names.length]} ${i + 1}`, author: i % 3 ? '灯台工房' : null, kind: kinds[m], single: m !== 'm5', name: `架空の作品 ${i + 1}`, ext: '.png', folder,
    size: 3e6 * (1 + (i % 40)), added: new Date(Date.parse('2026-12-17T09:00:00+09:00') - i * 3.6e6).toISOString(), age: 'general', ownAge: false, rating: i % 5 === 0 ? 4 : 0,
    color: i % 7 === 2 ? 'blue' : 'none', favorite: i % 6 === 1, tags: i % 2 ? ['風景', '海'] : [], candidates: ['灯台', '夜'], inbox, review: false, kept: false, v: '1' };
};
let works = [...Array.from({ length: 74 }, (_, i) => work(media[i % 5 % 4][0], true, 'PC\\@tmp\\架空サークル')), ...Array.from({ length: 30 }, (_, i) => work(media[i % 5][0], false, 'PC\\架空のフォルダー'))];
const svg = (i, w, h) => `<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 ${w} ${h}"><rect width="${w}" height="${h}" fill="${palette[i % palette.length]}"/><circle cx="${w * 0.3}" cy="${h * 0.4}" r="${h * 0.22}" fill="#fff" opacity=".35"/><path d="M0 ${h} L${w * 0.45} ${h * 0.55} L${w * 0.7} ${h * 0.75} L${w} ${h * 0.5} V${h}Z" fill="#000" opacity=".25"/></svg>`;
const sites = [['rule34video', '動画のサイト'], ['hitomi', '漫画のサイト'], ['pawchive', '投稿のサイト'], ['x', 'X'], ['pixiv', 'pixiv'], ['dlsite', 'DLsite'], ['asmrone', '音声のサイト']];
let jobs = [{ source: 'pixiv', site: 'pixiv', id: 'j1', title: '灯台の朝', state: 'saving', percent: 42, text: '42%（12 MB / 28 MB）', paused: false }, { source: 'x', site: 'X', id: 'j2', title: '海辺の自販機', state: 'waiting', percent: -1, text: '待っています', paused: false }];
let problems = [{ source: 'hitomi', site: '漫画のサイト', id: 'j3', title: '夜行列車', state: 'failed', percent: 0, text: '12月17日 9:12　ページを開けませんでした', paused: false }];
let paused = [{ source: 'dlsite', name: 'DLsite', reason: null }];
const arrived = Array.from({ length: 80 }, (_, i) => ({ source: 'pixiv', id: `a${i}`, at: new Date(Date.parse('2026-12-17T08:00:00+09:00') - i * 5.4e6).toISOString(), site: 'pixiv', title: names[i % names.length], seconds: null, pages: null, work: i % 4 === 3 ? null : `w${i % 70}` }));
let undo = null, page = 0, wakes = 0;
// 作る（本物は PhoneCreate）。頼むと、聞くたびに進み、4 回目でできあがる
const made = Array.from({ length: 14 }, (_, i) => madeWork(i, Date.parse('2026-12-16T20:00:00+09:00') - i * 6e5));
function madeWork(i, at) {
  return { id: `gen:${i + 1}`, kind: 'image', single: true, title: new Date(at).toLocaleString('ja-JP', { month: 'numeric', day: 'numeric', hour: 'numeric', minute: '2-digit' }), author: '架空のモデル', name: `架空の絵 ${i + 1}`, ext: '.png', size: 3e5, added: new Date(at).toISOString(), at: at / 1000,
    prompt: 'lighthouse, night sky, beach', v: '1', file: { root: addWorkRoot(`架空の絵 ${i + 1}.png`, 'image'), name: `架空の絵 ${i + 1}.png`, kind: 'image', open: null, mime: 'image/png' } };
}
let making = null;
const run = () => (making ? { active: true, title: '生成しています', step: '', message: `${making.n} / 4`, fraction: making.n * 25, adopted: making.n, target: 4, clip: false, shown: true }
  : { active: false, title: '', step: '', message: '', fraction: 0, adopted: 0, target: 0, clip: false, shown: false });
const say = (message, more = {}) => [200, { message, ...more }];
const refuse = (message) => [409, { error: 'desk_refused', message }];
const places = [['r1', 'イラスト', 'イラスト'], ['r1', '漫画', '漫画'], ['r1', '動画', '動画'], ['r1', '音声', '音声'], ['r1', 'ゲーム', 'ゲーム']];

/** wake 回までは「起こしています」と返す */
export async function handleDesk(req, res, p, url, send, readBody, wake) {
  const m = p.match(/^\/api\/desk\/([a-z-]+)$/);
  if (!m) return false;
  const op = m[1];
  if (wakes < wake) { wakes++; send(res, 409, { error: 'desk_starting', message: 'PC の MediaShelf を起こしています' }); return true; }
  if (req.method === 'GET') {
    const n = Number((url.searchParams.get('id') ?? '').replace(/\D/g, '')) || 0;
    if (n % 11 === 10) send(res, 404, { error: 'not_found' }); else send(res, 200, op === 'pic' ? svg(n, 400, 300) : svg(n, 300, 300), 'image/svg+xml');
    return true;
  }
  const [status, json] = answer(op, await readBody(req).catch(() => ({})) ?? {});
  send(res, status, json);
  return true;
}

function answer(op, a) {
  if (op === 'works' && a.ids?.length && a.ids.every((id) => !id.startsWith('w'))) return [200, { total: 0, offset: 0, items: [], media: [], current: null, folders: [] }];
  const ids = new Set(a.ids ?? []), picked = works.filter((w) => ids.has(w.id));
  const named = picked.length === 1 ? `「${picked[0].title}」` : `${picked.length} 件`;
  const keep = (label) => { const before = works.map((w) => ({ ...w })); undo = { label, run: () => { works = before; } }; return { undo: label }; };
  switch (op) {
    case 'status': return [200, { inbox: works.filter((w) => w.inbox).length, undo: undo?.label ?? null, busy: false, result: null, resultNumber: 0 }];
    case 'works': {
      if (ids.size) return [200, { total: picked.length, offset: 0, items: picked, media: [], current: null, folders: [] }];
      const inbox = a.place === 'inbox', inMedia = a.place === 'media', cur = a.media || (inMedia ? 'm1' : '');
      const base = works.filter((w) => (a.place === 'all' ? true : a.place === 'author' ? (w.author ?? '未登録の架空') === a.author : w.inbox === inbox));
      let list = base.filter((w) => !cur || w.m === cur);
      const folders = !inMedia || a.q ? [] : a.root ? [] : [{ root: 'r1', path: 'イラスト\\架空サークル', name: '架空サークル', count: 18 }, { root: 'r1', path: 'イラスト\\灯台工房', name: '灯台工房', count: 7 }];
      if (a.q) list = list.filter((w) => `${w.title} ${w.author} ${w.tags}`.includes(a.q));
      if (a.sort === 'name') list = [...list].sort((x, y) => x.title.localeCompare(y.title, 'ja')); else if (a.sort === 'rating') list = [...list].sort((x, y) => y.rating - x.rating);
      const off = a.offset ?? 0;
      return [200, { total: list.length, offset: off, items: list.slice(off, off + 60), folders, current: inMedia ? cur : null,
        media: media.map(([id, name]) => ({ id, name, ...(inMedia ? {} : { count: base.filter((w) => w.m === id).length }) })).filter((x) => a.place !== 'all' && (inMedia || x.count)) }];
    }
    case 'authors': {
      let list = [['灯台工房', false], ['未登録の架空', true]].map(([key, tmp]) => { const of = works.filter((w) => (w.author ?? '未登録の架空') === key); return { key, name: key, count: of.length, tmp, media: 'イラスト・漫画', cover: of[0] ? { id: of[0].id, kind: of[0].kind, v: '1' } : null }; });
      for (let i = 1; i <= 70; i++) list.push({ key: `a${i}`, name: `架空サークル ${i}`, count: i, tmp: false, media: i % 2 ? '動画' : '音声', cover: i % 6 ? { id: `w${i}`, kind: i % 2 ? 'video' : 'audio', v: '1' } : null });
      if (a.q) list = list.filter((x) => x.name.includes(a.q));
      if (a.sort === 'count') list.sort((x, y) => y.count - x.count);
      return [200, { total: list.length, offset: a.offset ?? 0, items: list.slice(a.offset ?? 0, (a.offset ?? 0) + 60) }];
    }
    case 'create': {
      if (making && ++making.n > 4) { made.unshift(madeWork(made.length, Date.now())); making = null; }
      return [200, { why: null, llm: true, hidden: false, problem: null, queue: 0, run: run(),
        ...(a.form ? { models: [{ name: 'a.safetensors', title: '架空のモデル' }, { name: 'b.safetensors', title: 'もう 1 つの架空のモデル' }], form: { text: '', tags: false, checkpoint: 'a.safetensors', orientation: 'portrait', count: 4, gate: 'standard', useLoras: true, loras: ['架空の画風', '架空の背景'] } } : {}) }];
    }
    case 'create-start': making = { n: 0 }; return say('PC で生成を始めました', { at: Math.floor(Date.now() / 1000) });
    case 'create-stop': making = null; return say('生成を止めました');
    case 'create-results': {
      let list = a.kind === 'clip' ? [] : a.ids ? made.filter((x) => a.ids.includes(x.id)) : made.filter((x) => !a.since || x.at >= a.since);
      const off = a.offset ?? 0;
      return [200, { total: list.length, offset: off, items: list.slice(off, off + 60), hidden: false }];
    }
    case 'places':
      if (a.q) return [200, { places: places.filter((x) => x[1].includes(a.q)).map(([root, path, text]) => ({ root, path, text, more: null })) }];
      if (a.root) return [200, { here: a.path.replaceAll('\\', ' › '), places: a.path.split('\\').length > 2 ? [] : ['架空サークル', '灯台工房', '風景'].map((n, i) => ({ root: a.root, path: `${a.path}\\${n}`, text: n, more: i < 2 })) }];
      return [200, { recent: [{ root: 'r1', path: 'イラスト\\風景', text: 'イラスト › 風景', more: null }], places: places.map(([root, path, text]) => ({ root, path, text, more: true })) }];
    case 'move': { const u = keep(`${named}を移した`); for (const w of picked) { w.inbox = false; w.folder = `PC\\${a.path}`; } return say(`${named}を「${a.path}」へ移しました`, u); }
    case 'delete': { const u = keep(`${named}をごみ箱へ移した`); works = works.filter((w) => !ids.has(w.id)); return say(`${named}をごみ箱へ移しました`, u); }
    case 'undo': if (undo?.label !== a.label) return refuse('PC で、あとからほかの操作をしています。PC の MediaShelf で確かめてください'); undo.run(); undo = null; return say('元に戻しました');
    case 'reviewed': for (const w of picked) w.inbox = false; return say(`${named}を確認済みにしました`);
    case 'favorite': for (const w of picked) w.favorite = a.on; return say(a.on ? `${named}をお気に入りに入れました` : `${named}をお気に入りから外しました`);
    case 'rating': for (const w of picked) w.rating = a.value; return say(`${named}を★${a.value}にしました`);
    case 'color': for (const w of picked) w.color = a.value; return say(`${named}の色ラベルを変えました`);
    case 'age': for (const w of picked) { w.ownAge = a.value !== 'inherit'; w.age = w.ownAge ? a.value : 'general'; } return say(`${named}の年齢区分を変えました`);
    case 'tags': for (const w of picked) w.tags = [...new Set([...w.tags, ...a.add])].filter((t) => !a.remove.includes(t)); return say(`${named}のタグを変えました`);
    case 'rename': if (/[\\/:*?"<>|]/.test(a.name)) return refuse('名前に使えない文字があります'); picked[0].name = picked[0].title = a.name; return say(`名前を「${a.name}」に変えました`);
    case 'play': if (picked[0].id.endsWith('3') && !a.exe) return [200, { message: '起動する EXE を選んでください', choices: ['架空のゲーム.exe', '設定.exe'] }]; played.set(picked[0].id, Date.now()); return say(`${named}を PC で起動しました`);
    case 'play-state': { const at = played.get(a.ids?.[0]); if (at == null) return [200, { state: 'none' }]; const seconds = Math.round((Date.now() - at) / 1000); return [200, Date.now() - at < 2500 ? { state: 'loading', seconds } : { state: 'ready', seconds }]; }
    case 'sites': return [200, { hidden: false, sites: sites.map(([source, name]) => ({ source, name, home: '' })) }];
    case 'site-open': page = 0; // 続けて 1 ページ目を返す
    // falls through
    case 'site-more': { const n = page++; return [200, { session: 1, source: a.source, url: '', more: page < 3, items: Array.from({ length: 24 }, (_, i) => { const k = n * 24 + i; return { id: `s${k}`, title: names[k % names.length], picture: true, seen: k % 9 === 5, saved: k % 9 === 7, job: null }; }) }]; }
    case 'site-seen': return say(`${a.ids.length} 件を確認済みにしました`);
    case 'save': return say('PC に保存を頼みました');
    case 'jobs': { const off = a.offset ?? 0; return [200, { active: jobs, problems, paused, arrived: arrived.slice(off, off + 60), total: arrived.length, offset: off }]; }
    case 'cancel': jobs = jobs.filter((j) => j.id !== a.id); return say('保存を取りやめました');
    case 'forget': problems = problems.filter((j) => j.id !== a.id); return say('一覧から外しました');
    case 'retry': case 'retry-all': jobs.push(...problems.map((j) => ({ ...j, state: 'waiting', percent: -1, text: '待っています' }))); problems = []; return say('もう一度保存します');
    case 'pause': paused = paused.filter((x) => x.source !== a.source); if (a.on) paused.push({ source: a.source, name: sites.find((s) => s[0] === a.source)?.[1] ?? a.source, reason: null }); return say(a.on ? '保存を止めました' : '保存を再開しました');
    default: return [404, { error: 'not_found', message: 'その操作はありません' }];
  }
}

// ---------- Go の中でゲームを遊ぶ（ADR 0022）：起動して 2.5 秒たつと窓が出て、絵が 1 秒ごとに変わる ----------
export async function handlePlay(req, res, p, url, send, readBody) {
  if (p === '/api/play/frame') {
    if (playFails > 0) { playFails--; send(res, 503, { error: 'mock' }); return true; }
    const id = url.searchParams.get('id') ?? '';
    const at = played.get(id);
    if (at == null || Date.now() - at < 2500) { send(res, 409, { error: 'no_window', message: 'PC にゲームの窓がありません' }); return true; }
    const seq = Math.floor((Date.now() - at) / 1000);
    if (seq <= Number(url.searchParams.get('after') ?? 0)) { await new Promise((r) => setTimeout(r, 300)); res.writeHead(204, { 'X-Frame': String(seq), 'Cache-Control': 'no-store' }); res.end(); return true; }
    const svg = `<svg xmlns="http://www.w3.org/2000/svg" width="640" height="480"><rect width="640" height="480" fill="#1F3A5F"/><rect x="40" y="320" width="560" height="120" rx="12" fill="#0B1424" stroke="#9FB4D9"/><text x="70" y="380" font-size="28" fill="#FFFFFF" font-family="sans-serif">架空のゲームの画面 ${seq}</text></svg>`;
    res.writeHead(200, { 'Content-Type': 'image/svg+xml', 'X-Frame': String(seq), 'Cache-Control': 'no-store' });
    res.end(svg);
    return true;
  }
  if (p === '/api/mock/play-inputs') { send(res, 200, playInputs); return true; }
  if (p === '/api/mock/play-fail') { playFails = 2; send(res, 200, { ok: true }); return true; }
  if (p === '/api/play/input' && req.method === 'POST') {
    const body = await readBody(req);
    playInputs.push(body);
    send(res, played.has(body.id) ? 200 : 409, played.has(body.id) ? { ok: true } : { error: 'no_window' });
    return true;
  }
  return false;
}
