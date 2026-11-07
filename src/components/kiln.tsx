// Kiln らしさを出す小さな部品: ロゴ、導火線、器。

export function KilnIcon({ size = 32 }: { size?: number }) {
  return (
    <svg width={size} height={size} viewBox="0 0 128 128" aria-hidden="true">
      <rect width="128" height="128" rx="28" fill="#7C2D12" />
      <path d="M30 98 V62 A34 34 0 0 1 98 62 V98 Z" fill="#FFFFFF" />
      <path d="M48 98 V74 A16 16 0 0 1 80 74 V98 Z" fill="#7C2D12" />
      <path d="M64 96 C54 90 55 80 64 70 C73 80 74 90 64 96 Z" fill="#FDBA74" />
    </svg>
  );
}

/**
 * 導火線の進捗表示。燃えた部分は灰の点線、先端に火花、残りは縄。
 * `value` が null のときは、進み具合が分からない待ち状態として先端だけを揺らす。
 */
export function Fuse({ value, max, label }: { value: number | null; max: number; label: string }) {
  const ratio = value === null ? 0.5 : Math.min(1, Math.max(0, value / max));
  const x = 12 + ratio * 572;
  return (
    <div
      role="progressbar"
      aria-label={label}
      aria-valuemin={0}
      aria-valuemax={max}
      aria-valuenow={value ?? undefined}
      aria-valuetext={value === null ? "焼成中" : undefined}
    >
      <svg viewBox="0 0 600 56" style={{ width: "100%", height: "auto", display: "block" }} aria-hidden="true">
        <line x1="12" y1="30" x2={x} y2="30" stroke="var(--ash)" strokeWidth="3" strokeDasharray="2 6" strokeLinecap="round" />
        <line x1={x} y1="30" x2="584" y2="30" stroke="#C9A06B" strokeWidth="6" strokeLinecap="round" />
        <line x1={x} y1="30" x2="584" y2="30" stroke="#7E5B33" strokeWidth="6" strokeDasharray="2 5" />
        {ratio < 1 && (
          <g className="spark">
            <circle cx={x} cy="30" r="8" fill="#FF9A3C" />
            <circle cx={x} cy="30" r="4" fill="#FFF1B8" />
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

/** 1回の試行を器で表す。焼成中は下で炎が揺れる。 */
export function Pot({ state }: { state: PotState }) {
  const p = POT[state];
  return (
    <span role="img" aria-label={p.label} title={p.label} style={{ display: "inline-flex" }}>
      <svg width="30" height="34" viewBox="0 0 48 54" aria-hidden="true">
        <path d="M18 4 H30 V8 C30 12 40 16 40 28 C40 40 32 46 24 46 C16 46 8 40 8 28 C8 16 18 12 18 8 Z" fill={p.body} />
        <path d="M18 4 H30 V8 C30 12 40 16 40 28 H8 C8 16 18 12 18 8 Z" fill={p.glaze} />
        <path d="M20 30 L24 36 L22 42 M30 22 L27 29 L31 34" stroke={p.crack} strokeWidth="2" fill="none" strokeLinecap="round" strokeLinejoin="round" />
        {state === "firing" && (
          <g className="fire" fill="#F0601E">
            <path d="M13 54 L17 46 L21 54 Z" />
            <path d="M21 54 L25 44 L29 54 Z" />
            <path d="M29 54 L33 46 L37 54 Z" />
          </g>
        )}
      </svg>
    </span>
  );
}
