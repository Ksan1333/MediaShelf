// 大きく見るビュワー（作例のビュワー RefViewer・窯出しの画像のビュワー OutViewer）で共通の部品。
// 黒い舞台の拡大縮小・回転・ドラッグ・ホイールでの前後、スライドショー、キーの受け方、Tab を外に出さないこと、
// 下の操作の帯（位置のつまみ・前後・スライドショー・拡大縮小・回す）。見た目は theme.css の .rv-*（MediaShelf のビューアにならう）。
//
// 共通のキー: ← → ↑ ↓・Space・Backspace・PageUp/PageDown で前後、Home/End で最初と最後、
// Ctrl+ホイール・Ctrl+＋/－ で拡大縮小（100〜400%。100% が画面に合わせた大きさ）、Ctrl+0 で画面に合わせる、
// R で回す、S でスライドショー（右クリックで間隔）、I で情報の欄、F11 で画像だけ、Esc で画像だけをやめる／閉じる。
// ホイールで前後、拡大しているときはドラッグで動かす。
import { useEffect, useLayoutEffect, useRef, useState, type MouseEvent as ReactMouseEvent, type PointerEvent as ReactPointerEvent, type ReactNode } from "react";
import { Icon } from "./icons";
import { openMenu, toast } from "./Overlay";

export const ZOOM_MIN = 1;
export const ZOOM_MAX = 4;
export const ZOOM_STEP = 1.25;
/** 画像のまわりのすき間 */
const MARGIN = 12;
export const clamp = (v: number, lo: number, hi: number) => Math.min(hi, Math.max(lo, v));

/** 文字を打つ欄（つまみ・チェックは除く） */
export const typing = (el: EventTarget | null) =>
  el instanceof HTMLElement &&
  (el.isContentEditable ||
    el.tagName === "TEXTAREA" ||
    el.tagName === "SELECT" ||
    (el instanceof HTMLInputElement && !["range", "checkbox", "radio", "button"].includes(el.type)));
export const pressable = (el: EventTarget | null) => el instanceof HTMLElement && ["BUTTON", "A", "SUMMARY"].includes(el.tagName);
export const fileName = (p: string) => p.split(/[\\/]/).pop() ?? p;
export const folderOf = (p: string) => p.slice(0, Math.max(0, p.length - fileName(p).length - 1));
export function kindOf(p: string): string {
  const ext = (fileName(p).split(".").pop() ?? "").toLowerCase();
  return { png: "PNG 画像", jpg: "JPEG 画像", jpeg: "JPEG 画像", webp: "WebP 画像", gif: "GIF 画像", avif: "AVIF 画像" }[ext] ?? (ext ? `${ext.toUpperCase()} ファイル` : "—");
}

export const copyText = (text: string, what: string) =>
  navigator.clipboard
    .writeText(text)
    .then(() => toast(`${what}をコピーしました`, "good"))
    .catch((e) => toast(`コピーできませんでした: ${String(e)}`, "bad"));

// ---- 覚えておくもの（この PC のこの画面だけ） ----
export function readLocal<T>(key: string, fallback: T): T {
  try {
    const v = localStorage.getItem(key);
    return v == null ? fallback : (JSON.parse(v) as T);
  } catch {
    return fallback;
  }
}
export function writeLocal(key: string, value: unknown) {
  try {
    localStorage.setItem(key, JSON.stringify(value));
  } catch {
    // 覚えられなくても動く
  }
}

/** 覚えておく入り切り（情報の欄を出すかなど） */
export function useLocalFlag(key: string, fallback: boolean): [boolean, (v: boolean) => void] {
  const [v, setV] = useState<boolean>(() => readLocal(key, fallback));
  return [
    v,
    (next: boolean) => {
      setV(next);
      writeLocal(key, next);
    },
  ];
}

/**
 * 前後のまとまり（作例は投稿、焼いた画像は日）の最初のものの位置（なければ -1）。
 * `d` が -1 なら前のまとまりの最初、1 なら次のまとまりの最初
 */
export function groupTarget<T>(list: T[], index: number, d: 1 | -1, groupOf: (t: T) => unknown): number {
  const cur = list[index];
  if (cur === undefined) return -1;
  const g = groupOf(cur);
  let i = index;
  while (i + d >= 0 && i + d < list.length && groupOf(list[i + d]) === g) i += d;
  i += d;
  if (i < 0 || i >= list.length) return -1;
  if (d < 0) {
    const p = groupOf(list[i]);
    while (i - 1 >= 0 && groupOf(list[i - 1]) === p) i -= 1;
  }
  return i;
}

/**
 * 黒い舞台: 画面に合わせた大きさを 100% として、拡大縮小（100〜400%）・回転・ドラッグで動かす。
 * ホイールで前後（Ctrl なら拡大縮小）。`itemKey` が変わったら（次の画像）拡大・回転・位置を戻す。
 * `size` は画像の大きさ（読み込むまでの仮。読み込んだら setNat で本当の大きさにする）
 */
export function useStage(itemKey: string | number | null, size: { w: number; h: number } | null, onStep: (d: number) => void) {
  const stageRef = useRef<HTMLDivElement>(null);
  const [zoom, setZoom] = useState(1);
  const [rot, setRot] = useState(0);
  const [pan, setPan] = useState({ x: 0, y: 0 });
  const [nat, setNat] = useState<{ w: number; h: number } | null>(null);
  const [stage, setStage] = useState({ w: 0, h: 0 });
  const drag = useRef<{ x: number; y: number; px: number; py: number } | null>(null);

  // 画像が変わったら、拡大・回転・位置を戻す
  useEffect(() => {
    setZoom(1);
    setRot(0);
    setPan({ x: 0, y: 0 });
    setNat(null);
  }, [itemKey]);

  // 画像を出す場所の大きさ
  useLayoutEffect(() => {
    const el = stageRef.current;
    if (!el) return;
    const ro = new ResizeObserver(([e]) => setStage({ w: e.contentRect.width, h: e.contentRect.height }));
    ro.observe(el);
    return () => ro.disconnect();
  }, []);

  // 大きさの計算（100% は画面に合わせた大きさ）
  const nw = nat?.w || size?.w || 1;
  const nh = nat?.h || size?.h || 1;
  const turned = rot % 180 !== 0;
  const bw = turned ? nh : nw;
  const bh = turned ? nw : nh;
  const fit = stage.w > MARGIN * 2 && stage.h > MARGIN * 2 ? Math.min((stage.w - MARGIN * 2) / bw, (stage.h - MARGIN * 2) / bh) : 0;
  const scale = fit * zoom;
  const maxX = Math.max(0, (bw * scale - stage.w) / 2 + MARGIN);
  const maxY = Math.max(0, (bh * scale - stage.h) / 2 + MARGIN);
  const clampPan = (x: number, y: number) => ({ x: clamp(x, -maxX, maxX), y: clamp(y, -maxY, maxY) });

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
  const wheelRef = useRef({ onStep, zoomBy });
  wheelRef.current = { onStep, zoomBy };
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
        wheelRef.current.onStep(acc > 0 ? 1 : -1);
        acc = 0;
        lastStep = now;
      }
    };
    el.addEventListener("wheel", onWheel, { passive: false });
    return () => el.removeEventListener("wheel", onWheel);
  }, []);

  /** 舞台に付ける（拡大しているときはドラッグで動かす） */
  const handlers = {
    onPointerDown: (e: ReactPointerEvent<HTMLDivElement>) => {
      if (zoom <= 1 || e.button !== 0) return;
      drag.current = { x: e.clientX, y: e.clientY, px: pan.x, py: pan.y };
      e.currentTarget.setPointerCapture(e.pointerId);
    },
    onPointerMove: (e: ReactPointerEvent<HTMLDivElement>) => {
      const d = drag.current;
      if (d) setPan(clampPan(d.px + e.clientX - d.x, d.py + e.clientY - d.y));
    },
    onPointerUp: () => {
      drag.current = null;
    },
    onPointerCancel: () => {
      drag.current = null;
    },
  };
  /** 画像・動画の大きさと位置 */
  const mediaStyle = { width: nw * scale, height: nh * scale, transform: `translate(-50%, -50%) translate(${pan.x}px, ${pan.y}px) rotate(${rot}deg)` };
  return { stageRef, zoom, fit, setNat, zoomTo, zoomBy, rotate, handlers, mediaStyle };
}
export type Stage = ReturnType<typeof useStage>;

/** スライドショー: 間隔ごとに次へ。最後のものを出したら止まる。間隔は右クリックで選び、覚えておく（`intervalKey`） */
export function useSlideshow(index: number, count: number, go: (i: number) => void, itemKey: unknown, intervalKey: string) {
  const [playing, setPlaying] = useState(false);
  const [interval, setIntervalState] = useState<number>(() => readLocal(intervalKey, 5));
  useEffect(() => {
    if (!playing) return;
    const t = setTimeout(() => {
      if (index + 1 >= count - 1) setPlaying(false);
      if (index + 1 < count) go(index + 1);
    }, interval * 1000);
    return () => clearTimeout(t);
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [playing, itemKey, interval, count]);
  const toggle = () => {
    if (playing) return setPlaying(false);
    if (count < 2) return;
    if (index >= count - 1) go(0);
    setPlaying(true);
  };
  const menu = (e: ReactMouseEvent) =>
    openMenu(
      e,
      [3, 5, 10].map((s) => ({
        label: `${s} 秒ごと${s === interval ? "（いま）" : ""}`,
        onSelect: () => {
          setIntervalState(s);
          writeLocal(intervalKey, s);
        },
      })),
    );
  return { playing, interval, toggle, menu };
}
export type Slideshow = ReturnType<typeof useSlideshow>;

/** 開いたらビュワーにフォーカスし、閉じたら元の場所に戻す */
export function useFocusOnOpen(rootRef: { current: HTMLElement | null }) {
  useEffect(() => {
    const before = document.activeElement instanceof HTMLElement ? document.activeElement : null;
    rootRef.current?.focus();
    return () => before?.focus();
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, []);
}

/** Tab でビュワーの外（後ろの画面）に出ないようにする */
function trapTab(root: HTMLElement | null, e: KeyboardEvent) {
  if (!root) return;
  const els = [...root.querySelectorAll<HTMLElement>("button:not(:disabled), input:not(:disabled)")].filter((el) => el.getClientRects().length > 0);
  if (els.length === 0) return;
  const i = els.indexOf(document.activeElement as HTMLElement);
  if (e.shiftKey ? i <= 0 : i === -1 || i === els.length - 1) {
    e.preventDefault();
    (e.shiftKey ? els[els.length - 1] : els[0]).focus();
  }
}

export interface ViewerKeys {
  root: HTMLElement | null;
  full: boolean;
  setFull: (f: (full: boolean) => boolean) => void;
  close: () => void;
  go: (i: number) => void;
  step: (d: number) => void;
  index: number;
  count: number;
  stage: Stage;
  hasItem: boolean;
  slideshow: Slideshow;
  toggleInfo: () => void;
  /** そのビュワーだけのキー（処理したら true）。共通のキーより先に見る */
  extra?: (e: KeyboardEvent, ctrl: boolean) => boolean;
}

/**
 * キーは窓で受ける（メニュー・ダイアログを閉じてフォーカスが外れても効くように）。後ろの画面のキー操作には渡さない。
 * `get` は毎回の描画のときの値を返す（いまの一覧・位置で動く）
 */
export function useViewerKeys(get: () => ViewerKeys) {
  const ref = useRef(get);
  ref.current = get;
  useEffect(() => {
    const onKey = (e: KeyboardEvent) => {
      // 右クリックのメニュー・確認のダイアログの中のキーは、そちらに任せる
      if (e.target instanceof Element && e.target.closest(".ctx-menu, dialog")) return;
      e.stopPropagation();
      // メニュー・ダイアログが開いている間は、ビュワーのキーにしない（Esc でビュワーだけ閉じてメニューを残さない）
      if (document.querySelector(".ctx-menu, dialog[open]")) return;
      handleKey(e, ref.current());
    };
    window.addEventListener("keydown", onKey, true);
    return () => window.removeEventListener("keydown", onKey, true);
  }, []);
}

function handleKey(e: KeyboardEvent, c: ViewerKeys) {
  if (e.isComposing) return;
  if (e.key === "Escape") {
    e.preventDefault();
    if (c.full) c.setFull(() => false);
    else c.close();
    return;
  }
  if (e.key === "F11") {
    e.preventDefault();
    c.setFull((f) => !f);
    return;
  }
  if (e.key === "Tab") return trapTab(c.root, e);
  if (typing(e.target)) return;
  if (pressable(e.target) && (e.key === " " || e.key === "Enter")) return;
  const ctrl = e.ctrlKey || e.metaKey;
  const handled = (() => {
    if (c.extra?.(e, ctrl)) return true;
    if (ctrl && (e.key === "+" || e.key === "=" || e.key === ";")) return c.stage.zoomBy(ZOOM_STEP), true;
    if (ctrl && e.key === "-") return c.stage.zoomBy(1 / ZOOM_STEP), true;
    if (ctrl && e.key === "0") return c.stage.zoomTo(1), true;
    if (ctrl || e.altKey) return false;
    switch (e.key) {
      case "ArrowLeft":
      case "ArrowUp":
      case "PageUp":
      case "Backspace":
        return c.step(-1), true;
      case "ArrowRight":
      case "ArrowDown":
      case "PageDown":
      case " ":
        return c.step(1), true;
      case "Home":
        return c.go(0), true;
      case "End":
        return c.go(c.count - 1), true;
      case "r":
      case "R":
        return c.hasItem && c.stage.rotate(), true;
      case "s":
      case "S":
        return c.slideshow.toggle(), true;
      case "i":
      case "I":
        return c.toggleInfo(), true;
      default:
        return false;
    }
  })();
  if (handled) e.preventDefault();
}

/**
 * 舞台の下の帯: 位置のつまみと、前後・スライドショー（真ん中）・拡大縮小と回す（右）。
 * 左には、そのビュワーのまとまりの前後（作例は投稿、焼いた画像は日）を置く。`noun` はボタンの説明の「前の○○」
 */
export function ViewerControls({
  index,
  count,
  go,
  step,
  noun,
  stage,
  slideshow,
  hasItem,
  left,
}: {
  index: number;
  count: number;
  go: (i: number) => void;
  step: (d: number) => void;
  noun: string;
  stage: Stage;
  slideshow: Slideshow;
  hasItem: boolean;
  left?: ReactNode;
}) {
  const { zoom } = stage;
  const { playing, interval } = slideshow;
  const playLabel = playing ? "スライドショーを止める（S）" : `スライドショー（S）。${interval} 秒ごと・右クリックで間隔を変える`;
  return (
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
        <div className="rv-group">{left}</div>
        <div className="rv-group center">
          <button type="button" className="rv-round big" onClick={() => step(-1)} disabled={index === 0 || count === 0} aria-label={`前の${noun}（←）`} title={`前の${noun}（←）`}>
            <Icon name="back" />
          </button>
          <button type="button" className={`rv-play${playing ? " on" : ""}`} onClick={slideshow.toggle} onContextMenu={slideshow.menu} disabled={count < 2} aria-label={playLabel} title={playLabel}>
            <Icon name={playing ? "pause" : "play"} />
          </button>
          <button type="button" className="rv-round big" onClick={() => step(1)} disabled={index >= count - 1} aria-label={`次の${noun}（→）`} title={`次の${noun}（→）`}>
            <Icon name="forward" />
          </button>
        </div>
        <div className="rv-group end">
          <button type="button" className="rv-round" onClick={() => stage.zoomBy(1 / ZOOM_STEP)} disabled={!hasItem || zoom <= ZOOM_MIN} aria-label="縮小（Ctrl+－）" title="縮小（Ctrl+－）">
            <Icon name="zoomOut" size={18} />
          </button>
          <button type="button" className="btn rv-pill rv-zoom" onClick={() => stage.zoomTo(1)} disabled={!hasItem} title="画面に合わせる（Ctrl+0）">
            {Math.round(zoom * 100)}%
          </button>
          <button type="button" className="rv-round" onClick={() => stage.zoomBy(ZOOM_STEP)} disabled={!hasItem || zoom >= ZOOM_MAX} aria-label="拡大（Ctrl+＋）" title="拡大（Ctrl+＋）">
            <Icon name="zoomIn" size={18} />
          </button>
          <button type="button" className="rv-round" onClick={stage.rotate} disabled={!hasItem} aria-label="回す（R）" title="回す（R）">
            <Icon name="rotate" size={18} />
          </button>
        </div>
      </div>
    </div>
  );
}
