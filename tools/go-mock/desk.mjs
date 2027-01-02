// 仮のサーバーの「整理・集める」（/api/desk/*）。本物は MediaShelf 本体（src/MediaShelf.App の PhoneDesk）。中身はすべて架空。
import crypto from 'node:crypto';
import fs from 'node:fs';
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
export const playInputs = [];   // 遊ぶ画面から届いた操作（確かめるため）
const padKeys = new Map(), stopped = new Set();
const work = (m, inbox, folder) => {
  const i = seq++;
  return { file: fileOf(m, i), id: `w${i}`, m, title: `${names[i % names.length]} ${i + 1}`, author: i % 3 ? '灯台工房' : null, kind: kinds[m], single: m !== 'm5', name: `架空の作品 ${i + 1}`, ext: '.png', folder,
    size: 3e6 * (1 + (i % 40)), added: new Date(Date.parse('2026-12-17T09:00:00+09:00') - i * 3.6e6).toISOString(), age: 'general', ownAge: false, rating: i % 5 === 0 ? 4 : 0,
    color: i % 7 === 2 ? 'blue' : 'none', favorite: i % 6 === 1, tags: i % 2 ? ['風景', '海'] : [], candidates: ['灯台', '夜'], inbox, review: false, kept: false, v: '1' };
};
let works = [...Array.from({ length: 74 }, (_, i) => work(media[i % 5 % 4][0], true, 'PC\\@tmp\\架空サークル')), ...Array.from({ length: 30 }, (_, i) => work(media[i % 5][0], false, 'PC\\架空のフォルダー'))];
const first = new Set(works.map((w) => w.id));
const svg = (i, w, h) => `<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 ${w} ${h}"><rect width="${w}" height="${h}" fill="${palette[i % palette.length]}"/><circle cx="${w * 0.3}" cy="${h * 0.4}" r="${h * 0.22}" fill="#fff" opacity=".35"/><path d="M0 ${h} L${w * 0.45} ${h * 0.55} L${w * 0.7} ${h * 0.75} L${w} ${h * 0.5} V${h}Z" fill="#000" opacity=".25"/></svg>`;
const sites = [['rule34video', '動画のサイト'], ['hitomi', '漫画のサイト'], ['pawchive', '投稿のサイト'], ['x', 'X'], ['pixiv', 'pixiv'], ['dlsite', 'DLsite'], ['asmrone', '音声のサイト']];
let jobs = [{ source: 'pixiv', site: 'pixiv', id: 'j1', title: '灯台の朝', state: 'saving', percent: 42, text: '42%（12 MB / 28 MB）', paused: false }, { source: 'x', site: 'X', id: 'j2', title: '海辺の自販機', state: 'waiting', percent: -1, text: '待っています', paused: false }];
let problems = [{ source: 'hitomi', site: '漫画のサイト', id: 'j3', title: '夜行列車', state: 'failed', percent: 0, text: '12月17日 9:12　ページを開けませんでした', paused: false },
  { source: 'pawchive', site: '投稿のサイト', id: 'j4', title: '雨の便り', state: 'stopped', percent: 0, text: '12月17日 9:20　「架空の作者」は、新着の整理で 8 件中 7 件を消した作者です', paused: false }];
const held = new Set(['s3']);   // 整理でよく消す作者の作品（はじめに頼んだときは止め、もう一度頼むと保存する）
let paused = [{ source: 'dlsite', name: 'DLsite', reason: null }];
const arrived = Array.from({ length: 80 }, (_, i) => ({ source: 'pixiv', id: `a${i}`, at: new Date(Date.parse('2026-12-17T08:00:00+09:00') - i * 5.4e6).toISOString(), site: 'pixiv', title: names[i % names.length], seconds: null, pages: null, work: i % 4 === 3 ? null : `w${i % 70}` }));
let collections = [{ id: 'c1', name: '架空の海辺の旅', rule: false, works: ['w3', 'w1', 'w2'] }, { id: 'c2', name: '星空の作品', rule: true, works: ['w5', 'w6'] }];
let undo = null, page = 0, wakes = 0;
// 作る（本物は PhoneCreate）。頼むと、聞くたびに進み、4 回目でできあがる
const made = Array.from({ length: 14 }, (_, i) => madeWork(i, Date.parse('2026-12-16T20:00:00+09:00') - i * 6e5));
const judged = new Map();   // 仕分けで付けたもの
function madeWork(i, at) {
  return { id: `gen:${i + 1}`, kind: 'image', single: true, title: new Date(at).toLocaleString('ja-JP', { month: 'numeric', day: 'numeric', hour: 'numeric', minute: '2-digit' }), author: '架空のモデル', name: `架空の絵 ${i + 1}`, ext: '.png', size: 3e5, added: new Date(at).toISOString(), at: at / 1000,
    prompt: 'lighthouse, night sky, beach', v: '1', file: { root: addWorkRoot(`架空の絵 ${i + 1}.png`, 'image'), name: `架空の絵 ${i + 1}.png`, kind: 'image', open: null, mime: 'image/png' } };
}
// 「仕上げ」のタブの値・選べるもの・保存したプロンプト。説明の文は本体（CreateHelp.cs）から読む
const helpSource = fs.readFileSync(new URL('../../src/MediaShelf.App/Create/CreateHelp.cs', import.meta.url), 'utf8');
const pairsOf = (name) => [...helpSource.split(`> ${name} =`)[1].split('];')[0].matchAll(/\("([^"]+)", "([^"]+)"\)/g)].map(([, v, t]) => ({ v, t }));
const pcSet = { for: 'a.safetensors', base: 'illustrious', steps: 28, cfg: 5.5, sampler: 'euler_ancestral', scheduler: 'normal', clipSkip: 1, seed: '', width: 0, height: 0, hires: false, hiresScale: 1.5, hiresDenoise: 0.4, hiresSteps: 0, upscaler: '',
  upscale: false, clip: false, motion: '', keyTags: '', presets: [], negative: '', ownNegative: '' };
const choices = {
  bases: [{ v: 'illustrious', t: 'Illustrious 系' }, { v: 'z_image', t: 'Z-Image' }], samplers: pairsOf('Samplers'), schedulers: pairsOf('Schedulers'), upscalers: [{ v: '架空の拡大.pth', t: '架空の拡大' }, { v: 'lanczos', t: 'ふつうに拡大（lanczos）' }],
  presets: ['文字・透かしを避ける', '手と体の破綻を強めに避ける'], upscaleFactor: 2, help: Object.fromEntries([...helpSource.matchAll(/\["(\w+)"\] = "([^"]+)"/g)].map(([, k, v]) => [k, v])),
};
const recipes = [{ id: 1, name: '架空の灯台', body: 'lighthouse, night sky, beach', base: 'illustrious' }];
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
  const a = await readBody(req).catch(() => ({})) ?? {};
  if (dropReply > 0 && a.ticket && op !== 'status') { dropReply--; ticketed(op, a); res.destroy(); return true; }   // 頼みは届いたが、返事が届かない
  const [status, json] = a.ticket && op === 'status' ? jobState(a.ticket) : a.ticket ? await ticketed(op, a) : answer(op, a);
  send(res, status, json);
  return true;
}

// 番号（ticket）を付けた頼みごと（本物は ShellViewModel.Phone.cs の PhoneJob）：1 つずつ順に行い、1.5 秒で終わらなければ「続けています」を返す。同じ番号は 2 回しない
const tickets = new Map();
let lane = Promise.resolve(), slowMs = 0, refusals = 0, asked = [], dropReply = 0;
export const deskTest = (q) => {
  if (q.has('slow')) slowMs = Number(q.get('slow'));
  if (q.has('refuse')) refusals = Number(q.get('refuse'));
  if (q.has('drop')) dropReply = Number(q.get('drop'));
  if (q.has('clear')) asked = [];
  return { asked, inbox: works.filter((w) => w.inbox).map((w) => w.id), undo: undo?.label ?? null };
};
const jobState = (ticket) => { const j = tickets.get(ticket); return [200, j ? { ...(j.reply?.[1] ?? {}), known: true, done: !!j.reply, ok: j.reply?.[0] === 200 } : { known: false }]; };
async function ticketed(op, a) {
  const pause = (ms) => new Promise((r) => setTimeout(r, ms));
  let job = tickets.get(a.ticket);
  if (!job) {
    asked.push(op);
    const of = op === 'undo' && a.of ? tickets.get(a.of) : null;
    if (op === 'undo' && a.of && !of) return refuse('元に戻せる操作がありません');
    if (of && !of.started && !of.reply) { of.calledOff = true; return say('取りやめました'); }
    tickets.set(a.ticket, job = {});
    job.running = lane = lane.then(async () => {
      if (job.calledOff) return refuse('取りやめました');
      job.started = true;
      await pause(slowMs);
      if (of) { if (of.reply[0] !== 200) return say('元のままです'); return answer('undo', { label: of.reply[1].undo }); }
      if (refusals > 0) { refusals--; return refuse('同じ名前のファイルが、もうあります'); }
      return answer(op, a);
    }).then((r) => (job.reply = r));
  }
  return Promise.race([job.running, pause(1500).then(() => [200, { running: true, message: 'PC で続けています。終わったら知らせます' }])]);
}
/** 整理でごみ箱へ移した作品か（棚の一覧からも外す） */
export const isTrashed = (id) => first.has(id) && !works.some((w) => w.id === id);

function answer(op, a) {
  if (op === 'works' && a.ids?.length && a.ids.every((id) => !id.startsWith('w'))) return [200, { total: 0, offset: 0, items: [], media: [], current: null, folders: [] }];
  const ids = new Set(a.ids ?? []), picked = works.filter((w) => ids.has(w.id));
  const named = picked.length === 1 ? `「${picked[0].title}」` : `${picked.length} 件`;
  const keep = (label) => { const before = works.map((w) => ({ ...w })); const sets = collections.map((c) => ({ ...c, works: [...c.works] })); undo = { label, run: () => { works = before; collections = sets; } }; return { undo: label }; };
  switch (op) {
    case 'status': return [200, { inbox: works.filter((w) => w.inbox).length, undo: undo?.label ?? null, busy: false, result: null, resultNumber: 0 }];
    case 'works': {
      if (ids.size) return [200, { total: picked.length, offset: 0, items: picked, media: [], current: null, folders: [] }];
      const inbox = a.place === 'inbox', inMedia = a.place === 'media', cur = a.media || (inMedia ? 'm1' : '');
      const base = works.filter((w) => (a.place === 'all' ? true : a.place === 'collection' ? collections.find((c) => c.id === a.collection)?.works.includes(w.id) : a.place === 'author' ? (w.author ?? '未登録の架空') === a.author : w.inbox === inbox));
      let list = base.filter((w) => !cur || w.m === cur);
      const folders = !inMedia || a.q ? [] : a.root ? [] : [{ root: 'r1', path: 'イラスト\\架空サークル', name: '架空サークル', count: 18 }, { root: 'r1', path: 'イラスト\\灯台工房', name: '灯台工房', count: 7 }];
      if (a.q) list = list.filter((w) => `${w.title} ${w.author} ${w.tags}`.includes(a.q));
      if (a.sort === 'hand') { const at = collections.find((c) => c.id === a.collection)?.works ?? []; list = [...list].sort((x, y) => at.indexOf(x.id) - at.indexOf(y.id)); } else if (a.sort === 'name') list = [...list].sort((x, y) => x.title.localeCompare(y.title, 'ja')); else if (a.sort === 'rating') list = [...list].sort((x, y) => y.rating - x.rating);
      const off = a.offset ?? 0;
      return [200, { total: list.length, offset: off, items: list.slice(off, off + 60), folders, current: inMedia ? cur : null,
        media: media.map(([id, name]) => ({ id, name, ...(inMedia ? {} : { count: base.filter((w) => w.m === id).length }) })).filter((x) => a.place !== 'all' && (inMedia || x.count)) }];
    }
    case 'collections': return [200, { items: collections.map((c) => { const of = works.find((w) => w.id === c.works[0]); return { id: c.id, name: c.name, rule: c.rule, count: c.works.length, period: '2026/7/12 〜 7/15', kinds: '画像 3', cover: of ? { id: of.id, kind: of.kind, v: '1' } : null }; }) }];
    case 'collect': { const u = keep('コレクションに入れる'); let to = collections.find((c) => c.id === a.collection); if (!to) collections.push(to = { id: `c${collections.length + 1}`, name: a.name, rule: false, works: [] }); to.works.push(...[...ids].filter((id) => !to.works.includes(id))); return say(`${ids.size} 件を「${to.name}」に入れました`, u); }
    case 'uncollect': { const u = keep('コレクションから外す'), to = collections.find((c) => c.id === a.collection); to.works = to.works.filter((id) => !ids.has(id)); return say(`${ids.size} 件を「${to.name}」から外しました`, u); }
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
        ...(a.form ? { models: [{ name: 'a.safetensors', title: '架空のモデル' }, { name: 'b.safetensors', title: 'もう 1 つの架空のモデル' }], form: { text: '', tags: false, checkpoint: 'a.safetensors', orientation: 'portrait', count: 4, gate: 'standard', useLoras: true, loras: ['架空の画風', '架空の背景'], set: pcSet, pcSet }, choices } : {}) }];
    }
    case 'create-start': making = { n: 0 }; return say('PC で生成を始めました', { at: Math.floor(Date.now() / 1000) });
    case 'create-fit': return [200, a.checkpoint === 'b.safetensors' ? { for: 'b.safetensors', base: 'z_image', steps: 8, cfg: 1, sampler: 'res_multistep', scheduler: 'simple' } : { for: 'a.safetensors', base: 'illustrious', steps: 28, cfg: 5.5, sampler: 'euler_ancestral', scheduler: 'normal' }];
    case 'create-recipes': return [200, a.use ? {} : { hidden: false, items: recipes }];
    case 'create-keep': recipes.unshift({ id: recipes.length + 1, name: a.name, body: a.text ?? 'lighthouse, night sky', base: a.base ?? 'illustrious' }); return say(`「${a.name}」を PC に保存しました`);
    case 'create-stop': making = null; return say('生成を止めました');
    case 'create-results': {
      const waiting = made.filter((x) => !judged.has(x.id));
      let list = a.unrated ? waiting : a.kind === 'clip' ? [] : a.ids ? made.filter((x) => a.ids.includes(x.id)) : made.filter((x) => !a.since || x.at >= a.since);
      const off = a.offset ?? 0;
      return [200, { total: list.length, offset: off, items: list.slice(off, off + 60), hidden: false, unrated: a.kind === 'clip' ? 0 : waiting.length }];
    }
    case 'create-judge': if (a.level === 'undo') judged.delete(a.id); else judged.set(a.id, a.level); return [200, {}];
    case 'places':
      if (a.q) return [200, { places: places.filter((x) => x[1].includes(a.q)).map(([root, path, text]) => ({ root, path, text, more: null })) }];
      if (a.root) return [200, { here: a.path.replaceAll('\\', ' › '), places: a.path.split('\\').length > 2 ? [] : ['架空サークル', '灯台工房', '風景'].map((n, i) => ({ root: a.root, path: `${a.path}\\${n}`, text: n, more: i < 2 })) }];
      return [200, { shelf: picked.some((w) => w.inbox) ? '漫画' : null, own: a.ids?.length ? [{ root: 'r1', path: 'イラスト\\作者^灯台工房', text: 'イラスト: 作者^灯台工房', more: null }] : [], recent: [{ root: 'r1', path: 'イラスト\\風景', text: 'イラスト › 風景', more: null }], places: places.map(([root, path, text]) => ({ root, path, text, more: true })) }];
    case 'move':
      if (a.root === '*shelf*') { const u = keep(`${named}をしまった`); for (const w of picked) { w.inbox = false; w.folder = 'PC\\漫画'; } return say(`${named}を「漫画」にしまいました`, u); }
      { const u = keep(`${named}を移した`); for (const w of picked) { w.inbox = false; w.folder = `PC\\${a.path}`; } return say(`${named}を「${a.path}」へ移しました`, u); }
    case 'delete': { const u = keep(`${named}をごみ箱へ移した`); works = works.filter((w) => !ids.has(w.id)); return say(`${named}をごみ箱へ移しました`, u); }
    case 'undo': if (undo?.label !== a.label) return refuse('PC で、あとからほかの操作をしています。PC の MediaShelf で確かめてください'); undo.run(); undo = null; return say('元に戻しました');
    case 'reviewed': for (const w of picked) w.inbox = false; return say(`${named}を確認済みにしました`);
    case 'unreview': for (const w of picked) w.inbox = true; return say(`${named}を新着の整理に戻しました`);
    case 'favorite': for (const w of picked) w.favorite = a.on; return say(a.on ? `${named}をお気に入りに入れました` : `${named}をお気に入りから外しました`);
    case 'rating': for (const w of picked) w.rating = a.value; return say(`${named}を★${a.value}にしました`);
    case 'color': for (const w of picked) w.color = a.value; return say(`${named}の色ラベルを変えました`);
    case 'age': for (const w of picked) { w.ownAge = a.value !== 'inherit'; w.age = w.ownAge ? a.value : 'general'; } return say(`${named}の年齢区分を変えました`);
    case 'tags': for (const w of picked) w.tags = [...new Set([...w.tags, ...a.add])].filter((t) => !a.remove.includes(t)); return say(`${named}のタグを変えました`);
    case 'rename': if (/[\\/:*?"<>|]/.test(a.name)) return refuse('名前に使えない文字があります'); picked[0].name = picked[0].title = a.name; return say(`名前を「${a.name}」に変えました`);
    case 'play': if (picked[0].id.endsWith('3') && !a.exe) return [200, { message: '起動する EXE を選んでください', choices: ['架空のゲーム.exe', '設定.exe'] }]; played.set(picked[0].id, Date.now()); return say(`${named}を PC で起動しました`);
    case 'play-setup': return [200, { engine: 'mv', keys: padKeys.get(a.ids?.[0]) ?? null, start: 42 }];
    case 'play-keys': if (a.keys) padKeys.set(a.ids[0], a.keys); else padKeys.delete(a.ids[0]); return say(a.keys ? 'ボタンの並びを覚えました' : 'ボタンをはじめの並びに戻しました');
    case 'play-stop': if (a.force) played.delete(a.ids[0]); else stopped.add(a.ids[0]); return say(a.force ? `${named}を終わらせました` : `${named}に閉じるよう頼みました`);
    case 'play-restart': stopped.delete(a.ids[0]); played.set(a.ids[0], Date.now()); return say(`${named}を PC で起動しました`);
    case 'play-state': { const at = played.get(a.ids?.[0]); if (at == null || stopped.has(a.ids?.[0])) return [200, { state: at == null ? 'none' : 'exited' }]; const seconds = Math.round((Date.now() - at) / 1000); return [200, Date.now() - at < 2500 ? { state: 'loading', seconds } : { state: 'ready', seconds }]; }
    case 'sites': return [200, { hidden: false, sites: sites.map(([source, name]) => ({ source, name, home: '' })) }];
    case 'site-open': page = 0; // 続けて 1 ページ目を返す
    // falls through
    case 'site-more': { const n = page++; return [200, { session: 1, source: a.source, url: '', more: page < 3, items: Array.from({ length: 24 }, (_, i) => { const k = n * 24 + i; return { id: `s${k}`, title: names[k % names.length], picture: true, seen: k % 9 === 5, saved: k % 9 === 7, job: null, ...(a.source === 'pawchive' ? { posted: `12/${30 - n}`, author: k % 5 === 4 ? null : ['架空の星屑', '架空のとても長い名前の作者工房'][k % 2] } : {}) }; }) }]; }
    case 'site-seen': return say(`${a.ids.length} 件を確認済みにしました`);
    case 'save': return held.delete(a.ids[0]) ? [200, { message: '「架空の作者」は、新着の整理で 8 件中 7 件を消した作者です。保存を止めました（もう一度押すと保存します）', job: 'stopped' }] : [200, { message: 'PC に保存を頼みました', job: 'waiting' }];
    case 'jobs': { const off = a.offset ?? 0; return [200, { active: jobs, problems, paused, arrived: arrived.slice(off, off + 60), total: arrived.length, offset: off }]; }
    case 'cancel': jobs = jobs.filter((j) => j.id !== a.id); return say('保存を取りやめました');
    case 'forget': problems = problems.filter((j) => j.id !== a.id); return say('一覧から外しました');
    case 'retry': case 'retry-all': { const again = problems.filter((j) => (a.id ? j.id === a.id : j.state !== 'stopped')); jobs.push(...again.map((j) => ({ ...j, state: 'waiting', percent: -1, text: '待っています' }))); problems = problems.filter((j) => !again.includes(j)); return say('もう一度保存します'); }
    case 'pause': paused = paused.filter((x) => x.source !== a.source); if (a.on) paused.push({ source: a.source, name: sites.find((s) => s[0] === a.source)?.[1] ?? a.source, reason: null }); return say(a.on ? '保存を止めました' : '保存を再開しました');
    default: return [404, { error: 'not_found', message: 'その操作はありません' }];
  }
}

// ---------- Go の中でゲームを遊ぶ（ADR 0022）：WebSocket（/api/play/ws）。起動して 2.5 秒たつと窓が出て、絵が 1 秒ごとに変わり、音（小さな音）を送る ----------
const frames = [0, 1, 2].map((i) => fs.readFileSync(new URL(`./play/frame${i}.jpg`, import.meta.url)));
const sockets = new Set();
let playLocked = false, playFront = false;

/** 確かめる側が使う：届いた操作・つなぎを一度切る・ロック・窓を前に出せない */
export async function handlePlay(req, res, p, url, send) {
  if (p === '/api/mock/made') { for (let i = Number(url.searchParams.get('add')); i > 0; i--) made.unshift(madeWork(made.length, Date.now())); send(res, 200, { count: made.length }); return true; }
  if (p === '/api/mock/play-inputs') { send(res, 200, playInputs); return true; }
  if (p === '/api/mock/play-fail') { for (const s of sockets) s.destroy(); send(res, 200, { ok: true }); return true; }
  if (p === '/api/mock/play-lock') { playLocked = url.searchParams.get('on') === '1'; send(res, 200, { ok: true }); return true; }
  if (p === '/api/mock/play-front') { playFront = true; send(res, 200, { ok: true }); return true; }
  return false;
}

/** WebSocket の 1 つの枠（PC から送るものは隠さない） */
const wsFrame = (op, data) => {
  const len = data.length;
  const head = len < 126 ? Buffer.from([0x80 | op, len]) : len < 65536 ? Buffer.from([0x80 | op, 126, len >> 8, len & 255]) : (() => { const b = Buffer.alloc(10); b[0] = 0x80 | op; b[1] = 127; b.writeBigUInt64BE(BigInt(len), 2); return b; })();
  return Buffer.concat([head, data]);
};

export function handlePlayUpgrade(req, socket, allowed) {
  const url = new URL(req.url, 'http://x');
  if (url.pathname !== '/api/play/ws' || !allowed(req)) { socket.end('HTTP/1.1 401 Unauthorized\r\n\r\n'); return; }
  const id = url.searchParams.get('id') ?? '';
  const accept = crypto.createHash('sha1').update(req.headers['sec-websocket-key'] + '258EAFA5-E914-47DA-95CA-C5AB0DC85B11').digest('base64');
  socket.write(`HTTP/1.1 101 Switching Protocols\r\nUpgrade: websocket\r\nConnection: Upgrade\r\nSec-WebSocket-Accept: ${accept}\r\n\r\n`);
  sockets.add(socket);
  let buf = Buffer.alloc(0), audio = false, sent = 0, inFlight = 0, closed = false, startedAt = null, base = 0;
  const text = (o) => { if (!closed) socket.write(wsFrame(1, Buffer.from(JSON.stringify(o)))); };
  const bin = (b) => { if (!closed) socket.write(wsFrame(2, b)); };
  const windowUp = () => played.has(id) && Date.now() - played.get(id) >= 2500;
  const tick = setInterval(() => {
    if (!windowUp()) return;
    if (played.get(id) !== startedAt) { startedAt = played.get(id); base = sent; }   // 起動し直した：番号は増え続ける
    const seq = base + Math.floor((Date.now() - startedAt) / 1000) + 1;
    if (seq > sent && inFlight < 2) {
      sent = seq; inFlight++;
      const head = Buffer.alloc(5); head[0] = 1; head.writeInt32LE(seq, 1);
      bin(Buffer.concat([head, frames[seq % 3]]));
    }
    if (audio) {
      const pcm = Buffer.alloc(1 + 960 * 4); pcm[0] = 2;
      for (let i = 0; i < 960; i++) { const v = Math.round(Math.sin(i / 12) * 300); pcm.writeInt16LE(v, 1 + i * 4); pcm.writeInt16LE(v, 3 + i * 4); }
      bin(pcm);
    }
  }, 40);
  const state = () => text({ t: 'state', window: windowUp(), locked: playLocked, level: 0 });
  const stateTick = setInterval(state, 700);
  state();
  const handle = (m) => {
    if (m.t === 'hello') audio = !!m.audio;
    else if (m.t === 'audio') audio = !!m.on;
    else if (m.t === 'ack') inFlight = Math.max(0, inFlight - 1);
    else if (m.t === 'in') {
      playInputs.push(m);
      if (playFront) { playFront = false; text({ t: 'warn', code: 'front' }); }
    }
  };
  socket.on('data', (chunk) => {
    buf = Buffer.concat([buf, chunk]);
    while (buf.length >= 2) {
      const op = buf[0] & 15; let len = buf[1] & 127, at = 2;
      if (len === 126) { if (buf.length < 4) return; len = buf.readUInt16BE(2); at = 4; } else if (len === 127) { if (buf.length < 10) return; len = Number(buf.readBigUInt64BE(2)); at = 10; }
      if (buf.length < at + 4 + len) return;
      const mask = buf.subarray(at, at + 4), data = Buffer.from(buf.subarray(at + 4, at + 4 + len));
      for (let i = 0; i < data.length; i++) data[i] ^= mask[i % 4];
      buf = buf.subarray(at + 4 + len);
      if (op === 8) { socket.end(wsFrame(8, Buffer.alloc(0))); return; }
      if (op === 9) { socket.write(wsFrame(10, data)); continue; }
      if (op === 1) { try { handle(JSON.parse(data.toString('utf8'))); } catch { /* 読めない */ } }
    }
  });
  const end = () => { closed = true; clearInterval(tick); clearInterval(stateTick); sockets.delete(socket); };
  socket.on('close', end);
  socket.on('error', end);
}
