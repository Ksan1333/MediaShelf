// 折りたためるカード。見出しの右に、閉じていても分かる短い要約を出す。開いているかどうかは、この端末に覚えておく。
import { useState, type ReactNode } from "react";

const KEY = "kiln.fold.";

function readOpen(id: string, fallback: boolean): boolean {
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
  children: ReactNode;
}

export function Fold({ id, title, summary, defaultOpen = false, children }: Props) {
  const [open, setOpen] = useState(() => readOpen(id, defaultOpen));
  return (
    <details
      className="card fold"
      open={open}
      onToggle={(e) => {
        const next = (e.currentTarget as HTMLDetailsElement).open;
        setOpen(next);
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
        <svg className="fold-chevron" width="18" height="18" viewBox="0 0 24 24" fill="none" stroke="currentColor" strokeWidth="2" strokeLinecap="round" strokeLinejoin="round" aria-hidden="true">
          <path d="m6 9 6 6 6-6" />
        </svg>
      </summary>
      <div className="fold-body">{children}</div>
    </details>
  );
}
