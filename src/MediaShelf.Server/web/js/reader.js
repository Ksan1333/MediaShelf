// 漫画のビューア（Kindle に合わせた操作。設計書 5.3・5.4）
// - 画面の端（左右 30%）をタップでページ送り。右とじ（日本の漫画）は左をタップで次へ
// - 真ん中のタップで上下のメニューを出す・隠す（読んでいる間は何も出さない）
// - 左右のスワイプでページ送り。ダブルタップ・2 本指で拡大し、拡大中は指で動かす
// - 下のメニュー：ページのスライダー（動かしている間は小さな絵と番号）・残りのページ・ページの一覧
// - 横向きは見開き（表紙は 1 ページだけ）。最後のページの先は「次の巻」
// - 開いたとき、PC の続きからの方が新しく先のページなら「移動しますか？」を出す
import { api, isFileBook, marks, net, pageUrl, progress, settings } from './api.js';
import { icon } from './icons.js';
import { esc, swallowNextClick } from './main.js';
import { isLoose, looseOf, prefs, removeSaved, saved, savedUrl } from './offline.js';

const h = (html) => { const t = document.createElement('template'); t.innerHTML = html.trim(); return t.content.firstElementChild; };
const reduceMotion = () => window.matchMedia('(prefers-reduced-motion: reduce)').matches;

let current = null;

/** 開いているビューアを、戻る先へ移さずに閉じる（ブラウザーの「戻る」などで別の画面へ移ったとき） */
export function closeReader() {
  if (current) { current.teardown(); current = null; }
  document.querySelector('.reader')?.remove();
}

/** 作品と、そのページ。絵のファイルのまま保存した漫画（offline.js の isLoose）は PC の棚にないので、端末に入れた絵の並びをページにする */
async function bookOf(id) {
  const m = saved.get(id);
  if (!isLoose(m)) return Promise.all([api.work(id), api.pages(id)]);
  const pages = await looseOf(id);
  if (!pages.length) throw new Error('絵が入っていません');
  return [{ id, title: m.title, author: m.author, tags: m.tags ?? [], pages: pages.length, loose: true }, { count: pages.length, urls: pages.map((f) => savedUrl(id, f)) }];
}

export async function openReader(workId, { page = null, onClose, onNext, onOpen }) {
  closeReader();
  const root = h(`<div class="reader hide-chrome" role="dialog" aria-label="ビューア"><div class="stage"></div><div class="loading">読み込んでいます…</div></div>`);
  document.body.append(root);
  let w, meta;
  try {
    [w, meta] = await bookOf(workId);
  } catch {
    if (!root.isConnected) return;
    root.querySelector('.loading').textContent = '作品を読めませんでした。';
    setTimeout(() => { if (!root.isConnected) return; root.remove(); onClose?.(null); }, 1500);   // もう自分で戻っていたら、何もしない
    return;
  }
  root.querySelector('.loading').remove();
  if (!root.isConnected) return;   // 読み込む間に別の画面へ移った
  current = new Reader(root, w, meta, page, { onClose, onNext });
  current.start();
  onOpen?.(w);
}

class Reader {
  constructor(root, work, meta, page, cb) {
    this.root = root; this.w = work; this.meta = meta; this.cb = cb;
    this.count = meta.count;
    // 作品が向きを持っていればそれ、なければ設定の既定
    this.rtl = work.rtl ?? meta.rtl ?? settings.direction === 'rtl';
    this.bookmarks = new Set(work.bookmarks ?? []);
    const local = progress.local(work.id);
    const server = work.progress;
    let start = page;
    if (start == null) {
      const p = this.offers(local, server) ? local : progress.of(work);
      start = p && !p.finished ? p.page : 0;
    }
    if (start < 0) start = this.count - 1;   // 前の巻から戻ってきた：最後のページから
    this.page = Math.max(0, Math.min(this.count - 1, start));
    // まとめた書庫は 1 巻ずつ読む（2026-12-02 ユーザー「読む時に巻数でわけてほしい」）。ページの番号は書庫の全体のまま
    this.vols = Array.isArray(meta.volumes) && meta.volumes.length > 1 ? meta.volumes : null;
    this.vi = this.vols ? Math.max(0, this.vols.findIndex((v) => this.page >= v.first && this.page < v.first + v.count)) : 0;
    // PC の方が新しく、先まで読んでいれば聞く（Kindle の同期と同じ）
    if (page == null && this.offers(local, server)) {
      this.syncOffer = server.page;
      this.hold = true;   // 答えるか、ページを送るまで、今のページを記録しない（PC の進んだ記録を、古いページで上書きしないように）
    }
    this.ahead = new Map();   // 先読みしているページ → その絵
    this.zoom = { s: 1, x: 0, y: 0 };
    this.ended = false;
  }

  /** PC のほうが新しく、先のページまで読んでいる（読み終えてはいない） */
  offers(local, server) { return local && server && Date.parse(server.updatedAt) > Date.parse(local.updatedAt) && server.page > local.page && !server.finished; }

  // 読んでいる巻のページの範囲（まとめた書庫でなければ全部）
  get lo() { return this.vols ? this.vols[this.vi].first : 0; }
  get hi() { return this.vols ? this.vols[this.vi].first + this.vols[this.vi].count - 1 : this.count - 1; }
  get len() { return this.hi - this.lo + 1; }
  get titleText() { return this.vols ? `${this.w.title} ${this.vols[this.vi].label}` : this.w.title; }

  // ---------- 組み立て ----------
  start() {
    const r = this.root;
    r.append(h(`<div class="chrome topbar">
      <button class="icon-btn" data-act="close" aria-label="閉じる">${icon.back()}</button>
      <div class="title">${esc(this.titleText)}</div>
      ${isFileBook(this.w.id) || this.w.loose || !marks.bookmarks ? '' : `<button class="icon-btn" data-act="mark" aria-label="しおり" aria-pressed="false">${icon.bookmark()}</button>`}
      <button class="icon-btn" data-act="layout" aria-label="表示の設定">${icon.layout()}</button>
    </div>`));
    r.append(h(`<div class="chrome bottombar">
      <div class="slider-row" style="position:relative">
        <input class="slider ${this.rtl ? 'rtl-slider' : ''}" type="range" min="1" max="${this.len}" step="1" aria-label="ページ">
        <button class="icon-btn" data-act="pages" aria-label="ページの一覧">${icon.pages()}</button>
      </div>
      <div class="pos"><span data-k="pos"></span><span data-k="left"></span></div>
    </div>`));
    this.stage = r.querySelector('.stage');
    this.slider = r.querySelector('.slider');
    r.querySelector('[data-act="close"]').addEventListener('click', () => this.close());
    r.querySelector('[data-act="mark"]')?.addEventListener('click', () => this.toggleMark());   // PC のフォルダーから開いた本にしおりはない
    r.querySelector('[data-act="layout"]').addEventListener('click', () => this.layoutSheet());
    r.querySelector('[data-act="pages"]').addEventListener('click', () => this.pagesSheet());
    this.bindSlider();
    this.bindGestures();
    this.onKey = (e) => this.key(e);
    this.onResize = () => { const p = this.page; this.buildViews(); this.page = p; this.render(0); };
    window.addEventListener('keydown', this.onKey);
    window.addEventListener('resize', this.onResize);
    this.buildViews();
    this.render(0);
    if (this.syncOffer != null) this.toast(`別の端末で ${this.syncOffer + 1} ページまで読みました。移動しますか？`, '移動', () => this.goPage(this.syncOffer), () => { this.hold = false; this.remember(); });
  }

  get spreadMode() { return settings.spread && window.innerWidth > window.innerHeight && window.innerWidth >= 560; }

  buildViews() {
    // 見開き：表紙（0）は 1 ページ、あとは 2 ページずつ。単ページ：1 ページずつ
    // まとめた書庫は今の巻のページだけ（巻の 1 ページ目が表紙）
    const v = [], lo = this.lo, end = this.hi + 1;
    if (this.spreadMode) {
      v.push([lo]);
      for (let i = lo + 1; i < end; i += 2) v.push(i + 1 < end ? [i, i + 1] : [i]);
    } else for (let i = lo; i < end; i++) v.push([i]);
    this.views = v;
  }
  viewOf(page) { return Math.max(0, this.views.findIndex((v) => v.includes(page))); }

  /** ページの絵の場所。small は、ページの一覧などに出す小さい絵 */
  srcOf(n, small = false) { return this.meta.urls?.[n] ?? (small ? `/api/shelf/works/${encodeURIComponent(this.w.id)}/pages/${n}?w=240&q=60` : pageUrl(this.w.id, n)); }

  // ---------- 描く ----------
  spreadEl(viewIdx) {
    const pages = this.views[viewIdx] ?? [];
    const order = this.rtl ? [...pages].reverse() : pages;
    const el = h(`<div class="spread ${pages.length > 1 ? 'two' : ''}"></div>`);
    for (const n of order) {
      const img = new Image();
      img.alt = `${n + 1} ページ`;
      img.decoding = 'async';
      img.src = this.srcOf(n);
      this.watch(img, n);
      el.append(img);
    }
    return el;
  }
  /** 絵が届かなかったら少し待って読み直し、それでもだめなら、読めなかったことと「もう一度読む」を出す（それまでは白いままだった） */
  watch(img, n, tries = 0) {
    img.addEventListener('error', () => {
      if (!img.getAttribute('src')) return;   // 通り過ぎたので、読むのをやめた
      if (tries < 2) {
        setTimeout(() => { if (!img.isConnected || !img.getAttribute('src')) return; this.watch(img, n, tries + 1); img.src = this.srcOf(n); }, 1000 * (tries + 1));
        return;
      }
      const fail = h(`<div class="page-fail"><p>${n - this.lo + 1} ページを読めませんでした</p><button class="btn">もう一度読む</button></div>`);
      fail.querySelector('button').addEventListener('click', () => { fail.replaceWith(img); this.watch(img, n); img.src = this.srcOf(n); });
      img.replaceWith(fail);
    }, { once: true });
  }

  render(dir) {
    this.ended = false;
    this.stage.querySelector('.end')?.remove();
    const vi = this.viewOf(this.page);
    this.page = this.views[vi][0];
    const next = this.spreadEl(vi);
    const old = this.stage.querySelector('.spread:not(.leaving)');
    this.resetZoom();
    if (old && dir && !reduceMotion()) {
      // 右とじで次へ：絵は右へ流れる（次のページは左から来る）
      const sign = (dir > 0 ? 1 : -1) * (this.rtl ? 1 : -1);
      next.style.transform = `translateX(${-sign * 100}%)`;
      this.stage.append(next);
      old.classList.add('leaving');
      requestAnimationFrame(() => {
        for (const el of [old, next]) el.style.transition = 'transform 180ms ease-out';
        old.style.transform = `translateX(${sign * 100}%)`;
        next.style.transform = 'translateX(0)';
      });
      setTimeout(() => this.letGo(old), 200);
    } else {
      this.stage.querySelectorAll('.spread').forEach((e) => this.letGo(e));
      this.stage.append(next);
    }
    this.updateChrome();
    this.preload(vi);
    this.remember();
  }
  /** 今のページを「続きから」に覚える */
  remember() {
    if (!this.hold) progress.set(this.w.id, this.page, this.views[this.viewOf(this.page)].includes(this.count - 1), this.count);
  }
  /** 通り過ぎたページを外す。まだ届いていない絵は、読むのもやめる（速く送ったとき、見たいページが後回しにならないように） */
  letGo(el) {
    for (const img of el.querySelectorAll('img')) if (!img.complete) img.src = '';
    el.remove();
  }

  preload(vi) {
    const ahead = net.light ? 1 : 3;
    const want = [];
    for (let i = 1; i <= ahead; i++) want.push(...(this.views[vi + i] ?? []));
    want.push(...(this.views[vi - 1] ?? []));
    const keep = new Set([...want, ...this.views[vi]]);
    for (const [n, img] of this.ahead) if (!keep.has(n)) { if (!img.complete) img.src = ''; this.ahead.delete(n); }
    for (const n of want) if (!this.ahead.has(n)) { const img = new Image(); img.src = this.srcOf(n); this.ahead.set(n, img); }
  }

  updateChrome() {
    const vi = this.viewOf(this.page);
    const shown = this.views[vi];
    const lastShown = shown[shown.length - 1];
    // 番号・残り・% は今の巻の中で数える
    const lo = this.lo, len = this.len;
    this.slider.value = String(this.page - lo + 1);
    const left = this.hi - lastShown;
    const pct = Math.round((lastShown - lo + 1) / len * 100);
    this.root.querySelector('[data-k="pos"]').textContent = shown.length > 1 ? `${shown[0] - lo + 1}–${shown[1] - lo + 1} / ${len}` : `${this.page - lo + 1} / ${len}`;
    this.root.querySelector('[data-k="left"]').textContent = left > 0 ? `残り ${left} ページ（${pct}%）` : this.vols && this.vi < this.vols.length - 1 ? `この巻の最後のページ（次は ${this.vols[this.vi + 1].label}）` : '最後のページ';
    this.root.querySelector('.topbar .title').textContent = this.titleText;
    const marked = shown.some((n) => this.bookmarks.has(n));
    const b = this.root.querySelector('[data-act="mark"]');
    if (!b) return;
    b.setAttribute('aria-pressed', String(marked));
    b.innerHTML = marked ? icon.bookmarkOn() : icon.bookmark();
  }

  // ---------- 動き ----------
  // 巻の端の先（2026-12-02 ユーザー「一番後ろや前で右や左にスワイプしたら前の巻数にいけるように。全く関係ない本への移動はできなくして」）：
  // まとめた書庫の隣の巻、なければ同じシリーズの隣の巻（PC が返す next・prev）へ。どちらもなければ、先は「読み終わりました」、前は止まる
  turn(delta) {
    this.hold = false;
    if (this.ended) { if (delta < 0) this.render(-1); return; }
    const vi = this.viewOf(this.page);
    const to = vi + delta;
    if (to < 0) {
      if (this.vols && this.vi > 0) { this.switchVolume(this.vi - 1, 'last', delta); return; }
      const pv = this.w.prev;
      if (pv && this.canOpen(pv.id)) { this.toNeighbor(pv.id, -1); return; }
      this.toast(pv ? '前の巻は保存していないので、Wi-Fi のときに読めます。' : 'この巻の最初のページです。');
      return;
    }
    if (to >= this.views.length) {
      if (this.vols && this.vi < this.vols.length - 1) { this.switchVolume(this.vi + 1, 'first', delta); return; }
      const nx = this.w.next;
      if (nx && this.canOpen(nx.id)) {
        progress.set(this.w.id, this.count - 1, true, this.count);
        if (prefs.dropFinished && saved.has(this.w.id)) removeSaved(this.w.id);
        this.toNeighbor(nx.id, 0);
        return;
      }
      this.showEnd();
      return;
    }
    this.page = this.views[to][0];
    this.render(delta);
  }
  canOpen(id) { return net.canReadPc || saved.has(id) || net.canReadFiles; }
  /** まとめた書庫の別の巻へ（where は 'first'・'last'・ページの番号） */
  switchVolume(i, where, dir = 0) {
    this.vi = i;
    this.buildViews();
    this.slider.max = String(this.len);
    this.page = where === 'first' ? this.lo : where === 'last' ? this.views[this.views.length - 1][0] : Math.max(this.lo, Math.min(this.hi, where));
    this.render(dir);
    this.toast(this.vols[i].label);
  }
  /** 同じシリーズの隣の巻を開く（page が -1 なら最後のページ） */
  toNeighbor(id, page) {
    this.teardown();
    this.cb.onNext?.(id, page);
  }
  goPage(n) {
    this.hold = false;
    // まとめた書庫で別の巻のページ（しおり・続きからの「移動」）なら、その巻へ
    if (this.vols && (n < this.lo || n > this.hi)) {
      const i = this.vols.findIndex((v) => n >= v.first && n < v.first + v.count);
      if (i >= 0) { this.switchVolume(i, n); return; }
    }
    this.page = Math.max(this.lo, Math.min(this.hi, n));
    this.render(0);
  }

  showEnd() {
    this.ended = true;
    progress.set(this.w.id, this.count - 1, true, this.count);
    progress.flush();
    const nx = this.w.next;
    const end = h(`<div class="end">
      ${nx ? `<span class="cover"><img src="${esc(nx.cover)}" alt=""></span><h2>次は ${esc(nx.label)}</h2>` : `<h2>読み終わりました</h2><p class="sub">${esc(this.w.title)}</p>`}
      <div class="btns">
        ${nx ? (this.canOpen(nx.id) ? '<button class="btn primary" data-act="next">続けて読む</button>' : '<p class="note">次の巻は保存していないので、Wi-Fi のときに読めます。</p>') : ''}
        <button class="btn" data-act="close">${nx ? '閉じる' : '戻る'}</button>
        <button class="link" data-act="again" style="justify-content:center">最後のページに戻る</button>
      </div></div>`);
    end.querySelector('[data-act="next"]')?.addEventListener('click', () => { this.teardown(); this.cb.onNext?.(nx.id); });
    end.querySelector('[data-act="close"]').addEventListener('click', () => this.close());
    end.querySelector('[data-act="again"]').addEventListener('click', () => this.render(-1));
    this.stage.append(end);
    this.root.classList.add('hide-chrome');
  }

  toggleChrome(force) {
    const hidden = this.root.classList.contains('hide-chrome');
    const show = force ?? hidden;
    this.root.classList.toggle('hide-chrome', !show);
  }

  async toggleMark() {
    // 見開きは、どちらのページのしおりも外す
    const n = this.page, were = this.views[this.viewOf(n)].filter((p) => this.bookmarks.has(p)), on = !were.length;
    if (on) this.bookmarks.add(n); else were.forEach((p) => this.bookmarks.delete(p));
    this.updateChrome();
    try {
      for (const p of on ? [n] : were) await api.bookmark(this.w.id, p, on);
    } catch {
      if (on) this.bookmarks.delete(n); else were.forEach((p) => this.bookmarks.add(p));
      if (this.root.isConnected) { this.updateChrome(); this.toast('しおりを PC に送れませんでした。'); }
    }
  }

  // ---------- 拡大 ----------
  applyZoom() {
    const el = this.stage.querySelector('.spread:not(.leaving)');
    if (!el) return;
    const { s, x, y } = this.zoom;
    el.style.transition = 'none';
    el.style.transformOrigin = '0 0';
    el.style.transform = s === 1 ? '' : `translate(${x}px, ${y}px) scale(${s})`;
  }
  resetZoom() { this.zoom = { s: 1, x: 0, y: 0 }; }
  zoomAt(px, py, s) {
    const z = this.zoom;
    const ns = Math.max(1, Math.min(4, s));
    // 指の下の点が動かないように
    z.x = px - (px - z.x) * (ns / z.s);
    z.y = py - (py - z.y) * (ns / z.s);
    z.s = ns;
    if (ns === 1) { z.x = 0; z.y = 0; }
    this.clampZoom();
    this.applyZoom();
  }
  clampZoom() {
    const z = this.zoom, W = this.stage.clientWidth, H = this.stage.clientHeight;
    z.x = Math.min(0, Math.max(W - W * z.s, z.x));
    z.y = Math.min(0, Math.max(H - H * z.s, z.y));
  }

  // ---------- 指とキー ----------
  bindGestures() {
    const st = this.stage;
    const pts = new Map();
    let start = null, pinch = null, lastTap = 0, tapTimer = null, moved = false;
    const twoFingers = () => {
      const [a, b] = [...pts.values()];
      pinch = { d: Math.hypot(a.x - b.x, a.y - b.y), s: this.zoom.s };
      moved = true;
    };
    st.addEventListener('pointerdown', (e) => {
      // 最後のページの先（次の巻）のボタンは、ふつうに押せるようにする（捕まえると click が stage に行く）
      if (this.ended || e.target.closest('button, a')) return;
      st.setPointerCapture(e.pointerId);
      pts.set(e.pointerId, { x: e.clientX, y: e.clientY });
      if (pts.size === 1) { start = { x: e.clientX, y: e.clientY, t: performance.now(), zx: this.zoom.x, zy: this.zoom.y }; moved = false; }
      if (pts.size === 2) twoFingers();
    });
    st.addEventListener('pointermove', (e) => {
      if (!pts.has(e.pointerId)) return;
      pts.set(e.pointerId, { x: e.clientX, y: e.clientY });
      if (pinch && pts.size === 2) {
        const [a, b] = [...pts.values()];
        const d = Math.hypot(a.x - b.x, a.y - b.y);
        this.zoomAt((a.x + b.x) / 2, (a.y + b.y) / 2, pinch.s * d / pinch.d);
        return;
      }
      if (!start || pts.size > 1) return;   // 3 本目の指や手のひらが触れた：ほかの指の所を元に動かさない
      const dx = e.clientX - start.x, dy = e.clientY - start.y;
      if (Math.hypot(dx, dy) > 10) moved = true;
      if (this.zoom.s > 1 && moved) {
        this.zoom.x = start.zx + dx; this.zoom.y = start.zy + dy;
        this.clampZoom(); this.applyZoom();
      }
    });
    const up = (e) => {
      if (!pts.has(e.pointerId)) return;
      pts.delete(e.pointerId);
      if (pts.size === 2) twoFingers();
      if (pts.size === 1) { const [p] = [...pts.values()]; start = { x: p.x, y: p.y, t: 0, zx: this.zoom.x, zy: this.zoom.y }; }   // 残った 1 本は、今の所から動かし直す
      if (pts.size > 0) return;
      if (pinch || e.type === 'pointercancel') { pinch = null; start = null; return; }   // 端末に取られた指の動きは、押したことにしない
      if (!start) return;
      const dx = e.clientX - start.x, dy = e.clientY - start.y, dt = performance.now() - start.t;
      start = null;
      if (this.ended) return;
      if (moved) {
        // スワイプ（拡大していないとき）。右とじは右へスワイプで次へ
        if (this.zoom.s === 1 && Math.abs(dx) > 50 && Math.abs(dx) > Math.abs(dy) && dt < 800) this.turn((dx > 0) === this.rtl ? 1 : -1);
        return;
      }
      const now = performance.now();
      if (now - lastTap < 280) {
        clearTimeout(tapTimer); lastTap = 0;
        if (this.zoom.s > 1) { this.resetZoom(); this.applyZoom(); } else this.zoomAt(e.clientX, e.clientY, 2.5);
        return;
      }
      lastTap = now;
      const x = e.clientX / st.clientWidth;
      const zone = x < 0.3 ? 'left' : x > 0.7 ? 'right' : 'middle';
      // ダブルタップかどうかを待つのは真ん中と拡大中だけ（端のタップはすぐ送る）
      if (zone !== 'middle' && this.zoom.s === 1) {
        lastTap = 0;
        if (!this.root.classList.contains('hide-chrome')) { this.toggleChrome(false); return; }
        swallowNextClick();   // 隣の巻へ移るとビューアがいったん閉じ、その下の一覧が押されてしまう（2026-12-16）
        this.turn((zone === 'left') === this.rtl ? 1 : -1);
        return;
      }
      tapTimer = setTimeout(() => { if (this.zoom.s === 1) this.toggleChrome(); }, 280);
    };
    st.addEventListener('pointerup', up);
    st.addEventListener('pointercancel', up);
  }

  key(e) {
    if (document.querySelector('.reader .sheet')) { if (e.key === 'Escape') this.closeSheet(); return; }
    if (e.key === 'Escape') { this.close(); return; }
    // 押しっぱなしで、次の巻・前の巻まで行ってしまわない
    if (e.repeat && ['ArrowLeft', 'ArrowRight', ' '].includes(e.key)) {
      const to = this.viewOf(this.page) + (e.key === ' ' || (e.key === 'ArrowLeft') === this.rtl ? 1 : -1);
      if (this.ended || to < 0 || to >= this.views.length) { e.preventDefault(); return; }
    }
    if (e.key === 'ArrowLeft') this.turn(this.rtl ? 1 : -1);
    else if (e.key === 'ArrowRight') this.turn(this.rtl ? -1 : 1);
    else if (e.key === ' ') this.turn(1);
    else return;
    e.preventDefault();
  }

  bindSlider() {
    const s = this.slider;
    let peek = null;
    const show = () => {
      const k = Number(s.value) - 1;
      const n = this.lo + k;   // 書庫の全体での番号
      if (!peek) { peek = h('<div class="peek"><img alt=""><span></span></div>'); s.parentElement.append(peek); }
      const frac = k / Math.max(1, this.len - 1);
      const along = this.rtl ? 1 - frac : frac;
      const r = s.getBoundingClientRect(), pr = s.parentElement.getBoundingClientRect();
      const x = r.left - pr.left + 11 + along * (r.width - 22);
      peek.style.left = `${Math.max(54, Math.min(pr.width - 54, x))}px`;
      const img = peek.querySelector('img');
      const src = this.srcOf(n, true);
      if (img.getAttribute('src') !== src) img.src = src;
      peek.querySelector('span').textContent = `${k + 1} / ${this.len}`;
    };
    s.addEventListener('input', show);
    s.addEventListener('change', () => { peek?.remove(); peek = null; this.goPage(this.lo + Number(s.value) - 1); });
  }

  // ---------- シート ----------
  closeSheet() { this.root.querySelector('.sheet')?.remove(); }
  sheet(html) {
    this.closeSheet();
    const el = h(`<div class="sheet" role="dialog"><div class="grab"></div>${html}</div>`);
    this.root.append(el);
    return el;
  }
  pagesSheet() {
    const marked = marks.bookmarks ? this.bookmarks : new Set();
    // まとめた書庫は今の巻のページだけ。上に巻を切り替えるチップ
    const lo = this.lo;
    const el = this.sheet(`<div class="top" style="min-height:40px"><h1 style="font-size:17px">${this.vols ? esc(this.vols[this.vi].label) : 'ページ'}</h1><button class="icon-btn" data-act="x" aria-label="閉じる">${icon.close()}</button></div>
      ${this.vols ? `<div class="chips tight" aria-label="巻">${this.vols.map((v, i) => `<button class="chip" data-v="${i}" aria-pressed="${i === this.vi}">${esc(v.label)}</button>`).join('')}</div>` : ''}
      <div class="thumbs">${Array.from({ length: this.len }, (_, k) => lo + k).map((n) => `<button data-p="${n}" ${this.views[this.viewOf(this.page)].includes(n) ? 'aria-current="true"' : ''}>
        <img loading="lazy" src="${esc(this.srcOf(n, true))}" alt=""><span>${marked.has(n) ? '★ ' : ''}${n - lo + 1}</span></button>`).join('')}</div>`);
    el.querySelector('[data-act="x"]').addEventListener('click', () => this.closeSheet());
    el.querySelectorAll('[data-v]').forEach((b) => b.addEventListener('click', () => {
      const i = Number(b.dataset.v);
      if (i !== this.vi) { this.switchVolume(i, 'first'); this.pagesSheet(); }
    }));
    el.querySelectorAll('[data-p]').forEach((b) => b.addEventListener('click', () => { this.closeSheet(); this.toggleChrome(false); this.goPage(Number(b.dataset.p)); }));
    el.querySelector('[aria-current="true"]')?.scrollIntoView({ block: 'center' });
  }
  layoutSheet() {
    const el = this.sheet(`<div class="top" style="min-height:40px"><h1 style="font-size:17px">表示</h1><button class="icon-btn" data-act="x" aria-label="閉じる">${icon.close()}</button></div>
      <div class="list">
        <button class="item" style="width:100%" data-dir="rtl"><span class="grow">右とじ（左をタップで次へ）</span>${this.rtl ? '<span class="on">選択中</span>' : ''}</button>
        <button class="item" style="width:100%" data-dir="ltr"><span class="grow">左とじ（右をタップで次へ）</span>${!this.rtl ? '<span class="on">選択中</span>' : ''}</button>
        <button class="item" style="width:100%" data-spread><span class="grow">横向きのとき見開き</span><span class="val">${settings.spread ? 'オン' : 'オフ'}</span></button>
      </div>`);
    el.querySelector('[data-act="x"]').addEventListener('click', () => this.closeSheet());
    el.querySelectorAll('[data-dir]').forEach((b) => b.addEventListener('click', () => {
      this.rtl = b.dataset.dir === 'rtl';
      this.slider.classList.toggle('rtl-slider', this.rtl);
      this.closeSheet(); this.render(0);
    }));
    el.querySelector('[data-spread]').addEventListener('click', () => { settings.spread = !settings.spread; this.closeSheet(); this.onResize(); });
  }

  toast(text, action, fn, no) {
    this.root.querySelector('.toast')?.remove();
    const el = h(`<div class="toast" role="status"><span class="grow">${esc(text)}</span>${action ? `<button data-act="do">${esc(action)}</button><button class="plain" data-act="no">今のまま</button>` : ''}</div>`);
    this.root.append(el);
    el.querySelector('[data-act="do"]')?.addEventListener('click', () => { el.remove(); fn(); });
    el.querySelector('[data-act="no"]')?.addEventListener('click', () => { el.remove(); no?.(); });
    if (!action) setTimeout(() => el.remove(), 3000);
  }

  // ---------- 閉じる ----------
  teardown() {
    if (current === this) current = null;
    window.removeEventListener('keydown', this.onKey);
    window.removeEventListener('resize', this.onResize);
    progress.flush();
    for (const img of this.ahead.values()) if (!img.complete) img.src = '';
    this.letGo(this.root);
  }
  close() {
    this.teardown();
    // 設定の「読了したら端末から消す」：読み終えて閉じたら、保存した巻を消す
    if (this.ended && prefs.dropFinished && saved.has(this.w.id)) removeSaved(this.w.id);
    this.cb.onClose?.(this.w);
  }
}
