import { useEffect, useRef } from "react";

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
  useEffect(() => {
    const el = ref.current;
    if (!el || typeof IntersectionObserver === "undefined") return;
    const io = new IntersectionObserver(
      (entries) => {
        if (entries.some((e) => e.isIntersecting) && !busyRef.current) cb.current();
      },
      { root, rootMargin: "0px 0px 400px 0px" },
    );
    io.observe(el);
    return () => io.disconnect();
  }, [root]);
  return (
    <div ref={ref} className="load-more">
      <button type="button" className="btn small" onClick={() => onMore()} disabled={busy}>
        {busy ? "読み込んでいます…" : label}
      </button>
    </div>
  );
}
