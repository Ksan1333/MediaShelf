// 生成の流れ（2027-01-02 ユーザー「フヨフヨ浮かんでるようなドットがつながって、それが生成結果につながるみたいなノード形式？」）。
// 置き場所の決め方は PC の FlowLayout.cs と同じ：広ければ左から右、そうでなければ上から下。入りきらない段は分け、線は次の段のいちばん近い点へ流す。
import { esc } from './main.js';

const SPOT = { w: 82, h: 118, r: 28 }, GOAL = { w: 176, h: 196, r: 60 }, EDGE = 4, GAP = 28;

/** 1 段に入る数で分ける（4＋1 でなく 3＋2 のように、そろえる） */
function split(ids, fits) {
  const rows = Math.ceil(ids.length / fits), out = [];
  for (let r = 0, at = 0; r < rows; r++) { const take = Math.ceil((ids.length - at) / (rows - r)); out.push(ids.slice(at, at + take)); at += take; }
  return out;
}

/** 点の中心・高さ・つなぐ組を決める。nodes は { id, layer, to }（いちばん大きい layer の 1 つが生成結果） */
export function place(nodes, width) {
  const layers = [...new Set(nodes.map((n) => n.layer))].sort((a, b) => a - b).map((l) => nodes.filter((n) => n.layer === l).map((n) => n.id));
  const goal = layers.at(-1)[0], before = layers.slice(0, -1), at = {};
  const wide = width >= EDGE * 2 + before.length * (SPOT.w + 60) + GOAL.w;
  let groups, total;
  if (wide) {
    groups = before; total = Math.max(GOAL.h, Math.max(...before.map((l) => l.length)) * SPOT.h) + EDGE * 2;
    const gap = Math.min((width - EDGE * 2 - before.length * SPOT.w - GOAL.w) / before.length, 130);
    let x = (width - before.length * (SPOT.w + gap) - GOAL.w) / 2;
    groups.forEach((ids, c) => {
      const step = (total - EDGE * 2) / ids.length;
      ids.forEach((id, i) => { at[id] = { x: x + SPOT.w / 2 + (ids.length === 1 ? 0 : (i + c) % 2 ? 8 : -8), y: EDGE + step * (i + 0.5) }; });
      x += SPOT.w + gap;
    });
    at[goal] = { x: x + GOAL.w / 2, y: total / 2 };
  } else {
    groups = before.flatMap((l) => split(l, Math.max(1, Math.floor((width - EDGE * 2) / SPOT.w))));
    let y = EDGE;
    for (const ids of groups) {
      const step = (width - EDGE * 2) / ids.length;
      ids.forEach((id, i) => { at[id] = { x: EDGE + step * (i + 0.5), y: y + SPOT.h / 2 + (ids.length === 1 ? 0 : i % 2 ? 4 : -4) }; });
      y += SPOT.h + GAP;
    }
    at[goal] = { x: width / 2, y: y + GOAL.h / 2 };
    total = y + GOAL.h + EDGE;
  }
  const all = [...groups, [goal]];
  const near = (id, ids) => [...ids].sort((a, b) => Math.abs(at[a].x - at[id].x) - Math.abs(at[b].x - at[id].x))[0];
  const links = wide ? nodes.flatMap((n) => (n.to ?? []).filter((id) => at[id]).map((id) => [n.id, id]))
    : all.slice(1).flatMap((ids, i) => { const from = all[i].map((id) => [id, near(id, ids)]); return [...from, ...ids.filter((id) => !from.some(([, b]) => b === id)).map((id) => [near(id, all[i]), id])]; });
  return { at, height: total, wide, links, goal };
}

/**
 * 盤を作る。nodes は { id, layer, title, icon, to, value(), on?(), care?() }、goal() は { title, value, picture, part }（part は進み具合 0〜1、なければ null）。
 * 返す refresh() で、値・しるし・進み具合を読み直す。
 */
export function flowBoard(box, nodes, goal, open) {
  box.innerHTML = `<canvas aria-hidden="true"></canvas>${nodes.map((n) => `<button type="button" class="fnode${n.goal ? ' goal' : ''}" data-node="${n.id}"><span class="fdot">${n.icon}</span><span class="fwords"><b></b><span></span></span></button>`).join('')}`;
  const canvas = box.querySelector('canvas'), g = canvas.getContext('2d'), of = (id) => box.querySelector(`[data-node="${id}"]`);
  const still = matchMedia('(prefers-reduced-motion: reduce)');
  let plan = null, now = goal(), frame = 0, last = 0;
  const drift = (i, t) => (still.matches ? { x: 0, y: 0 } : { x: Math.sin(t * 0.55 + i * 1.7) * 3, y: Math.cos(t * 0.42 + i * 2.2) * 4 });
  const sizeOf = (id) => (id === plan.goal ? GOAL : SPOT);

  function lay() {
    const width = box.clientWidth;
    if (!width) return;
    plan = place(nodes, width);
    box.style.height = `${plan.height}px`;
    const scale = Math.min(devicePixelRatio || 1, 2);
    [canvas.width, canvas.height] = [Math.round(width * scale), Math.round(plan.height * scale)];
    [canvas.style.width, canvas.style.height] = [`${width}px`, `${plan.height}px`];
    g.setTransform(scale, 0, 0, scale, 0, 0);
    for (const n of nodes) { const s = sizeOf(n.id), p = plan.at[n.id]; Object.assign(of(n.id).style, { left: `${p.x - s.w / 2}px`, top: `${p.y - s.h / 2}px`, width: `${s.w}px`, height: `${s.h}px` }); }
    draw(last / 1000);
  }

  function draw(t) {
    if (!plan) return;
    const css = getComputedStyle(box), ink = css.getPropertyValue('--ink3'), line = css.getPropertyValue('--line'), violet = css.getPropertyValue('--violet'), runs = now.part != null, at = {};
    g.clearRect(0, 0, canvas.width, canvas.height);
    nodes.forEach((n, i) => {
      const d = drift(i, t), p = plan.at[n.id], s = sizeOf(n.id);
      of(n.id).style.transform = `translate(${d.x.toFixed(2)}px, ${d.y.toFixed(2)}px)`;
      at[n.id] = { x: p.x + d.x, y: p.y - s.h / 2 + s.r + 4 + d.y, r: s.r, n };
    });
    for (const [a, b] of plan.links) {
      const p = at[a], q = at[b], quiet = p.n.care?.() || p.n.on?.() === false, speed = runs ? 50 : 13;
      const c1 = plan.wide ? { x: (p.x + q.x) / 2, y: p.y } : { x: p.x, y: (p.y + q.y) / 2 }, c2 = plan.wide ? { x: (p.x + q.x) / 2, y: q.y } : { x: q.x, y: (p.y + q.y) / 2 };
      const length = Math.hypot(q.x - p.x, q.y - p.y) * 1.1, count = Math.max(3, Math.floor(length / 13)), phase = still.matches ? 0 : ((t * speed) / length * count) % 1;
      g.fillStyle = quiet ? line : runs ? violet : ink;
      for (let i = 0; i < count; i++) {
        const u = (i + phase) / count, v = 1 - u, k = [v * v * v, 3 * v * v * u, 3 * v * u * u, u * u * u];
        const x = k[0] * p.x + k[1] * c1.x + k[2] * c2.x + k[3] * q.x, y = k[0] * p.y + k[1] * c1.y + k[2] * c2.y + k[3] * q.y;
        if (Math.hypot(x - p.x, y - p.y) < p.r + 5 || Math.hypot(x - q.x, y - q.y) < q.r + 8) continue;
        g.beginPath(); g.arc(x, y, 1.2 + 1.1 * Math.sin(Math.PI * u), 0, Math.PI * 2); g.fill();
      }
    }
    if (runs) {
      const c = at[plan.goal];
      g.lineWidth = 4; g.lineCap = 'round';
      g.strokeStyle = line; g.beginPath(); g.arc(c.x, c.y, c.r + 5, 0, Math.PI * 2); g.stroke();
      if (now.part > 0) { g.strokeStyle = violet; g.beginPath(); g.arc(c.x, c.y, c.r + 5, -Math.PI / 2, -Math.PI / 2 + Math.PI * 2 * Math.min(1, now.part)); g.stroke(); }
    }
  }

  function refresh() {
    now = goal();
    for (const n of nodes) {
      const b = of(n.id), [title, value] = n.goal ? [now.title, now.value] : [n.title, n.value()];
      b.querySelector('b').textContent = title; b.querySelector('.fwords span').textContent = value;
      b.classList.toggle('off', n.on?.() === false); b.classList.toggle('care', !!n.care?.());
      b.setAttribute('aria-label', `${title}：${value}`);
    }
    const dot = of(nodes.find((n) => n.goal).id).querySelector('.fdot'), shown = dot.querySelector('img');
    if ((shown?.getAttribute('src') ?? null) !== (now.picture ?? null)) {
      shown?.remove();
      if (now.picture) { dot.insertAdjacentHTML('beforeend', `<img alt="" src="${esc(now.picture)}">`); dot.querySelector('img').addEventListener('error', (e) => e.target.remove()); }
    }
    draw(last / 1000);
  }

  /** 見えている間だけ、1 秒に 30 回ほど描く。画面を離れたら止める */
  const tick = (ms) => {
    if (!box.isConnected) { watch.disconnect(); return; }
    frame = requestAnimationFrame(tick);
    if (ms - last < 32 || still.matches || document.querySelector('.ask')) return;
    last = ms; draw(ms / 1000);
  };
  const watch = new ResizeObserver(lay);
  watch.observe(box);
  box.addEventListener('click', (e) => { const b = e.target.closest('[data-node]'); if (b) open(b.dataset.node); });
  refresh(); lay();
  cancelAnimationFrame(frame); frame = requestAnimationFrame(tick);
  return { refresh };
}
