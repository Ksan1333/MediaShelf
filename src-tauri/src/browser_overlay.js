// Kiln のサイトの画面: Civitai・Hugging Face のページに「DL」「保存」のボタンを重ねる。
// - ページから Kiln へは何も呼ばない。押されたことはこの中の列に積み、Kiln が eval で取りに来る（__kilnSite.take）
// - Kiln からは、ボタンの状態（手持ち・DL 中・保存済み）だけを受け取る（__kilnSite.state）
// - ボタンはページとは別の固定の層（Shadow DOM）に描き、サムネイルの位置に合わせて並べる（サイトの CSS の影響を受けない）
// - サイトのダウンロードのリンク（Civitai のモデル・Hugging Face のモデルのファイル）を押したら、Kiln の配置に回す
(() => {
  "use strict";
  if (window.top !== window || window.__kilnSite) return;
  const norm = (h) => String(h || "").toLowerCase().replace(/^www\./, "");
  const host = norm(location.hostname);
  const mode = /^civitai\.(com|red|green)$/.test(host) ? "civitai" : host === "huggingface.co" ? "hf" : "";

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
      return { url: location.href, title: document.title, actions: queue.splice(0, 50), keys: shownKeys() };
    },
    state(map) {
      state = map && typeof map === "object" ? map : Object.create(null);
      for (const e of entries.values()) render(e);
    },
  };
  Object.defineProperty(window, "__kilnSite", { value: api });

  // ───── 右クリックのメニュー（どのサイトでも。Kiln 専用のメニューに替える） ─────
  // 入力欄の中は、元に戻す・切り取り・コピー・貼り付けなどのメニュー。Shift を押しながらの右クリックは、いつものメニュー（検証など）。
  // Kiln でする操作は、ボタンと同じく列に積み、Kiln が取りに来る。
  // 貼り付けは、ページからはクリップボードを読めないので、列に積んで Kiln に読んでもらい、__kilnSite.paste で受け取る
  (() => {
    // 右クリックした入力欄と、そのときの選択（メニューを開くとフォーカスが移るので、操作の前に戻す）
    let field = null;
    const isText = (el) =>
      el instanceof HTMLTextAreaElement ||
      (el instanceof HTMLInputElement && /^(text|search|url|tel|email|password|number|)$/i.test(el.type));
    function remember(el) {
      if (isText(el)) {
        let start = null;
        let end = null;
        try {
          start = el.selectionStart;
          end = el.selectionEnd;
        } catch {}
        field = { el, start, end, range: null };
      } else {
        const s = getSelection();
        field = { el, start: null, end: null, range: s && s.rangeCount && el.contains(s.anchorNode) ? s.getRangeAt(0).cloneRange() : null };
      }
    }
    function restore() {
      if (!field || !field.el.isConnected) return false;
      const { el } = field;
      el.focus({ preventScroll: true });
      if (isText(el)) {
        try {
          if (field.start != null) el.setSelectionRange(field.start, field.end);
        } catch {}
      } else if (field.range) {
        const s = getSelection();
        s.removeAllRanges();
        s.addRange(field.range);
      }
      return true;
    }
    const exec = (cmd, value) => {
      if (!restore()) return;
      try {
        document.execCommand(cmd, false, value);
      } catch {}
    };
    function selectedIn(el) {
      if (isText(el)) {
        try {
          return el.value.slice(el.selectionStart ?? 0, el.selectionEnd ?? 0);
        } catch {
          return "";
        }
      }
      return String(getSelection() || "");
    }
    Object.defineProperty(api, "paste", {
      value(text) {
        if (typeof text !== "string" || !text) return false;
        if (!restore()) return false;
        // insertText なら、サイトの入力の扱い（input イベント）にも、元に戻す（Ctrl+Z）にも乗る
        let ok = false;
        try {
          ok = document.execCommand("insertText", false, text);
        } catch {}
        if (!ok && isText(field.el)) {
          const el = field.el;
          const a = el.selectionStart ?? el.value.length;
          const b = el.selectionEnd ?? a;
          el.setRangeText(text, a, b, "end");
          el.dispatchEvent(new InputEvent("input", { bubbles: true, inputType: "insertFromPaste", data: text }));
        }
        return true;
      },
    });
    function fieldItems(el) {
      const ro = el.readOnly || el.disabled || (el.isContentEditable === false && !isText(el));
      const sel = selectedIn(el);
      const hasText = isText(el) ? el.value.length > 0 : (el.textContent || "").length > 0;
      const out = [];
      const add = (ic, tx, fn, extra = {}) => out.push({ ic, tx, fn, ...extra });
      out.push({ label: "入力欄" });
      if (!ro) {
        add("↶", "元に戻す", () => exec("undo"), { kb: "Ctrl+Z" });
        add("↷", "やり直し", () => exec("redo"), { kb: "Ctrl+Y" });
        out.push("sep");
        if (sel) add("✂", "切り取り", () => exec("cut"), { kb: "Ctrl+X" });
      }
      if (sel && !(el instanceof HTMLInputElement && el.type === "password")) add("⧉", "コピー", () => exec("copy"), { kb: "Ctrl+C" });
      if (!ro) {
        add("⎘", "貼り付け", () => send({ t: "paste" }), { kb: "Ctrl+V" });
        if (sel) add("⌫", "削除", () => exec("delete"), { kb: "Del" });
      }
      if (hasText) {
        out.push("sep");
        add("▣", "すべて選択", () => {
          if (!restore()) return;
          if (isText(el)) el.select();
          else document.execCommand("selectAll");
        }, { kb: "Ctrl+A" });
        if (!ro)
          add("✕", "すべて消す", () => {
            if (!restore()) return;
            if (isText(el)) el.select();
            else document.execCommand("selectAll");
            document.execCommand("delete");
          });
      }
      if (sel.trim() && !(el instanceof HTMLInputElement && el.type === "password")) {
        out.push("sep");
        add("✎", "焼成の本文に使う", () => send({ t: "prompt", text: sel.trim().slice(0, 4000) }));
      }
      return out;
    }
    let box = null;
    let root = null;
    let menu = null;
    const MENU_STYLE = `
    .menu { position: fixed; min-width: 230px; max-width: 340px; padding: 6px; border-radius: 12px;
      background: #1e1b18; border: 1px solid rgba(255,255,255,.14); color: #f5efe8;
      box-shadow: 0 14px 40px rgba(0,0,0,.5); font: 13px/1.4 "Yu Gothic UI", "Segoe UI", "Meiryo", sans-serif;
      pointer-events: auto; user-select: none; animation: pop .12s ease-out;
      max-height: calc(100vh - 8px); overflow-y: auto; scrollbar-width: thin; }
    .nav { display: flex; gap: 4px; padding: 2px 4px 4px; }
    .nav .item { justify-content: center; width: auto; flex: 1; padding: 7px 0; font-size: 15px; }
    @keyframes pop { from { opacity: 0; transform: scale(.97); } }
    .head { display: flex; align-items: center; gap: 6px; padding: 4px 10px 6px; color: #F08A4B; font-weight: 700; font-size: 13px; }
    .head i { width: 14px; height: 14px; border-radius: 4px; background: linear-gradient(145deg,#f08a4b,#b4501c); }
    .item { display: flex; align-items: center; gap: 10px; width: 100%; padding: 7px 10px; border: 0; border-radius: 8px;
      background: transparent; color: inherit; font: inherit; text-align: left; cursor: pointer; }
    .item .ic { width: 18px; flex: none; text-align: center; opacity: .85; }
    .item .tx { flex: 1; min-width: 0; overflow: hidden; text-overflow: ellipsis; white-space: nowrap; }
    .item .kb { color: #a8a097; font-size: 13px; }
    .item:hover, .item.hi { background: #F08A4B; color: #1c1917; }
    .item:hover .kb, .item.hi .kb { color: #1c1917; }
    .item.accent .tx { font-weight: 700; }
    .sep { height: 1px; margin: 5px 6px; background: rgba(255,255,255,.12); }
    .label { padding: 6px 10px 2px; color: #a8a097; font-size: 13px; }
    .foot { padding: 6px 10px 2px; color: #8f877e; font-size: 13px; }
    @media (prefers-reduced-motion: reduce) { .menu { animation: none; } }`;

    function ensure() {
      if (box && box.isConnected) return;
      box = document.createElement("div");
      box.style.cssText = "position:fixed;inset:0;pointer-events:none;z-index:2147483646;";
      root = box.attachShadow({ mode: "closed" });
      root.innerHTML = `<style>${MENU_STYLE}</style>`;
      document.documentElement.appendChild(box);
    }

    function close() {
      if (menu) menu.remove();
      menu = null;
    }

    async function copy(text) {
      try {
        await navigator.clipboard.writeText(text);
        return;
      } catch {}
      const ta = document.createElement("textarea");
      ta.value = text;
      ta.style.cssText = "position:fixed;left:-9999px;top:0;";
      document.body.appendChild(ta);
      ta.select();
      try {
        document.execCommand("copy");
      } catch {}
      ta.remove();
    }

    const send = (act) => queue.push(act);
    const abs = (u) => {
      try {
        return new URL(u, location.href).href;
      } catch {
        return "";
      }
    };
    const short = (s, n = 24) => (s.length > n ? s.slice(0, n) + "…" : s);
    // Civitai のモデル・画像（リンクか、いま見ているページ）
    function civitaiOf(href) {
      if (!/^civitai\.(com|red|green)$/.test(host)) return null;
      try {
        const u = new URL(href, location.href);
        if (!/^civitai\.(com|red|green)$/.test(norm(u.hostname))) return null;
        let m = u.pathname.match(/^\/models\/(\d+)/);
        if (m) return { kind: "model", act: { t: "model", id: Number(m[1]), v: Number(u.searchParams.get("modelVersionId")) || null } };
        m = u.pathname.match(/^\/images\/(\d+)/);
        if (m) return { kind: "image", act: { t: "image", id: Number(m[1]) } };
      } catch {}
      return null;
    }

    function items(ev) {
      const t = ev.target instanceof Element ? ev.target : null;
      const link = t && t.closest("a[href]");
      const href = link ? abs(link.getAttribute("href")) : "";
      const media = t && t.closest("img, video");
      const src = media ? abs(media.currentSrc || media.src || media.getAttribute("poster") || "") : "";
      const sel = String(getSelection() || "").trim();
      const out = [];
      const add = (ic, tx, fn, extra = {}) => out.push({ ic, tx, fn, ...extra });
      const sep = () => out.length && out[out.length - 1] !== "sep" && out.push("sep");

      // Civitai: リンクの先か、このページのモデル・画像
      const item = (href && civitaiOf(href)) || civitaiOf(location.href);
      if (item && item.kind === "image") {
        out.push({ label: href && civitaiOf(href) ? "この画像（Civitai）" : "このページの画像（Civitai）" });
        add("★", "この 1 枚を作例に保存", () => send({ ...item.act, whole: false }), { accent: true });
        add("▤", "投稿ごと作例に保存", () => send({ ...item.act, whole: true }));
      } else if (item && item.kind === "model") {
        out.push({ label: href && civitaiOf(href) ? "このモデル（Civitai）" : "このページのモデル（Civitai）" });
        add("↓", "Kiln でダウンロードして配置", () => send(item.act), { accent: true });
      }
      if (sel) {
        sep();
        out.push({ label: `選んだ文字「${short(sel)}」` });
        add("⧉", "コピー", () => copy(sel), { kb: "Ctrl+C" });
        add("✎", "焼成の本文に使う", () => send({ t: "prompt", text: sel.slice(0, 4000) }));
        add("⌕", "Civitai で探す", () => send({ t: "search", text: sel.slice(0, 200) }));
      }
      if (href && /^https?:/.test(href)) {
        sep();
        out.push({ label: "リンク" });
        add("⧉", "リンクのアドレスをコピー", () => copy(href));
        add("↗", "リンクを外のブラウザで開く", () => send({ t: "external", url: href }));
      }
      if (src && /^https?:/.test(src)) {
        sep();
        out.push({ label: media.tagName === "VIDEO" ? "動画" : "画像" });
        add("⧉", `${media.tagName === "VIDEO" ? "動画" : "画像"}のアドレスをコピー`, () => copy(src));
        add("↗", `${media.tagName === "VIDEO" ? "動画" : "画像"}を外のブラウザで開く`, () => send({ t: "external", url: src }));
      }
      sep();
      out.push({ label: "このページ" });
      add("⧉", "このページのアドレスをコピー", () => copy(location.href));
      add("↗", "このページを外のブラウザで開く", () => send({ t: "external", url: location.href }));
      return out;
    }

    function open(ev, fieldEl) {
      ensure();
      close();
      const list = fieldEl ? fieldItems(fieldEl) : items(ev);
      menu = document.createElement("div");
      menu.className = "menu";
      menu.setAttribute("role", "menu");
      menu.innerHTML = `<div class="head"><i></i>Kiln</div><div class="nav"></div>`;
      const buttons = [];
      // 戻る・進む・読み直すは、いちばん上にアイコンで並べる
      const nav = menu.querySelector(".nav");
      for (const [ic, title, action] of [["←", "戻る", "back"], ["→", "進む", "forward"], ["↻", "読み直す", "reload"]]) {
        const b = document.createElement("button");
        b.type = "button";
        b.className = "item";
        b.title = title;
        b.setAttribute("role", "menuitem");
        b.setAttribute("aria-label", title);
        b.textContent = ic;
        b.addEventListener("click", (e) => {
          e.preventDefault();
          e.stopPropagation();
          close();
          send({ t: "go", action });
        });
        buttons.push(b);
        nav.appendChild(b);
      }
      for (const it of list) {
        if (it === "sep") {
          menu.insertAdjacentHTML("beforeend", `<div class="sep"></div>`);
          continue;
        }
        if (it.label) {
          const d = document.createElement("div");
          d.className = "label";
          d.textContent = it.label;
          menu.appendChild(d);
          continue;
        }
        const b = document.createElement("button");
        b.type = "button";
        b.className = "item" + (it.accent ? " accent" : "");
        b.setAttribute("role", "menuitem");
        b.innerHTML = `<span class="ic"></span><span class="tx"></span>${it.kb ? '<span class="kb"></span>' : ""}`;
        b.querySelector(".ic").textContent = it.ic;
        b.querySelector(".tx").textContent = it.tx;
        if (it.kb) b.querySelector(".kb").textContent = it.kb;
        b.addEventListener("click", (e) => {
          e.preventDefault();
          e.stopPropagation();
          close();
          it.fn();
        });
        b.addEventListener("pointerenter", () => {
          for (const x of buttons) x.classList.toggle("hi", x === b);
        });
        buttons.push(b);
        menu.appendChild(b);
      }
      menu.insertAdjacentHTML("beforeend", `<div class="foot">Shift+右クリックで、いつものメニュー</div>`);
      for (const type of ["pointerdown", "mousedown", "mouseup"]) menu.addEventListener(type, (e) => e.stopPropagation());
      root.appendChild(menu);
      // 画面の中に収める
      const r = menu.getBoundingClientRect();
      const x = Math.max(4, Math.min(ev.clientX, innerWidth - r.width - 4));
      const y = ev.clientY + r.height > innerHeight - 4 ? Math.max(4, ev.clientY - r.height) : ev.clientY;
      menu.style.left = `${x}px`;
      menu.style.top = `${y}px`;
      // キーで選ぶ
      let hi = -1;
      menu.tabIndex = -1;
      menu.focus({ preventScroll: true });
      menu.addEventListener("keydown", (e) => {
        if (e.key === "Escape") {
          e.preventDefault();
          close();
        } else if (e.key === "ArrowDown" || e.key === "ArrowUp") {
          e.preventDefault();
          hi = (hi + (e.key === "ArrowDown" ? 1 : -1) + buttons.length) % buttons.length;
          buttons.forEach((x, i) => x.classList.toggle("hi", i === hi));
        } else if (e.key === "Enter" && hi >= 0) {
          e.preventDefault();
          buttons[hi].click();
        }
      });
    }

    addEventListener(
      "contextmenu",
      (ev) => {
        if (ev.shiftKey) return;
        const t = ev.target instanceof Element ? ev.target : null;
        // 選ぶ欄（select）は、いつものまま
        if (t && t.closest("select")) return;
        // 入力欄・書ける所は、入力欄のメニュー（元に戻す・切り取り・コピー・貼り付けなど）
        const input = t && t.closest("input, textarea");
        const editable = t && !input ? t.closest("[contenteditable]") : null;
        const fieldEl = input && isText(input) ? input : editable && editable.isContentEditable ? editable : null;
        if (input && !fieldEl) return; // チェックボックスなどは、いつものまま
        ev.preventDefault();
        ev.stopPropagation();
        if (fieldEl) remember(fieldEl);
        open(ev, fieldEl);
      },
      true,
    );
    const away = (e) => {
      if (menu && !(box && e.composedPath && e.composedPath().includes(box))) close();
    };
    addEventListener("pointerdown", away, true);
    addEventListener("scroll", () => close(), true);
    addEventListener("resize", () => close());
    addEventListener("blur", () => close());
    addEventListener("keydown", (e) => {
      if (e.key === "Escape") close();
    });
  })();

  if (!mode) return;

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

  /** ダウンロードのリンクが指すもの（Kiln で配置するもの） */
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

  // サイトのダウンロードのリンクは、ブラウザーで落とさずに Kiln の配置に回す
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
    border-radius: 999px; border: 1px solid rgba(255,255,255,.3); background: rgba(28,25,22,.88); color: #fff;
    display: inline-flex; align-items: center; gap: 5px; cursor: pointer; white-space: nowrap;
    font: 700 13px/1 "Yu Gothic UI", "Segoe UI", "Meiryo", sans-serif; box-shadow: 0 2px 10px rgba(0,0,0,.45);
    transition: background-color .15s, color .15s, border-color .15s, transform .15s; }
  .btn:hover { background: #F08A4B; border-color: #F08A4B; color: #1c1917; transform: translateY(-1px); }
  .btn:active { transform: scale(.95); }
  .btn svg { width: 15px; height: 15px; flex: none; }
  .btn.done { border-color: #4ade80; color: #4ade80; }
  .btn.done:hover { background: rgba(28,25,22,.95); color: #86efac; }
  .btn.busy { background: #F08A4B; border-color: #F08A4B; color: #1c1917; }
  .btn.fail { background: #dc2626; border-color: #dc2626; color: #fff; }
  .btn.off { border-color: #93c5fd; color: #bfdbfe; }
  .btn.off:hover { background: rgba(28,25,22,.95); color: #dbeafe; }
  .btn.split { padding: 0; gap: 0; overflow: hidden; }
  .btn.split:hover { background: rgba(28,25,22,.88); color: #fff; border-color: rgba(255,255,255,.3); transform: none; }
  .btn.split .seg { display: inline-flex; align-items: center; gap: 5px; height: 100%; padding: 0 10px; }
  .btn.split .seg:first-child { padding-left: 9px; }
  .btn.split .seg + .seg { border-left: 1px solid rgba(255,255,255,.3); }
  .btn.split .seg:hover { background: #F08A4B; color: #1c1917; }
  .inline { position: absolute; left: 0; top: 0; }
  .inline .btn { position: static; height: 26px; padding: 0 10px 0 8px; font-size: 13px; }
  .prog { position: absolute; left: 0; right: 0; bottom: 0; height: 5px; background: rgba(0,0,0,.55); display: none; border-radius: 0 0 10px 10px; overflow: hidden; }
  .prog i { display: block; height: 100%; width: 0; background: #F08A4B; transition: width .3s ease-out; }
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
    if (s === "queued") return ["右の欄で配置", "busy", ICON.dl];
    if (s === "fail") return ["失敗・もう一度", "fail", ICON.dl];
    return ["Kiln で配置", "", ICON.dl];
  }

  function render(e) {
    const st = state[e.key];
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
          ? `<span class="seg" data-whole="0" title="この 1 枚だけを（プロンプト・設定ごと）Kiln の作例に保存します">${icon}<span>1 枚保存</span></span><span class="seg" data-whole="1" title="この画像の投稿をまるごと（同じ投稿の画像・動画・プロンプトと投稿者も）Kiln の作例に保存します">投稿ごと</span>`
          : `${icon}<span>${text}</span>`;
      btn.title =
        e.kind === "model"
          ? cls === "done"
            ? "このモデルは手持ちにあります"
            : cls === "off"
              ? "退避先（HDD など）にあります。押すと右の欄で ON にできます"
              : "Kiln でダウンロードして、ComfyUI の models に配置します"
          : e.kind === "image"
            ? cls === "done" ? "作例に保存済みです（レシピ帳の「作例」）" : cls === "split" ? "" : "この 1 枚を（プロンプト・設定ごと）Kiln の作例に保存します"
            : "Kiln でダウンロードして、ComfyUI の models に配置します（種類は右の欄で選びます）";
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
    const e = { key: info.key, kind: info.kind, act: info.act, ov, inline, pos: null };
    btn.addEventListener(
      "click",
      (ev) => {
        ev.preventDefault();
        ev.stopPropagation();
        // 分けたボタン（画像の保存）は、押したほうで 1 枚だけか投稿ごとかを決める
        const seg = ev.target instanceof Element ? ev.target.closest(".seg") : null;
        if (btn.classList.contains("split") && !seg) return;
        queue.push(seg ? { ...e.act, whole: seg.dataset.whole === "1" } : e.act);
        // Kiln が答えるまでのあいだも、押したことが分かるようにする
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
