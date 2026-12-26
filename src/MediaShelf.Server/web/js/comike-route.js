// 即売会の「回る順」（2026-12-27 ユーザー希望。とれはんっ！のルート案内を参考に）。1 つのホールの中で、まだ回っていない所を近い順に並べ、通路を通る線を出す。
// PC の Collecting/ComikeRoute.cs と同じ決まり（直すときは両方。tools/go-mock/check.mjs と ComikeRouteTests.cs が同じ図で確かめる）。混雑・通行止めは分からないので、目安
// - 図を升目に分け、机と壁をふさぐ。机の列の短い切れ目（サークルの人の出入り口）もふさぐ。列と列の間は通路なので、狭くてもふさがない
// - 歩く長さは縦と横だけで数える。並べ方は、いちばん近い所へ進んでから、入れ替えて短くなる所を直す

/** 升目の大きさと、ふさぐ切れ目（どちらも机の奥行きの何倍か） */
const CELL = 0.5, GAP = 1.6;
const DIRS = [[1, 0], [-1, 0], [0, 1], [0, -1]];

/** 歩ける所。rects は、その日に置く机 [x, y, 幅, 高さ, …, 6 番目に「上下に並ぶ」]（loadMap の desks のまま） */
export function walkway(map, rects) {
  const cell = map.desk * CELL, margin = 6;
  const [x0, y0] = [map.view[0] - margin * cell, map.view[1] - margin * cell];
  const w = Math.ceil(map.view[2] / cell) + margin * 2, h = Math.ceil(map.view[3] / cell) + margin * 2;
  const desks = new Uint8Array(w * h);
  const at = (v, from, most) => Math.max(0, Math.min(most - 1, Math.floor((v - from) / cell)));
  for (const [x, y, rw, rh, , , stacked] of rects) {
    const right = at(x + rw - cell * 0.01, x0, w), bottom = at(y + rh - cell * 0.01, y0, h);
    for (let j = at(y, y0, h); j <= bottom; j++) for (let i = at(x, x0, w); i <= right; i++) desks[j * w + i] = stacked ? 1 : 2;   // 1 は列が上下、2 は左右
  }
  const blocked = desks.slice(), most = Math.floor(GAP / CELL);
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

/** steps の元へ、なるべくまっすぐ戻る道の曲がり角（図の座標。goal から元へ） */
export function pathBack(way, steps, goal) {
  const { w } = way, point = (c) => [way.x0 + (c % w + 0.5) * way.cell, way.y0 + (Math.floor(c / w) + 0.5) * way.cell];
  const points = [point(goal)];
  let c = goal, dir = -1;
  while (steps[c] > 0) {
    const ok = (k) => { const i = c % w + DIRS[k][0], n = c + DIRS[k][0] + DIRS[k][1] * w; return i >= 0 && i < w && n >= 0 && n < steps.length && steps[n] === steps[c] - 1; };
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
function measure(map, rects) {
  if (!measured.has(rects)) measured.set(rects, { way: walkway(map, rects), steps: new Map() });
  const m = measured.get(rects);
  return { way: m.way, from: (node) => { if (!m.steps.has(node)) m.steps.set(node, stepsFrom(m.way, node)); return m.steps.get(node); } };
}

/** 並べ方：far[a][b] は長さ（どちら向きも同じ）、from は先頭に置く番号（-1 なら、全体が短くなる所から）。from も入れて返す */
export function bestOrder(far, items, from = -1) {
  if (from >= 0) return shorten(far, nearest(far, items, from));
  // はじめの所を全部試し、短かった 4 つだけを直して比べる
  const tries = items.map((s) => nearest(far, items.filter((x) => x !== s), s)).map((order, i) => ({ order, i, length: lengthOf(far, order) }));
  let best = [], least = Infinity;
  for (const t of tries.sort((a, b) => a.length - b.length || a.i - b.i).slice(0, 4)) {
    const order = shorten(far, t.order), length = lengthOf(far, order);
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
function shorten(far, order) {
  const n = order.length, gap = (a, b) => (b < n ? far[order[a]][order[b]] : 0);
  for (let round = 0, better = true; better && round < 50; round++) {
    better = false;
    for (let a = 1; a < n - 1; a++) for (let b = a + 1; b < n; b++) {
      const cut = gap(a - 1, a) + gap(b, b + 1), join = far[order[a - 1]][order[b]] + (b + 1 < n ? far[order[a]][order[b + 1]] : 0);
      if (join < cut) { for (let i = a, j = b; i < j; i++, j--) [order[i], order[j]] = [order[j], order[i]]; better = true; }
    }
    for (let a = 1; a < n; a++) for (let b = 1; b < n; b++) {
      if (a === b) continue;
      const x = order[a], [p, q] = b > a ? [b, b + 1] : [b - 1, b];   // x を p と q の間へ
      const cut = gap(a - 1, a) + gap(a, a + 1) + gap(p, q);
      const join = (a + 1 < n ? far[order[a - 1]][order[a + 1]] : 0) + far[order[p]][x] + (q < n ? far[x][order[q]] : 0);
      if (p !== a && q !== a && join < cut) { order.splice(b, 0, order.splice(a, 1)[0]); better = true; }
    }
  }
  return order;
}
const lengthOf = (far, order) => { let n = 0; for (let k = 1; k < order.length; k++) n += far[order[k - 1]][order[k]]; return n; };

/**
 * 回る順。stops は { id, rect: 机の四角, must: 本命 }。from は今いる所の四角（最後に回った所。なければ null）、first は次に行くと決めた id（なければ近い所から）、mustFirst なら本命を先に全部回る。
 * 返すのは並べた [{ id, path: 前の所からの線, meters: 前の所からの長さの目安 }]（先頭は、今いる所がなければ線なし）
 */
export function routeOf(map, rects, stops, { from = null, first = null, mustFirst = true } = {}) {
  if (!stops.length) return [];
  const { way, from: stepsOf } = measure(map, rects), nodes = stops.map((s) => frontOf(way, s.rect));
  if (from) nodes.push(frontOf(way, from));
  const steps = nodes.map(stepsOf), away = way.w * way.h;
  const far = nodes.map((_, a) => nodes.map((n) => (steps[a][n] < 0 ? away : steps[a][n])));
  const chosen = stops.findIndex((s) => s.id === first), start = chosen >= 0 ? chosen : from ? stops.length : -1;
  const every = stops.map((_, i) => i).filter((i) => i !== start);
  const musts = mustFirst ? every.filter((i) => stops[i].must) : [], others = every.filter((i) => !musts.includes(i));
  let order = musts.length ? bestOrder(far, musts, start) : [];
  if (others.length || !order.length) order = order.length ? [...order.slice(0, -1), ...bestOrder(far, others, order.at(-1))] : bestOrder(far, others, start);
  if (chosen >= 0 && from) order = [stops.length, ...order];
  // 机の長いほうが 1.8 m
  const long = Math.max(rects[0][2], rects[0][3]), scale = way.cell * 1.8 / long;
  return order.map((k, i) => ({ k, before: order[i - 1] })).filter(({ k }) => k < stops.length).map(({ k, before }) => {
    const n = before === undefined ? -1 : steps[before][nodes[k]];
    return { id: stops[k].id, path: n < 0 ? [] : pathBack(way, steps[before], nodes[k]).reverse(), meters: n < 0 ? null : Math.round(n * scale) };
  });
}
