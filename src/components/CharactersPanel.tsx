// キャラクターシート: 同じキャラクターを焼くときに毎回使う、見た目のタグと LoRA をまとめておく。
import { useCallback, useEffect, useState } from "react";
import { api, BASE_MODELS, type Character, type CharacterInput, type LoraSpec } from "../lib/api";
import { ask, openMenu, toast } from "./Overlay";

const EMPTY: CharacterInput = { name: "", baseModel: "illustrious", tags: "", loras: [], checkpoint: null, note: "" };

export function CharactersPanel({ onUse, createNonce }: { onUse: (c: Character) => void; createNonce: number }) {
  const [list, setList] = useState<Character[]>([]);
  const [editing, setEditing] = useState<{ id: number | null; input: CharacterInput } | null>(null);
  const [loraText, setLoraText] = useState("");
  const [error, setError] = useState<string | null>(null);

  const reload = useCallback(() => {
    api.listCharacters().then(setList).catch((e) => setError(String(e)));
  }, []);
  useEffect(reload, [reload]);
  // 見出しの「キャラクターを作る」が押されたら、空の編集欄を開く
  useEffect(() => {
    if (createNonce > 0) edit(null, EMPTY);
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [createNonce]);

  function edit(id: number | null, input: CharacterInput) {
    setEditing({ id, input });
    setLoraText(input.loras.map((l) => `${l.name}:${l.strength}`).join("\n"));
  }

  /** 「ファイル名:強さ」を1行に1つ。強さを省くと 0.8。 */
  function parseLoras(text: string): LoraSpec[] {
    return text
      .split("\n")
      .map((l) => l.trim())
      .filter(Boolean)
      .map((l) => {
        const i = l.lastIndexOf(":");
        const strength = i > 0 ? Number(l.slice(i + 1)) : NaN;
        return Number.isFinite(strength) ? { name: l.slice(0, i).trim(), strength } : { name: l, strength: 0.8 };
      });
  }

  async function save() {
    if (!editing) return;
    try {
      await api.saveCharacter(editing.id, { ...editing.input, loras: parseLoras(loraText) });
      setEditing(null);
      setError(null);
      reload();
    } catch (e) {
      setError(String(e));
    }
  }

  async function remove(c: Character) {
    const ok = await ask({ title: `キャラクター「${c.name}」を削除しますか？`, message: "元に戻せません。", ok: "削除する", danger: true });
    if (!ok) return;
    try {
      await api.deleteCharacter(c.id);
      if (editing?.id === c.id) setEditing(null);
      reload();
      toast(`キャラクター「${c.name}」を削除しました`);
    } catch (e) {
      setError(String(e));
    }
  }

  const editCharacter = (c: Character) => edit(c.id, { name: c.name, baseModel: c.baseModel, tags: c.tags, loras: c.loras, checkpoint: c.checkpoint, note: c.note });

  const patch = (p: Partial<CharacterInput>) => editing && setEditing({ ...editing, input: { ...editing.input, ...p } });

  return (
    <div className="columns">
      <div className="col-main">
        {error && <p className="error">{error}</p>}
        {list.length === 0 ? (
          <section className="card">
            <h2>まだありません</h2>
            <p className="muted" style={{ margin: 0 }}>
              髪・目・服などの見た目のタグと、キャラクター用の LoRA をまとめておくと、焼成画面で本文の先頭に足せます。
            </p>
          </section>
        ) : (
          <div className="recipe-grid">
            {list.map((c) => (
              <section
                key={c.id}
                className="card"
                onContextMenu={(e) =>
                  openMenu(e, [
                    { label: "焼成で使う", onSelect: () => onUse(c) },
                    { label: "編集", onSelect: () => editCharacter(c) },
                    "separator",
                    { label: "削除", onSelect: () => remove(c), danger: true },
                  ])
                }
              >
                <h2>{c.name}</h2>
                <p className="code" style={{ margin: 0 }}>
                  {c.tags || "（タグなし）"}
                </p>
                <span className="muted">
                  {BASE_MODELS.find((b) => b.value === c.baseModel)?.label}
                  {c.loras.length > 0 && `・LoRA ${c.loras.map((l) => `${l.name}（${l.strength}）`).join(", ")}`}
                  {c.checkpoint && `・${c.checkpoint}`}
                </span>
                {c.note && <span className="muted">{c.note}</span>}
                <div style={{ display: "flex", gap: 8, flexWrap: "wrap" }}>
                  <button type="button" className="btn primary" onClick={() => onUse(c)}>
                    焼成で使う
                  </button>
                  <button type="button" className="btn" onClick={() => editCharacter(c)}>
                    編集
                  </button>
                  <button type="button" className="btn danger-text" onClick={() => remove(c)}>
                    削除
                  </button>
                </div>
              </section>
            ))}
          </div>
        )}
      </div>
      {editing && (
        <aside className="col-side">
          <section className="card">
            <h2>{editing.id === null ? "キャラクターを作る" : "キャラクターを編集"}</h2>
            <div className="field">
              <label htmlFor="ch-name">名前</label>
              <input id="ch-name" className="input" value={editing.input.name} onChange={(e) => patch({ name: e.target.value })} />
            </div>
            <div className="field">
              <label htmlFor="ch-base">ベースモデル</label>
              <select id="ch-base" className="select" value={editing.input.baseModel} onChange={(e) => patch({ baseModel: e.target.value as CharacterInput["baseModel"] })}>
                {BASE_MODELS.map((b) => (
                  <option key={b.value} value={b.value}>
                    {b.label}
                  </option>
                ))}
              </select>
            </div>
            <div className="field">
              <label htmlFor="ch-tags">見た目のタグ（カンマ区切り）</label>
              <textarea
                id="ch-tags"
                className="textarea"
                rows={3}
                placeholder="例: 1girl, silver hair, long hair, red eyes, black jacket"
                value={editing.input.tags}
                onChange={(e) => patch({ tags: e.target.value })}
              />
            </div>
            <div className="field">
              <label htmlFor="ch-loras">LoRA（1行に1つ。「ファイル名:強さ」）</label>
              <textarea id="ch-loras" className="textarea" rows={2} placeholder="例: character_lora_v2.safetensors:0.8" value={loraText} onChange={(e) => setLoraText(e.target.value)} />
            </div>
            <div className="field">
              <label htmlFor="ch-ckpt">決まったモデル（空なら変えない）</label>
              <input id="ch-ckpt" className="input" value={editing.input.checkpoint ?? ""} onChange={(e) => patch({ checkpoint: e.target.value || null })} />
            </div>
            <div className="field">
              <label htmlFor="ch-note">メモ</label>
              <input id="ch-note" className="input" value={editing.input.note} onChange={(e) => patch({ note: e.target.value })} />
            </div>
            <div style={{ display: "flex", gap: 8 }}>
              <button type="button" className="btn primary" onClick={save} disabled={!editing.input.name.trim()}>
                保存
              </button>
              <button type="button" className="btn" onClick={() => setEditing(null)}>
                やめる
              </button>
            </div>
          </section>
        </aside>
      )}
    </div>
  );
}
