// 画面の上に重ねて出す部品: お知らせ（トースト）・確認のダイアログ・右クリックのメニュー。
// どの画面からでも toast() / ask() / openMenu() で呼べるよう、状態はこのファイルに持ち、App に置いた <OverlayHost /> が描く。
import { useEffect, useLayoutEffect, useRef, useState, useSyncExternalStore, type MouseEvent as ReactMouseEvent } from "react";
import { createPortal } from "react-dom";

function store<T>(initial: T) {
  let value = initial;
  const listeners = new Set<() => void>();
  return {
    get: () => value,
    set: (next: T) => {
      value = next;
      listeners.forEach((l) => l());
    },
    subscribe: (l: () => void) => {
      listeners.add(l);
      return () => {
        listeners.delete(l);
      };
    },
  };
}

// ---- お知らせ（数秒で消える） ----

export type ToastKind = "info" | "good" | "warn" | "bad";
export interface Toast {
  id: number;
  message: string;
  kind: ToastKind;
}
const toasts = store<Toast[]>([]);
let lastToast = 0;

/** 画面の上に短いお知らせを出す。失敗（bad）は長めに残す。 */
export function toast(message: string, kind: ToastKind = "info") {
  const id = ++lastToast;
  toasts.set([...toasts.get().filter((t) => t.message !== message), { id, message, kind }].slice(-3));
  setTimeout(() => toasts.set(toasts.get().filter((t) => t.id !== id)), kind === "bad" ? 9000 : 4500);
}

/** 出ているお知らせ（サイトの画面は、サイトに隠れないよう下の帯に出す） */
export function useToasts(): Toast[] {
  return useSyncExternalStore(toasts.subscribe, toasts.get);
}

export function dismissToast(id: number) {
  toasts.set(toasts.get().filter((t) => t.id !== id));
}

// ---- 確認のダイアログ（window.confirm の代わり） ----

export interface AskOptions {
  title: string;
  message?: string;
  /** 実行するボタンの文言（例: 「削除する」） */
  ok: string;
  /** 取り消せない操作。ボタンを赤くし、はじめは「やめる」を選んでおく */
  danger?: boolean;
  /** あれば 1 行の入力欄を出す（askText で使う。空のままでは実行できない） */
  input?: { label: string; placeholder?: string; value?: string };
}
interface Asking extends AskOptions {
  resolve: (ok: boolean, text?: string) => void;
}
const asking = store<Asking | null>(null);

/** アプリの中のダイアログで確かめる。「やめる」・Esc なら false。 */
export function ask(options: AskOptions): Promise<boolean> {
  return new Promise((resolve) => {
    asking.get()?.resolve(false);
    asking.set({ ...options, resolve });
  });
}

/** アプリの中のダイアログで 1 行入れてもらう（window.prompt の代わり）。前後の空白を除いた文、「やめる」・Esc なら null */
export function askText(options: AskOptions & { input: NonNullable<AskOptions["input"]> }): Promise<string | null> {
  return new Promise((resolve) => {
    asking.get()?.resolve(false);
    asking.set({ ...options, resolve: (ok, text) => resolve(ok ? (text ?? "").trim() || null : null) });
  });
}

// ---- 右クリックのメニュー ----

export type MenuItem = { label: string; onSelect: () => void; disabled?: boolean; danger?: boolean; /** 右に出すキー（例: Ctrl+C） */ kb?: string } | "separator";
interface MenuState {
  x: number;
  y: number;
  items: MenuItem[];
  /** 閉じたあとにフォーカスを戻す要素 */
  opener: HTMLElement | null;
}
const menu = store<MenuState | null>(null);

/** onContextMenu から呼ぶ。マウスの位置に（キーボードで開いたときは要素の下に）メニューを出す。 */
export function openMenu(e: ReactMouseEvent | MouseEvent, items: MenuItem[]) {
  e.preventDefault();
  e.stopPropagation();
  const el = e.currentTarget instanceof HTMLElement ? e.currentTarget : null;
  let { clientX: x, clientY: y } = e;
  if (el && x === 0 && y === 0) {
    const r = el.getBoundingClientRect();
    x = r.left + 12;
    y = r.top + Math.min(r.height, 40);
  }
  menu.set({ x, y, items, opener: el });
}

/** 位置を決めて出す（アプリ全体の右クリック。appMenu.ts）。opener は閉じたあとにフォーカスを戻す要素 */
export function openMenuAt(x: number, y: number, items: MenuItem[], opener: HTMLElement | null) {
  menu.set({ x, y, items, opener });
}

/** 確認のダイアログか右クリックのメニューが出ているか（サイトの画面は、その間サイトを隠す。サイトは Kiln の画面より手前に描かれるため） */
export function useOverlayOpen(): boolean {
  const a = useSyncExternalStore(asking.subscribe, asking.get);
  const m = useSyncExternalStore(menu.subscribe, menu.get);
  return a !== null || m !== null;
}

// ---- 描くところ ----

export function OverlayHost() {
  return (
    <>
      <Toasts />
      <AskDialog />
      <ContextMenu />
    </>
  );
}

function Toasts() {
  const list = useSyncExternalStore(toasts.subscribe, toasts.get);
  return (
    <div className="toasts" role="status" aria-live="polite">
      {list.map((t) => (
        <div key={t.id} className={`toast ${t.kind}`}>
          <span className="toast-dot" aria-hidden="true" />
          <span className="toast-text">{t.message}</span>
          <button type="button" className="toast-close" aria-label="お知らせを閉じる" onClick={() => toasts.set(toasts.get().filter((x) => x.id !== t.id))}>
            <svg width="14" height="14" viewBox="0 0 24 24" fill="none" stroke="currentColor" strokeWidth="2.4" strokeLinecap="round" aria-hidden="true">
              <path d="M6 6l12 12M18 6 6 18" />
            </svg>
          </button>
        </div>
      ))}
    </div>
  );
}

function AskDialog() {
  const a = useSyncExternalStore(asking.subscribe, asking.get);
  const ref = useRef<HTMLDialogElement>(null);
  const okRef = useRef<HTMLButtonElement>(null);
  const cancelRef = useRef<HTMLButtonElement>(null);
  const inputRef = useRef<HTMLInputElement>(null);
  // 入力欄の文（askText）
  const [text, setText] = useState("");
  useEffect(() => {
    const d = ref.current;
    if (!d) return;
    if (a && !d.open) d.showModal();
    if (!a && d.open) d.close();
    setText(a?.input?.value ?? "");
    if (a?.input) {
      inputRef.current?.focus();
      inputRef.current?.select();
    } else if (a) (a.danger ? cancelRef : okRef).current?.focus();
  }, [a]);
  const blank = !!a?.input && !text.trim();
  const finish = (ok: boolean) => {
    if (ok && blank) return;
    a?.resolve(ok, text);
    asking.set(null);
  };
  return (
    <dialog
      ref={ref}
      className="ask"
      aria-labelledby="ask-title"
      onCancel={(e) => {
        e.preventDefault();
        finish(false);
      }}
    >
      {a && (
        <>
          <h2 id="ask-title">{a.title}</h2>
          {a.message && <p>{a.message}</p>}
          {a.input && (
            <label className="ask-input">
              <span>{a.input.label}</span>
              <input
                ref={inputRef}
                className="input"
                value={text}
                placeholder={a.input.placeholder}
                maxLength={40}
                onChange={(e) => setText(e.target.value)}
                onKeyDown={(e) => {
                  if (e.key === "Enter" && !e.nativeEvent.isComposing) {
                    e.preventDefault();
                    finish(true);
                  }
                }}
              />
            </label>
          )}
          {/* Windows の慣習どおり、実行するボタンを先（左）に置く */}
          <div className="ask-actions">
            <button ref={okRef} type="button" className={`btn ${a.danger ? "danger" : "primary"}`} onClick={() => finish(true)} disabled={blank}>
              {a.ok}
            </button>
            <button ref={cancelRef} type="button" className="btn" onClick={() => finish(false)}>
              やめる
            </button>
          </div>
        </>
      )}
    </dialog>
  );
}

function ContextMenu() {
  const m = useSyncExternalStore(menu.subscribe, menu.get);
  const ref = useRef<HTMLDivElement>(null);
  const [pos, setPos] = useState<{ left: number; top: number } | null>(null);

  // 画面からはみ出さない位置に置き直し、最初の項目にフォーカスする
  useLayoutEffect(() => {
    const el = ref.current;
    if (!m || !el) {
      setPos(null);
      return;
    }
    const r = el.getBoundingClientRect();
    const left = Math.max(8, Math.min(m.x, window.innerWidth - r.width - 8));
    const top = m.y + r.height > window.innerHeight - 8 ? Math.max(8, m.y - r.height) : m.y;
    setPos({ left, top });
  }, [m]);

  // 置き直して見えるようになってから、最初の項目にフォーカスする（位置を決めるまでは隠しているので、その間はフォーカスできない）
  useEffect(() => {
    if (pos) ref.current?.querySelector<HTMLButtonElement>("button:not(:disabled)")?.focus({ preventScroll: true });
  }, [pos]);

  useEffect(() => {
    if (!m) return;
    const close = () => menu.set(null);
    const onDown = (e: PointerEvent) => {
      if (!ref.current?.contains(e.target as Node)) close();
    };
    window.addEventListener("pointerdown", onDown, true);
    window.addEventListener("resize", close);
    window.addEventListener("blur", close);
    document.addEventListener("scroll", close, true);
    return () => {
      window.removeEventListener("pointerdown", onDown, true);
      window.removeEventListener("resize", close);
      window.removeEventListener("blur", close);
      document.removeEventListener("scroll", close, true);
    };
  }, [m]);

  if (!m) return null;
  // モーダル（dialog）が開いていれば、その中に出す（dialog はいちばん手前に描かれ、外に出すと隠れるため）
  const dialogs = document.querySelectorAll("dialog[open]");
  const host = dialogs.length > 0 ? dialogs[dialogs.length - 1] : null;
  const closeAndRestore = () => {
    menu.set(null);
    m.opener?.focus();
  };
  const el = (
    <div
      ref={ref}
      className="ctx-menu"
      role="menu"
      style={pos ? { left: pos.left, top: pos.top } : { left: m.x, top: m.y, visibility: "hidden" }}
      onContextMenu={(e) => e.preventDefault()}
      onKeyDown={(e) => {
        const buttons = [...(ref.current?.querySelectorAll<HTMLButtonElement>("button:not(:disabled)") ?? [])];
        const i = buttons.indexOf(document.activeElement as HTMLButtonElement);
        if (e.key === "Escape" || e.key === "Tab") {
          e.preventDefault();
          closeAndRestore();
        } else if (e.key === "ArrowDown") {
          e.preventDefault();
          buttons[(i + 1) % buttons.length]?.focus();
        } else if (e.key === "ArrowUp") {
          e.preventDefault();
          buttons[(i - 1 + buttons.length) % buttons.length]?.focus();
        } else if (e.key === "Home") {
          e.preventDefault();
          buttons[0]?.focus();
        } else if (e.key === "End") {
          e.preventDefault();
          buttons[buttons.length - 1]?.focus();
        }
      }}
    >
      {m.items.map((it, i) =>
        it === "separator" ? (
          <div key={`sep-${i}`} role="separator" className="ctx-sep" />
        ) : (
          <button
            key={it.label}
            type="button"
            role="menuitem"
            className={it.danger ? "danger" : undefined}
            disabled={it.disabled}
            onClick={() => {
              closeAndRestore();
              it.onSelect();
            }}
          >
            <span className="ctx-label">{it.label}</span>
            {it.kb && <span className="ctx-kb">{it.kb}</span>}
          </button>
        ),
      )}
    </div>
  );
  return host ? createPortal(el, host) : el;
}
