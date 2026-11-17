// 作例のビュワー（MediaShelf のビューアにならう）: 左に作例の一覧、真ん中に黒い舞台、下に位置のつまみ・前後・スライドショー・
// 拡大縮小と、操作の帯（情報・お気に入り・焼成の画面に反映・プロンプトをコピー・元のページ・場所を開く・削除・その他）、
// 右に情報の欄（投稿者・投稿・生成の設定・使われたモデル〔手持ちにないものはダウンロード〕・プロンプト）。
// どの画面からでも openRefViewer() で開き、App に置いた <RefViewerHost /> が描く。
//
// キー: ← → ↑ ↓・Space・Backspace・PageUp/PageDown で前後、Home/End で最初と最後、Ctrl+← → で前後の投稿、
// Ctrl+ホイール・Ctrl+＋/－ で拡大縮小（100〜400%。100% が画面に合わせた大きさ）、Ctrl+0 で画面に合わせる、
// R で回す、S でスライドショー（右クリックで間隔）、I で情報の欄、F でお気に入り、F11 で画像だけ、Delete で削除、
// Esc で画像だけをやめる／閉じる。ホイールで前後、拡大しているときはドラッグで動かす。画像を押してもめくらない。
import { useEffect, useLayoutEffect, useMemo, useRef, useState, useSyncExternalStore, type MouseEvent as ReactMouseEvent } from "react";
import { revealItemInDir } from "@tauri-apps/plugin-opener";
import { Icon } from "./icons";
import { ask, openMenu, toast, type MenuItem } from "./Overlay";
import { RefModels, RefSource, type ModelCtx } from "./RefInfo";
import { RefThumb } from "./RefMedia";
import { api, fileUrl, type FirePreset, type RefView } from "../lib/api";
import { settingRows } from "../lib/civitai";
import { fmtSaved, isVideoRef, presetFromRef } from "../lib/refs";

/** 一覧を絞る（同じ投稿・同じ投稿者の作例・お気に入り・今回保存した作例） */
export interface RefScope {
  /** 一覧の上に出す説明（例: 「投稿 #123 だけ」） */
  label: string;
  postId?: string | null;
  /** 投稿者（作例に書かれた名前） */
  author?: string | null;
  /** お気に入りだけ */
  favorite?: boolean;
  /** Civitai の画像の id */
  sourceIds?: string[];
}

export interface RefViewerRequest {
  /** 並べる作例（なければ、保存したものをすべて新しい順に読む） */
  items?: RefView[];
  /** 最初に出す作例（Kiln の作例の id） */
  startId?: number | null;
  /** 最初に出す作例（Civitai の画像の id） */
  startSourceId?: string | null;
  /** 一覧を絞る（「すべて」で外せる） */
  scope?: RefScope | null;
  /** 作例を消したとき（開いた側の一覧を読み直す） */
  onChanged?: () => void;
  /** 「戻る」・Esc で閉じたとき（開いた側の画面に戻す。焼成・サイトの画面へ移るときは呼ばない） */
  onClosed?: () => void;
}

// ---- どの画面からでも開けるよう、開いているかをこのファイルに持つ ----
type Open = RefViewerRequest & { nonce: number };
let opened: Open | null = null;
const listeners = new Set<() => void>();
const setOpened = (v: Open | null) => {
  opened = v;
  listeners.forEach((l) => l());
};
const subscribe = (l: () => void) => {
  listeners.add(l);
  return () => {
    listeners.delete(l);
  };
};

/** 作例のビュワーを開く */
export function openRefViewer(req: RefViewerRequest = {}) {
  setOpened({ ...req, nonce: Date.now() });
}

/** 作例のビュワーが開いているか（サイトの画面は、開いている間はサイトを隠す） */
export function useRefViewerOpen(): boolean {
  return useSyncExternalStore(subscribe, () => opened !== null);
}

export function RefViewerHost({ onUse, onOpenSite, models }: { onUse: (p: FirePreset) => void; onOpenSite: (url?: string) => void; models: ModelCtx }) {
  const req = useSyncExternalStore(subscribe, () => opened);
  if (!req) return null;
  const close = () => setOpened(null);
  const back = () => {
    close();
    req.onClosed?.();
  };
  return (
    <RefViewer
      key={req.nonce}
      req={req}
      models={models}
      onClose={back}
      onUse={(p) => {
        close();
        onUse(p);
      }}
      onOpenSite={(url) => {
        close();
        onOpenSite(url);
      }}
    />
  );
}

// ---- 覚えておくもの（この PC のこの画面だけ） ----
const INFO_KEY = "kiln.refViewer.info";
const INTERVAL_KEY = "kiln.refViewer.interval";
function readLocal<T>(key: string, fallback: T): T {
  try {
    const v = localStorage.getItem(key);
    return v == null ? fallback : (JSON.parse(v) as T);
  } catch {
    return fallback;
  }
}
function writeLocal(key: string, value: unknown) {
  try {
    localStorage.setItem(key, JSON.stringify(value));
  } catch {
    // 覚えられなくても動く
  }
}

const ZOOM_MIN = 1;
const ZOOM_MAX = 4;
const ZOOM_STEP = 1.25;
/** 画像のまわりのすき間 */
const MARGIN = 12;
const clamp = (v: number, lo: number, hi: number) => Math.min(hi, Math.max(lo, v));
/** 文字を打つ欄（つまみ・チェックは除く） */
const typing = (el: EventTarget | null) =>
  el instanceof HTMLElement &&
  (el.isContentEditable ||
    el.tagName === "TEXTAREA" ||
    el.tagName === "SELECT" ||
    (el instanceof HTMLInputElement && !["range", "checkbox", "radio", "button"].includes(el.type)));
const pressable = (el: EventTarget | null) => el instanceof HTMLElement && ["BUTTON", "A", "SUMMARY"].includes(el.tagName);
const fileName = (p: string) => p.split(/[\\/]/).pop() ?? p;
const folderOf = (p: string) => p.slice(0, Math.max(0, p.length - fileName(p).length - 1));
const titleOf = (r: RefView) => r.author ?? `画像 #${r.sourceId}`;
function kindOf(p: string): string {
  const ext = (fileName(p).split(".").pop() ?? "").toLowerCase();
  return { png: "PNG 画像", jpg: "JPEG 画像", jpeg: "JPEG 画像", webp: "WebP 画像", gif: "GIF 画像", avif: "AVIF 画像" }[ext] ?? (ext ? `${ext.toUpperCase()} ファイル` : "—");
}

function inScope(r: RefView, s: RefScope | null, ids: Set<string> | null): boolean {
  if (!s) return true;
  if (s.postId != null && r.postId !== s.postId) return false;
  if (s.author != null && r.author !== s.author) return false;
  if (s.favorite && r.favoriteAt == null) return false;
  if (ids && !ids.has(r.sourceId)) return false;
  return true;
}

function pickStart(list: RefView[], req: RefViewerRequest): number | null {
  const hit = list.find((r) => (req.startId != null && r.id === req.startId) || (req.startSourceId != null && r.sourceId === req.startSourceId));
  return (hit ?? list[0])?.id ?? null;
}

const copy = (text: string, what: string) =>
  navigator.clipboard
    .writeText(text)
    .then(() => toast(`${what}をコピーしました`, "good"))
    .catch((e) => toast(`コピーできませんでした: ${String(e)}`, "bad"));

function RefViewer({
  req,
  models,
  onClose,
  onUse,
  onOpenSite,
}: {
  req: Open;
  models: ModelCtx;
  onClose: () => void;
  onUse: (p: FirePreset) => void;
  onOpenSite: (url?: string) => void;
}) {
  const [all, setAll] = useState<RefView[] | null>(req.items ?? null);
  const [error, setError] = useState<string | null>(null);
  const [scope, setScope] = useState<RefScope | null>(req.scope ?? null);
  const [curId, setCurId] = useState<number | null>(() => {
    if (!req.items) return null;
    const ids = req.scope?.sourceIds ? new Set(req.scope.sourceIds) : null;
    return pickStart(
      req.items.filter((r) => inScope(r, req.scope ?? null, ids)),
      req,
    );
  });
  const [info, setInfoState] = useState<boolean>(() => readLocal(INFO_KEY, true));
  const [full, setFull] = useState(false);
  const [playing, setPlaying] = useState(false);
  const [interval, setIntervalState] = useState<number>(() => readLocal(INTERVAL_KEY, 5));
  const [applying, setApplying] = useState(false);
  const [zoom, setZoom] = useState(1);
  const [rot, setRot] = useState(0);
  const [pan, setPan] = useState({ x: 0, y: 0 });
  const [nat, setNat] = useState<{ w: number; h: number } | null>(null);
  const [stage, setStage] = useState({ w: 0, h: 0 });
  const rootRef = useRef<HTMLDivElement>(null);
  const stageRef = useRef<HTMLDivElement>(null);
  const curItemRef = useRef<HTMLButtonElement>(null);
  const drag = useRef<{ x: number; y: number; px: number; py: number } | null>(null);

  const setInfo = (v: boolean) => {
    setInfoState(v);
    writeLocal(INFO_KEY, v);
  };
  const setInterval_ = (s: number) => {
    setIntervalState(s);
    writeLocal(INTERVAL_KEY, s);
  };

  // 並べるものを渡されなければ、保存した作例をすべて読む
  useEffect(() => {
    if (req.items) return;
    api
      .refsList({ text: "", postId: null, sort: "new" })
      .then((list) => {
        setAll(list);
        const ids = req.scope?.sourceIds ? new Set(req.scope.sourceIds) : null;
        let scoped = list.filter((r) => inScope(r, req.scope ?? null, ids));
        if (req.scope && scoped.length === 0) {
          // 絞った先が 1 枚もなければ（消したなど）、すべてを出す
          setScope(null);
          scoped = list;
        }
        setCurId(pickStart(scoped, req));
      })
      .catch((e) => setError(String(e)));
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, []);

  // 開いたらビュワーにフォーカスし、閉じたら元の場所に戻す
  useEffect(() => {
    const before = document.activeElement instanceof HTMLElement ? document.activeElement : null;
    rootRef.current?.focus();
    return () => before?.focus();
  }, []);

  const scopeIds = useMemo(() => (scope?.sourceIds ? new Set(scope.sourceIds) : null), [scope]);
  const list = useMemo(() => (all ? all.filter((r) => inScope(r, scope, scopeIds)) : []), [all, scope, scopeIds]);
  const found = list.findIndex((r) => r.id === curId);
  const index = Math.max(0, found);
  const cur = list[index] ?? null;
  const count = list.length;

  // 画像が変わったら、拡大・回転・位置を戻す
  useEffect(() => {
    setZoom(1);
    setRot(0);
    setPan({ x: 0, y: 0 });
    setNat(null);
  }, [cur?.id]);

  // 一覧の中の今の作例が見えるようにする
  useEffect(() => {
    curItemRef.current?.scrollIntoView({ block: "nearest" });
  }, [cur?.id, full, scope]);

  // 前後の画像を先に読んでおく
  useEffect(() => {
    for (const r of [list[index + 1], list[index - 1]]) {
      // 動画は先に読まない（大きい）
      if (r && !isVideoRef(r)) new Image().src = fileUrl(r.filePath);
    }
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [cur?.id, count]);

  // 画像を出す場所の大きさ
  useLayoutEffect(() => {
    const el = stageRef.current;
    if (!el) return;
    const ro = new ResizeObserver(([e]) => setStage({ w: e.contentRect.width, h: e.contentRect.height }));
    ro.observe(el);
    return () => ro.disconnect();
  }, []);

  // 大きさの計算（100% は画面に合わせた大きさ）
  const nw = nat?.w || cur?.width || 1;
  const nh = nat?.h || cur?.height || 1;
  const turned = rot % 180 !== 0;
  const bw = turned ? nh : nw;
  const bh = turned ? nw : nh;
  const fit = stage.w > MARGIN * 2 && stage.h > MARGIN * 2 ? Math.min((stage.w - MARGIN * 2) / bw, (stage.h - MARGIN * 2) / bh) : 0;
  const scale = fit * zoom;
  const maxX = Math.max(0, (bw * scale - stage.w) / 2 + MARGIN);
  const maxY = Math.max(0, (bh * scale - stage.h) / 2 + MARGIN);
  const clampPan = (x: number, y: number) => ({ x: clamp(x, -maxX, maxX), y: clamp(y, -maxY, maxY) });

  const go = (i: number) => {
    const r = list[clamp(i, 0, count - 1)];
    if (r) setCurId(r.id);
  };
  const step = (d: number) => go(index + d);
  /** 前後の投稿の最初の作例の位置（なければ -1） */
  const postTarget = (d: 1 | -1): number => {
    if (!cur) return -1;
    let i = index;
    while (i + d >= 0 && i + d < count && list[i + d].postId === cur.postId) i += d;
    i += d;
    if (i < 0 || i >= count) return -1;
    if (d < 0) {
      const p = list[i].postId;
      while (i - 1 >= 0 && list[i - 1].postId === p) i -= 1;
    }
    return i;
  };
  const postStep = (d: 1 | -1) => {
    const i = postTarget(d);
    if (i >= 0) go(i);
  };
  const zoomTo = (z: number) => {
    const nz = clamp(Math.round(z * 100) / 100, ZOOM_MIN, ZOOM_MAX);
    setZoom(nz);
    if (nz <= 1) setPan({ x: 0, y: 0 });
    else setPan((p) => ({ x: (p.x * nz) / zoom, y: (p.y * nz) / zoom }));
  };
  const zoomBy = (f: number) => zoomTo(zoom * f);
  const rotate = () => {
    setRot((r) => (r + 90) % 360);
    setPan({ x: 0, y: 0 });
  };

  // ホイール: 前後（Ctrl なら拡大縮小）。WebView の拡大・スクロールにさせないよう、受け身でない受け方にする
  const wheelRef = useRef({ step, zoomBy });
  wheelRef.current = { step, zoomBy };
  useEffect(() => {
    const el = stageRef.current;
    if (!el) return;
    let acc = 0;
    let last = 0;
    let lastStep = 0;
    const onWheel = (e: WheelEvent) => {
      e.preventDefault();
      if (e.ctrlKey) {
        wheelRef.current.zoomBy(e.deltaY < 0 ? 1.15 : 1 / 1.15);
        return;
      }
      const now = performance.now();
      if (now - last > 400) acc = 0;
      last = now;
      acc += e.deltaY;
      // タッチパッドの惰性で何枚も進まないよう、めくった直後は少し待つ
      if (Math.abs(acc) >= 60 && now - lastStep > 160) {
        wheelRef.current.step(acc > 0 ? 1 : -1);
        acc = 0;
        lastStep = now;
      }
    };
    el.addEventListener("wheel", onWheel, { passive: false });
    return () => el.removeEventListener("wheel", onWheel);
  }, []);

  // スライドショー: 間隔ごとに次へ。最後の作例を出したら止まる
  useEffect(() => {
    if (!playing) return;
    const t = setTimeout(() => {
      if (index + 1 >= count - 1) setPlaying(false);
      if (index + 1 < count) go(index + 1);
    }, interval * 1000);
    return () => clearTimeout(t);
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [playing, cur?.id, interval, count]);
  const togglePlay = () => {
    if (playing) return setPlaying(false);
    if (count < 2) return;
    if (index >= count - 1) go(0);
    setPlaying(true);
  };
  const intervalMenu = (e: ReactMouseEvent) =>
    openMenu(
      e,
      [3, 5, 10].map((s) => ({ label: `${s} 秒ごと${s === interval ? "（いま）" : ""}`, onSelect: () => setInterval_(s) })),
    );

  // 使われたモデルを調べている間に閉じたら、調べ終わっても焼成の画面に移らない
  const alive = useRef(true);
  useEffect(() => {
    alive.current = true;
    return () => {
      alive.current = false;
    };
  }, []);
  /** 焼成の画面に入れる。img2img なら、この作例の画像をもとの画像にする */
  async function apply(img2img = false) {
    if (!cur) return;
    setApplying(true);
    try {
      const { preset } = await presetFromRef(cur, { img2img });
      if (alive.current) onUse(preset);
    } finally {
      if (alive.current) setApplying(false);
    }
  }

  async function remove() {
    if (!cur) return;
    const target = cur;
    const ok = await ask({ title: "この作例を削除しますか？", message: "保存した画像のファイルも消します（Civitai の元のページには残っています）。", ok: "削除する", danger: true });
    rootRef.current?.focus();
    if (!ok) return;
    try {
      await api.refsDelete(target.id);
      const rest = (all ?? []).filter((r) => r.id !== target.id);
      let restList = rest.filter((r) => inScope(r, scope, scopeIds));
      if (scope && restList.length === 0) {
        setScope(null);
        restList = rest;
      }
      setAll(rest);
      setCurId(restList[Math.min(index, restList.length - 1)]?.id ?? null);
      req.onChanged?.();
      toast("作例を削除しました");
      if (rest.length === 0) onClose();
    } catch (e) {
      toast(String(e), "bad");
    }
  }

  /** 今の作例をお気に入りにする・外す（F） */
  async function toggleFavorite() {
    if (!cur) return;
    const target = cur;
    const on = target.favoriteAt == null;
    try {
      await api.refsSetFavorite([target.id], on);
      const now = Math.floor(Date.now() / 1000);
      const next = (all ?? []).map((r) => (r.id === target.id ? { ...r, favoriteAt: on ? now : null } : r));
      // お気に入りだけを見ているときに外したら、次の作例へ（削除と同じ）
      if (!on && scope?.favorite) {
        let restList = next.filter((r) => inScope(r, scope, scopeIds));
        if (restList.length === 0) {
          setScope(null);
          restList = next;
        }
        setCurId(restList[Math.min(index, restList.length - 1)]?.id ?? null);
      }
      setAll(next);
      req.onChanged?.();
      toast(on ? "お気に入りにしました" : "お気に入りから外しました", on ? "good" : undefined);
    } catch (e) {
      toast(String(e), "bad");
    }
  }
  const favLabel = cur?.favoriteAt != null ? "お気に入りから外す（F）" : "お気に入りにする（F）";

  const reveal = () => cur && revealItemInDir(cur.filePath).catch((e) => toast(`エクスプローラーで開けませんでした: ${String(e)}`, "bad"));
  const openFolder = () => api.refsOpenFolder().catch((e) => toast(String(e instanceof Error ? e.message : e), "bad"));
  const samePost = (postId = cur?.postId) => postId && setScope({ label: `投稿 #${postId} だけ`, postId });
  const sameAuthor = (author = cur?.author) => author && setScope({ label: `${author} の作例だけ`, author });
  const infoRef = useRef<HTMLElement>(null);
  /** 情報の欄の「使われたモデル」を見せる */
  const showModels = () => {
    setInfo(true);
    setTimeout(() => infoRef.current?.querySelector(".ref-models")?.scrollIntoView({ block: "start", behavior: "smooth" }), 60);
  };

  const moreItems = (): MenuItem[] => [
    { label: "作例のフォルダを開く", onSelect: openFolder },
    { label: "使われたモデル・ダウンロード（情報の欄）", onSelect: showModels, disabled: !cur?.generation },
    "separator",
    ...(scope
      ? [{ label: "すべての作例に戻す", onSelect: () => setScope(null) }]
      : [
          { label: "同じ投稿の作例だけにする", onSelect: () => samePost(), disabled: !cur?.postId },
          { label: "同じ投稿者の作例だけにする", onSelect: () => sameAuthor(), disabled: !cur?.author },
          { label: "お気に入りだけにする", onSelect: () => setScope({ label: "お気に入りだけ", favorite: true }), disabled: !(all ?? []).some((r) => r.favoriteAt != null) },
        ]),
    "separator",
    { label: "この画像で img2img（焼成の画面へ）", onSelect: () => void apply(true), disabled: !cur || applying || isVideoRef(cur) },
    { label: "ネガティブをコピー", onSelect: () => cur && copy(cur.negative, "ネガティブ"), disabled: !cur?.negative },
    { label: "画像の場所（パス）をコピー", onSelect: () => cur && copy(cur.filePath, "画像の場所"), disabled: !cur },
    "separator",
    { label: "回す（R）", onSelect: rotate, disabled: !cur },
    { label: "画像だけにする（F11）", onSelect: () => setFull(true) },
  ];
  const stageMenu = (e: ReactMouseEvent) => {
    if (!cur) return;
    openMenu(e, [
      { label: favLabel, onSelect: () => void toggleFavorite() },
      { label: "焼成の画面に反映", onSelect: () => void apply(), disabled: !cur.prompt || applying },
      { label: "この画像で img2img", onSelect: () => void apply(true), disabled: applying || isVideoRef(cur) },
      { label: "プロンプトをコピー", onSelect: () => copy(cur.prompt, "プロンプト"), disabled: !cur.prompt },
      { label: "元のページを開く（サイトの画面）", onSelect: () => onOpenSite(cur.pageUrl) },
      { label: "場所を開く（エクスプローラー）", onSelect: reveal },
      "separator",
      ...moreItems(),
      "separator",
      { label: "削除", onSelect: () => void remove(), danger: true },
    ]);
  };

  /** Tab でビュワーの外（後ろの画面）に出ないようにする */
  function trapTab(e: KeyboardEvent) {
    const root = rootRef.current;
    if (!root) return;
    const els = [...root.querySelectorAll<HTMLElement>("button:not(:disabled), input:not(:disabled)")].filter((el) => el.getClientRects().length > 0);
    if (els.length === 0) return;
    const i = els.indexOf(document.activeElement as HTMLElement);
    if (e.shiftKey ? i <= 0 : i === -1 || i === els.length - 1) {
      e.preventDefault();
      (e.shiftKey ? els[els.length - 1] : els[0]).focus();
    }
  }

  // キーは窓で受ける（メニュー・ダイアログを閉じてフォーカスが外れても効くように）。後ろの画面のキー操作には渡さない
  const keyRef = useRef<(e: KeyboardEvent) => void>(() => {});
  keyRef.current = (e: KeyboardEvent) => {
    if (e.isComposing) return;
    if (e.key === "Escape") {
      e.preventDefault();
      if (full) setFull(false);
      else onClose();
      return;
    }
    if (e.key === "F11") {
      e.preventDefault();
      setFull((f) => !f);
      return;
    }
    if (e.key === "Tab") return trapTab(e);
    if (typing(e.target)) return;
    if (pressable(e.target) && (e.key === " " || e.key === "Enter")) return;
    const ctrl = e.ctrlKey || e.metaKey;
    const handled = (() => {
      if (ctrl && e.key === "ArrowLeft") return postStep(-1), true;
      if (ctrl && e.key === "ArrowRight") return postStep(1), true;
      if (ctrl && (e.key === "+" || e.key === "=" || e.key === ";")) return zoomBy(ZOOM_STEP), true;
      if (ctrl && e.key === "-") return zoomBy(1 / ZOOM_STEP), true;
      if (ctrl && e.key === "0") return zoomTo(1), true;
      if (ctrl || e.altKey) return false;
      switch (e.key) {
        case "ArrowLeft":
        case "ArrowUp":
        case "PageUp":
        case "Backspace":
          return step(-1), true;
        case "ArrowRight":
        case "ArrowDown":
        case "PageDown":
        case " ":
          return step(1), true;
        case "Home":
          return go(0), true;
        case "End":
          return go(count - 1), true;
        case "r":
        case "R":
          return cur && rotate(), true;
        case "s":
        case "S":
          return togglePlay(), true;
        case "i":
        case "I":
          return setInfo(!info), true;
        case "f":
        case "F":
          return void toggleFavorite(), true;
        case "Delete":
          return void remove(), true;
        default:
          return false;
      }
    })();
    if (handled) e.preventDefault();
  };
  useEffect(() => {
    const onKey = (e: KeyboardEvent) => {
      // 右クリックのメニュー・確認のダイアログの中のキーは、そちらに任せる
      if (e.target instanceof Element && e.target.closest(".ctx-menu, dialog")) return;
      e.stopPropagation();
      // メニュー・ダイアログが開いている間は、ビュワーのキーにしない（Esc でビュワーだけ閉じてメニューを残さない）
      if (document.querySelector(".ctx-menu, dialog[open]")) return;
      keyRef.current(e);
    };
    window.addEventListener("keydown", onKey, true);
    return () => window.removeEventListener("keydown", onKey, true);
  }, []);

  const g = cur?.generation ?? null;
  const loading = !all && !error;

  return (
    <div ref={rootRef} className={`rv${full ? " full" : ""}${info && !full ? " with-info" : ""}`} role="dialog" aria-modal="true" aria-label="作例のビュワー" tabIndex={-1}>
      {!full && (
        <nav className="rv-list" aria-label="作例の一覧">
          <div className="rv-list-head">
            <span>
              作例（{count}）{scope && <span className="rv-list-note">{scope.label}</span>}
            </span>
            {scope && (
              <button type="button" className="btn small" onClick={() => setScope(null)} title="絞り込みをやめて、保存したすべての作例を並べます">
                すべて
              </button>
            )}
          </div>
          <div className="rv-list-body">
            {list.map((r, i) => (
              <button
                key={r.id}
                ref={i === index ? curItemRef : undefined}
                type="button"
                className="rv-item"
                aria-current={i === index ? "true" : undefined}
                onClick={() => go(i)}
                title={r.prompt || "プロンプトなし"}
              >
                <RefThumb r={r} compact />
                <span className="rv-item-text">
                  <span className="rv-item-title">
                    {r.favoriteAt != null && <Icon name="heartOn" size={13} className="rv-item-fav" />}
                    {titleOf(r)}
                  </span>
                  <span className="rv-item-sub">
                    {r.baseModel || "—"}・{r.prompt || "（プロンプトなし）"}
                  </span>
                </span>
              </button>
            ))}
          </div>
        </nav>
      )}

      <div className="rv-main">
        {!full && (
          <header className="rv-top">
            <button type="button" className="btn rv-back" onClick={onClose} title="閉じて、前の画面に戻ります（Esc）">
              <Icon name="back" size={18} />
              戻る
            </button>
            <span className="rv-title">{cur ? titleOf(cur) : "作例"}</span>
            {count > 0 && (
              <span className="rv-count">
                {index + 1} / {count}
              </span>
            )}
            <span className="rv-spacer" />
            <button type="button" className="btn rv-pill" onClick={openFolder} title="作例の画像を置いているフォルダを、エクスプローラーで開きます">
              <Icon name="folder" size={16} />
              作例のフォルダを開く
            </button>
            <button type="button" className="rv-round" onClick={() => setFull(true)} disabled={!cur} aria-label="画像だけにする（F11）" title="画像だけにする（F11）">
              <Icon name="expand" size={18} />
            </button>
          </header>
        )}

        <div
          ref={stageRef}
          className={`rv-stage${zoom > 1 ? " zoomed" : ""}`}
          onContextMenu={stageMenu}
          onPointerDown={(e) => {
            if (zoom <= 1 || e.button !== 0) return;
            drag.current = { x: e.clientX, y: e.clientY, px: pan.x, py: pan.y };
            e.currentTarget.setPointerCapture(e.pointerId);
          }}
          onPointerMove={(e) => {
            const d = drag.current;
            if (d) setPan(clampPan(d.px + e.clientX - d.x, d.py + e.clientY - d.y));
          }}
          onPointerUp={() => (drag.current = null)}
          onPointerCancel={() => (drag.current = null)}
        >
          {cur && fit > 0 && isVideoRef(cur) ? (
            // 動画はそのまま再生する（音は消して始める。下の操作で音を出せる）
            <video
              key={cur.id}
              className="rv-img rv-video"
              src={fileUrl(cur.filePath)}
              poster={cur.thumbPath ? fileUrl(cur.thumbPath) : undefined}
              aria-label={cur.prompt ? `作例の動画: ${cur.prompt.slice(0, 80)}` : "作例の動画"}
              controls
              autoPlay
              loop
              muted
              playsInline
              onLoadedMetadata={(e) => setNat({ w: e.currentTarget.videoWidth, h: e.currentTarget.videoHeight })}
              style={{ width: nw * scale, height: nh * scale, transform: `translate(-50%, -50%) translate(${pan.x}px, ${pan.y}px) rotate(${rot}deg)` }}
            />
          ) : cur && fit > 0 ? (
            <img
              key={cur.id}
              className="rv-img"
              src={fileUrl(cur.filePath)}
              alt={cur.prompt ? `作例: ${cur.prompt.slice(0, 80)}` : "作例の画像"}
              draggable={false}
              onLoad={(e) => setNat({ w: e.currentTarget.naturalWidth, h: e.currentTarget.naturalHeight })}
              style={{ width: nw * scale, height: nh * scale, transform: `translate(-50%, -50%) translate(${pan.x}px, ${pan.y}px) rotate(${rot}deg)` }}
            />
          ) : null}
          {loading && <p className="rv-empty">読み込んでいます…</p>}
          {error && <p className="rv-empty bad-text">{error}</p>}
          {all && count === 0 && (
            <div className="rv-empty">
              <p>作例はまだありません。サイトの画面で Civitai の画像の右上の「保存」を押すと、ここで見られます。</p>
              <button type="button" className="btn" onClick={() => onOpenSite()}>
                サイトの画面を開く
              </button>
            </div>
          )}
          {full && <span className="rv-full-hint">Esc・F11 で戻る</span>}
        </div>

        {!full && (
          <div className="rv-controls">
            <div className="rv-slider-row">
              <input
                type="range"
                className="rv-slider"
                min={1}
                max={Math.max(1, count)}
                value={count ? index + 1 : 1}
                disabled={count < 2}
                onChange={(e) => go(Number(e.target.value) - 1)}
                aria-label="何枚目を見るか"
              />
              <span className="rv-count">{count ? `${index + 1} / ${count}` : "0 / 0"}</span>
            </div>
            <div className="rv-buttons">
              <div className="rv-group">
                <button type="button" className="btn rv-pill" onClick={() => postStep(-1)} disabled={postTarget(-1) < 0} title="前の投稿の作例へ（Ctrl+←）">
                  <Icon name="skipBack" size={16} />
                  投稿
                </button>
                <button type="button" className="btn rv-pill" onClick={() => postStep(1)} disabled={postTarget(1) < 0} title="次の投稿の作例へ（Ctrl+→）">
                  投稿
                  <Icon name="skipForward" size={16} />
                </button>
              </div>
              <div className="rv-group center">
                <button type="button" className="rv-round big" onClick={() => step(-1)} disabled={index === 0 || count === 0} aria-label="前の作例（←）" title="前の作例（←）">
                  <Icon name="back" />
                </button>
                <button
                  type="button"
                  className={`rv-play${playing ? " on" : ""}`}
                  onClick={togglePlay}
                  onContextMenu={intervalMenu}
                  disabled={count < 2}
                  aria-label={playing ? "スライドショーを止める（S）" : `スライドショー（S）。${interval} 秒ごと・右クリックで間隔を変える`}
                  title={playing ? "スライドショーを止める（S）" : `スライドショー（S）。${interval} 秒ごと・右クリックで間隔を変える`}
                >
                  <Icon name={playing ? "pause" : "play"} />
                </button>
                <button type="button" className="rv-round big" onClick={() => step(1)} disabled={index >= count - 1} aria-label="次の作例（→）" title="次の作例（→）">
                  <Icon name="forward" />
                </button>
              </div>
              <div className="rv-group end">
                <button type="button" className="rv-round" onClick={() => zoomBy(1 / ZOOM_STEP)} disabled={!cur || zoom <= ZOOM_MIN} aria-label="縮小（Ctrl+－）" title="縮小（Ctrl+－）">
                  <Icon name="zoomOut" size={18} />
                </button>
                <button type="button" className="btn rv-pill rv-zoom" onClick={() => zoomTo(1)} disabled={!cur} title="画面に合わせる（Ctrl+0）">
                  {Math.round(zoom * 100)}%
                </button>
                <button type="button" className="rv-round" onClick={() => zoomBy(ZOOM_STEP)} disabled={!cur || zoom >= ZOOM_MAX} aria-label="拡大（Ctrl+＋）" title="拡大（Ctrl+＋）">
                  <Icon name="zoomIn" size={18} />
                </button>
                <button type="button" className="rv-round" onClick={rotate} disabled={!cur} aria-label="回す（R）" title="回す（R）">
                  <Icon name="rotate" size={18} />
                </button>
              </div>
            </div>
          </div>
        )}

        {!full && (
          <div className="rv-actions" role="toolbar" aria-label="作例の操作">
            <button type="button" className={`btn rv-pill${info ? " on" : ""}`} aria-pressed={info} onClick={() => setInfo(!info)} title="情報の欄（I）">
              <Icon name="info" size={16} />
              情報
            </button>
            <button
              type="button"
              className={`btn rv-pill rv-fav${cur?.favoriteAt != null ? " on" : ""}`}
              aria-pressed={cur?.favoriteAt != null}
              onClick={() => void toggleFavorite()}
              disabled={!cur}
              title={favLabel}
            >
              <Icon name={cur?.favoriteAt != null ? "heartOn" : "heart"} size={16} />
              お気に入り
            </button>
            <button type="button" className="btn primary rv-pill" onClick={() => void apply()} disabled={!cur?.prompt || applying} title="同じプロンプト・設定（手持ちのモデル・LoRA）で、焼成の画面に入れます">
              {applying ? "使われたモデルを調べています…" : "焼成の画面に反映"}
            </button>
            <button type="button" className="btn rv-pill" onClick={() => cur && copy(cur.prompt, "プロンプト")} disabled={!cur?.prompt}>
              <Icon name="copy" size={16} />
              プロンプトをコピー
            </button>
            <button type="button" className="btn rv-pill" onClick={() => cur && onOpenSite(cur.pageUrl)} disabled={!cur} title="Civitai の元のページを、サイトの画面で開きます">
              <Icon name="globe" size={16} />
              元のページ
            </button>
            <button type="button" className="btn rv-pill" onClick={reveal} disabled={!cur} title="画像のあるフォルダを、画像を選んだ状態でエクスプローラーで開きます">
              <Icon name="folder" size={16} />
              場所を開く
            </button>
            <button type="button" className="btn danger-ghost rv-pill" onClick={() => void remove()} disabled={!cur} title="この作例を削除します（Delete）">
              <Icon name="trash" size={16} />
              削除
            </button>
            <button type="button" className="btn rv-pill" onClick={(e) => openMenu(e, moreItems())} aria-haspopup="menu">
              <Icon name="more" size={16} />
              その他 ▾
            </button>
          </div>
        )}
      </div>

      {info && !full && cur && (
        <aside ref={infoRef} className="rv-info" aria-label="作例の情報">
          <div className="rv-info-head">
            <h2>情報</h2>
            <button type="button" className="rv-round" onClick={() => setInfo(false)} aria-label="情報の欄をしまう（I）" title="情報の欄をしまう（I）">
              <Icon name="close" size={16} />
            </button>
          </div>
          <RefSource r={cur} onOpenSite={(url) => onOpenSite(url)} onAuthor={(a) => sameAuthor(a)} onPost={(p) => samePost(p)} />
          <dl className="rv-dl">
            <div>
              <dt>ベースモデル</dt>
              <dd>{cur.baseModel || "—"}</dd>
            </div>
            <div>
              <dt>大きさ</dt>
              <dd>
                {cur.width} × {cur.height}
              </dd>
            </div>
            <div>
              <dt>保存</dt>
              <dd>{fmtSaved(cur.savedAt)}</dd>
            </div>
            <div>
              <dt>Civitai</dt>
              <dd>
                画像 #{cur.sourceId}
                {cur.postId ? `・投稿 #${cur.postId}` : ""}
              </dd>
            </div>
            <div>
              <dt>種類</dt>
              <dd>{kindOf(cur.filePath)}</dd>
            </div>
            <div>
              <dt>ファイル名</dt>
              <dd className="rv-path">{fileName(cur.filePath)}</dd>
            </div>
            <div>
              <dt>場所</dt>
              <dd className="rv-path">{folderOf(cur.filePath)}</dd>
            </div>
          </dl>
          {g && (
            <>
              <h4 className="rv-info-sub">生成の設定</h4>
              <dl className="rv-dl">
                {settingRows(g).map(([k, v]) => (
                  <div key={k}>
                    <dt>{k}</dt>
                    <dd>{v}</dd>
                  </div>
                ))}
              </dl>
            </>
          )}
          <RefModels r={cur} ctx={models} onOpenSite={(url) => onOpenSite(url)} />
          <div className="field">
            <span className="label-text">プロンプト</span>
            <div className="civ-text">{cur.prompt || "（なし）"}</div>
          </div>
          <div className="field">
            <span className="label-text">ネガティブ</span>
            <div className="civ-text">{cur.negative || "（なし）"}</div>
          </div>
        </aside>
      )}
    </div>
  );
}
