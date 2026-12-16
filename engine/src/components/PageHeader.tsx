// 各画面の見出し。左に題名と短い説明、右にその画面の主な操作を置く（どの画面でも同じ位置）。
import type { ReactNode } from "react";

export function PageHeader({ title, note, actions }: { title: string; note: string; actions?: ReactNode }) {
  return (
    <header className="page-header">
      <h1 className="page-title">
        {title}
        <small>{note}</small>
      </h1>
      {actions && <div className="page-actions">{actions}</div>}
    </header>
  );
}
