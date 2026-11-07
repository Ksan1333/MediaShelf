// レシピ帳: 保存したプロンプトの検索・作成・編集・削除と、ワイルドカードの候補の管理。
import { PageHeader } from "../components/PageHeader";
import { useCallback, useEffect, useState } from "react";
import { CharactersPanel } from "../components/CharactersPanel";
import { api, BASE_MODELS, type Character, type Recipe, type RecipeInput, type Wildcard } from "../lib/api";

interface Props {
  /** 「このレシピで焼く」が押されたとき */
  onUse: (recipe: Recipe) => void;
  /** キャラクターシートの「焼成で使う」が押されたとき */
  onUseCharacter: (c: Character) => void;
}

const EMPTY: RecipeInput = { name: "", body: "", baseModel: "illustrious", tags: [], note: "", rating: 0 };

export function LibraryScreen({ onUse, onUseCharacter }: Props) {
  const [view, setView] = useState<"recipes" | "characters">("recipes");
  const [newCharacter, setNewCharacter] = useState(0);
  const [query, setQuery] = useState("");
  const [recipes, setRecipes] = useState<Recipe[]>([]);
  const [editing, setEditing] = useState<{ id: number | null; input: RecipeInput } | null>(null);
  const [wildcards, setWildcards] = useState<Wildcard[]>([]);
  const [wcEdit, setWcEdit] = useState<{ name: string; text: string } | null>(null);
  const [error, setError] = useState<string | null>(null);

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
    if (!window.confirm(`レシピ「${r.name}」を削除します。元に戻せません。よろしいですか？`)) return;
    await api.deleteRecipe(r.id);
    if (editing?.id === r.id) setEditing(null);
    reload();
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

  const patch = (p: Partial<RecipeInput>) => editing && setEditing({ ...editing, input: { ...editing.input, ...p } });

  const tabs = (
    <div className="tabs" role="tablist" aria-label="レシピ帳の中身">
      <button type="button" role="tab" aria-selected={view === "recipes"} onClick={() => setView("recipes")}>
        レシピ
      </button>
      <button type="button" role="tab" aria-selected={view === "characters"} onClick={() => setView("characters")}>
        キャラクター
      </button>
    </div>
  );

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

  return (
    <>
      <PageHeader
        title="レシピ帳"
        note="保存したプロンプト"
        actions={
          <>
            <label htmlFor="q" className="visually-hidden">
              レシピを検索
            </label>
            <input id="q" className="input" type="search" placeholder="名前・本文・タグで検索" value={query} onChange={(e) => setQuery(e.target.value)} style={{ width: 260 }} />
            <button type="button" className="btn primary flame-btn" onClick={() => setEditing({ id: null, input: EMPTY })}>
              レシピを作る
            </button>
          </>
        }
      />
      {tabs}
      {error && <p className="error">{error}</p>}

      <div className="columns">
        <div className="col-main">
          {recipes.length === 0 ? (
            <section className="card">
              <h2>{query ? "見つかりません" : "レシピはまだありません"}</h2>
              <p className="muted" style={{ margin: 0 }}>
                焼成画面の「レシピ帳に保存」か、右上の「新規作成」で追加できます。
              </p>
            </section>
          ) : (
            <div className="recipe-grid">
              {recipes.map((r) => (
                <article key={r.id} className="card">
                  <div style={{ display: "flex", justifyContent: "space-between", gap: 8 }}>
                    <h2>{r.name}</h2>
                    <span style={{ color: "var(--warn)", fontSize: 13 }} aria-label={`評価 ${r.rating}`}>
                      {"★".repeat(r.rating)}
                    </span>
                  </div>
                  <p className="code" style={{ margin: 0 }}>
                    {r.body}
                  </p>
                  <div style={{ display: "flex", flexWrap: "wrap", gap: 6 }}>
                    <span className="chip">{BASE_MODELS.find((b) => b.value === r.baseModel)?.label}</span>
                    {r.tags.map((t) => (
                      <span key={t} className="chip">
                        {t}
                      </span>
                    ))}
                    <span className="muted">使用 {r.uses}回</span>
                  </div>
                  <div style={{ display: "flex", gap: 8, flexWrap: "wrap" }}>
                    <button type="button" className="btn primary" onClick={() => onUse(r)}>
                      このレシピで焼く
                    </button>
                    <button
                      type="button"
                      className="btn"
                      onClick={() => setEditing({ id: r.id, input: { name: r.name, body: r.body, baseModel: r.baseModel, tags: r.tags, note: r.note, rating: r.rating } })}
                    >
                      編集
                    </button>
                    <button type="button" className="btn" style={{ color: "var(--bad)" }} onClick={() => remove(r)}>
                      削除
                    </button>
                  </div>
                </article>
              ))}
            </div>
          )}
        </div>

        <div className="col-side">
          {editing && (
            <section className="card" aria-label="レシピの編集">
              <h2>{editing.id === null ? "新しいレシピ" : "レシピを編集"}</h2>
              <div className="field">
                <label htmlFor="r-name">名前</label>
                <input id="r-name" className="input" value={editing.input.name} onChange={(e) => patch({ name: e.target.value })} />
              </div>
              <div className="field">
                <label htmlFor="r-body">本文（品質タグは自動で付くので不要）</label>
                <textarea id="r-body" className="textarea" rows={4} value={editing.input.body} onChange={(e) => patch({ body: e.target.value })} />
                <span className="muted">{"{髪型}"} のように書くと焼成時に値を入れられ、__expression__ のように書くと1枚ごとに候補から選ばれます。</span>
              </div>
              <div className="grid-2">
                <div className="field">
                  <label htmlFor="r-base">ベースモデル</label>
                  <select id="r-base" className="select" value={editing.input.baseModel} onChange={(e) => patch({ baseModel: e.target.value as RecipeInput["baseModel"] })}>
                    {BASE_MODELS.map((b) => (
                      <option key={b.value} value={b.value}>
                        {b.label}
                      </option>
                    ))}
                  </select>
                </div>
                <div className="field">
                  <label htmlFor="r-rating">評価（0〜5）</label>
                  <input id="r-rating" className="input" type="number" min={0} max={5} value={editing.input.rating} onChange={(e) => patch({ rating: Number(e.target.value) })} />
                </div>
              </div>
              <div className="field">
                <label htmlFor="r-tags">分類タグ（カンマ区切り）</label>
                <input
                  id="r-tags"
                  className="input"
                  value={editing.input.tags.join(", ")}
                  onChange={(e) => patch({ tags: e.target.value.split(",").map((t) => t.trim()).filter(Boolean) })}
                />
              </div>
              <div className="field">
                <label htmlFor="r-note">メモ</label>
                <input id="r-note" className="input" value={editing.input.note} onChange={(e) => patch({ note: e.target.value })} />
              </div>
              <div style={{ display: "flex", gap: 8 }}>
                <button type="button" className="btn primary" onClick={saveRecipe}>
                  保存
                </button>
                <button type="button" className="btn" onClick={() => setEditing(null)}>
                  やめる
                </button>
              </div>
            </section>
          )}

          <section className="card">
            <div style={{ display: "flex", justifyContent: "space-between", alignItems: "baseline" }}>
              <h2>ワイルドカード</h2>
              <button type="button" className="btn" onClick={() => setWcEdit({ name: "", text: "" })}>
                追加
              </button>
            </div>
            <p className="muted" style={{ margin: 0 }}>
              本文に __名前__ と書くと、1枚ごとに候補からランダムに選ばれます。
            </p>
            {wildcards.map((w) => (
              <button
                key={w.name}
                type="button"
                className="btn"
                style={{ justifyContent: "space-between", display: "flex", alignItems: "center", textAlign: "left" }}
                onClick={() => setWcEdit({ name: w.name, text: w.items.join("\n") })}
              >
                <span>__{w.name}__</span>
                <span className="muted">{w.items.length}件</span>
              </button>
            ))}
            {wcEdit && (
              <>
                <div className="field">
                  <label htmlFor="wc-name">名前</label>
                  <input id="wc-name" className="input" value={wcEdit.name} placeholder="例: expression" onChange={(e) => setWcEdit({ ...wcEdit, name: e.target.value })} />
                </div>
                <div className="field">
                  <label htmlFor="wc-items">候補（1行に1つ。空にすると削除）</label>
                  <textarea id="wc-items" className="textarea" rows={5} value={wcEdit.text} onChange={(e) => setWcEdit({ ...wcEdit, text: e.target.value })} />
                </div>
                <div style={{ display: "flex", gap: 8 }}>
                  <button type="button" className="btn primary" onClick={saveWildcard}>
                    保存
                  </button>
                  <button type="button" className="btn" onClick={() => setWcEdit(null)}>
                    やめる
                  </button>
                </div>
              </>
            )}
          </section>
        </div>
      </div>
    </>
  );
}
