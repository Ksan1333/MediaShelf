// Kiln らしさを出す小さな部品: ロゴ、導火線、器。
import { useState } from "react";

/**
 * サイドバーの見出しカードに置くロゴ（アプリのアイコンと同じ窯と炎）。
 * 地の四角は描かず、窯の口は抜いて、下の見出しカードの色を透かす（MediaShelf の見出しカードと同じ置き方）
 */
export function KilnGlyph({ size = 22 }: { size?: number }) {
  return (
    <svg width={size} height={size} viewBox="24 24 80 80" aria-hidden="true">
      <path fillRule="evenodd" d="M30 98 V62 A34 34 0 0 1 98 62 V98 Z M48 98 V74 A16 16 0 0 1 80 74 V98 Z" fill="#FFFFFF" />
      <path d="M64 96 C54 90 55 80 64 70 C73 80 74 90 64 96 Z" fill="#FDBA74" />
    </svg>
  );
}

/**
 * 導火線の進捗表示。燃えた部分は灰の点線、先端に火花、残りは縄。
 * `value` が null のときは、進み具合が分からない待ち状態として先端だけを揺らす。
 * `compact` は画面の下の帯に入れる細いもの。
 */
/** 導火線の進み具合。`value` は小数でもよい（今の 1 枚の進み具合を足したもの）。`text` は読み上げの文 */
export function Fuse({ value, max, label, compact = false, text }: { value: number | null; max: number; label: string; compact?: boolean; text?: string }) {
  const ratio = value === null ? 0 : Math.min(1, Math.max(0, value / max));
  const x = 12 + ratio * 576;
  const h = compact ? 24 : 56;
  const y = h / 2 + (compact ? 0 : 2);
  return (
    <div
      role="progressbar"
      aria-label={label}
      aria-valuemin={0}
      aria-valuemax={max}
      aria-valuenow={value ?? undefined}
      aria-valuetext={value === null ? "準備中" : (text ?? `${value} / ${max}`)}
    >
      <svg viewBox={`0 0 600 ${h}`} style={{ width: "100%", height: "auto", display: "block" }} aria-hidden="true">
        <line x1="12" y1={y} x2={x} y2={y} stroke="var(--ash)" strokeWidth="3" strokeDasharray="2 6" strokeLinecap="round" />
        <line x1={x} y1={y} x2="588" y2={y} stroke="#C9A06B" strokeWidth={compact ? 5 : 6} strokeLinecap="round" />
        <line x1={x} y1={y} x2="588" y2={y} stroke="#7E5B33" strokeWidth={compact ? 5 : 6} strokeDasharray="2 5" />
        {ratio < 1 && (
          <g className="spark">
            <circle cx={x} cy={y} r={compact ? 7 : 8} fill="#FF9A3C" />
            <circle cx={x} cy={y} r={compact ? 3.5 : 4} fill="#FFF1B8" />
          </g>
        )}
      </svg>
    </div>
  );
}

export type PotState = "fired" | "cracked" | "bisque" | "firing";

const POT: Record<PotState, { label: string; body: string; glaze: string; crack: string }> = {
  fired: { label: "焼き上がり（採用）", body: "#9C5A2E", glaze: "#6FA39A", crack: "none" },
  cracked: { label: "ひび割れ（破綻で棄却）", body: "#6B5A4E", glaze: "#4E4741", crack: "#14110E" },
  bisque: { label: "素焼き（指示不足で棄却）", body: "#D9A07A", glaze: "#D9A07A", crack: "none" },
  firing: { label: "焼成中", body: "#B86A49", glaze: "#E8925F", crack: "none" },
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
 * 1回の試行を器で表す。`image` があれば、カーソルを合わせるか Tab で選ぶと、焼き上がった画像が浮かぶ。
 */
export function Pot({ state, image, size = 30 }: { state: PotState; image?: string | null; size?: number }) {
  const p = POT[state];
  // 画面の右半分にある器は、画像を左へ広げる（はみ出さないように）
  const [side, setSide] = useState<"left" | "right">("left");
  const place = (el: HTMLElement) => setSide(el.getBoundingClientRect().left > window.innerWidth / 2 ? "right" : "left");
  if (!image) {
    return (
      <span role="img" aria-label={p.label} title={p.label} className="pot">
        <PotSvg state={state} size={size} />
      </span>
    );
  }
  return (
    <span
      className="pot has-image"
      tabIndex={0}
      role="img"
      aria-label={`${p.label}（カーソルを合わせると画像が見えます）`}
      onPointerEnter={(e) => place(e.currentTarget)}
      onFocus={(e) => place(e.currentTarget)}
    >
      <PotSvg state={state} size={size} />
      <span className={`pot-peek ${side}`} aria-hidden="true">
        <img src={image} alt="" loading="lazy" />
        <span>{p.label}</span>
      </span>
    </span>
  );
}
