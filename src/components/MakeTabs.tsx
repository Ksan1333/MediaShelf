// 焼成の画面の上のタブ（Chrome のタブのような形）。txt2img・img2img・img2vid・txt2vid を切り替える。
// 選んでいるタブは下の画面と同じ地の色になり、つながって見える。動いているもの（焼成・ろくろ）には印を出す。
import { useRef } from "react";
import { Icon, type IconName } from "./icons";

export type MakeTab = "txt2img" | "img2img" | "img2vid" | "txt2vid";

export const MAKE_TABS: { id: MakeTab; label: string; note: string; icon: IconName; video: boolean }[] = [
  { id: "txt2img", label: "txt2img", note: "文から画像", icon: "fire", video: false },
  { id: "img2img", label: "img2img", note: "画像から画像", icon: "images", video: false },
  { id: "txt2vid", label: "txt2vid", note: "文から動画", icon: "play", video: true },
  { id: "img2vid", label: "img2vid", note: "画像から動画", icon: "wheel", video: true },
];

export function MakeTabs({
  tab,
  onTab,
  firing,
  firingImg2img,
  turning,
}: {
  tab: MakeTab;
  onTab: (t: MakeTab) => void;
  /** 窯に火が入っている（画像のタブに印） */
  firing: string | null;
  /** 火が入っているのが img2img か（txt2img・img2img のどちらのタブに印を出すか）。分からなければ null で両方に出す */
  firingImg2img: boolean | null;
  /** ろくろを回している（動画のタブに印） */
  turning: string | null;
}) {
  const refs = useRef<(HTMLButtonElement | null)[]>([]);
  const index = MAKE_TABS.findIndex((t) => t.id === tab);
  return (
    <div
      className="make-tabs"
      role="tablist"
      aria-label="作るもの"
      onKeyDown={(e) => {
        // ← → で隣のタブへ（Ctrl+Tab でも）
        let next = -1;
        if (e.key === "ArrowRight" || (e.ctrlKey && e.key === "Tab" && !e.shiftKey)) next = (index + 1) % MAKE_TABS.length;
        else if (e.key === "ArrowLeft" || (e.ctrlKey && e.key === "Tab" && e.shiftKey)) next = (index + MAKE_TABS.length - 1) % MAKE_TABS.length;
        else if (e.key === "Home") next = 0;
        else if (e.key === "End") next = MAKE_TABS.length - 1;
        if (next < 0) return;
        e.preventDefault();
        onTab(MAKE_TABS[next].id);
        refs.current[next]?.focus();
      }}
    >
      {MAKE_TABS.map((t, i) => {
        const on = t.id === tab;
        const live = t.video
          ? turning
          : firingImg2img == null || firingImg2img === (t.id === "img2img")
            ? firing
            : null;
        return (
          <button
            key={t.id}
            ref={(el) => {
              refs.current[i] = el;
            }}
            type="button"
            role="tab"
            id={`make-tab-${t.id}`}
            aria-selected={on}
            tabIndex={on ? 0 : -1}
            className={`make-tab${t.video ? " video" : ""}`}
            title={live ? `${t.note}（${live}）` : t.note}
            onClick={() => onTab(t.id)}
          >
            <span className="make-tab-ic" aria-hidden="true">
              <Icon name={t.icon} size={15} />
            </span>
            <span className="make-tab-text">
              <span className="make-tab-label">{t.label}</span>
              <span className="make-tab-note">{t.note}</span>
            </span>
            {live && (
              <span className="make-tab-live" aria-label={live}>
                <span className="live-dot" aria-hidden="true" />
              </span>
            )}
          </button>
        );
      })}
      <span className="make-tabs-fill" aria-hidden="true" />
    </div>
  );
}
