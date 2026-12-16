import { useEffect, useRef } from "react";

/** いちばん近い、縦にスクロールする親（なければ null = 画面） */
function scrollParent(el: Element): Element | null {
  for (let p = el.parentElement; p; p = p.parentElement) {
    if (/(auto|scroll)/.test(getComputedStyle(p).overflowY)) return p;
  }
  return null;
}

/**
 * 一覧の下に置く。見える所まで来たら（スクロールで下の端に近づいたら）onMore を呼ぶ。
 * root を渡すと、その要素の中のスクロールで見る（なければ画面のスクロール）。
 * 押しても読めるようにボタンも出す（自動で読めなかったときのため）。
 */
export function LoadMore({ onMore, busy = false, label, root = null }: { onMore: () => void; busy?: boolean; label: string; root?: Element | null }) {
  const ref = useRef<HTMLDivElement>(null);
  const cb = useRef(onMore);
  cb.current = onMore;
  const busyRef = useRef(busy);
  busyRef.current = busy;
  // 読み終えるたびに（busy が変わるたびに）見張り直す。見張りを始めたときの見え方も知らせてくるので、
  // 日を閉じて一覧が短く、ずっと見えたままでも、続きを読み続ける（2026-11-20）
  useEffect(() => {
    const el = ref.current;
    if (!el || typeof IntersectionObserver === "undefined") return;
    const io = new IntersectionObserver(
      (entries) => {
        if (entries.some((e) => e.isIntersecting) && !busyRef.current) cb.current();
      },
      // root がなければ、いちばん近いスクロールする親で見る（一覧のカードの中だけスクロールするときに、
      // 画面を基準にすると 400px 手前で読む余白が効かず、ボタンが見えるまで読まないため）
      { root: root ?? scrollParent(el), rootMargin: "0px 0px 400px 0px" },
    );
    io.observe(el);
    return () => io.disconnect();
  }, [root, busy]);
  return (
    <div ref={ref} className="load-more">
      <button type="button" className="btn small" onClick={() => onMore()} disabled={busy}>
        {busy ? "読み込んでいます…" : label}
      </button>
    </div>
  );
}
