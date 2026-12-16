// 折りたためる欄。見出しの右に、閉じていても分かる短い要約を出す。開いているかどうかは、この端末に覚えておく。
// card: 1枚のカードとして置く。sub: カードの中の小さな折りたたみ（上に区切り線）。
import { useState, type ReactNode } from "react";
import { Icon } from "./icons";

const KEY = "kiln.fold.";

function readOpen(id: string, fallback: boolean, remember: boolean): boolean {
  if (!remember) return fallback;
  try {
    const v = localStorage.getItem(KEY + id);
    return v === null ? fallback : v === "1";
  } catch {
    return fallback;
  }
}

interface Props {
  /** 開閉を覚えておくための名前（画面の中で重ならないもの） */
  id: string;
  title: string;
  /** 閉じていても見える要約（例: 「2 個」「28 ステップ・CFG 5.5」） */
  summary?: ReactNode;
  defaultOpen?: boolean;
  variant?: "card" | "sub";
  /** false なら開閉を覚えず、画面を開くたびに defaultOpen に戻す（ふだんは触らない設定） */
  remember?: boolean;
  children: ReactNode;
}

export function Fold({ id, title, summary, defaultOpen = false, variant = "card", remember = true, children }: Props) {
  const [open, setOpen] = useState(() => readOpen(id, defaultOpen, remember));
  return (
    <details
      className={variant === "card" ? "card fold" : "subfold"}
      open={open}
      onToggle={(e) => {
        const next = (e.currentTarget as HTMLDetailsElement).open;
        setOpen(next);
        if (!remember) return;
        try {
          localStorage.setItem(KEY + id, next ? "1" : "0");
        } catch {
          // 覚えておけなくても、開閉はできる
        }
      }}
    >
      <summary>
        <span className="fold-title">{title}</span>
        {summary && <span className="fold-summary">{summary}</span>}
        <Icon name="chevron" size={18} className="fold-chevron" />
      </summary>
      <div className={variant === "card" ? "fold-body" : "subfold-body"}>{children}</div>
    </details>
  );
}
