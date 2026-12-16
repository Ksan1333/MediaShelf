import { useEffect, useState } from "react";

/**
 * 貼り付けた（position: sticky）右の欄の高さを、窓の中で見えている分にそろえる。
 * 一覧が短くて欄が上に貼り付けないときは、欄の上が下がった分だけ欄を低くし、欄の中のスクロールで下まで見えるようにする
 * （高さを「窓の高さ − 余白」に決めておくと、貼り付けないときに下が窓の外にはみ出して見切れる）。
 * 貼り付けていない（窓が狭く、欄が一覧の下に回る）ときは何もしない。
 * fill にすると、上限ではなく高さそのものを決める（中を 1:1 に分けるときなど、中身より高くしたいとき）。
 * 戻り値を欄の ref に渡す（あとから出る欄でも測れるように、コールバックの ref にしている）。
 */
export function useFitHeight(margin = 12, fill = false): (el: HTMLElement | null) => void {
  const [el, setEl] = useState<HTMLElement | null>(null);
  useEffect(() => {
    if (!el) return;
    let frame = 0;
    const fit = () => {
      cancelAnimationFrame(frame);
      frame = requestAnimationFrame(() => {
        const prop = fill ? "height" : "maxHeight";
        if (getComputedStyle(el).position !== "sticky") {
          if (el.style[prop]) el.style[prop] = "";
          return;
        }
        const top = Math.max(el.getBoundingClientRect().top, margin);
        // 画面をスクロールする親（.main）があれば、その下端から下の余白を引いた所までに収める
        // （窓の下端で測ると、親の下の余白の分だけ画面全体がスクロールしてしまうため。2026-11-20）
        let bottom = window.innerHeight - margin;
        for (let p = el.parentElement; p; p = p.parentElement) {
          const cs = getComputedStyle(p);
          if (/(auto|scroll)/.test(cs.overflowY)) {
            bottom = Math.min(bottom, p.getBoundingClientRect().bottom - (parseFloat(cs.paddingBottom) || 0));
            break;
          }
        }
        const h = Math.max(160, Math.floor(bottom - top));
        const next = `${h}px`;
        if (el.style[prop] !== next) el.style[prop] = next;
      });
    };
    fit();
    window.addEventListener("scroll", fit, true);
    window.addEventListener("resize", fit);
    const ro = new ResizeObserver(fit);
    if (el.parentElement) ro.observe(el.parentElement);
    return () => {
      cancelAnimationFrame(frame);
      window.removeEventListener("scroll", fit, true);
      window.removeEventListener("resize", fit);
      ro.disconnect();
    };
  }, [el, margin, fill]);
  return setEl;
}
