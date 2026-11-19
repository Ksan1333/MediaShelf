import { useEffect, useState, type CSSProperties, type MouseEvent, type ReactNode } from "react";
import { getCurrentWindow } from "@tauri-apps/api/window";
import { Icon, type IconName } from "./icons";
import { KilnGlyph } from "./kiln";
import { inTauri, type GpuReading } from "../lib/api";

/**
 * 窓のいちばん上の帯（Windows のタイトルバーの代わり。MediaShelf と同じ考え）。
 * 左にロゴと今の画面、真ん中に動いているもの（焼成・ろくろ・アップスケール・ダウンロード・移動）、
 * 右に ComfyUI と窯の温度、いちばん右に最小化・最大化・閉じる。
 * 空いている所をつかむと窓を動かせ、ダブルクリックで最大化・元に戻す。
 */

export interface TitleChip {
  key: string;
  icon: IconName;
  text: string;
  title: string;
  /** 0〜1。分かるときだけ下に細い進み具合を出す */
  progress?: number | null;
  paused?: boolean;
  onClick: () => void;
}

const HEAT_COLORS = ["#7C2D12", "#B4501C", "#F08A4B", "#FBBF24", "#FDE68A"];

/** タウリの窓（作り物の画面や、ブラウザで開いたときは無い） */
function currentWindow() {
  if (!inTauri) return null;
  try {
    return getCurrentWindow();
  } catch {
    return null;
  }
}

export function TitleBar({
  screen,
  chips,
  connection,
  gpu,
  onHeat,
}: {
  screen: { label: string; icon: IconName; tile: string; note: string };
  chips: TitleChip[];
  /** idle: 動いていないが、必要になったら Kiln が起動する（待機中） */
  connection: "checking" | "ok" | "ng" | "idle" | "browser";
  gpu: GpuReading | null;
  onHeat: () => void;
}) {
  const win = currentWindow();
  const [maximized, setMaximized] = useState(false);
  useEffect(() => {
    if (!win) return;
    let off: (() => void) | null = null;
    let gone = false;
    const check = () => win.isMaximized().then((m) => !gone && setMaximized(m)).catch(() => {});
    check();
    win
      .onResized(check)
      .then((f) => (gone ? f() : (off = f)))
      .catch(() => {});
    return () => {
      gone = true;
      off?.();
    };
  }, [win]);

  // 空いている所をつかんだら窓を動かす。2 回目の押しは最大化・元に戻す
  const grab = (e: MouseEvent<HTMLElement>) => {
    if (!win || e.button !== 0) return;
    if (e.target instanceof Element && e.target.closest("button, a, input, select, [data-no-drag]")) return;
    e.preventDefault();
    if (e.detail === 2) win.toggleMaximize().catch(() => {});
    else win.startDragging().catch(() => {});
  };

  const lit = gpu ? Math.max(0, Math.min(5, Math.round(((gpu.tempC - 40) / 55) * 5))) : 0;
  const busy = chips.some((c) => !c.paused);

  return (
    <header className={`titlebar${busy ? " busy" : ""}`} onMouseDown={grab}>
      <div className="tb-brand">
        <span className="tb-logo" aria-hidden="true">
          <KilnGlyph size={16} />
        </span>
        <span className="tb-name">Kiln</span>
        <span className="tb-sep" aria-hidden="true">
          ›
        </span>
        <span className="tb-screen" title={screen.note}>
          <span className="tb-screen-tile" style={{ "--tile": screen.tile } as CSSProperties} aria-hidden="true">
            <Icon name={screen.icon} size={12} />
          </span>
          {screen.label}
        </span>
      </div>

      <div className="tb-middle" role="status" aria-label="動いているもの">
        {chips.length === 0 ? (
          <span className="tb-idle">窯は空いています</span>
        ) : (
          chips.map((c) => (
            <TitleChipButton key={c.key} chip={c}>
              <Icon name={c.icon} size={13} />
              <span>{c.text}</span>
            </TitleChipButton>
          ))
        )}
      </div>

      <button type="button" className="tb-heat" onClick={onHeat} title="窯の温度（GPU の温度と負荷）を開く">
        <span className={`tb-conn ${connection}`} title={`ComfyUI: ${{ checking: "確認中", ok: "接続中", ng: "未接続", idle: "待機中（必要になったら起動します）", browser: "ブラウザ表示" }[connection]}`}>
          <span className="conn-dot" aria-hidden="true" />
          ComfyUI
        </span>
        <span className="tb-temp">{gpu ? `${gpu.tempC.toFixed(0)}°C` : "—"}</span>
        <span className="tb-heat-bar" aria-hidden="true">
          {HEAT_COLORS.map((c, i) => (
            <span key={c} style={i < lit ? { background: c } : undefined} />
          ))}
        </span>
      </button>

      {win && (
        <div className="tb-controls">
          <button type="button" className="tb-ctl" aria-label="最小化" title="最小化" onClick={() => win.minimize().catch(() => {})}>
            <svg width="10" height="10" viewBox="0 0 10 10" aria-hidden="true">
              <path d="M0 5.5h10" stroke="currentColor" strokeWidth="1" />
            </svg>
          </button>
          <button
            type="button"
            className="tb-ctl"
            aria-label={maximized ? "元に戻す" : "最大化"}
            title={maximized ? "元に戻す" : "最大化"}
            onClick={() => win.toggleMaximize().catch(() => {})}
          >
            {maximized ? (
              <svg width="10" height="10" viewBox="0 0 10 10" aria-hidden="true" fill="none" stroke="currentColor" strokeWidth="1">
                <path d="M2.5 2.5V.5h7v7h-2" />
                <rect x=".5" y="2.5" width="7" height="7" />
              </svg>
            ) : (
              <svg width="10" height="10" viewBox="0 0 10 10" aria-hidden="true" fill="none" stroke="currentColor" strokeWidth="1">
                <rect x=".5" y=".5" width="9" height="9" />
              </svg>
            )}
          </button>
          <button type="button" className="tb-ctl close" aria-label="閉じる" title="閉じる" onClick={() => win.close().catch(() => {})}>
            <svg width="10" height="10" viewBox="0 0 10 10" aria-hidden="true">
              <path d="M.5.5l9 9M9.5.5l-9 9" stroke="currentColor" strokeWidth="1.1" />
            </svg>
          </button>
        </div>
      )}
    </header>
  );
}

function TitleChipButton({ chip, children }: { chip: TitleChip; children: ReactNode }) {
  const p = chip.progress == null ? null : Math.max(0, Math.min(1, chip.progress));
  return (
    <button type="button" className={`tb-chip${chip.paused ? " paused" : ""}`} title={chip.title} onClick={chip.onClick}>
      <span className="live-dot" aria-hidden="true" />
      {children}
      {p != null && (
        <span className="tb-chip-prog" aria-hidden="true">
          <i style={{ width: `${Math.round(p * 100)}%` }} />
        </span>
      )}
    </button>
  );
}
