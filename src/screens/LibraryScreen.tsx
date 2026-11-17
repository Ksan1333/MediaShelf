// レシピ帳: 保存したプロンプトの検索・作成・編集・削除と、ワイルドカードの候補の管理、キャラクター、作例（サイトで保存した画像）。
import { PageHeader } from "../components/PageHeader";
import { useCallback, useEffect, useRef, useState, type MouseEvent as ReactMouseEvent } from "react";
import { CharactersPanel } from "../components/CharactersPanel";
import type { ModelCtx } from "../components/RefInfo";
import { RefsPanel } from "../components/RefsPanel";
import { ask, openMenu, toast } from "../components/Overlay";
import { api, BASE_MODELS, type Character, type FirePreset, type Recipe, type RecipeInput, type Wildcard } from "../lib/api";
import type { SitePanel } from "./SiteScreen";

interface Props {
  /** 「このレシピで焼く」が押されたとき */
  onUse: (recipe: Recipe) => void;
  /** キャラクターシートの「焼成で使う」が押されたとき */
  onUseCharacter: (c: Character) => void;
  /** 作例の「焼成の画面に反映」 */
  onUsePreset: (preset: FirePreset) => void;
  /** サイトの画面を開く（作例の元のページ・保存したもの） */
  onOpenSite: (url?: string, panel?: SitePanel) => void;
  /** 作例の「使われたモデル」のダウンロード・ON にするのに要るもの */
  models: ModelCtx;
}

type Sort = "recent" | "uses" | "rating" | "name";
const SORTS: { value: Sort; label: string }[] = [
  { value: "recent", label: "新しい順" },
  { value: "uses", label: "よく使う順" },
  { value: "rating", label: "評価の高い順" },
  { value: "name", label: "名前順" },
];

const EMPTY: RecipeInput = { name: "", body: "", baseModel: "illustrious", tags: [], note: "", rating: 0 };

type Editing = { id: number | null; input: RecipeInput };

const VIEW_KEY = "kiln.library.view";
type View = "recipes" | "characters" | "refs";

export function LibraryScreen({ onUse, onUseCharacter, onUsePreset, onOpenSite, models }: Props) {
  // 前に開いていた表示（この端末に覚えておく）
  const [view, setViewState] = useState<View>(() => {
    try {
      const v = localStorage.getItem(VIEW_KEY);
      return v === "characters" || v === "refs" ? v : "recipes";
    } catch {
      return "recipes";
    }
  });
  const setView = (v: View) => {
    setViewState(v);
    try {
      localStorage.setItem(VIEW_KEY, v);
    } catch {
      // 覚えられなくても切り替えはできる
    }
  };
  const [newCharacter, setNewCharacter] = useState(0);
  const [query, setQuery] = useState("");
  const [recipes, setRecipes] = useState<Recipe[]>([]);
  const [editing, setEditing] = useState<Editing | null>(null);
  const [wildcards, setWildcards] = useState<Wildcard[]>([]);
  const [wcEdit, setWcEdit] = useState<{ name: string; text: string } | null>(null);
  const [error, setError] = useState<string | null>(null);
  const [tagFilter, setTagFilter] = useState<string | null>(null);
  const [sort, setSort] = useState<Sort>("recent");

  const reload = useCallback(() => {
    api.listRecipes(query).then(setRecipes).catch((e) => setError(String(e)));
    api.listWildcards().then(setWildcards).catch(() => {});
  }, [query]);

  useEffect(reload, [reload]);

  async function saveRecipe() {
    if (!editing) return;
    try {
      await api.saveRecipe(editing.id, editing.input);
      setEditing(null);
      setError(null);
      reload();
    } catch (e) {
      setError(String(e));
    }
  }

  async function remove(r: Recipe) {
    const ok = await ask({ title: `レシピ「${r.name}」を削除しますか？`, message: "元に戻せません。", ok: "削除する", danger: true });
    if (!ok) return;
    try {
      await api.deleteRecipe(r.id);
      if (editing?.id === r.id) setEditing(null);
      reload();
      toast(`レシピ「${r.name}」を削除しました`);
    } catch (e) {
      setError(String(e));
    }
  }

  const editRecipe = (r: Recipe) =>
    setEditing({ id: r.id, input: { name: r.name, body: r.body, baseModel: r.baseModel, tags: r.tags, note: r.note, rating: r.rating } });

  /** レシピのカードの右クリックメニュー */
  function recipeMenu(e: ReactMouseEvent, r: Recipe) {
    openMenu(e, [
      { label: "このレシピで焼く", onSelect: () => onUse(r) },
      { label: "編集", onSelect: () => editRecipe(r) },
      {
        label: "本文をコピー",
        onSelect: () =>
          navigator.clipboard
            .writeText(r.body)
            .then(() => toast("本文をコピーしました", "good"))
            .catch((err) => setError(`コピーできませんでした: ${String(err)}`)),
      },
      "separator",
      { label: "削除", onSelect: () => remove(r), danger: true },
    ]);
  }

  async function removeWildcard(name: string) {
    const ok = await ask({
      title: `ワイルドカード「__${name}__」を削除しますか？`,
      message: "本文で使っていると、その部分は選ばれなくなります。元に戻せません。",
      ok: "削除する",
      danger: true,
    });
    if (!ok) return;
    try {
      await api.saveWildcard(name, []);
      setWcEdit(null);
      reload();
      toast(`ワイルドカード「__${name}__」を削除しました`);
    } catch (e) {
      setError(String(e));
    }
  }

  async function saveWildcard() {
    if (!wcEdit) return;
    try {
      await api.saveWildcard(wcEdit.name, wcEdit.text.split("\n"));
      setWcEdit(null);
      setError(null);
      reload();
    } catch (e) {
      setError(String(e));
    }
  }

  const patch = (p: Partial<RecipeInput>) => setEditing((cur) => (cur ? { ...cur, input: { ...cur.input, ...p } } : cur));

  const tabs = (
    <div className="tabs" role="tablist" aria-label="レシピ帳の中身">
      <button type="button" role="tab" aria-selected={view === "recipes"} onClick={() => setView("recipes")}>
        レシピ
      </button>
      <button type="button" role="tab" aria-selected={view === "characters"} onClick={() => setView("characters")}>
        キャラクター
      </button>
      <button type="button" role="tab" aria-selected={view === "refs"} onClick={() => setView("refs")}>
        作例
      </button>
    </div>
  );

  if (view === "refs") {
    return (
      <>
        <PageHeader title="レシピ帳" note="作例（サイトで保存した画像とプロンプト）" />
        {tabs}
        <RefsPanel onUse={onUsePreset} onOpenSite={onOpenSite} models={models} />
      </>
    );
  }

  if (view === "characters") {
    return (
      <>
        <PageHeader
          title="レシピ帳"
          note="キャラクターシート"
          actions={
            <button type="button" className="btn primary flame-btn" onClick={() => setNewCharacter((n) => n + 1)}>
              キャラクターを作る
            </button>
          }
        />
        {tabs}
        <CharactersPanel onUse={onUseCharacter} createNonce={newCharacter} />
      </>
    );
  }

  // 分類タグで絞り、並べ替える（言葉の検索はサーバー側で、名前・本文・タグから）
  const allTags = [...new Set(recipes.flatMap((r) => r.tags))].sort((a, b) => a.localeCompare(b, "ja"));
  const shown = recipes
    .filter((r) => !tagFilter || r.tags.includes(tagFilter))
    .sort((a, b) => {
      if (sort === "uses") return b.uses - a.uses;
      if (sort === "rating") return b.rating - a.rating || b.updatedAt - a.updatedAt;
      if (sort === "name") return a.name.localeCompare(b.name, "ja");
      return b.updatedAt - a.updatedAt;
    });
  const filtering = query.trim() !== "" || tagFilter !== null;

  return (
    <>
      <PageHeader
        title="レシピ帳"
        note="保存したプロンプト"
        actions={
          <button type="button" className="btn primary flame-btn" onClick={() => setEditing({ id: null, input: EMPTY })}>
            レシピを作る
          </button>
        }
      />
      {tabs}
      {error && <p className="error">{error}</p>}

      <div className="columns">
        <div className="col-main">
          <div className="lib-toolbar">
            <label htmlFor="q" className="visually-hidden">
              レシピを検索
            </label>
            <input id="q" className="input lib-search" type="search" placeholder="名前・本文・タグで検索" value={query} onChange={(e) => setQuery(e.target.value)} />
            <label htmlFor="lib-sort" className="visually-hidden">
              並び順
            </label>
            <select id="lib-sort" className="select" value={sort} onChange={(e) => setSort(e.target.value as Sort)}>
              {SORTS.map((o) => (
                <option key={o.value} value={o.value}>
                  {o.label}
                </option>
              ))}
            </select>
          </div>
          {allTags.length > 0 && (
            <div className="filter-chips" role="group" aria-label="分類タグで絞る">
              <button type="button" className={`chip filter-chip${tagFilter === null ? " on" : ""}`} aria-pressed={tagFilter === null} onClick={() => setTagFilter(null)}>
                すべて
                <span className="filter-count">{recipes.length}</span>
              </button>
              {allTags.map((t) => (
                <button
                  key={t}
                  type="button"
                  className={`chip filter-chip${tagFilter === t ? " on" : ""}`}
                  aria-pressed={tagFilter === t}
                  onClick={() => setTagFilter(tagFilter === t ? null : t)}
                >
                  {t}
                  <span className="filter-count">{recipes.filter((r) => r.tags.includes(t)).length}</span>
                </button>
              ))}
            </div>
          )}

          {shown.length === 0 ? (
            <section className="card lib-empty">
              <h2>{filtering ? "見つかりません" : "レシピはまだありません"}</h2>
              <p className="muted" style={{ margin: 0 }}>
                {filtering ? "言葉を変えるか、タグの絞り込みを外してください。" : "焼成画面の「レシピ帳に保存」か、右上の「レシピを作る」で追加できます。"}
              </p>
            </section>
          ) : (
            <div className="recipe-grid">
              {shown.map((r) => (
                <article key={r.id} className={`recipe-card base-${r.baseModel}`} onContextMenu={(e) => recipeMenu(e, r)}>
                  <div className="recipe-card-head">
                    <span className="base-badge">{BASE_MODELS.find((b) => b.value === r.baseModel)?.label ?? r.baseModel}</span>
                    {r.rating > 0 && (
                      <span className="recipe-stars" aria-label={`評価 ${r.rating}`}>
                        {"★".repeat(r.rating)}
                        <span className="off">{"★".repeat(5 - r.rating)}</span>
                      </span>
                    )}
                  </div>
                  <h2 className="recipe-name">{r.name}</h2>
                  {r.note && <p className="recipe-note">{r.note}</p>}
                  <p className="recipe-body" title={r.body}>
                    {r.body}
                  </p>
                  {r.tags.length > 0 && (
                    <div className="recipe-tags">
                      {r.tags.map((t) => (
                        <button key={t} type="button" className={`chip filter-chip${tagFilter === t ? " on" : ""}`} onClick={() => setTagFilter(t)} title={`「${t}」で絞る`}>
                          {t}
                        </button>
                      ))}
                    </div>
                  )}
                  <div className="recipe-foot">
                    <span className="recipe-meta">
                      使用 {r.uses}回・{new Date(r.updatedAt * 1000).toLocaleDateString("ja-JP")}
                    </span>
                    <div className="recipe-actions">
                      <button type="button" className="btn small" onClick={() => editRecipe(r)}>
                        編集
                      </button>
                      <button type="button" className="btn small danger-text" onClick={() => remove(r)}>
                        削除
                      </button>
                      <button type="button" className="btn small primary" onClick={() => onUse(r)}>
                        このレシピで焼く
                      </button>
                    </div>
                  </div>
                </article>
              ))}
            </div>
          )}
        </div>

        <div className="col-side">
          <section className="card wc-panel">
            <div style={{ display: "flex", justifyContent: "space-between", alignItems: "center" }}>
              <h2>ワイルドカード</h2>
              <button type="button" className="btn small" onClick={() => setWcEdit({ name: "", text: "" })}>
                追加
              </button>
            </div>
            <p className="muted" style={{ margin: 0 }}>
              本文に __名前__ と書くと、1枚ごとに候補からランダムに選ばれます。
            </p>
            {wildcards.length > 0 && (
              <ul className="wc-list">
                {wildcards.map((w) => (
                  <li key={w.name}>
                    <button
                      type="button"
                      className="wc-item"
                      aria-pressed={wcEdit?.name === w.name}
                      onClick={() => setWcEdit({ name: w.name, text: w.items.join("\n") })}
                      onContextMenu={(e) =>
                        openMenu(e, [
                          { label: "編集", onSelect: () => setWcEdit({ name: w.name, text: w.items.join("\n") }) },
                          "separator",
                          { label: "削除", onSelect: () => removeWildcard(w.name), danger: true },
                        ])
                      }
                    >
                      <span className="wc-name">__{w.name}__</span>
                      <span className="wc-count">{w.items.length}</span>
                      <span className="wc-preview">{w.items.slice(0, 4).join("・")}</span>
                    </button>
                  </li>
                ))}
              </ul>
            )}
            {wcEdit && (
              <div className="wc-edit">
                <div className="field">
                  <label htmlFor="wc-name">名前</label>
                  <input id="wc-name" className="input" value={wcEdit.name} placeholder="例: expression" onChange={(e) => setWcEdit({ ...wcEdit, name: e.target.value })} />
                </div>
                <div className="field">
                  <label htmlFor="wc-items">候補（1行に1つ）</label>
                  <textarea id="wc-items" className="textarea" rows={5} value={wcEdit.text} onChange={(e) => setWcEdit({ ...wcEdit, text: e.target.value })} />
                </div>
                <div className="row-actions">
                  <button type="button" className="btn primary" onClick={saveWildcard} disabled={!wcEdit.name.trim()}>
                    保存
                  </button>
                  <button type="button" className="btn" onClick={() => setWcEdit(null)}>
                    やめる
                  </button>
                  {wildcards.some((w) => w.name === wcEdit.name) && (
                    <button type="button" className="btn danger-text" style={{ marginLeft: "auto" }} onClick={() => removeWildcard(wcEdit.name)}>
                      削除
                    </button>
                  )}
                </div>
              </div>
            )}
          </section>
        </div>
      </div>

      <RecipeDialog editing={editing} onPatch={patch} onSave={saveRecipe} onClose={() => setEditing(null)} />
    </>
  );
}

/** レシピを作る・編集するダイアログ */
function RecipeDialog({
  editing,
  onPatch,
  onSave,
  onClose,
}: {
  editing: Editing | null;
  onPatch: (p: Partial<RecipeInput>) => void;
  onSave: () => void;
  onClose: () => void;
}) {
  const ref = useRef<HTMLDialogElement>(null);
  useEffect(() => {
    const d = ref.current;
    if (!d) return;
    if (editing && !d.open) d.showModal();
    if (!editing && d.open) d.close();
  }, [editing]);
  const input = editing?.input;

  return (
    <dialog
      ref={ref}
      className="picker recipe-dialog"
      aria-labelledby="recipe-dialog-title"
      onClose={onClose}
      onClick={(e) => {
        // 外側（背景）を押したら閉じる
        if (e.target === e.currentTarget) onClose();
      }}
    >
      {editing && input && (
        <form
          className="recipe-form"
          onSubmit={(e) => {
            e.preventDefault();
            onSave();
          }}
        >
          <div className="picker-head">
            <h2 id="recipe-dialog-title">{editing.id === null ? "新しいレシピ" : "レシピを編集"}</h2>
            <button type="button" className="icon-btn" aria-label="閉じる" onClick={onClose}>
              ✕
            </button>
          </div>
          <div className="field">
            <label htmlFor="r-name">名前</label>
            <input id="r-name" className="input" value={input.name} onChange={(e) => onPatch({ name: e.target.value })} />
          </div>
          <div className="field">
            <label htmlFor="r-body">本文（品質タグは自動で付くので不要）</label>
            <textarea id="r-body" className="textarea" rows={6} value={input.body} onChange={(e) => onPatch({ body: e.target.value })} />
            <span className="muted">{"{髪型}"} のように書くと焼成時に値を入れられ、__expression__ のように書くと1枚ごとに候補から選ばれます。</span>
          </div>
          <div className="grid-2">
            <div className="field">
              <label htmlFor="r-base">ベースモデル</label>
              <select id="r-base" className="select" value={input.baseModel} onChange={(e) => onPatch({ baseModel: e.target.value as RecipeInput["baseModel"] })}>
                {BASE_MODELS.map((b) => (
                  <option key={b.value} value={b.value}>
                    {b.label}
                  </option>
                ))}
              </select>
            </div>
            <div className="field">
              <span style={{ fontSize: 14 }}>評価</span>
              <div className="stars" role="group" aria-label="評価">
                {[1, 2, 3, 4, 5].map((n) => (
                  <button
                    key={n}
                    type="button"
                    className={n <= input.rating ? "on" : ""}
                    aria-label={`星${n}`}
                    aria-pressed={n <= input.rating}
                    onClick={() => onPatch({ rating: input.rating === n ? 0 : n })}
                  >
                    ★
                  </button>
                ))}
              </div>
            </div>
          </div>
          <div className="field">
            <label htmlFor="r-tags">分類タグ（カンマ区切り）</label>
            <input
              id="r-tags"
              className="input"
              value={input.tags.join(", ")}
              onChange={(e) => onPatch({ tags: e.target.value.split(",").map((t) => t.trim()).filter(Boolean) })}
            />
          </div>
          <div className="field">
            <label htmlFor="r-note">メモ</label>
            <input id="r-note" className="input" value={input.note} onChange={(e) => onPatch({ note: e.target.value })} />
          </div>
          <div style={{ display: "flex", gap: 8, justifyContent: "flex-end" }}>
            <button type="button" className="btn" onClick={onClose}>
              やめる
            </button>
            <button type="submit" className="btn primary">
              保存
            </button>
          </div>
        </form>
      )}
    </dialog>
  );
}
