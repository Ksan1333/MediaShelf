// Kiln らしさを出す小さな部品: ロゴ、導火線、器。
import { useEffect, useLayoutEffect, useRef, useState, type CSSProperties } from "react";
import { createPortal } from "react-dom";

/** 器の画像を浮かべる場所（画面の中に収まるように、上下の広いほうに出し、高さも空いている分までにする） */
function peekPlace(el: HTMLElement): CSSProperties {
  const r = el.getBoundingClientRect();
  const vw = window.innerWidth;
  const vh = window.innerHeight;
  const gap = 8;
  const margin = 8;
  const width = Math.min(260, vw - margin * 2);
  const left = Math.max(margin, Math.min(r.left + r.width / 2 - width / 2, vw - width - margin));
  const above = r.top - gap - margin;
  const below = vh - r.bottom - gap - margin;
  // 画像の下の文と余白の分を引いた高さまで画像を縮める
  const room = Math.max(above, below);
  const imgMax = Math.max(80, room - 44);
  const base: CSSProperties = { left, width, ["--peek-img-max" as string]: `${imgMax}px` };
  return above >= below ? { ...base, bottom: vh - r.top + gap } : { ...base, top: r.bottom + gap };
}

/**
 * タイトルバーのロゴ（アプリのアイコンそのもの。2026-12-08 の新ルール、scoop-bucket の icons/src/kiln.svg と同じ絵）。
 * 角丸の正方形・左上の三角（ジャンル：メディア）・右下の丸（技術：Desktop）まで描くので、置く側（.tb-logo）は地を塗らない
 */
export function KilnGlyph({ size = 22 }: { size?: number }) {
  return (
    <svg width={size} height={size} viewBox="0 0 100 100" aria-hidden="true">
      <rect width="100" height="100" rx="22" fill="#4A2216" />
      <path d="M0 22 Q0 0 22 0 H40 L0 40 Z" fill="#FF5CC8" />
      <path d="M30 70 V54 Q30 34 49 34 Q68 34 68 54 V70 M26 70 H70 M41 70 V60 Q41 52 49 52 Q57 52 57 60 V70" fill="none" stroke="#FFFFFF" strokeWidth="5" strokeLinecap="round" strokeLinejoin="round" />
      <path d="M49 68 Q44 64 47 59 Q48 62 50 60 Q49 56 52 54 Q55 60 53 64 Q52 68 49 68 Z" fill="#FFFFFF" />
      <circle cx="80" cy="80" r="12" fill="#5B8DEF" stroke="#4A2216" strokeWidth="3" />
    </svg>
  );
}

/**
 * 導火線の進捗表示。燃えた部分は灰の点線、先端に火花、残りは縄。
 * `value` が null のときは、進み具合が分からない待ち状態として先端だけを揺らす。
 * `compact` は画面の下の帯に入れる細いもの。`value` は小数でもよい（今の 1 枚の進み具合を足したもの）。`text` は読み上げの文。
 * `marks` を付けると、1 枚ごとの区切りに器を置く（火花がそこまで来たら、その 1 枚が焼き上がった印）。
 * 焼き上がった器は、押すかカーソルを合わせると画像が見える（`images` は焼き上がった順の画像）。
 * 器が重ならないよう、幅に入りきらない枚数のときは何枚かごとに 1 つ置く
 */
export function Fuse({
  value,
  max,
  label,
  compact = false,
  text,
  marks = false,
  firing = false,
  images = [],
}: {
  value: number | null;
  max: number;
  label: string;
  compact?: boolean;
  text?: string;
  /** 1 枚ごとの区切りに器を置く */
  marks?: boolean;
  /** 窯に火が入っている（次に焼き上がる器の下で炎を揺らす） */
  firing?: boolean;
  /** 焼き上がった画像（焼き上がった順） */
  images?: (string | null)[];
}) {
  // 縄の太さ・火花の大きさは窓の幅で変えない（幅を測って、画素のままの座標で描く）
  const wrap = useRef<HTMLDivElement>(null);
  const [width, setWidth] = useState(600);
  useLayoutEffect(() => {
    const el = wrap.current;
    if (!el) return;
    const w0 = el.getBoundingClientRect().width;
    if (w0 > 0) setWidth(w0);
    const ro = new ResizeObserver(([e]) => {
      if (e.contentRect.width > 0) setWidth(e.contentRect.width);
    });
    ro.observe(el);
    return () => ro.disconnect();
  }, []);
  const ratio = value === null ? 0 : Math.min(1, Math.max(0, value / max));
  const h = compact ? 26 : 44;
  const y = h / 2;
  const x0 = 12;
  const x1 = Math.max(x0 + 1, width - 12);
  const xAt = (r: number) => x0 + r * (x1 - x0);
  const x = xAt(ratio);

  // 器が重ならないよう、器の幅と間の 10px ぶんずつで入る数まで
  const size = compact ? 20 : 28;
  const room = Math.max(1, Math.floor((x1 - x0) / (size + 10)));
  const per = Math.max(1, Math.ceil(max / room));
  const done = value === null ? 0 : Math.floor(value + 1e-6);
  const stops = marks && max > 0 ? Array.from({ length: Math.ceil(max / per) }, (_, i) => Math.min(max, (i + 1) * per)) : [];
  const next = stops.find((k) => k > done);

  return (
    <div ref={wrap} className={`fuse${compact ? " compact" : ""}`}>
      <div
        role="progressbar"
        aria-label={label}
        aria-valuemin={0}
        aria-valuemax={max}
        aria-valuenow={value ?? undefined}
        aria-valuetext={value === null ? "準備中" : (text ?? `${value} / ${max}`)}
      >
        <svg viewBox={`0 0 ${width} ${h}`} width="100%" height={h} style={{ display: "block" }} aria-hidden="true">
          <line x1={x0} y1={y} x2={x} y2={y} stroke="var(--ash)" strokeWidth="3" strokeDasharray="2 6" strokeLinecap="round" />
          <line x1={x} y1={y} x2={x1} y2={y} stroke="#C9A06B" strokeWidth={compact ? 5 : 6} strokeLinecap="round" />
          <line x1={x} y1={y} x2={x1} y2={y} stroke="#7E5B33" strokeWidth={compact ? 5 : 6} strokeDasharray="2 5" />
          {ratio < 1 && (
            <g className="spark">
              <circle cx={x} cy={y} r={compact ? 7 : 8} fill="#FF9A3C" />
              <circle cx={x} cy={y} r={compact ? 3.5 : 4} fill="#FFF1B8" />
            </g>
          )}
        </svg>
      </div>
      {stops.length > 0 && (
        <div className="fuse-marks" style={{ top: y }}>
          {stops.map((k) => {
            const left = xAt(k / max);
            return k <= done ? (
              <span key={k} className="fuse-mark" style={{ left }}>
                <Pot state="fired" image={images[k - 1] ?? null} size={size} label={`${k} 枚目の焼き上がり`} tabbable={false} />
              </span>
            ) : (
              <span key={k} className="fuse-mark" style={{ left }} title={`${k} 枚目（火花がここまで来たら焼き上がり）`} aria-hidden="true">
                <PotSvg state={firing && k === next ? "firing" : "raw"} size={size} />
              </span>
            );
          })}
        </div>
      )}
    </div>
  );
}

export type PotState = "fired" | "cracked" | "bisque" | "firing" | "raw";

const POT: Record<PotState, { label: string; body: string; glaze: string; crack: string }> = {
  fired: { label: "焼き上がり（採用）", body: "#9C5A2E", glaze: "#6FA39A", crack: "none" },
  cracked: { label: "ひび割れ（破綻で棄却）", body: "#6B5A4E", glaze: "#4E4741", crack: "#14110E" },
  bisque: { label: "素焼き（指示不足で棄却）", body: "#D9A07A", glaze: "#D9A07A", crack: "none" },
  firing: { label: "焼成中", body: "#B86A49", glaze: "#E8925F", crack: "none" },
  // これから焼く器（導火線の上の、まだ火花が来ていない区切り）。ダーク・ライトのどちらの地とも 3:1 以上の差
  raw: { label: "これから焼く器", body: "#8B7F73", glaze: "#9D9184", crack: "none" },
};

/** 器の SVG。焼成中は下で炎が揺れる。 */
function PotSvg({ state, size }: { state: PotState; size: number }) {
  const p = POT[state];
  return (
    <svg width={size} height={Math.round((size * 54) / 48)} viewBox="0 0 48 54" aria-hidden="true">
      <path d="M18 4 H30 V8 C30 12 40 16 40 28 C40 40 32 46 24 46 C16 46 8 40 8 28 C8 16 18 12 18 8 Z" fill={p.body} />
      <path d="M18 4 H30 V8 C30 12 40 16 40 28 H8 C8 16 18 12 18 8 Z" fill={p.glaze} />
      <path d="M20 30 L24 36 L22 42 M30 22 L27 29 L31 34" stroke={p.crack} strokeWidth="2" fill="none" strokeLinecap="round" strokeLinejoin="round" />
      {state === "firing" && (
        <g className="fire">
          <path d="M15 54 C11 51 12 47 15 43 C16 46 19 48 18 51 C18 53 17 54 15 54 Z" fill="#F0601E" />
          <path d="M24 54 C19 51 20 45 24 40 C25 44 29 47 28 51 C27.5 53 26 54 24 54 Z" fill="#F0601E" />
          <path d="M33 54 C30 52 30 48 33 44 C34 47 37 49 36 51.5 C35.5 53 34.5 54 33 54 Z" fill="#F0601E" />
          <path d="M24 54 C21.5 52.5 22 49 24 46 C25 48.5 26.5 50 26 52 C25.7 53.3 25 54 24 54 Z" fill="#FFC861" />
        </g>
      )}
    </svg>
  );
}

/**
 * 1回の試行を器で表す。`image` があれば、押す（タップ）・カーソルを合わせる・Tab で選ぶと、焼き上がった画像が浮かぶ。
 * 押して出した画像は、もう一度押すか、ほかの所を押すか、Esc で消える。
 * `label` は読み上げと画像の下の文（なければ状態の名前）。`tabbable` が false なら Tab では選ばない
 * （導火線の上の器。同じ画像は、窯の中の器の並びでも見られる）
 */
export function Pot({
  state,
  image,
  size = 30,
  label,
  tabbable = true,
}: {
  state: PotState;
  image?: string | null;
  size?: number;
  label?: string;
  tabbable?: boolean;
}) {
  const p = POT[state];
  const name = label ?? p.label;
  // 画像を浮かべる場所（画面の中に収める。器の並びがはみ出しを切るので、画面のいちばん上に出す）
  const [spot, setSpot] = useState<CSSProperties | null>(null);
  // カーソルが乗っている・キーで選んでいる
  const [hover, setHover] = useState(false);
  const [keyFocus, setKeyFocus] = useState(false);
  // 押して出したまま（もう一度押す・ほかの所を押す・Esc で消える）
  const [pinned, setPinned] = useState(false);
  // 指（ペン）で押したか。押したあとはカーソルが乗ったままの扱いになるので、乗せたときの表示を使わない
  const [touch, setTouch] = useState(false);
  const ref = useRef<HTMLButtonElement>(null);
  const place = (el: HTMLElement) => setSpot(peekPlace(el));
  const open = !!image && (pinned || keyFocus || (hover && !touch));
  // 出している間にスクロール・窓の大きさが変わったら置き直す
  useEffect(() => {
    if (!open) return;
    const again = () => ref.current && setSpot(peekPlace(ref.current));
    window.addEventListener("scroll", again, true);
    window.addEventListener("resize", again);
    return () => {
      window.removeEventListener("scroll", again, true);
      window.removeEventListener("resize", again);
    };
  }, [open]);
  useEffect(() => {
    if (!pinned) return;
    const away = (e: PointerEvent) => {
      if (!(e.target instanceof Node && ref.current?.contains(e.target))) setPinned(false);
    };
    const esc = (e: KeyboardEvent) => {
      if (e.key === "Escape") setPinned(false);
    };
    document.addEventListener("pointerdown", away, true);
    window.addEventListener("keydown", esc);
    return () => {
      document.removeEventListener("pointerdown", away, true);
      window.removeEventListener("keydown", esc);
    };
  }, [pinned]);
  if (!image) {
    return (
      <span role="img" aria-label={name} title={name} className="pot">
        <PotSvg state={state} size={size} />
      </span>
    );
  }
  return (
    <button
      ref={ref}
      type="button"
      className={`pot has-image${pinned ? " pinned" : ""}${touch ? " touch" : ""}`}
      tabIndex={tabbable ? undefined : -1}
      aria-label={`${name}（押すと画像が見えます）`}
      aria-expanded={pinned}
      onPointerEnter={(e) => {
        if (e.pointerType === "mouse") setTouch(false);
        place(e.currentTarget);
        setHover(true);
      }}
      onPointerLeave={() => setHover(false)}
      onPointerDown={(e) => setTouch(e.pointerType !== "mouse")}
      onFocus={(e) => {
        place(e.currentTarget);
        setKeyFocus(e.currentTarget.matches(":focus-visible"));
      }}
      onBlur={() => setKeyFocus(false)}
      onClick={(e) => {
        place(e.currentTarget);
        setPinned((v) => !v);
      }}
    >
      <PotSvg state={state} size={size} />
      {open &&
        spot &&
        createPortal(
          <span className="pot-peek" style={spot} aria-hidden="true">
            <img src={image} alt="" />
            <span>{name}</span>
          </span>,
          document.body,
        )}
    </button>
  );
}
