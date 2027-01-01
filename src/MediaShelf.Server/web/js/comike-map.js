// 即売会の配置図（2026-12-16。コミケ以外は、PC が場所の番号から描いた地図）。スマホでは広さが要るので、画面いっぱいに出す。PC の配置図（ComikeMapView）と同じデータ・同じ決まりで描く。
// - 指で動かす・2 本指かダブルタップで大きく・右下のボタンで 大きく／小さく／全体。机を押すと下にサークルの小さなカード、もう一度押すと詳しい画面
// - お気に入りは行きたさの色、作者別の人は緑。全体を見ているときは見つけられる大きさの丸、大きくすると机ごと塗って番号と a・b を書く
import { after, net, store } from './api.js';
import { comike, loadAll, loadMap, placeKey, placeOf, planOf, setPlan, venuePictures } from './comike-data.js';
import { planRoute as routeBy } from './comike-route.js';
import { closeResult, faceHtml, openResult } from './comike-result.js';
import { ALL_DAYS, V, bindPics, dayNow, dayText, doneHtml, hallShort, hallName, isPast, justSwapped, markHtml, noteHtml, remember, saidText, sayUndo } from './comike.js';
import { openVenue } from './comike-venue.js';
import { icon } from './icons.js';
import { esc, goBack, h, replaceHash, swallowNextClick } from './main.js';

const NUMBER = 0.56;        // 番号の文字（机の奥行きに対して）
const READABLE = 6.5;       // これより小さい番号は読めないので出さない（px）
const LARGEST = 64;         // いちばん大きくしたときの、机の奥行き（px）
const ROUTE = '#C4204A';    // 回る順の線（白の上で 5.6:1）
const RANK = { must: 3, want: 2, maybe: 1, extra: 0.5 };
const FONT = (px, weight = 700) => `${weight} ${px}px "Hiragino Sans", "Noto Sans JP", "Yu Gothic UI", sans-serif`;

let cur = null;
let shownDay = 1;           // 図は 1 日ずつ。一覧が「すべて」の日でも、図の日だけを替える
const kept = new Map();     // 回とホールごとの、前に見ていた所 { x, y, z }（詳しい画面から戻ったとき、同じ所を出す）

export function closeComikeMap() { cur?.close(); cur = null; }
/** 今出している地図（tools/go-mock/check.mjs で、並んだ順を見るため） */
export const openedMap = () => cur;
window.addEventListener('msgo:comike-undo', (e) => cur?.changed(e.detail));

function showDay(day) { shownDay = day; if (V.day !== ALL_DAYS) V.day = day; }

/** 配置図のあるホール（企業ブースにはない） */
const mapHalls = () => comike.board.halls.filter((x) => x.map !== false);

/** お気に入りがいちばん多い日・ホール（まだ回っていない分で比べ、どこも残っていなければ全部で） */
function busiest(ids, has) {
  const favs = comike.board.circles.filter((c) => c.mark);
  const most = (list) => ids.map((id) => [id, list.filter((c) => has(c, id)).length]).sort((a, b) => b[1] - a[1])[0];
  const left = most(favs.filter((c) => !c.visited));
  return (left[1] ? left : most(favs))[0];
}
/** 見ていたホールを覚える（サークルの場所をのぞいただけのときは覚えない）。一覧へ戻って開き直しても、同じホールから続ける */
const keepHall = (hall) => store.set('comike.mapHall', { event: comike.board.event, day: shownDay, hall });
function lastHall() {
  const last = store.get('comike.mapHall', null);
  return last?.event === comike.board.event && last.day === shownDay ? last.hall : null;
}

/** params：h（ホール）・c（場所を見せるサークル）・see=1（その画面から戻ったので、動かさない）・go=1（回る順の途中で開いたので、回っていたら次の所を選ぶ） */
export async function openComikeMap(params) {
  closeComikeMap();
  const id = Number(params.get('c')), hash = location.hash;
  // お気に入りでないサークルの場所は、「すべてのサークル」を読まないと分からない（遅ければ、待たずに図だけ出す）
  if (id && !comike.byId.has(id) && !comike.all) {
    await Promise.race([loadAll().catch(() => null), after(4000)]);
    if (location.hash !== hash) return;
  }
  const circle = comike.byId.get(id) ?? comike.all?.rows.find((x) => x.id === id) ?? null;
  const days = comike.board.days.map((d) => d.day), asked = Number(params.get('d'));
  showDay(circle?.day ?? (V.day !== ALL_DAYS ? V.day : days.includes(asked) ? asked : dayNow() ?? busiest(days, (c, day) => c.day === day)));
  const halls = mapHalls().map((x) => x.id);
  const hall = [circle?.hall, params.get('h'), V.hall, lastHall()].find((x) => halls.includes(x)) ?? busiest(halls, (c, id) => c.day === shownDay && c.hall === id);
  if (!circle) keepHall(hall);
  cur = new MapScreen(hall, circle, params.get('see') !== '1', params.get('go') === '1' && !!circle?.visited);
}

/** 場所の四角（a・b だけのサークルは、机の半分） */
function partOf(desk, side) {
  const [x, y, w, hh, , , stacked, reversed] = desk;
  if (side !== 'a' && side !== 'b') return [x, y, w, hh];
  const second = (side === 'b') !== !!reversed;
  return stacked ? [x, y + (second ? hh / 2 : 0), w, hh / 2] : [x + (second ? w / 2 : 0), y, w / 2, hh];
}
const cssColor = (name) => getComputedStyle(document.documentElement).getPropertyValue(name).trim();

/** 図を描く所（画面いっぱいの配置図と、詳しい画面の小さい地図で同じ） */
class MapDrawing {
  constructor(el, day, hall) {
    Object.assign(this, { hall, z: 1, x: 0, y: 0, map: null, sel: null, route: [], canvas: el.querySelector('canvas') });
    if (day) this.day = day;
    this.ctx = this.canvas.getContext('2d');
    this.color = Object.fromEntries([['must', '--must'], ['want', '--want'], ['maybe', '--maybe'], ['extra', '--extra'], ['known', '--green'], ['ink', '--ink'], ['ink2', '--ink2'], ['ink3', '--ink3'], ['white', '--white'], ['paper', '--paper'],
      ['structure', '--map-structure'], ['building', '--map-building'], ['line', '--map-line'], ['desk', '--map-desk'], ['wall', '--map-wall'], ['edge', '--map-edge'], ['wallEdge', '--map-wall-edge']].map(([k, v]) => [k, cssColor(v)]));
  }
  /** 描く広さを、置いた所に合わせる */
  measure(box) {
    this.W = box.clientWidth; this.H = box.clientHeight;
    this.dpr = Math.min(3, window.devicePixelRatio || 1);
    this.canvas.width = Math.round(this.W * this.dpr); this.canvas.height = Math.round(this.H * this.dpr);
  }
  /** その日・そのホールの、場所ごとのサークル */
  index() {
    this.at = new Map();
    const add = (c) => { if (c.day === this.day && c.hall === this.hall && !this.at.has(placeKey(c.place))) this.at.set(placeKey(c.place), c); };
    comike.board.circles.forEach(add);
    comike.all?.rows.forEach(add);
    this.marked = [...this.at.values()].filter((c) => c.mark || c.creator).sort((a, b) => (RANK[a.mark] ?? 0) - (RANK[b.mark] ?? 0));
    this.shapes = null;
  }
  /** その人の机を真ん中に、大きさを z にする。図にいなければ false */
  center(c, z) {
    const part = this.part(c);
    if (!part) return false;
    this.z = z; this.fitted = false;
    this.x = part[0] + part[2] / 2 - this.W / 2 / z; this.y = part[1] + part[3] / 2 - this.H / 2 / z;
    return true;
  }
  deskOf(place) {
    const p = placeOf(place);
    if (!p || !this.map) return [];
    const block = this.map.area ? p.area + p.block : p.block;
    return [this.map.desks.find((d) => d[5] === p.number && d[4] === block && !String(d[9]).includes(this.day)), p.side];
  }
  part(c) { const [desk, side] = this.deskOf(c.place); return desk ? partOf(desk, side) : null; }

  /** 机・柱などの形（日かホールが変わるまで使い回す） */
  build() {
    const { map } = this;
    const rings = (shapes) => { const p = new Path2D(); for (const s of shapes) for (const r of s) { if (r.length < 3) continue; r.forEach(([x, y], i) => (i ? p.lineTo(x, y) : p.moveTo(x, y))); p.closePath(); } return p; };
    const desks = map.desks.filter((d) => !String(d[9]).includes(this.day));
    const boxes = (list) => { const p = new Path2D(); for (const d of list) p.rect(d[0], d[1], d[2], d[3]); return p; };
    const blocks = new Set(desks.map((d) => d[4]));
    this.shapes = { desks, plain: boxes(desks.filter((d) => !d[8])), wall: boxes(desks.filter((d) => d[8])), buildings: rings(map.buildings), structures: rings(map.structures), pictures: (map.pictures ?? []).map(([tone, shape]) => [tone, rings([shape])]), labels: map.labels.filter((l) => blocks.has(l[3])) };
  }
  numberSize([, , w, hh, , , , , wall]) {
    const size = NUMBER * this.map.desk, short = Math.min(w, hh), long = Math.max(w, hh);
    return wall ? Math.min(size, 0.72 * short, 0.45 * long) : size;
  }
  draw() {
    const { ctx, map, dpr, W, H, z, color } = this;
    if (!W) return;
    ctx.setTransform(dpr, 0, 0, dpr, 0, 0);
    ctx.fillStyle = color.white;
    ctx.fillRect(0, 0, W, H);
    if (!map) return;
    if (!this.shapes) this.build();
    const { desks, plain, wall, buildings, structures, pictures, labels } = this.shapes;
    const X = (x) => (x - this.x) * z, Y = (y) => (y - this.y) * z;
    const seen = (x, y, w, hh, pad = 0) => X(x + w) > -pad && Y(y + hh) > -pad && X(x) < W + pad && Y(y) < H + pad;
    // 形（図の大きさのまま）
    ctx.setTransform(dpr * z, 0, 0, dpr * z, -this.x * z * dpr, -this.y * z * dpr);
    ctx.fillStyle = color.structure; ctx.fill(structures, 'evenodd');
    ctx.fillStyle = color.building; ctx.fill(buildings, 'evenodd');
    ctx.strokeStyle = color.line;
    for (const [w, points] of map.lines) { ctx.lineWidth = w; ctx.beginPath(); points.forEach(([x, y], i) => (i ? ctx.lineTo(x, y) : ctx.moveTo(x, y))); ctx.stroke(); }
    for (const [tone, shape] of pictures) { ctx.fillStyle = tone ? color.white : color.ink3; ctx.fill(shape, 'evenodd'); }   // 「Restroom」の文字や印（公式の地図から作ったとき）
    ctx.fillStyle = color.desk; ctx.fill(plain);
    ctx.fillStyle = color.wall; ctx.fill(wall);
    const edge = map.desk / 20;   // 枠の太さは、机の奥行き 20 のときに合わせてある
    ctx.strokeStyle = color.edge; ctx.lineWidth = 1.2 * edge; ctx.stroke(plain);
    ctx.strokeStyle = color.wallEdge; ctx.lineWidth = 2.4 * edge; ctx.stroke(wall);
    // 文字と印（画面の大きさで）
    ctx.setTransform(dpr, 0, 0, dpr, 0, 0);
    ctx.textAlign = 'center'; ctx.textBaseline = 'middle';
    const numbers = NUMBER * map.desk * z >= READABLE;
    if (numbers) {
      ctx.fillStyle = color.ink2;
      for (const d of desks) if (seen(d[0], d[1], d[2], d[3])) { ctx.font = FONT(this.numberSize(d) * z, 600); ctx.fillText(String(d[5]).padStart(2, '0'), X(d[0] + d[2] / 2), Y(d[1] + d[3] / 2) + 0.5); }
    }
    const taken = [], hit = (a, b) => a[0] < b[0] + b[2] && b[0] < a[0] + a[2] && a[1] < b[1] + b[3] && b[1] < a[1] + a[3];
    ctx.fillStyle = color.ink;
    for (const [x, y, size, text] of labels) {
      const px = Math.max(12, Math.min(48, Math.max(size, 0.9 * map.desk) * z)), box = [X(x) - px * 0.62, Y(y) - px * 0.62, px * 1.24, px * 1.24];
      if (!seen(x, y, 0, 0, px) || taken.some((t) => hit(t, box))) continue;   // 全体を見ているときは、重ならない分だけ
      ctx.font = FONT(px); ctx.fillText(text, X(x), Y(y));
      taken.push(box);
    }
    ctx.fillStyle = color.ink3;
    if (map.desk * z >= 5) for (const [x, y] of map.toilets) { ctx.font = FONT(Math.max(0.8 * map.desk * z, 10)); ctx.fillText('WC', X(x), Y(y)); }
    const tags = [];
    const named = [];
    this.drawRoute(X, Y);
    for (const c of this.marked) {
      const part = this.part(c);
      if (!part || !seen(...part, 12)) continue;
      ctx.globalAlpha = c.visited ? 0.35 : 1;   // 回ったところは薄く
      taken.push(this.mark(c, part, X, Y));
      ctx.globalAlpha = 1;
      if (!this.route.length && c !== this.sel && !numbers && (c.mark === 'must' || map.desk * z >= 9)) named.push([c, part]);
    }
    const part = this.sel && this.part(this.sel);
    if (part) {
      if (!this.sel.mark && !this.sel.creator) this.mark(this.sel, part, X, Y);
      ctx.strokeStyle = color.ink; ctx.lineWidth = 3;
      const r = Math.max(13, Math.hypot(part[2], part[3]) / 2 * z + 6);
      ctx.beginPath(); ctx.arc(X(part[0] + part[2] / 2), Y(part[1] + part[3] / 2), r, 0, Math.PI * 2); ctx.stroke();
      tags.push([X(part[0] + part[2] / 2) - r, Y(part[1] + part[3] / 2) - r, r * 2, r * 2]);
    }
    this.drawNumbers(X, Y);
    for (const [c, p] of named.reverse()) this.tag(this.map.area ? c.place : c.place.slice(1), p, X, Y, tags, taken, hit);
  }
  /** お気に入り・作者別の人の机。塗った範囲を返す */
  mark(c, part, X, Y) {
    const { ctx, z, color } = this;
    const kind = c.mark ?? (c.creator ? 'known' : 'plain');
    const fill = color[kind] ?? color.white, dark = ['must', 'extra', 'plain'].includes(kind), text = dark ? color.ink : color.white;
    const [x, y, w, hh] = [X(part[0]), Y(part[1]), part[2] * z, part[3] * z];
    ctx.fillStyle = fill;
    ctx.lineWidth = 1.5;
    if (Math.min(w, hh) < 9) {
      const r = kind === 'must' ? 7 : 5.5;
      ctx.strokeStyle = text;
      ctx.beginPath(); ctx.arc(x + w / 2, y + hh / 2, r, 0, Math.PI * 2); ctx.fill(); ctx.stroke();
      return [x + w / 2 - r, y + hh / 2 - r, r * 2, r * 2];
    }
    // 机の半分だけのサークルは、真ん中の番号が切れて見えるので、半分ずつに番号と a・b を書く
    const [desk, side] = this.deskOf(c.place);
    const number = (p, s, col) => {
      const size = Math.min(this.numberSize(desk) * z, p[2] * z / (s ? 2 : 1.4), p[3] * z * 0.8);
      if (size < READABLE) return;
      ctx.fillStyle = col; ctx.font = FONT(size);
      ctx.fillText(`${String(desk[5]).padStart(2, '0')}${s}`, X(p[0] + p[2] / 2), Y(p[1] + p[3] / 2) + 0.5);
    };
    if (side === 'a' || side === 'b') {
      const other = side === 'a' ? 'b' : 'a', o = this.at.get(placeKey(c.place).slice(0, -1) + other);
      if (!o?.mark && !o?.creator) {
        const p = partOf(desk, other);
        ctx.fillStyle = desk[8] ? color.wall : color.desk;
        ctx.fillRect(X(p[0]) + 0.5, Y(p[1]) + 0.5, p[2] * z - 1, p[3] * z - 1);
        number(p, other, color.ink2);
      }
    }
    ctx.fillStyle = fill; ctx.strokeStyle = color.ink;
    ctx.fillRect(x, y, w, hh); ctx.strokeRect(x, y, w, hh);
    number(part, side === 'ab' ? '' : side, text);
    return [x, y, w, hh];
  }
  /** 場所の札。右・左・上・下の空いている所に出し、ほかの札と重なるなら出さない */
  tag(text, part, X, Y, tags, taken, hit) {
    const { ctx, W, H, z, color } = this;
    ctx.font = FONT(13);
    const w = ctx.measureText(text).width + 12, hh = 20, gap = 9;
    const [l, t, r, b] = [X(part[0]), Y(part[1]), X(part[0] + part[2]), Y(part[1] + part[3])], [mx, my] = [(l + r) / 2, (t + b) / 2];
    const free = [[r + gap, my - hh / 2, w, hh], [l - gap - w, my - hh / 2, w, hh], [mx - w / 2, t - gap - hh, w, hh], [mx - w / 2, b + gap, w, hh]]
      .filter((p) => p[0] > 0 && p[1] > 0 && p[0] + w < W && p[1] + hh < H && !tags.some((x) => hit(x, p)))
      .map((p) => [taken.filter((x) => hit(x, p)).length, p]).sort((p, q) => p[0] - q[0])[0]?.[1];
    if (!free) return;
    ctx.fillStyle = color.ink;
    ctx.beginPath(); ctx.roundRect(...free, 5); ctx.fill();
    ctx.fillStyle = color.white;
    ctx.fillText(text, free[0] + w / 2, free[1] + hh / 2 + 0.5);
    tags.push(free);
  }
  drawRoute() { /* 小さい地図では出さない */ }
  drawNumbers() { /* 小さい地図では出さない */ }
}

/** 詳しい画面の地図：その人の机を真ん中に、まわりの机まで（動かさない。押すと配置図を開く）。図か場所がなければ、開くボタンだけにする */
export async function drawPlace(box, c) {
  const map = await loadMap(c.hall).catch(() => null);
  if (!box.isConnected) return;
  const d = Object.assign(new MapDrawing(box, c.day, c.hall), { map });
  if (!map || !d.part(c)) { box.classList.add('none'); return; }
  const draw = () => {
    if (!box.isConnected) { resize.disconnect(); return; }
    d.sel = comike.byId.get(c.id) ?? c;
    d.measure(box);
    d.index();
    d.center(c, 15 / map.desk);
    d.draw();
  };
  const resize = new ResizeObserver(draw);   // はじめの 1 回も、ここから来る
  resize.observe(box);
  if (!comike.all) loadAll().then((all) => { if (all) draw(); }).catch(() => { /* まわりの人が分からないだけ */ });
}

class MapScreen extends MapDrawing {
  constructor(hall, circle, zoomTo, goOn) {
    const el = h(`<div class="cmap" role="dialog" aria-label="配置図">
      <div class="cmap-top"><button class="icon-btn" data-act="close" aria-label="戻る">${icon.back()}</button>
        <div class="seg" role="group" aria-label="日"${comike.board.days.length < 2 ? ' hidden' : ''}>${comike.board.days.map((d) => `<button${isPast(d.day) ? ' class="past"' : ''} data-day="${d.day}" title="${esc(dayText(d.day))}">${d.day}日目</button>`).join('')}</div>
        <button class="chip cmap-venue" data-act="venue"${venuePictures().length ? '' : ' hidden'}>会場の地図</button>
        <p class="note cmap-about" hidden>場所の番号から描いた図です。本当の並びとは違います。</p></div>
      <div class="chips tight cmap-halls" role="group" aria-label="ホール"></div>
      <div class="cmap-stage"><canvas role="img"></canvas><p class="note cmap-note"></p>
        <div class="cmap-zoom"><button class="icon-btn" data-act="in" aria-label="大きく">${icon.plus(22)}</button><button class="icon-btn" data-act="out" aria-label="小さく">${icon.minus(22)}</button><button class="icon-btn" data-act="fit">全体</button></div>
        <div class="cmap-route" hidden><button class="chip" data-act="route">回る順</button><button class="chip" data-act="must">◎を先に</button><button class="chip" data-act="wide">広い通路</button></div></div>
      <div class="cmap-card" hidden></div></div>`);
    super(el, 0, hall);
    this.el = el;
    this.goOn = goOn;   // 詳しい画面で「回った」にして戻った：次の所を選ぶ
    this.event = comike.board.event;
    this.sel = circle;
    this.zoomTo = zoomTo && circle;
    document.body.append(el);
    this.stage = this.el.querySelector('.cmap-stage');
    this.note = this.el.querySelector('.cmap-note');
    this.card = this.el.querySelector('.cmap-card');
    this.card.addEventListener('click', (e) => {
      if (justSwapped()) { e.preventDefault(); return; }
      const hall = e.target.closest('[data-hall]')?.dataset.hall;
      if (hall) { this.toHall(hall); return; }
      if (e.target.closest('[data-act="first"]')) { if (planOf(this.orderKey)) this.byHand(this.sel.id, 0); else setPlan(this.firstKey, String(this.sel.id)); this.planRoute(); return; }
      const step = e.target.closest('[data-step]')?.dataset.step;
      if (step) { this.byHand(this.sel.id, this.route.findIndex((r) => r.id === this.sel.id) + Number(step)); this.planRoute(); return; }
      const spot = e.target.closest('[data-spot]')?.dataset.spot;
      if (spot !== undefined) { if (spot) setPlan(`${spot}:${shownDay}:${this.hall}`, this.spot.map((v) => Math.round(v * 10) / 10).join()); this.spot = null; this.planRoute(); return; }
      const off = e.target.closest('[data-off]')?.dataset.off;
      if (off) { setPlan(`${off}:${shownDay}:${this.hall}`, ''); this.spot = null; this.planRoute(); return; }
      if (e.target.closest('[data-act="next"]')) { this.select(this.next); return; }
      if (e.target.closest('[data-act="venue"]')) { openVenue(); return; }
      if (!e.target.closest('.cdone')) return;
      const c = comike.byId.get(this.sel.id) ?? this.sel, had = c.mark, was = !!c.visited;
      openResult(c, (undo) => {
        const now = comike.byId.get(c.id);
        if (cur !== this) return;
        const next = this.routing && now.visited && !was;
        if (next) this.planRoute(true); else this.changed(c.id);   // 回ったら、次の所を選ぶ
        if (next || !had !== !now.mark) sayUndo(saidText(c, had), c.id, undo);
      });
    });
    // ホールの間のメモは、書き終えたら PC にも入れる（PC の「1 日分」と同じ所）
    this.card.addEventListener('change', (e) => { const way = e.target.dataset?.way; if (way) setPlan(way, e.target.value.replace(/\s+/g, ' ').trim().slice(0, 200)); });
    const on = (act, fn) => this.el.querySelector(`[data-act="${act}"]`).addEventListener('click', fn);
    on('close', () => goBack('#/comike'));
    on('venue', openVenue);
    on('in', () => this.zoomBy(1.6));
    on('out', () => this.zoomBy(1 / 1.6));
    on('fit', () => { this.fit(); this.draw(); });
    on('route', () => { V.route = !V.route; remember(); this.planRoute(true); });
    // ◎を先に → ◎→○→△ → 近い順。自分で直した順があれば、自動の順に戻す
    on('must', () => { if (planOf(this.orderKey)) setPlan(this.orderKey, ''); else setPlan('must', { '': '3', 3: '0', 0: '' }[planOf('must')] ?? ''); this.planRoute(true); });
    on('wide', () => { setPlan('wide', planOf('wide') === '1' ? '' : '1'); this.planRoute(true); });
    this.el.querySelector('.seg').addEventListener('click', (e) => { const b = e.target.closest('[data-day]'); if (b) { showDay(Number(b.dataset.day)); remember(); keepHall(this.hall); this.index(); this.select(null); this.planRoute(true); } });
    this.el.querySelector('.cmap-halls').addEventListener('click', (e) => { const b = e.target.closest('[data-hall]'); if (b && b.dataset.hall !== this.hall) this.toHall(b.dataset.hall); });
    this.onKey = (e) => { if (e.key === 'Escape') goBack('#/comike'); };
    document.addEventListener('keydown', this.onKey);
    this.resize = new ResizeObserver(() => this.size());
    this.resize.observe(this.stage);
    this.gestures();
    bindPics(this.card);
    this.load();
  }

  /** 出している日（一覧の日とそろえる） */
  get day() { return shownDay; }
  toHall(hall) { this.keep(); this.hall = hall; this.sel = null; keepHall(hall); this.load(); }
  /** 印か「回った」を変えたサークルを選んで（この図にいれば）、図・数・回る順に出す */
  changed(id) {
    this.index();
    const c = comike.byId.get(id);
    if (c?.day === shownDay && c.hall === this.hall) this.sel = c;
    if (this.routing) this.planRoute(); else this.select(this.sel);
  }
  close() {
    closeResult();
    this.keep();
    this.resize.disconnect();
    document.removeEventListener('keydown', this.onKey);
    this.el.remove();
  }
  keep() { if (this.map) kept.set(`${this.event} ${this.hall}`, { x: this.x, y: this.y, z: this.z, fitted: this.fitted }); }

  /** ホールの配置図を読んで出す */
  async load() {
    const hall = this.hall;
    this.map = null;
    this.route = []; this.sorted = false;
    this.index();
    this.heads();
    this.el.querySelector('.cmap-halls [aria-pressed="true"]')?.scrollIntoView({ inline: 'nearest', block: 'nearest' });
    this.showCard();
    this.note.textContent = '読み込んでいます…';
    this.draw();
    let map = null, why = '';
    try { map = await loadMap(hall); } catch (e) { why = e.message; }
    if (cur !== this || this.hall !== hall) return;
    if (!map) { this.note.textContent = why || (net.canReadComike ? 'この回の配置図は PC にありません。PC の「イベント › 即売会」で、一覧を取ってください。' : 'この端末に配置図を保存していません。家の Wi-Fi で一度コミケモードを開くと、会場でも見られます。'); return; }
    this.note.textContent = '';
    this.map = map;
    this.el.querySelector('.cmap-about').hidden = !map.area;   // コミケ以外は、机の座標が配られていない
    this.shapes = null;
    this.size();
    const at = kept.get(`${this.event} ${hall}`);
    if (this.zoomTo) { this.showAt(this.sel, Math.max(30 / map.desk, this.fitZoom)); this.zoomTo = null; }
    else if (at) { Object.assign(this, at); if (this.fitted) this.fit(); }
    else this.fit();
    this.place();
    this.draw();
    this.planRoute(!this.sel || this.goOn);
    this.goOn = false;
    // お気に入りでない机も押せるように、すべてのサークルを裏で読む
    if (!comike.all) loadAll().then((all) => { if (all && cur === this) { this.index(); this.heads(); this.draw(); } }).catch(() => { /* お気に入りと作者別の人だけ押せる */ });
  }

  heads() {
    this.el.querySelectorAll('[data-day]').forEach((b) => b.setAttribute('aria-pressed', String(Number(b.dataset.day) === shownDay)));
    const count = (id) => comike.board.circles.filter((c) => c.day === shownDay && c.hall === id && (c.mark || c.creator)).length;
    this.el.querySelector('.cmap-halls').innerHTML = (mapHalls().length < 2 ? [] : mapHalls()).map((x) => `<button class="chip" data-hall="${x.id}" aria-pressed="${x.id === this.hall}">${esc(hallShort(x.id))}<span>${count(x.id)}</span></button>`).join('');
    this.canvas.setAttribute('aria-label', `${hallName(this.hall)}の配置図。${dayText(shownDay)}のお気に入りと作者別の人 ${this.marked.length} サークル`);
    const sel = this.sel && (comike.byId.get(this.sel.id) ?? this.sel);
    replaceHash(`#/comike/map?h=${this.hall}${V.day === ALL_DAYS ? `&d=${shownDay}` : ''}${sel ? `&c=${sel.id}&see=1${this.routing && sel.mark && !sel.visited ? '&go=1' : ''}` : ''}`);
  }

  // ---------- 回る順（2026-12-27。並べ方は comike-route.js） ----------
  /** 回る順を出しているか。コミケ以外の地図は、本当の並びではないので出さない */
  get routing() { return V.route && !!this.map && !this.map.area; }
  get firstKey() { return `first:${shownDay}:${this.hall}`; }
  get orderKey() { return `order:${shownDay}:${this.hall}`; }
  /** 始める所・終わる所（図の座標。なければ null） */
  point(name) { const p = planOf(`${name}:${shownDay}:${this.hall}`).split(',').map(Number); return p.length === 2 && p.every(Number.isFinite) ? p : null; }
  /** 回る順を、自分で直す：その人を to 番目へ（0 から）。直したら、その順を守る */
  byHand(id, to) {
    const ids = this.route.map((r) => r.id).filter((x) => x !== id);
    ids.splice(Math.max(0, Math.min(ids.length, to)), 0, id);
    setPlan(this.orderKey, ids.join(' '));
  }
  /** その日に置く机（道の計算を使い回せるよう、日ごとに同じ並びを返す） */
  rects() {
    this.byDay ??= new WeakMap();
    if (!this.byDay.has(this.map)) this.byDay.set(this.map, {});
    return (this.byDay.get(this.map)[shownDay] ??= this.map.desks.filter((d) => !String(d[9]).includes(shownDay)));
  }
  /** まだ回っていないお気に入りを、最後に回った所から近い順に並べ直す。pick なら、次に行く所を選ぶ */
  planRoute(pick = false) {
    const bar = this.el.querySelector('.cmap-route'), must = planOf('must'), manual = planOf(this.orderKey), wide = planOf('wide') === '1', turn = this.turn = (this.turn ?? 0) + 1;
    bar.hidden = !this.map || !!this.map.area;
    bar.classList.toggle('on', this.routing);
    bar.querySelector('[data-act="route"]').setAttribute('aria-pressed', String(this.routing));
    const order = bar.querySelector('[data-act="must"]');
    order.textContent = manual ? '自動の順に戻す' : must === '0' ? '近い順' : must === '3' ? '◎→○→△' : '◎を先に';
    order.setAttribute('aria-pressed', String(!manual && must !== '0'));
    bar.querySelector('[data-act="wide"]').setAttribute('aria-pressed', String(wide));
    if (!this.routing) { this.route = []; this.last = this.spot = null; this.showCard(); this.size(); return; }
    setTimeout(() => {   // 押したボタンの色を先に描く
      if (cur !== this || this.turn !== turn || !this.map) return;
      const favs = this.marked.map((c) => comike.byId.get(c.id) ?? c).filter((c) => c.mark && this.part(c));
      const last = favs.filter((c) => c.visited).sort((a, b) => b.visited - a.visited)[0];
      const start = this.point('start'), goal = this.point('goal'), spot = (p) => (p ? [...p, 0, 0] : null);   // 1 つ回ったら、始める所より、最後に回った所から
      const found = routeBy(this.map, this.rects(), favs.filter((c) => !c.visited).map((c) => ({ id: c.id, rect: this.part(c), rank: { must: 3, want: 2 }[c.mark] ?? 1 })),
        { from: last ? this.part(last) : spot(start), goal: spot(goal), first: Number(planOf(this.firstKey)) || null, order: must === '0' ? 'near' : must === '3' ? 'mark' : 'must', wide, manual: manual ? manual.split(' ').map(Number) : null });
      this.route = found.legs; this.last = found.goal;
      this.sorted = true;
      if (pick) this.sel = comike.byId.get(this.route[0]?.id) ?? null;
      this.select(this.sel);
    }, 30);
  }
  /** 回る順の線と番号。次に行く所までを濃く */
  drawRoute(X, Y) {
    const { ctx } = this, next = this.route[0]?.path.length > 1 ? 0 : 1;
    ctx.strokeStyle = ROUTE; ctx.lineCap = ctx.lineJoin = 'round';
    const legs = this.last ? [...this.route, this.last] : this.route;
    for (let i = legs.length - 1; i >= 0; i--) {
      const { path } = legs[i];
      if (path.length < 2) continue;
      ctx.globalAlpha = i === next ? 1 : 0.45; ctx.lineWidth = i === next ? 5 : 3;
      ctx.beginPath(); path.forEach(([x, y], k) => (k ? ctx.lineTo(X(x), Y(y)) : ctx.moveTo(X(x), Y(y)))); ctx.stroke();
    }
    ctx.globalAlpha = 1; ctx.lineCap = 'butt'; ctx.lineJoin = 'miter';
  }
  drawNumbers(X, Y) {
    const { ctx } = this;
    if (this.routing) for (const [name, text] of [['start', '始'], ['goal', '終']]) {
      const p = this.point(name);
      if (!p) continue;
      ctx.beginPath(); ctx.roundRect(X(p[0]) - 12, Y(p[1]) - 12, 24, 24, 6);
      ctx.fillStyle = ROUTE; ctx.fill(); ctx.strokeStyle = '#FFFFFF'; ctx.lineWidth = 1.5; ctx.stroke();
      ctx.fillStyle = '#FFFFFF'; ctx.font = FONT(13); ctx.fillText(text, X(p[0]), Y(p[1]) + 0.5);
    }
    if (this.spot) { ctx.beginPath(); ctx.arc(X(this.spot[0]), Y(this.spot[1]), 9, 0, Math.PI * 2); ctx.strokeStyle = ROUTE; ctx.lineWidth = 3; ctx.stroke(); }
    for (let i = this.route.length - 1; i >= 0; i--) {
      const c = comike.byId.get(this.route[i].id), p = c && this.part(c);
      if (!p) continue;
      const [x, y] = [X(p[0] + p[2] / 2), Y(p[1] + p[3] / 2)];
      ctx.beginPath(); ctx.arc(x, y, 11, 0, Math.PI * 2);
      ctx.fillStyle = i ? '#15181F' : ROUTE; ctx.fill();
      ctx.strokeStyle = '#FFFFFF'; ctx.lineWidth = 1.5; ctx.stroke();
      ctx.fillStyle = '#FFFFFF'; ctx.font = FONT(13); ctx.fillText(String(i + 1), x, y + 0.5);
    }
  }
  /** 回る順で、次に行くサークル */
  get next() { return this.routing ? comike.byId.get(this.route[0]?.id) ?? null : null; }
  far(i) { const { meters } = this.route[i]; return meters === null ? '' : `約 ${Math.max(5, Math.round(meters / 5) * 5)} m`; }
  /** 下のカードの上に出す、回る順での番号と長さ。回る順にない人なら、次に行く所へ戻るボタン */
  stepHtml(c) {
    const i = this.route.findIndex((r) => r.id === c.id);
    if (i < 0) return this.next ? `<div class="cstep"><span class="note">${c.visited ? '回りました' : c.mark ? '' : 'お気に入りではありません'}</span><button class="chip" data-act="next">次の ${esc(this.next.place)} へ</button></div>` : '';
    const m = this.far(i), far = m && i ? `前の所から${m}` : m;
    const length = this.route.reduce((n, r) => n + (r.meters ?? 0), 0) + (this.last?.meters ?? 0);
    return `<div class="cstep"><b>${i ? `${i + 1} 番目` : '次はここ'}</b><span class="note">${far}</span>${i ? `<button class="chip" data-step="-1" aria-label="1 つ先に回る">↑</button>${i < this.route.length - 1 ? '<button class="chip" data-step="1" aria-label="1 つあとに回る">↓</button>' : ''}<button class="chip" data-act="first">次はここへ</button>` : `<span class="note left">あと ${this.route.length} か所${length ? `・約 ${length.toLocaleString()} m` : ''}</span>`}</div>`;
  }
  /** 地図の何もない所を長押しした：始める所・終わる所を決める */
  spotCard() {
    const off = [['start', '始める所'], ['goal', '終わる所']].filter(([name]) => this.point(name));
    return `<div class="cstep over"><b>この場所</b><div class="chips tight"><button class="chip" data-spot="start">ここから始める</button><button class="chip" data-spot="goal">ここで終わる</button>${off.map(([name, text]) => `<button class="chip" data-off="${name}">${text}を消す</button>`).join('')}<button class="chip" data-spot="">やめる</button></div></div>`;
  }
  /** まだ残っているホール：自分で決めた順（PC の「1 日分」）→ 今と同じ棟 → ほかの棟 */
  hallsLeft() {
    const order = planOf(`halls:${shownDay}`).split(' '), at = (id) => (order.includes(id) ? order.indexOf(id) : order.length), building = (id) => /^[a-z]*/.exec(id)[0], far = (id) => Number(building(id) !== building(this.hall));
    return mapHalls().map((x) => [x.id, comike.board.circles.filter((c) => c.mark && !c.visited && c.day === shownDay && c.hall === x.id).length])
      .filter(([id, n]) => n && id !== this.hall).sort(([a], [b]) => at(a) - at(b) || far(a) - far(b));
  }
  /** このホールを回り終わったら、まだ残っているホールへ。次のホールへの通り方のメモを、ここで見て、書ける */
  doneCard() {
    const left = this.hallsLeft(), some = this.marked.some((c) => c.mark), next = left[0]?.[0], way = `way:${this.hall}:${next}`;
    return `<div class="cstep over"><b>${some ? 'このホールは回り終わりました' : 'このホールに、お気に入りはありません'}</b>${left.length ? `<div class="chips tight">${left.map(([id, n]) => `<button class="chip" data-hall="${id}">${esc(hallShort(id))}へ<span>${n}</span></button>`).join('')}${venuePictures().length ? '<button class="chip" data-act="venue">会場の地図</button>' : ''}</div>
      <label class="cway"><span>${esc(hallShort(this.hall))} → ${esc(hallShort(next))}</span><input type="text" data-way="${way}" maxlength="200" value="${esc(planOf(way))}" placeholder="通り方のメモ（この向きだけ）" enterkeyhint="done"></label>` : ''}</div>`;
  }

  // ---------- 大きさと場所 ----------
  size() {
    this.measure(this.stage);
    if (!this.map) return;
    if (this.fitted) this.fit(); else this.place();
    this.draw();
  }
  get fitZoom() { const [, , w, hh] = this.map.view; return Math.min(this.W / w, this.H / hh); }
  fit() {
    if (!this.map) return;
    const [x, y, w, hh] = this.map.view;
    this.z = this.fitZoom; this.fitted = true;
    this.x = x + w / 2 - this.W / 2 / this.z; this.y = y + hh / 2 - this.H / 2 / this.z;
    this.place();
  }
  /** はみ出しすぎないように直す（図が画面より小さい向きは真ん中、大きい向きは端から 3 割まで） */
  place() {
    const [vx, vy, vw, vh] = this.map.view;
    const keep = (at, start, length, win) => (length <= win ? start - (win - length) / 2 : Math.max(start - win * 0.3, Math.min(start + length - win * 0.7, at)));
    this.x = keep(this.x, vx, vw, this.W / this.z); this.y = keep(this.y, vy, vh, this.H / this.z);
  }
  /** 画面の (px, py) にある所を (cx, cy) に置いて、大きさを z にする */
  zoomAt(px, py, z, cx = px, cy = py) {
    const mx = this.x + px / this.z, my = this.y + py / this.z;
    this.z = Math.max(this.fitZoom, Math.min(Math.max(this.fitZoom, LARGEST / this.map.desk), z));
    this.fitted = this.z <= this.fitZoom * 1.001;
    this.x = mx - cx / this.z; this.y = my - cy / this.z;
    this.place();
    this.ask();
  }
  /** ボタンで大きくする・小さくする。大きくするときは、選んだ机か真ん中にいちばん近い印を、真ん中へ寄せていく（西館のように真ん中が空いているホールで、何もない所が大きくならないように） */
  zoomBy(f) {
    if (!this.map) return;
    let to = [this.W / 2, this.H / 2], far = Infinity;
    if (f > 1) {
      for (const c of this.sel ? [this.sel] : this.marked) {
        const p = this.part(c);
        if (!p) continue;
        const x = (p[0] + p[2] / 2 - this.x) * this.z, y = (p[1] + p[3] / 2 - this.y) * this.z, d = Math.hypot(x - this.W / 2, y - this.H / 2);
        if (d < far && x > 0 && y > 0 && x < this.W && y < this.H) { far = d; to = [x, y]; }
      }
    }
    this.zoomAt(...to, this.z * f, (to[0] + this.W / 2) / 2, (to[1] + this.H / 2) / 2);
  }
  showAt(c, z) { if (this.center(c, z)) this.place(); }

  // ---------- 描く ----------
  ask() { if (!this.frame) this.frame = requestAnimationFrame(() => { this.frame = 0; if (cur === this) this.draw(); }); }
  // ---------- 押した机 ----------
  circleAt(px, py) {
    const { map, z } = this;
    const mx = this.x + px / z, my = this.y + py / z;
    // 指は机より太い：机が小さいうちは、近くの印を先に拾う
    const reach = map.desk * z < 18 ? 22 : 8;
    let best = null, far = reach;
    for (const c of this.marked) {
      const p = this.part(c);
      if (!p) continue;
      const dx = Math.max(p[0] - mx, 0, mx - p[0] - p[2]) * z, dy = Math.max(p[1] - my, 0, my - p[1] - p[3]) * z, d = Math.hypot(dx, dy);
      if (d < far) { far = d; best = c; }
    }
    if (best && (map.desk * z < 18 || far === 0)) return best;
    const desk = this.shapes.desks.find(([x, y, w, hh]) => mx >= x && my >= y && mx <= x + w && my <= y + hh);
    if (!desk) return best;
    const area = this.map.area ? '' : this.at.keys().next().value?.[0] ?? '', name = `${area}${desk[4]}${String(desk[5]).padStart(2, '0')}`;
    const a = partOf(desk, 'a'), inA = mx >= a[0] && my >= a[1] && mx <= a[0] + a[2] && my <= a[1] + a[3];
    return this.at.get(`${name}ab`) ?? this.at.get(name + (inA ? 'a' : 'b')) ?? this.at.get(name) ?? null;
  }
  select(c) {
    this.sel = c; this.spot = null;
    this.heads();
    this.showCard();
    this.size();
    this.reveal();
  }
  /** 下に出たカードや端に隠れないよう、選んだ机が見える所まで動かす */
  reveal() {
    const p = this.sel && this.part(this.sel);
    if (!p) return;
    const x = (p[0] + p[2] / 2 - this.x) * this.z, y = (p[1] + p[3] / 2 - this.y) * this.z;
    const dx = x - Math.max(28, Math.min(this.W - 28, x)), dy = y - Math.max(28, Math.min(this.H - 28, y));
    if (!dx && !dy) return;
    this.x += dx / this.z; this.y += dy / this.z;
    this.ask();
  }
  showCard() {
    const c = this.sel && (comike.byId.get(this.sel.id) ?? this.sel), { next } = this;
    if (this.spot) { this.card.hidden = false; this.card.innerHTML = this.spotCard(); return; }
    const ended = !c && this.routing && this.sorted && !this.route.length;
    this.card.hidden = !c && !ended && !next;
    if (!c) {
      this.card.innerHTML = ended ? this.doneCard() : next ? `<button class="cstep cnext" data-act="next"><b>次は ${esc(next.place)}</b><span class="note ellipsis">${esc(next.name)}</span><span class="note left">${this.far(0)}</span></button>` : '';
      return;
    }
    this.card.innerHTML = `${this.stepHtml(c)}<div class="ccard${c.visited ? ' done' : ''}"><a class="crow" href="#/comike/${c.id}">${faceHtml(c)}<span class="grow"><span class="cplace">${markHtml(c)}${esc(c.place)}</span><span class="cname ellipsis">${esc(c.name)}</span>
      ${noteHtml(c)}</span>${icon.chevron(20)}</a>${doneHtml(c)}</div>`;
  }

  // ---------- 指とマウス ----------
  gestures() {
    const el = this.canvas, pts = new Map();
    let start = null, pinch = null, moved = false, tap = null, speed = [0, 0], last = null, hold = 0;
    const press = (p) => {   // 何もない所の長押し。回る順を出しているときだけ
      if (!this.routing || moved || pts.size !== 1 || this.circleAt(...p)) return;
      start = tap = null;
      swallowNextClick();
      this.sel = null; this.spot = [this.x + p[0] / this.z, this.y + p[1] / this.z];
      navigator.vibrate?.(10);
      this.showCard(); this.size();
    };
    const at = (e) => { const r = el.getBoundingClientRect(); return [e.clientX - r.left, e.clientY - r.top]; };
    el.addEventListener('pointerdown', (e) => {
      if (!this.map || e.button > 0) return;
      el.setPointerCapture(e.pointerId);
      cancelAnimationFrame(this.glide);
      pts.set(e.pointerId, at(e));
      clearTimeout(hold);
      if (pts.size === 1) { start = { p: at(e), x: this.x, y: this.y }; moved = false; speed = [0, 0]; last = [...at(e), performance.now()]; hold = setTimeout(press, 550, at(e)); }
      else if (pts.size === 2) { const [a, b] = [...pts.values()]; pinch = { d: Math.hypot(a[0] - b[0], a[1] - b[1]), z: this.z, mid: [(a[0] + b[0]) / 2, (a[1] + b[1]) / 2] }; moved = true; }
    });
    el.addEventListener('pointermove', (e) => {
      if (!pts.has(e.pointerId)) return;
      const p = at(e);
      pts.set(e.pointerId, p);
      if (pinch && pts.size === 2) {
        const [a, b] = [...pts.values()], mid = [(a[0] + b[0]) / 2, (a[1] + b[1]) / 2];
        this.x -= (mid[0] - pinch.mid[0]) / this.z; this.y -= (mid[1] - pinch.mid[1]) / this.z;
        pinch.mid = mid;
        this.zoomAt(mid[0], mid[1], pinch.z * Math.hypot(a[0] - b[0], a[1] - b[1]) / pinch.d);
        return;
      }
      if (!start || pts.size > 1) return;   // 3 本目の指や手のひらが触れた
      const dx = p[0] - start.p[0], dy = p[1] - start.p[1];
      if (!moved && Math.hypot(dx, dy) < 8) return;
      moved = true; clearTimeout(hold);
      this.fitted = false;
      this.x = start.x - dx / this.z; this.y = start.y - dy / this.z;
      this.place();
      const now = performance.now(), dt = Math.max(1, now - last[2]);
      speed = [(p[0] - last[0]) / dt * 0.6 + speed[0] * 0.4, (p[1] - last[1]) / dt * 0.6 + speed[1] * 0.4];
      last = [...p, now];
      this.ask();
    });
    const up = (e) => {
      if (!pts.delete(e.pointerId)) return;
      clearTimeout(hold);
      if (pts.size > 1) { pinch = null; const [a, b] = [...pts.values()]; pinch = { d: Math.hypot(a[0] - b[0], a[1] - b[1]), z: this.z, mid: [(a[0] + b[0]) / 2, (a[1] + b[1]) / 2] }; return; }
      if (pts.size) { // 2 本指から 1 本になった：残った指から動かし直す
        pinch = null;
        const p = [...pts.values()][0];
        start = { p, x: this.x, y: this.y }; last = [...p, performance.now()]; speed = [0, 0];
        return;
      }
      pinch = null;
      if (!start || e.type === 'pointercancel') { start = null; return; }
      start = null;
      if (moved) { if (performance.now() - last[2] < 60) this.slide(speed); return; }
      const p = at(e), now = performance.now();
      if (tap && now - tap.t < 300 && Math.hypot(p[0] - tap.p[0], p[1] - tap.p[1]) < 30) { tap = null; this.zoomAt(p[0], p[1], this.z * 2.4); return; }
      tap = { p, t: now };
      swallowNextClick();   // 下のほうを押すと、指の下に出たカードまで押される
      this.select(this.circleAt(...p));
    };
    el.addEventListener('pointerup', up);
    el.addEventListener('pointercancel', up);
    el.addEventListener('wheel', (e) => { if (!this.map) return; e.preventDefault(); this.zoomAt(...at(e), this.z * (e.deltaY > 0 ? 0.8 : 1.25)); }, { passive: false });
  }
  /** 指を離したあと、少しすべらせる */
  slide([vx, vy]) {
    if (Math.hypot(vx, vy) < 0.15 || window.matchMedia('(prefers-reduced-motion: reduce)').matches) return;
    let t = performance.now();
    const run = (now) => {
      if (cur !== this) return;
      const dt = Math.min(40, now - t);
      t = now;
      this.x -= vx * dt / this.z; this.y -= vy * dt / this.z;
      const k = Math.exp(-dt / 180);
      vx *= k; vy *= k;
      this.place(); this.draw();
      if (Math.hypot(vx, vy) > 0.02) this.glide = requestAnimationFrame(run);
    };
    this.glide = requestAnimationFrame(run);
  }
}
