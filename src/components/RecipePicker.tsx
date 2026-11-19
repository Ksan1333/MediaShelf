// 窯出しの「レシピ」に保存したレシピを選ぶモーダル。名前・本文・タグで探して、押すと焼成画面に読み込む。
import { useEffect, useRef, useState } from "react";
import { api, BASE_MODELS, type Recipe } from "../lib/api";

interface Props {
  open: boolean;
  onClose: () => void;
  onPick: (recipe: Recipe) => void;
}

export function RecipePicker({ open, onClose, onPick }: Props) {
  const ref = useRef<HTMLDialogElement>(null);
  const [query, setQuery] = useState("");
  const [recipes, setRecipes] = useState<Recipe[] | null>(null);
  const [error, setError] = useState<string | null>(null);

  useEffect(() => {
    const d = ref.current;
    if (!d) return;
    if (open && !d.open) d.showModal();
    if (!open && d.open) d.close();
  }, [open]);

  // 開いている間、入力に合わせて探し直す（打つたびに問い合わせないよう少し待つ）
  useEffect(() => {
    if (!open) return;
    const t = setTimeout(() => {
      api
        .listRecipes(query.trim())
        .then((r) => {
          setRecipes(r);
          setError(null);
        })
        .catch((e) => setError(String(e)));
    }, 150);
    return () => clearTimeout(t);
  }, [open, query]);

  const baseLabel = (v: string) => BASE_MODELS.find((b) => b.value === v)?.label ?? v;

  return (
    <dialog
      ref={ref}
      className="picker"
      aria-labelledby="picker-title"
      onClose={onClose}
      onClick={(e) => {
        // 外側（背景）を押したら閉じる
        if (e.target === e.currentTarget) onClose();
      }}
    >
      <div className="picker-head">
        <h2 id="picker-title">レシピから選ぶ</h2>
        <button type="button" className="icon-btn" aria-label="閉じる" onClick={onClose}>
          <svg width="18" height="18" viewBox="0 0 24 24" fill="none" stroke="currentColor" strokeWidth="2" strokeLinecap="round" aria-hidden="true">
            <path d="M6 6l12 12M18 6 6 18" />
          </svg>
        </button>
      </div>
      <label htmlFor="picker-q" className="visually-hidden">
        レシピを探す
      </label>
      <input
        id="picker-q"
        className="input"
        type="search"
        placeholder="名前・本文・タグで探す"
        value={query}
        onChange={(e) => setQuery(e.target.value)}
        autoFocus
      />
      <div className="picker-list">
        {error && <p className="error">{error}</p>}
        {recipes === null && !error && <p className="muted">読み込んでいます…</p>}
        {recipes?.length === 0 && (
          <p className="muted">{query.trim() ? "見つかりません。" : "レシピはまだありません。焼成の画面の「本文の道具」の「レシピに保存」か、窯出しの「レシピ」で作れます。"}</p>
        )}
        {recipes?.map((r) => (
          <button
            key={r.id}
            type="button"
            className="picker-item"
            onClick={() => {
              onPick(r);
              onClose();
            }}
          >
            <span className="picker-item-head">
              <strong>{r.name}</strong>
              <span className="chip">{baseLabel(r.baseModel)}</span>
              {r.rating > 0 && <span className="muted">{"★".repeat(r.rating)}</span>}
              {r.uses > 0 && <span className="muted">{r.uses} 回使用</span>}
            </span>
            <span className="picker-item-body">{r.body}</span>
            {r.tags.length > 0 && <span className="muted">{r.tags.join("・")}</span>}
          </button>
        ))}
      </div>
    </dialog>
  );
}
