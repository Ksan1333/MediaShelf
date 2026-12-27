// 絵を大きく見る画面の、指の操作（フォルダーの写真・動画と、即売会の絵で同じもの）。
// v は { el: 画面の入れ物（中に .spread）, zoom: { s, x, y } }。絵を替えたら、呼ぶ側が zoom を元に戻す。
/**
 * 指の操作（漫画のビューアと同じ）：横のスワイプで前後へ、下へ払うと閉じる。写真はタップで上下のバーを出す・隠す、ダブルタップ・2 本指で拡大し、拡大中は指で動かす。
 * v.foot は、拡大中も下に出したままのものの高さ（その上まで絵を引き上げられる）
 */
export function bindPhoto(v, { image, step, leave }) {
  const el = v.el, pts = new Map();
  let start = null, pinch = null, moved = false, lastTap = 0, timer = 0;
  /** 画面の (px, py) にある所を動かさずに、大きさを s 倍にする（1〜5） */
  const zoomTo = (px, py, s) => {
    const z = v.zoom, next = Math.max(1, Math.min(5, s));
    moveTo(px - (px - z.x) * next / z.s, py - (py - z.y) * next / z.s, next);
  };
  const moveTo = (x, y, s) => {
    const W = el.clientWidth, H = el.clientHeight;
    v.zoom = { s, x: Math.min(0, Math.max(W - W * s, x)), y: Math.min(0, Math.max(H - H * s - (s > 1 ? v.foot ?? 0 : 0), y)) };
    el.querySelector('.spread').style.transform = s === 1 ? '' : `translate(${v.zoom.x}px, ${v.zoom.y}px) scale(${s})`;
    if (s > 1 && !el.classList.contains('zoomed')) el.classList.add('hide-chrome');
    el.classList.toggle('zoomed', s > 1);   // 拡大中にバーを出しても、写真の場所を変えない
  };
  el.addEventListener('pointerdown', (ev) => {
    if (ev.target.closest('.chrome, video, button') || ev.button > 0) return;
    el.setPointerCapture(ev.pointerId);
    pts.set(ev.pointerId, [ev.clientX, ev.clientY]);
    if (pts.size === 1) { start = { x: ev.clientX, y: ev.clientY, zx: v.zoom.x, zy: v.zoom.y }; moved = false; }
    else if (pts.size === 2 && image()) { const [a, b] = [...pts.values()]; pinch = { d: Math.hypot(a[0] - b[0], a[1] - b[1]), s: v.zoom.s }; moved = true; }
  });
  el.addEventListener('pointermove', (ev) => {
    if (!pts.has(ev.pointerId)) return;
    pts.set(ev.pointerId, [ev.clientX, ev.clientY]);
    if (pinch && pts.size === 2) { const [a, b] = [...pts.values()]; zoomTo((a[0] + b[0]) / 2, (a[1] + b[1]) / 2, pinch.s * Math.hypot(a[0] - b[0], a[1] - b[1]) / pinch.d); return; }
    if (!start) return;
    const dx = ev.clientX - start.x, dy = ev.clientY - start.y;
    if (Math.hypot(dx, dy) > 10) moved = true;
    if (moved && v.zoom.s > 1) moveTo(start.zx + dx, start.zy + dy, v.zoom.s);
  });
  const up = (ev) => {
    if (!pts.delete(ev.pointerId)) return;
    pinch = null;
    if (pts.size) { const [p] = pts.values(); start = { x: p[0], y: p[1], zx: v.zoom.x, zy: v.zoom.y }; return; }   // 2 本から 1 本になった：残った指から動かし直す
    const from = start;
    start = null;
    if (!from || ev.type === 'pointercancel') return;
    const dx = ev.clientX - from.x, dy = ev.clientY - from.y;
    clearTimeout(timer);
    if (moved) {
      if (v.zoom.s > 1) return;
      if (Math.abs(dx) > 60 && Math.abs(dx) > Math.abs(dy)) step(dx < 0 ? 1 : -1);
      else if (dy > 90 && dy > Math.abs(dx)) leave();
      return;
    }
    if (!image()) return;
    if (performance.now() - lastTap < 280) { lastTap = 0; zoomTo(ev.clientX, ev.clientY, v.zoom.s > 1 ? 1 : 2.5); return; }
    lastTap = performance.now();
    timer = setTimeout(() => { if (image()) el.classList.toggle('hide-chrome'); }, 280);   // ダブルタップかどうかを待つ
  };
  el.addEventListener('pointerup', up);
  el.addEventListener('pointercancel', up);
}
