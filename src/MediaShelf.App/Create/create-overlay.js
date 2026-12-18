// 「集める › サイト」の Kiln から移したサイト: Civitai・Hugging Face のページに「DL」「保存」のボタンを重ねる（Kiln の browser_overlay.js から）。
// - ページから MediaShelf へは何も呼ばない。押されたことはこの中の列に積み、MediaShelf が取りに来る（__mediaShelfSite.take）
// - MediaShelf からは、ボタンの状態（手持ち・DL 中・保存済み）だけを受け取る（__mediaShelfSite.state）
// - ボタンはページとは別の固定の層（Shadow DOM）に描き、サムネイルの位置に合わせて並べる（サイトの CSS の影響を受けない）
// - サイトのダウンロードのリンク（Civitai のモデル・Hugging Face のモデルのファイル）を押したら、ComfyUI に置くほうに回す
(() => {
  "use strict";
  if (window.top !== window || window.__mediaShelfSite) return;
  const norm = (h) => String(h || "").toLowerCase().replace(/^www\./, "");
  const host = norm(location.hostname);
  const mode = /^civitai\.(com|red|green)$/.test(host) ? "civitai" : host === "huggingface.co" ? "hf" : "";
  if (!mode) return;

  const queue = [];
  let state = Object.create(null); // キー -> { s: "local" | "saved" | "busy" | "queued" | "fail", p: 0〜100 }
  const entries = new Map(); // サイトの要素 -> { key, info, ov }
  const WEIGHT = /\.(safetensors|sft|ckpt|pt|pth|bin|gguf)$/i;

  function shownKeys() {
    const keys = new Set();
    for (const [el, e] of entries) if (el.isConnected) keys.add(e.key);
    return [...keys].slice(0, 400);
  }

  const api = {
    take() {
      return { actions: queue.splice(0, 50), keys: shownKeys() };
    },
    state(map) {
      state = map && typeof map === "object" ? map : Object.create(null);
      for (const e of entries.values()) render(e);
    },
  };
  Object.defineProperty(window, "__mediaShelfSite", { value: api });

  const parse = (href) => {
    try {
      const u = new URL(href, location.href);
      return norm(u.hostname) === host || (mode === "civitai" && /^civitai\.(com|red|green)$/.test(norm(u.hostname))) ? u : null;
    } catch {
      return null;
    }
  };

  /** サムネイルのリンクが指すもの（Civitai のモデル・画像） */
  function itemOf(a) {
    if (mode !== "civitai") return null;
    const u = parse(a.getAttribute("href"));
    if (!u) return null;
    let m = u.pathname.match(/^\/models\/(\d+)/);
    if (m) {
      const v = Number(u.searchParams.get("modelVersionId")) || null;
      return { key: "m:" + m[1], kind: "model", act: { t: "model", id: Number(m[1]), v } };
    }
    m = u.pathname.match(/^\/images\/(\d+)/);
    if (m) return { key: "i:" + m[1], kind: "image", act: { t: "image", id: Number(m[1]) } };
    return null;
  }

  /** ダウンロードのリンクが指すもの（ComfyUI に置くもの） */
  function downloadOf(href) {
    const u = parse(href);
    if (!u) return null;
    if (mode === "civitai") {
      const m = u.pathname.match(/^\/api\/download\/models\/(\d+)/);
      return m ? { t: "version", id: Number(m[1]) } : null;
    }
    const m = u.pathname.match(/^\/([\w.-]+\/[\w.-]+)\/(?:resolve|blob)\/[^/]+\/(.+)$/);
    if (!m) return null;
    const path = decodeURIComponent(m[2]);
    return WEIGHT.test(path) ? { t: "hf", repo: m[1], path } : null;
  }

  // サイトのダウンロードのリンクは、ブラウザーで落とさずに ComfyUI に置くほうに回す
  document.addEventListener(
    "click",
    (e) => {
      const a = e.target instanceof Element ? e.target.closest("a[href]") : null;
      if (!a || !a.getAttribute("href")) return;
      const u = parse(a.getAttribute("href"));
      if (!u) return;
      // Hugging Face のファイル名（blob）は中身を見るリンクなのでそのまま。ダウンロード（resolve）だけ
      if (mode === "hf" && !/\/resolve\//.test(u.pathname)) return;
      const d = downloadOf(a.getAttribute("href"));
      if (!d) return;
      e.preventDefault();
      e.stopPropagation();
      queue.push(d);
    },
    true,
  );

  // ───── 見た目 ─────
  const STYLE = `
  * { box-sizing: border-box; }
  .ov { position: absolute; left: 0; top: 0; pointer-events: none; border-radius: 10px; }
  .ov[hidden] { display: none; }
  .ov.gone { visibility: hidden; }
  .btn { pointer-events: auto; position: absolute; top: 6px; right: 6px; height: 30px; padding: 0 12px 0 9px;
    border-radius: 999px; border: 1px solid rgba(255,255,255,.3); background: rgba(28,28,30,.88); color: #fff;
    display: inline-flex; align-items: center; gap: 5px; cursor: pointer; white-space: nowrap;
    font: 700 13px/1 "Yu Gothic UI", "Segoe UI", "Meiryo", sans-serif; box-shadow: 0 2px 10px rgba(0,0,0,.45);
    transition: background-color .15s, color .15s, border-color .15s, transform .15s; }
  .btn:hover { background: #0A84FF; border-color: #0A84FF; color: #FFFFFF; transform: translateY(-1px); }
  .btn:active { transform: scale(.95); }
  .btn svg { width: 15px; height: 15px; flex: none; }
  .btn.done { border-color: #30D158; color: #30D158; }
  .btn.done:hover { background: rgba(28,28,30,.95); color: #5EE07F; }
  .btn.busy { background: #0A84FF; border-color: #0A84FF; color: #FFFFFF; }
  .btn.fail { background: #FF453A; border-color: #FF453A; color: #fff; }
  .btn.off { border-color: #93c5fd; color: #bfdbfe; }
  .btn.off:hover { background: rgba(28,28,30,.95); color: #dbeafe; }
  .btn.split { padding: 0; gap: 0; overflow: hidden; }
  .btn.split:hover { background: rgba(28,28,30,.88); color: #fff; border-color: rgba(255,255,255,.3); transform: none; }
  .btn.split .seg { display: inline-flex; align-items: center; gap: 5px; height: 100%; padding: 0 10px; }
  .btn.split .seg:first-child { padding-left: 9px; }
  .btn.split .seg + .seg { border-left: 1px solid rgba(255,255,255,.3); }
  .btn.split .seg:hover { background: #0A84FF; color: #FFFFFF; }
  .inline { position: absolute; left: 0; top: 0; }
  .inline .btn { position: static; height: 26px; padding: 0 10px 0 8px; font-size: 13px; }
  .prog { position: absolute; left: 0; right: 0; bottom: 0; height: 5px; background: rgba(0,0,0,.55); display: none; border-radius: 0 0 10px 10px; overflow: hidden; }
  .prog i { display: block; height: 100%; width: 0; background: #0A84FF; transition: width .3s ease-out; }
  .ov.busy .prog { display: block; }
  @media (prefers-reduced-motion: reduce) { .btn, .prog i { transition: none; } }`;
  const STROKE = 'fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round"';
  const ICON = {
    dl: `<svg viewBox="0 0 24 24"><path d="M12 4v11.5M7 10.5l5 5 5-5M5 20h14" ${STROKE}/></svg>`,
    save: `<svg viewBox="0 0 24 24"><path d="M6.5 3.5h11v17l-5.5-4-5.5 4z" ${STROKE}/></svg>`,
    done: `<svg viewBox="0 0 24 24"><path d="M5 12.5 9.5 17 19 7.5" ${STROKE} stroke-width="2.4"/></svg>`,
  };

  let layer = null;
  function ensureLayer() {
    if (layer) return layer;
    const hostEl = document.createElement("div");
    hostEl.style.cssText = "position:fixed;inset:0;pointer-events:none;z-index:2147483000;overflow:hidden;";
    const root = hostEl.attachShadow({ mode: "closed" });
    root.innerHTML = `<style>${STYLE}</style><div class="cards"></div>`;
    document.documentElement.appendChild(hostEl);
    layer = { hostEl, cards: root.querySelector(".cards") };
    return layer;
  }
  const ours = (n) => layer && n === layer.hostEl;

  function label(kind, st) {
    const s = st && st.s;
    if (kind === "model") {
      if (s === "local") return ["手持ち", "done", ICON.done];
      if (s === "off") return ["OFF（退避中）", "off", ICON.done];
      if (s === "busy") return [st.p >= 0 ? `DL ${st.p}%` : "DL 中", "busy", ICON.dl];
      if (s === "queued") return ["待機中", "busy", ICON.dl];
      if (s === "fail") return ["失敗・もう一度", "fail", ICON.dl];
      return ["DL", "", ICON.dl];
    }
    if (kind === "image") {
      if (s === "saved") return ["保存済み", "done", ICON.done];
      if (s === "busy" || s === "queued") return ["保存中", "busy", ICON.save];
      if (s === "fail") return ["失敗・もう一度", "fail", ICON.save];
      // まだ保存していない画像は、「1 枚」と「投稿ごと」の 2 つに分けたボタン
      return ["保存", "split", ICON.save];
    }
    if (s === "local") return ["手持ち", "done", ICON.done];
    if (s === "off") return ["OFF（退避中）", "off", ICON.done];
    if (s === "busy") return [st.p >= 0 ? `${st.p}%` : "DL 中", "busy", ICON.dl];
    if (s === "queued") return ["右の欄で選ぶ", "busy", ICON.dl];
    if (s === "fail") return ["失敗・もう一度", "fail", ICON.dl];
    return ["ComfyUIに置く", "", ICON.dl];
  }

  // 手持ち・保存済みのカードは、絵を灰色で薄くする（乗せると戻る）
  const PAGE_STYLE = `
  [data-ms-have] img, [data-ms-have] video { opacity: .35 !important; filter: grayscale(1) !important; transition: opacity .2s; }
  [data-ms-have]:hover img, [data-ms-have]:hover video { opacity: .9 !important; filter: none !important; }`;

  function render(e) {
    const st = state[e.key];
    if (!e.inline) e.el.toggleAttribute("data-ms-have", !!st && (st.s === "saved" || st.s === "local" || st.s === "off"));
    const [text, cls, icon] = label(e.kind, st);
    const key = `${cls}|${text}`;
    const btn = e.ov.querySelector(".btn");
    if (btn.dataset.key !== key) {
      btn.dataset.key = key;
      e.pos = null; // 幅が変わるので、すぐ置き場所を決め直す
      queueLayout();
      btn.className = "btn" + (cls ? ` ${cls}` : "");
      btn.innerHTML =
        cls === "split"
          ? `<span class="seg" data-whole="0" title="この 1 枚だけを（プロンプト・設定ごと）参考画像に保存します">${icon}<span>保存</span></span><span class="seg" data-whole="1" title="この画像の投稿をまるごと（同じ投稿の画像・動画・プロンプトと投稿者も）参考画像に保存します">投稿ごと</span>`
          : `${icon}<span>${text}</span>`;
      btn.title =
        e.kind === "model"
          ? cls === "done"
            ? "このモデルは手持ちにあります"
            : cls === "off"
              ? "退避先（HDD など）にあります。押すと右の欄で ON にできます"
              : "ダウンロードして、ComfyUI の models に置きます"
          : e.kind === "image"
            ? cls === "done" ? "参考画像に保存済みです（作る › 生成結果）" : cls === "split" ? "" : "この 1 枚を（プロンプト・設定ごと）参考画像に保存します"
            : "ダウンロードして、ComfyUI の models に置きます（種類は右の欄で選びます）";
    }
    const busy = !!st && (st.s === "busy" || st.s === "queued");
    e.ov.classList.toggle("busy", busy);
    const bar = e.ov.querySelector(".prog i");
    if (bar) bar.style.width = st && st.p > 0 ? `${Math.min(100, st.p)}%` : "0";
  }

  function decorate(el, info, inline) {
    const old = entries.get(el);
    if (old && old.key === info.key) return;
    if (old) old.ov.remove();
    const ov = document.createElement("div");
    // 置き場所が決まるまでは見せない
    ov.className = inline ? "inline" : "ov gone";
    if (inline) ov.hidden = true;
    ov.innerHTML = `<button type="button" class="btn"></button>${inline ? "" : '<div class="prog"><i></i></div>'}`;
    const btn = ov.querySelector(".btn");
    for (const type of ["pointerdown", "mousedown", "mouseup", "touchstart"]) btn.addEventListener(type, (ev) => ev.stopPropagation(), true);
    const e = { el, key: info.key, kind: info.kind, act: info.act, ov, inline, pos: null };
    btn.addEventListener(
      "click",
      (ev) => {
        ev.preventDefault();
        ev.stopPropagation();
        // 分けたボタン（画像の保存）は、押したほうで 1 枚だけか投稿ごとかを決める
        const seg = ev.target instanceof Element ? ev.target.closest(".seg") : null;
        if (btn.classList.contains("split") && !seg) return;
        queue.push(seg ? { ...e.act, whole: seg.dataset.whole === "1" } : e.act);
        // MediaShelf が答えるまでのあいだも、押したことが分かるようにする
        const st = state[e.key];
        if (!st || st.s === "fail") {
          state[e.key] = { s: "queued" };
          render(e);
        }
      },
      true,
    );
    ensureLayer().cards.appendChild(ov);
    entries.set(el, e);
    render(e);
  }

  /** サムネイル（画像・動画）の範囲。小さすぎるものは除く */
  function thumbRect(a) {
    let l = Infinity, t = Infinity, r = -Infinity, b = -Infinity;
    for (const m of a.querySelectorAll("img, video, picture, canvas")) {
      const x = m.getBoundingClientRect();
      if (x.width < 60 || x.height < 60) continue;
      l = Math.min(l, x.left); t = Math.min(t, x.top); r = Math.max(r, x.right); b = Math.max(b, x.bottom);
    }
    return r > l ? { left: l, top: t, width: r - l, height: b - t } : null;
  }

  /** hit が el（カードのリンク）と同じカードの中にあるか（共通の祖先がカードくらいの大きさ） */
  function inCard(el, hit, r) {
    let p = el.parentElement;
    for (let i = 0; p && i < 5; i++, p = p.parentElement) {
      if (!p.contains(hit)) continue;
      const b = p.getBoundingClientRect();
      return b.width <= r.width * 1.4 + 48 && b.height <= r.height * 1.4 + 160;
    }
    return false;
  }

  // (x, y) にあるもの:
  // free … カードの画像の上（ボタンを置ける）
  // part … カードの中のサイト自身のボタン・バッジ（Civitai の「⋮」など。重ならないようによける）
  // covered … サイトのメニュー・重ねて開く画面・固定の帯の下（ボタンは出さない）
  function probe(el, r, x, y) {
    if (x < 0 || y < 0 || x >= innerWidth || y >= innerHeight) return { k: "covered" };
    const hit = document.elementsFromPoint(x, y).find((n) => !ours(n));
    if (!hit) return { k: "covered" };
    if (hit === el || el.contains(hit) || hit.contains(el)) return { k: "free" };
    if (!inCard(el, hit, r)) return { k: "covered" };
    const b = (hit.closest("button, a, input, select, [role=button]") || hit).getBoundingClientRect();
    // カード全体を覆う飾り（枠・影・グラデーション）は部品ではない
    if (b.width * b.height > r.width * r.height * 0.4) return { k: "free" };
    return { k: "part", rect: b };
  }

  const BTN_H = 30;
  const PAD = 6;
  /** ボタンの置き場所: サムネイルの右上。サイト自身のボタンがあればその左へ、行に入らなければ下の行へよける */
  function place(el, r, w) {
    let top = r.top + PAD;
    for (let row = 0; row < 3; row++) {
      if (top + BTN_H > r.top + r.height - PAD) return null;
      let right = r.left + r.width - PAD;
      let low = top + BTN_H;
      for (let step = 0; step < 5 && right - w >= r.left + PAD; step++) {
        let block = null;
        const n = Math.max(2, Math.ceil((w - 6) / 16) + 1);
        for (let k = 0; k < n && !block; k++) {
          const p = probe(el, r, right - 3 - ((w - 6) * k) / (n - 1), top + BTN_H / 2);
          if (p.k === "covered") return null;
          if (p.k === "part") block = p.rect;
        }
        if (!block) return { x: right - w, y: top };
        low = Math.max(low, block.bottom);
        right = Math.min(right - 1, block.left - PAD);
      }
      top = low + PAD;
    }
    return null;
  }

  function layout() {
    for (const [el, e] of entries) {
      if (!el.isConnected) {
        e.ov.remove();
        entries.delete(el);
        continue;
      }
      if (e.inline) {
        const r = el.getBoundingClientRect();
        const ok =
          r.width > 0 && r.height > 0 && r.bottom > 0 && r.top < innerHeight &&
          probe(el, r, r.left + Math.min(r.width / 2, 40), r.top + r.height / 2).k !== "covered";
        e.ov.hidden = !ok;
        if (!ok) continue;
        const w = e.ov.offsetWidth || 110;
        const x = r.right + 8 + w <= innerWidth ? r.right + 8 : Math.max(0, r.left - w - 8);
        e.ov.style.transform = `translate(${Math.round(x)}px, ${Math.round(r.top + r.height / 2 - 13)}px)`;
        continue;
      }
      const r = thumbRect(el);
      if (!r || r.top + r.height <= 0 || r.top >= innerHeight || r.left + r.width <= 0 || r.left >= innerWidth) {
        e.ov.classList.add("gone");
        continue;
      }
      const btn = e.ov.querySelector(".btn");
      const w = btn.offsetWidth || 64;
      const rw = Math.round(r.width);
      const rh = Math.round(r.height);
      let pos = e.pos && e.pos.w === w && e.pos.rw === rw && e.pos.rh === rh ? e.pos : null;
      if (pos) {
        // 前に決めた場所が、いまも空いているか（サイトのメニューが開いた・部品が出てきたなど）。ボタンの両端と真ん中で見る
        const kinds = [3, w / 2, w - 3].map((x) => probe(el, r, r.left + pos.dx + x, r.top + pos.dy + BTN_H / 2).k);
        if (kinds.includes("covered")) {
          e.ov.classList.add("gone");
          continue;
        }
        if (kinds.includes("part")) pos = null;
      }
      if (!pos) {
        const at = place(el, r, w);
        e.pos = pos = at ? { dx: at.x - r.left, dy: at.y - r.top, w, rw, rh } : null;
        if (!pos) {
          e.ov.classList.add("gone");
          continue;
        }
      }
      e.ov.classList.remove("gone");
      e.ov.style.transform = `translate(${Math.round(r.left)}px, ${Math.round(r.top)}px)`;
      e.ov.style.width = `${rw}px`;
      e.ov.style.height = `${rh}px`;
      // 右端をそろえる（文字が変わって幅が変わっても、右のサイトの部品には伸びない）
      btn.style.right = `${Math.round(rw - pos.dx - w)}px`;
      btn.style.top = `${Math.round(pos.dy)}px`;
    }
  }
  let queued = false;
  const queueLayout = () => {
    if (queued) return;
    queued = true;
    requestAnimationFrame(() => {
      queued = false;
      layout();
    });
  };

  function scan() {
    if (mode === "civitai") {
      for (const a of document.querySelectorAll("a[href]")) {
        if (!a.querySelector("img, video, picture, canvas")) continue;
        const info = itemOf(a);
        if (info) decorate(a, info, false);
      }
    } else if (mode === "hf") {
      // ファイルの一覧: モデルのファイル名（blob）のリンクの横に置く
      for (const a of document.querySelectorAll('a[href*="/blob/"]')) {
        const d = downloadOf(a.getAttribute("href"));
        if (d && d.t === "hf") decorate(a, { key: `f:${d.repo}/${d.path}`, kind: "file", act: d }, true);
      }
    }
    queueLayout();
  }

  function start() {
    const prev = { href: location.href };
    const sheet = new CSSStyleSheet();
    sheet.replaceSync(PAGE_STYLE);
    document.adoptedStyleSheets = [...document.adoptedStyleSheets, sheet];
    scan();
    addEventListener("scroll", queueLayout, { capture: true, passive: true });
    addEventListener("resize", queueLayout, { passive: true });
    // ページの中の移動（URL だけが変わる）や、画像の遅延読み込みで位置が変わったとき
    setInterval(() => {
      if (prev.href !== location.href) {
        prev.href = location.href;
        scan();
      } else queueLayout();
    }, 500);
    let timer = 0;
    new MutationObserver(() => {
      clearTimeout(timer);
      timer = setTimeout(scan, 250);
    }).observe(document.documentElement, { childList: true, subtree: true });
  }
  if (document.readyState === "loading") document.addEventListener("DOMContentLoaded", start, { once: true });
  else start();
})();
