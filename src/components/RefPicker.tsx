// 焼成の画面の「作例から選ぶ」のモーダル。保存した作例をサムネイルの一覧で出し、探す・お気に入りだけ・並べ方で絞る。
// カードを押すと、その作例の設定（プロンプト・モデル・LoRA・大きさなど）を焼成の画面に入れる。
// 「大きく見る」は作例のビュワーで開く（閉じるとこのモーダルに戻る）。右クリックでも同じ操作を選べる。
import { useEffect, useRef, useState } from "react";
import { openMenu, toast } from "./Overlay";
import { RefThumb } from "./RefMedia";
import { openRefViewer } from "./RefViewer";
import { api, BASE_MODELS, type FirePreset, type RefView } from "../lib/api";
import { presetFromRef } from "../lib/refs";

interface Props {
  open: boolean;
  onClose: () => void;
  /** 作例の設定を焼成の画面に入れる */
  onUse: (preset: FirePreset) => void;
  /** ビュワーを閉じたあと、このモーダルを開き直す */
  onReopen: () => void;
}

const baseLabel = (v: string) => BASE_MODELS.find((b) => b.value === v)?.label ?? v;

export function RefPicker({ open, onClose, onUse, onReopen }: Props) {
  const ref = useRef<HTMLDialogElement>(null);
  const [query, setQuery] = useState("");
  const [favOnly, setFavOnly] = useState(false);
  const [sort, setSort] = useState<"new" | "old">("new");
  const [items, setItems] = useState<RefView[] | null>(null);
  const [error, setError] = useState<string | null>(null);
  const [busy, setBusy] = useState<number | null>(null);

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
        .refsList({ text: query.trim(), sort, favorite: favOnly })
        .then((r) => {
          setItems(r);
          setError(null);
        })
        .catch((e) => setError(String(e)));
    }, 150);
    return () => clearTimeout(t);
  }, [open, query, sort, favOnly]);

  async function use(r: RefView, img2img = false) {
    setBusy(r.id);
    try {
      const { preset } = await presetFromRef(r, { img2img });
      onUse(preset);
      onClose();
    } catch (e) {
      toast(`作例を読み込めません: ${String(e)}`, "bad");
    } finally {
      setBusy(null);
    }
  }
  function view(r: RefView) {
    onClose();
    openRefViewer({ items: items ?? undefined, startId: r.id, onClosed: onReopen });
  }

  return (
    <dialog
      ref={ref}
      className="picker ref-picker"
      aria-labelledby="ref-picker-title"
      onClose={onClose}
      onClick={(e) => {
        if (e.target === e.currentTarget) onClose();
      }}
    >
      <div className="picker-head">
        <h2 id="ref-picker-title">作例から選ぶ</h2>
        <button type="button" className="icon-btn" aria-label="閉じる" onClick={onClose}>
          <svg width="18" height="18" viewBox="0 0 24 24" fill="none" stroke="currentColor" strokeWidth="2" strokeLinecap="round" aria-hidden="true">
            <path d="M6 6l12 12M18 6 6 18" />
          </svg>
        </button>
      </div>
      <div className="ref-picker-bar">
        <label htmlFor="ref-picker-q" className="visually-hidden">
          作例を探す
        </label>
        <input id="ref-picker-q" className="input" type="search" placeholder="プロンプト・投稿者・モデルで探す" value={query} onChange={(e) => setQuery(e.target.value)} autoFocus />
        <label className="check-line">
          <input type="checkbox" checked={favOnly} onChange={(e) => setFavOnly(e.target.checked)} />
          お気に入りだけ
        </label>
        <label htmlFor="ref-picker-sort" className="visually-hidden">
          並べ方
        </label>
        <select id="ref-picker-sort" className="select" value={sort} onChange={(e) => setSort(e.target.value as "new" | "old")}>
          <option value="new">新しい順</option>
          <option value="old">古い順</option>
        </select>
      </div>
      <p className="muted ref-picker-note">押すと、その作例のプロンプト・モデル・LoRA・大きさを焼成の画面に入れます。右クリックで img2img・大きく見る。</p>
      <div className="ref-picker-grid" role="list">
        {error && <p className="error">{error}</p>}
        {items === null && !error && <p className="muted">読み込んでいます…</p>}
        {items?.length === 0 && <p className="muted">{query.trim() || favOnly ? "見つかりません。" : "作例はまだありません。サイトの画面で Civitai の画像を保存すると、ここに並びます。"}</p>}
        {items?.map((r) => (
          <div key={r.id} role="listitem" className="ref-pick-card">
            <button
              type="button"
              className="ref-pick-main"
              disabled={busy !== null}
              onClick={() => void use(r)}
              onContextMenu={(e) =>
                openMenu(e, [
                  { label: "焼成の画面に反映", onSelect: () => void use(r) },
                  { label: "この画像で img2img", onSelect: () => void use(r, true) },
                  "separator",
                  { label: "大きく見る", onSelect: () => view(r) },
                  { label: "プロンプトをコピー", onSelect: () => void navigator.clipboard.writeText(r.prompt).then(() => toast("プロンプトをコピーしました", "good")), disabled: !r.prompt },
                ])
              }
              title={r.prompt || "プロンプトなし"}
            >
              <RefThumb r={r} compact className="ref-pick-thumb" />
              <span className="ref-pick-meta">
                <span className="chip">{baseLabel(r.baseModel)}</span>
                {r.favoriteAt != null && <span className="ref-pick-fav" aria-label="お気に入り">♥</span>}
                {busy === r.id && <span className="muted">読み込み中…</span>}
              </span>
              <span className="ref-pick-prompt">{r.prompt || "（プロンプトなし）"}</span>
            </button>
            <button type="button" className="btn small ref-pick-view" onClick={() => view(r)}>
              大きく見る
            </button>
          </div>
        ))}
      </div>
    </dialog>
  );
}
