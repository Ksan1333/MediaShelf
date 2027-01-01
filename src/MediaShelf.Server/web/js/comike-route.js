// 即売会の「回る順」（2026-12-27 ユーザー希望。とれはんっ！のルート案内を参考に。2027-01-01 に、始める所・終わる所・並べ方・広い通路・自分で直した順を足した）。
// 1 つのホールの中で、まだ回っていない所を並べ、通路を通る線を出す。
// PC の Collecting/ComikeRoute.cs と同じ決まり（直すときは両方。tools/go-mock/check.mjs と ComikeRouteTests.cs が同じ図で確かめる）。混雑・通行止めは分からないので、目安
// - 図を升目に分け、机と壁をふさぐ。机の列の短い切れ目（サークルの人の出入り口）もふさぐ。列と列の間は通路なので、狭くてもふさがない
// - 歩く長さは縦と横だけで数える。並べ方は、いちばん近い所へ進んでから、入れ替えて短くなる所を直す

/** 升目の大きさと、ふさぐ切れ目（どちらも机の奥行きの何倍か） */
const CELL = 0.5, GAP = 1.6;
/** 公式の地図から作った図（1 m の長さが分かる）では、メートルで決める。「広い通路」は、幅 4 m から。狭い所は、2 倍の長さとみなす */
const CELL_METERS = 0.45, GAP_METERS = 1, WIDE_METERS = 4, NARROW = 2;
const DIRS = [[1, 0], [-1, 0], [0, 1], [0, -1]];

/** 歩ける所。rects は、その日に置く机 [x, y, 幅, 高さ, …, 6 番目に「上下に並ぶ」]（loadMap の desks のまま） */
export function walkway(map, rects) {
  const cell = map.meter ? map.meter * CELL_METERS : map.desk * CELL, margin = 6;
  const [x0, y0] = [map.view[0] - margin * cell, map.view[1] - margin * cell];
  const w = Math.ceil(map.view[2] / cell) + margin * 2, h = Math.ceil(map.view[3] / cell) + margin * 2;
  const desks = new Uint8Array(w * h);
  const at = (v, from, most) => Math.max(0, Math.min(most - 1, Math.floor((v - from) / cell)));
  for (const [x, y, rw, rh, , , stacked] of rects) {
    const right = at(x + rw - cell * 0.01, x0, w), bottom = at(y + rh - cell * 0.01, y0, h);
    for (let j = at(y, y0, h); j <= bottom; j++) for (let i = at(x, x0, w); i <= right; i++) desks[j * w + i] = stacked ? 1 : 2;   // 1 は列が上下、2 は左右
  }
  const blocked = desks.slice(), most = Math.floor(map.meter ? GAP_METERS / CELL_METERS : GAP / CELL);
  const close = (from, step, count, kind) => {
    let last = -1;
    for (let k = 0; k < count; k++) {
      if (desks[from + k * step] !== kind) { if (desks[from + k * step]) last = -1; continue; }
      if (last >= 0 && k - last - 1 <= most) for (let g = last + 1; g < k; g++) blocked[from + g * step] = 1;
      last = k;
    }
  };
  for (let j = 0; j < h; j++) close(j * w, 1, w, 2);
  for (let i = 0; i < w; i++) close(i, w, h, 1);
  // 壁・柱（輪の中と、輪の線の上）
  for (const rings of [...(map.buildings ?? []), ...(map.structures ?? [])]) fill(rings);
  return { cell, x0, y0, w, h, blocked };

  function fill(rings) {
    for (let j = 0; j < h; j++) {
      const y = y0 + (j + 0.5) * cell, cuts = [];
      for (const ring of rings) for (let k = 0; k < ring.length; k++) {
        const [ax, ay] = ring[k], [bx, by] = ring[(k + 1) % ring.length];
        if ((ay <= y) !== (by <= y)) cuts.push(ax + (y - ay) / (by - ay) * (bx - ax));
      }
      cuts.sort((a, b) => a - b);
      for (let k = 0; k + 1 < cuts.length; k += 2) for (let i = at(cuts[k], x0, w); i <= at(cuts[k + 1], x0, w); i++) blocked[j * w + i] = 1;
    }
  }
}

/** 机の前（いちばん近い、歩ける升） */
export function frontOf(way, [x, y, w, h]) {
  const cx = (x + w / 2 - way.x0) / way.cell - 0.5, cy = (y + h / 2 - way.y0) / way.cell - 0.5;
  const ci = Math.round(cx), cj = Math.round(cy);
  let best = -1, far = Infinity;
  for (let r = 0; r <= Math.max(way.w, way.h) && r - 1 <= far; r++) {
    for (let j = cj - r; j <= cj + r; j++) for (let i = ci - r; i <= ci + r; i++) {
      if (Math.max(Math.abs(i - ci), Math.abs(j - cj)) !== r || i < 0 || j < 0 || i >= way.w || j >= way.h || way.blocked[j * way.w + i]) continue;
      const d = Math.hypot(i - cx, j - cy);
      if (d < far - 1e-9) { far = d; best = j * way.w + i; }
    }
  }
  return best;
}

/** 1 つの升から全部の升への歩数（行けない所は -1） */
export function stepsFrom(way, start) {
  const { w, h, blocked } = way, steps = new Int32Array(w * h).fill(-1), queue = new Int32Array(w * h);
  let head = 0, tail = 0;
  steps[start] = 0; queue[tail++] = start;
  while (head < tail) {
    const c = queue[head++], i = c % w, j = (c - i) / w;
    for (const [dx, dy] of DIRS) {
      const ni = i + dx, nj = j + dy, n = nj * w + ni;
      if (ni < 0 || nj < 0 || ni >= w || nj >= h || blocked[n] || steps[n] >= 0) continue;
      steps[n] = steps[c] + 1; queue[tail++] = n;
    }
  }
  return steps;
}

/** 升ごとの重さ：広い通路は 1、狭い所は 2（幅は、その升から横に続く長さと縦に続く長さの、短いほう） */
export function weights({ w, h, blocked }, wide) {
  const across = new Int32Array(w * h), down = new Int32Array(w * h);
  const runs = (from, step, count, out) => { for (let k = 0; k < count;) { if (blocked[from + k * step]) { k++; continue; } let end = k; while (end < count && !blocked[from + end * step]) end++; for (let i = k; i < end; i++) out[from + i * step] = end - k; k = end; } };
  for (let j = 0; j < h; j++) runs(j * w, 1, w, across);
  for (let i = 0; i < w; i++) runs(i, w, h, down);
  return across.map((a, c) => (Math.min(a, down[c]) >= wide ? 1 : NARROW));
}

/** 1 つの升から全部の升への、重さの合計（入る升の重さを足していく。行けない所は -1） */
export function weighedFrom({ w, h, blocked }, weight, start) {
  const far = new Int32Array(w * h).fill(-1), done = new Uint8Array(w * h), rings = Array.from({ length: NARROW + 1 }, () => []);
  far[start] = 0; rings[0].push(start);
  for (let d = 0, empty = 0; empty <= NARROW; d++) {
    const ring = rings[d % rings.length];
    empty = ring.length ? 0 : empty + 1;
    rings[d % rings.length] = [];
    for (const c of ring) {
      if (done[c] || far[c] !== d) continue;
      done[c] = 1;
      const i = c % w, j = (c - i) / w;
      for (const [dx, dy] of DIRS) {
        const ni = i + dx, nj = j + dy, n = nj * w + ni;
        if (ni < 0 || nj < 0 || ni >= w || nj >= h || blocked[n] || done[n]) continue;
        const sum = d + weight[n];
        if (far[n] < 0 || sum < far[n]) { far[n] = sum; rings[sum % rings.length].push(n); }
      }
    }
  }
  return far;
}

/** steps の元へ、なるべくまっすぐ戻る道の曲がり角（図の座標。goal から元へ）。weight は、重さを付けて測ったとき */
export function pathBack(way, steps, goal, weight = null) {
  const { w } = way, point = (c) => [way.x0 + (c % w + 0.5) * way.cell, way.y0 + (Math.floor(c / w) + 0.5) * way.cell];
  const points = [point(goal)];
  let c = goal, dir = -1;
  while (steps[c] > 0) {
    const ok = (k) => { const i = c % w + DIRS[k][0], n = c + DIRS[k][0] + DIRS[k][1] * w; return i >= 0 && i < w && n >= 0 && n < steps.length && steps[n] === steps[c] - (weight ? weight[c] : 1) && !way.blocked[n]; };
    const next = dir >= 0 && ok(dir) ? dir : [0, 1, 2, 3].find(ok);
    if (next !== dir && dir >= 0) points.push(point(c));
    dir = next;
    c += DIRS[dir][0] + DIRS[dir][1] * w;
  }
  points.push(point(c));
  return points;
}

/** 前に測った分（同じ机の並びなら使い回す。1 つ回るたびに全部を測り直すと、スマホでは待たされる） */
const measured = new WeakMap();
function measure(map, rects, wide) {
  if (!measured.has(rects)) measured.set(rects, { way: walkway(map, rects), steps: new Map(), weighed: new Map() });
  const m = measured.get(rects), kept = wide ? m.weighed : m.steps;
  if (wide) m.weight ??= weights(m.way, WIDE_METERS / (m.way.cell * metersOf(map, rects)));
  return { way: m.way, weight: wide ? m.weight : null, from: (node) => { if (!kept.has(node)) kept.set(node, wide ? weighedFrom(m.way, m.weight, node) : stepsFrom(m.way, node)); return kept.get(node); } };
}
/** 図の 1 の長さが何 m か（分からない図では、机の長いほうが 1.8 m） */
const metersOf = (map, rects) => (map.meter ? 1 / map.meter : 1.8 / Math.max(rects[0][2], rects[0][3]));

/** 並べ方：far[a][b] は長さ（どちら向きも同じ）、from は先頭に置く番号（-1 なら、全体が短くなる所から）、end は最後に行く所（-1 なら、決めない）。from も入れて返す */
export function bestOrder(far, items, from = -1, end = -1) {
  if (from >= 0) return shorten(far, nearest(far, items, from), end);
  // はじめの所を全部試し、短かった 4 つだけを直して比べる
  const tries = items.map((s) => nearest(far, items.filter((x) => x !== s), s)).map((order, i) => ({ order, i, length: lengthOf(far, order, end) }));
  let best = [], least = Infinity;
  for (const t of tries.sort((a, b) => a.length - b.length || a.i - b.i).slice(0, 4)) {
    const order = shorten(far, t.order, end), length = lengthOf(far, order, end);
    if (length < least) { least = length; best = order; }
  }
  return best;
}
/** いちばん近い所へ進んでいく */
function nearest(far, items, from) {
  const order = [from], rest = [...items];
  while (rest.length) {
    const row = far[order.at(-1)];
    let k = 0;
    for (let n = 1; n < rest.length; n++) if (row[rest[n]] < row[rest[k]]) k = n;
    order.push(rest.splice(k, 1)[0]);
  }
  return order;
}
/** 先頭はそのままで、間をひっくり返すか 1 つを移して、短くなるあいだ直す */
function shorten(far, order, end) {
  const n = order.length, to = (x, b) => (b < n ? far[x][order[b]] : end >= 0 ? far[x][end] : 0), gap = (a, b) => to(order[a], b);
  for (let round = 0, better = true; better && round < 50; round++) {
    better = false;
    for (let a = 1; a < n - (end >= 0 ? 0 : 1); a++) for (let b = a + 1; b < n; b++) {
      const cut = gap(a - 1, a) + gap(b, b + 1), join = far[order[a - 1]][order[b]] + to(order[a], b + 1);
      if (join < cut) { for (let i = a, j = b; i < j; i++, j--) [order[i], order[j]] = [order[j], order[i]]; better = true; }
    }
    for (let a = 1; a < n; a++) for (let b = 1; b < n; b++) {
      if (a === b) continue;
      const x = order[a], [p, q] = b > a ? [b, b + 1] : [b - 1, b];   // x を p と q の間へ
      if (p === a || q === a) continue;
      const cut = gap(a - 1, a) + gap(a, a + 1) + gap(p, q);
      const join = to(order[a - 1], a + 1) + far[order[p]][x] + to(x, q);
      if (join < cut) { order.splice(b, 0, order.splice(a, 1)[0]); better = true; }
    }
  }
  return order;
}
const lengthOf = (far, order, end = -1) => { let n = 0; for (let k = 1; k < order.length; k++) n += far[order[k - 1]][order[k]]; return end >= 0 && order.length ? n + far[order.at(-1)][end] : n; };

/** 自分で直した順：覚えている順に並べ、あとで足した所は、いちばん遠回りにならない間に入れる */
function byHand(far, line, ids, stops, start, end) {
  const order = start >= 0 ? [start] : [], known = ids.map((id) => stops.findIndex((s) => s.id === id)).filter((i) => i >= 0);
  order.push(...new Set(known));
  for (const x of line.filter((i) => !known.includes(i))) {
    let best = -1, least = Infinity;
    for (let k = start >= 0 ? 1 : 0; k <= order.length; k++) {
      const p = k > 0 ? order[k - 1] : -1, q = k < order.length ? order[k] : end;
      const more = (p < 0 ? 0 : far[p][x]) + (q < 0 ? 0 : far[x][q]) - (p < 0 || q < 0 ? 0 : far[p][q]);
      if (more < least) { least = more; best = k; }
    }
    order.splice(best, 0, x);
  }
  return order;
}

/** 行きたさの順（◎ 3・○ 2・ほか 1） */
const rankOf = (s) => s.rank ?? (s.must ? 3 : 1);

/**
 * 回る順。stops は { id, rect: 机の四角, rank: ◎ 3・○ 2・ほか 1 }。
 * from は今いる所の四角（最後に回った所か、始める所。なければ null）、goal は終わる所の四角、first は次に行くと決めた id（なければ近い所から）、
 * order は「near」（近い順）・「must」（◎を先に全部回る）・「mark」（◎→○→△）、wide なら広い通路を選ぶ（長さは本当の長さ）、manual は自分で直した順（id）。
 * 返すのは legs（[{ id, path: 前の所からの線, meters: 前の所からの長さの目安 }]。先頭は、今いる所がなければ線なし）、終わる所への線 goal、全部の長さ meters、◎が終わるまでの長さ mustMeters
 */
export function planRoute(map, rects, stops, { from = null, goal = null, first = null, order = 'must', wide = false, manual = null } = {}) {
  const none = { legs: [], goal: null, meters: 0, mustMeters: 0 };
  if (!stops.length || !rects.length) return none;
  const { way, weight, from: stepsOf } = measure(map, rects, wide), nodes = stops.map((s) => frontOf(way, s.rect));
  const S = from ? nodes.push(frontOf(way, from)) - 1 : -1, E = goal ? nodes.push(frontOf(way, goal)) - 1 : -1;
  if (nodes.includes(-1)) return none;
  const steps = nodes.map(stepsOf), away = way.w * way.h * NARROW;
  const far = nodes.map((_, a) => nodes.map((n) => (steps[a][n] < 0 ? away : steps[a][n])));
  for (let a = 0; a < nodes.length; a++) for (let b = a + 1; b < nodes.length; b++) far[a][b] = far[b][a] = Math.min(far[a][b], far[b][a]);   // 重さを付けると、行きと帰りで少し違う
  const every = stops.map((_, i) => i), chosen = manual?.length ? -1 : stops.findIndex((s) => s.id === first), start = chosen >= 0 ? chosen : S;
  let line = start >= 0 ? [start] : [];
  if (manual?.length) line = byHand(far, every, manual, stops, S, E);
  else {
    const rest = every.filter((i) => i !== start), tiers = order === 'near' ? [[3, 2, 1]] : order === 'mark' ? [[3], [2], [1]] : [[3], [2, 1]];
    const groups = tiers.map((t) => rest.filter((i) => t.includes(rankOf(stops[i])))).filter((g) => g.length);
    groups.forEach((g, k) => { line = [...line.slice(0, -1), ...bestOrder(far, g, line.at(-1) ?? -1, k === groups.length - 1 ? E : -1)]; });
    if (chosen >= 0 && S >= 0) line = [S, ...line];
  }
  const scale = way.cell * metersOf(map, rects);
  const leg = (before, k) => {
    if (before === undefined || steps[before][nodes[k]] < 0) return { path: [], meters: null };
    const path = pathBack(way, steps[before], nodes[k], weight).reverse();
    const n = weight ? Math.round(path.reduce((sum, p, i) => (i ? sum + Math.abs(p[0] - path[i - 1][0]) + Math.abs(p[1] - path[i - 1][1]) : 0), 0) / way.cell) : steps[before][nodes[k]];
    return { path, meters: Math.round(n * scale) };
  };
  const legs = line.map((k, i) => ({ k, before: line[i - 1] })).filter(({ k }) => k !== S).map(({ k, before }) => ({ id: stops[k].id, ...leg(before, k) }));
  const last = E >= 0 ? leg(line.at(-1), E) : null, sum = (list) => list.reduce((n, l) => n + (l.meters ?? 0), 0);
  const musts = legs.findLastIndex((l) => rankOf(stops.find((s) => s.id === l.id)) === 3);
  return { legs, goal: last, meters: sum(legs) + (last?.meters ?? 0), mustMeters: sum(legs.slice(0, musts + 1)) };
}

/** planRoute の legs だけ */
export const routeOf = (map, rects, stops, options) => planRoute(map, rects, stops, options).legs;
