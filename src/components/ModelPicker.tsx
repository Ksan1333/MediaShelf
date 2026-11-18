// モデル・LoRA を、Civitai の作例（参考の画像）を見ながら選ぶ一覧。
// 欄を押すと下（入らなければ上）に一覧が開き、行ごとに作例を 4 枚まで並べる。
// 名前で絞り込め、↑↓・Enter・Esc で選べる。一覧は body の直下に出す（カードの端で切れないように）。
import { useEffect, useLayoutEffect, useMemo, useRef, useState, type CSSProperties } from "react";
import { createPortal } from "react-dom";
import { civitaiThumb } from "../lib/api";
import type { LoraFit } from "../lib/family";

export interface PickerOption {
  value: string;
  /** 一覧に出す名前（なければ value） */
  label?: string;
  /** 作例の画像の URL（Civitai。4 枚まで使う） */
  previews: string[];
  /** ベースモデルなど、名前の横の小さな印 */
  note?: string | null;
  /**
   * モデルに合うか（LoRA の一覧）。good → unknown → weak の順に並べ、bad は「合わないものも表示」を押すまで隠す。
   * どれにもなければ分けない
   */
  fit?: LoraFit | null;
}

const FIT_ORDER: Record<LoraFit, number> = { good: 0, unknown: 1, weak: 2, bad: 3 };
const FIT_HEAD: Record<LoraFit, string> = {
  good: "このモデルに合うもの",
  unknown: "ベースモデルが分からないもの",
  weak: "同じ SDXL 系の別の種類（効きが弱いことがあります）",
  bad: "このモデルには合わないもの（読み込まれず効きません）",
};
const FIT_MARK: Partial<Record<LoraFit, string>> = { unknown: "ベースモデル不明", weak: "効きが弱いことがあります", bad: "効きません" };

function placeList(el: HTMLElement): CSSProperties {
  const r = el.getBoundingClientRect();
  const vw = window.innerWidth;
  const vh = window.innerHeight;
  const margin = 8;
  const width = Math.min(Math.max(r.width, 420), vw - margin * 2);
  const left = Math.max(margin, Math.min(r.left, vw - width - margin));
  const below = vh - r.bottom - margin - 4;
  const above = r.top - margin - 4;
  const down = below >= 260 || below >= above;
  const maxHeight = Math.max(160, Math.min(560, down ? below : above));
  return down ? { left, width, top: r.bottom + 4, maxHeight } : { left, width, bottom: vh - r.top + 4, maxHeight };
}

/** 作例の小さな並び。読めなかった画像は出さない */
function Thumbs({ urls, size }: { urls: string[]; size: "row" | "chip" }) {
  const [broken, setBroken] = useState<ReadonlySet<string>>(new Set());
  const shown = urls.filter((u) => !broken.has(u)).slice(0, size === "chip" ? 1 : 4);
  if (shown.length === 0) return size === "row" ? <span className="mp-nothumb">作例なし</span> : null;
  return (
    <span className={`mp-thumbs ${size}`} aria-hidden="true">
      {shown.map((u) => (
        <img key={u} src={civitaiThumb(u, 160)} alt="" loading="lazy" decoding="async" draggable={false} onError={() => setBroken((b) => new Set(b).add(u))} />
      ))}
    </span>
  );
}

export function ModelPicker({
  id,
  value,
  options,
  onPick,
  placeholder,
  ariaLabel,
  disabled = false,
}: {
  id?: string;
  /** 選んでいるもの（足すだけの欄なら空） */
  value: string;
  options: PickerOption[];
  onPick: (value: string) => void;
  /** 何も選んでいないときの文 */
  placeholder: string;
  ariaLabel?: string;
  disabled?: boolean;
}) {
  const [open, setOpen] = useState(false);
  const [q, setQ] = useState("");
  const [hi, setHi] = useState(0);
  const [spot, setSpot] = useState<CSSProperties | null>(null);
  // 合わないもの（fit が bad）も出すか
  const [showBad, setShowBad] = useState(false);
  const btn = useRef<HTMLButtonElement>(null);
  const pop = useRef<HTMLDivElement>(null);
  const listRef = useRef<HTMLUListElement>(null);

  const current = options.find((o) => o.value === value) ?? null;
  const grouped = options.some((o) => o.fit);
  const { shown, hiddenBad } = useMemo(() => {
    const words = q.trim().toLowerCase().split(/\s+/).filter(Boolean);
    const hit = options.filter((o) => {
      const t = `${o.label ?? o.value} ${o.value} ${o.note ?? ""}`.toLowerCase();
      return words.every((w) => t.includes(w));
    });
    if (!grouped) return { shown: hit, hiddenBad: 0 };
    // 合うものから順に（同じ組の中は今までの順）
    const sorted = hit
      .map((o, i) => ({ o, i }))
      .sort((a, b) => FIT_ORDER[a.o.fit ?? "unknown"] - FIT_ORDER[b.o.fit ?? "unknown"] || a.i - b.i)
      .map((x) => x.o);
    const bad = sorted.filter((o) => o.fit === "bad").length;
    return { shown: showBad ? sorted : sorted.filter((o) => o.fit !== "bad"), hiddenBad: showBad ? 0 : bad };
  }, [options, q, grouped, showBad]);

  const close = (focus = true) => {
    setOpen(false);
    setQ("");
    setShowBad(false);
    if (focus) btn.current?.focus();
  };
  const choose = (v: string) => {
    onPick(v);
    close();
  };

  useLayoutEffect(() => {
    if (!open || !btn.current) return;
    setSpot(placeList(btn.current));
    const i = Math.max(0, options.findIndex((o) => o.value === value));
    setHi(i);
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [open]);
  useEffect(() => setHi(0), [q]);
  useEffect(() => {
    if (!open) return;
    const again = () => btn.current && setSpot(placeList(btn.current));
    const away = (e: PointerEvent) => {
      const t = e.target as Node;
      if (!pop.current?.contains(t) && !btn.current?.contains(t)) close(false);
    };
    const onScroll = (e: Event) => {
      if (pop.current?.contains(e.target as Node)) return;
      again();
    };
    window.addEventListener("resize", again);
    window.addEventListener("scroll", onScroll, true);
    document.addEventListener("pointerdown", away, true);
    return () => {
      window.removeEventListener("resize", again);
      window.removeEventListener("scroll", onScroll, true);
      document.removeEventListener("pointerdown", away, true);
    };
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [open]);
  // 選んでいる行を見える所に
  useEffect(() => {
    if (!open) return;
    listRef.current?.querySelector<HTMLElement>(`[data-i="${hi}"]`)?.scrollIntoView({ block: "nearest" });
  }, [hi, open]);

  const onKey = (e: React.KeyboardEvent) => {
    if (e.nativeEvent.isComposing) return;
    if (e.key === "ArrowDown") {
      e.preventDefault();
      setHi((h) => Math.min(shown.length - 1, h + 1));
    } else if (e.key === "ArrowUp") {
      e.preventDefault();
      setHi((h) => Math.max(0, h - 1));
    } else if (e.key === "Enter") {
      e.preventDefault();
      const o = shown[hi];
      if (o) choose(o.value);
    } else if (e.key === "Escape") {
      e.preventDefault();
      e.stopPropagation();
      close();
    }
  };

  return (
    <>
      <button
        ref={btn}
        id={id}
        type="button"
        className={`select mp-trigger${open ? " open" : ""}`}
        aria-haspopup="listbox"
        aria-expanded={open}
        aria-label={ariaLabel}
        disabled={disabled}
        onClick={() => (open ? close() : setOpen(true))}
        onKeyDown={(e) => {
          if (!open && (e.key === "ArrowDown" || e.key === "ArrowUp")) {
            e.preventDefault();
            setOpen(true);
          }
        }}
      >
        {current && <Thumbs urls={current.previews} size="chip" />}
        <span className={`mp-trigger-text${current ? "" : " placeholder"}`} title={current ? current.value : undefined}>
          {current ? (current.label ?? current.value) : value || placeholder}
        </span>
      </button>
      {open &&
        spot &&
        createPortal(
          <div ref={pop} className="mp-pop" style={spot} onKeyDown={onKey}>
            <input
              className="input mp-search"
              autoFocus
              placeholder={`名前で絞り込む（${options.length} 件）`}
              aria-label="名前で絞り込む"
              value={q}
              onChange={(e) => setQ(e.target.value)}
            />
            <ul ref={listRef} className="mp-list" role="listbox" aria-label={ariaLabel ?? placeholder}>
              {shown.length === 0 && <li className="mp-empty muted">見つかりません</li>}
              {shown.map((o, i) => [
                <FitHead key={`h-${o.value}`} grouped={grouped} fit={o.fit} prev={i > 0 ? shown[i - 1].fit : undefined} />,
                <li
                  key={o.value}
                  data-i={i}
                  role="option"
                  aria-selected={o.value === value}
                  className={`mp-row${i === hi ? " hi" : ""}${o.value === value ? " on" : ""}${o.fit === "bad" ? " bad" : ""}`}
                  onPointerMove={() => setHi(i)}
                  onClick={() => choose(o.value)}
                  title={o.value}
                >
                  <span className="mp-row-text">
                    <span className="mp-name">{o.label ?? o.value}</span>
                    {(o.note || (o.fit && FIT_MARK[o.fit])) && (
                      <span className="mp-note">
                        {o.note}
                        {o.fit && FIT_MARK[o.fit] && <span className={`mp-fit ${o.fit}`}>{FIT_MARK[o.fit]}</span>}
                      </span>
                    )}
                  </span>
                  <Thumbs urls={o.previews} size="row" />
                </li>,
              ])}
            </ul>
            {grouped && (hiddenBad > 0 || showBad) && (
              <button type="button" className="btn small mp-showbad" onClick={() => setShowBad((v) => !v)}>
                {showBad ? "合わないものを隠す" : `合わないものも表示（${hiddenBad} 件）`}
              </button>
            )}
          </div>,
          document.body,
        )}
    </>
  );
}

/** 組（合う・分からない・弱い・合わない）の見出し。組が変わる所にだけ出す */
function FitHead({ grouped, fit, prev }: { grouped: boolean; fit: LoraFit | null | undefined; prev: LoraFit | null | undefined | "none" }) {
  if (!grouped) return null;
  const f = fit ?? "unknown";
  if (prev !== undefined && (prev ?? "unknown") === f) return null;
  return (
    <li className={`mp-head ${f}`} role="presentation">
      {FIT_HEAD[f]}
    </li>
  );
}
