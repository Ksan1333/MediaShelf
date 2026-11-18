// 窯出しの「ワイルドカード」: 本文に __名前__ と書くと 1 枚ごとに候補から選ばれる言葉の一覧の、作成・編集・削除。
// 夜なべの「言葉の組」にも、ここから読み込める。
// 2026-11-18 にレシピを消したとき、レシピの右の欄にあったものをこのタブに分けた。
import { useCallback, useEffect, useState } from "react";
import { ask, openMenu, toast } from "./Overlay";
import { api, type Wildcard } from "../lib/api";

export function WildcardsPanel() {
  const [wildcards, setWildcards] = useState<Wildcard[]>([]);
  const [edit, setEdit] = useState<{ name: string; text: string; isNew: boolean } | null>(null);
  const [error, setError] = useState<string | null>(null);

  const reload = useCallback(() => {
    api
      .listWildcards()
      .then(setWildcards)
      .catch((e) => setError(String(e)));
  }, []);
  useEffect(reload, [reload]);

  async function remove(name: string) {
    const ok = await ask({
      title: `ワイルドカード「__${name}__」を削除しますか？`,
      message: "本文で使っていると、その部分は選ばれなくなります。元に戻せません。",
      ok: "削除する",
      danger: true,
    });
    if (!ok) return;
    try {
      await api.saveWildcard(name, []);
      if (edit?.name === name) setEdit(null);
      reload();
      toast(`ワイルドカード「__${name}__」を削除しました`);
    } catch (e) {
      setError(String(e));
    }
  }

  async function save() {
    if (!edit) return;
    const name = edit.name.trim();
    const items = edit.text.split("\n").map((x) => x.trim()).filter(Boolean);
    if (!name) return;
    if (items.length === 0) {
      setError("候補を 1 つ以上書いてください");
      return;
    }
    try {
      await api.saveWildcard(name, items);
      setEdit(null);
      setError(null);
      reload();
      toast(`ワイルドカード「__${name}__」を保存しました`, "good");
    } catch (e) {
      setError(String(e));
    }
  }

  const open = (w: Wildcard) => setEdit({ name: w.name, text: w.items.join("\n"), isNew: false });

  return (
    <div className="columns">
      <div className="col-main">
        <section className="card wc-panel">
          <div className="wc-head">
            <p className="muted" style={{ margin: 0 }}>
              本文に __名前__ と書くと、1 枚ごとに候補からランダムに選ばれます。夜なべの「言葉の組」にも「ワイルドカードから」で読み込めます。
            </p>
            <button type="button" className="btn primary" onClick={() => setEdit({ name: "", text: "", isNew: true })}>
              ワイルドカードを作る
            </button>
          </div>
          {error && <p className="error">{error}</p>}
          {wildcards.length === 0 ? (
            <p className="muted" style={{ margin: 0 }}>
              まだありません。「ワイルドカードを作る」で、名前と候補（1 行に 1 つ）を書いて保存します。
            </p>
          ) : (
            <ul className="wc-list">
              {wildcards.map((w) => (
                <li key={w.name}>
                  <button
                    type="button"
                    className="wc-item"
                    aria-pressed={edit?.name === w.name && !edit.isNew}
                    onClick={() => open(w)}
                    onContextMenu={(e) =>
                      openMenu(e, [
                        { label: "編集", onSelect: () => open(w) },
                        {
                          label: `__${w.name}__ をコピー`,
                          onSelect: () => void navigator.clipboard.writeText(`__${w.name}__`).then(() => toast("コピーしました", "good")),
                        },
                        "separator",
                        { label: "削除", onSelect: () => void remove(w.name), danger: true },
                      ])
                    }
                  >
                    <span className="wc-name">__{w.name}__</span>
                    <span className="wc-count">{w.items.length}</span>
                    <span className="wc-preview">{w.items.slice(0, 6).join("・")}</span>
                  </button>
                </li>
              ))}
            </ul>
          )}
        </section>
      </div>
      <div className="col-side">
        {edit && (
          <section className="card wc-edit" aria-label={edit.isNew ? "ワイルドカードを作る" : `__${edit.name}__ を編集`}>
            <h2 style={{ margin: 0 }}>{edit.isNew ? "ワイルドカードを作る" : `__${edit.name}__`}</h2>
            <div className="field">
              <label htmlFor="wc-name">名前</label>
              <input id="wc-name" className="input" value={edit.name} placeholder="例: expression" disabled={!edit.isNew} onChange={(e) => setEdit({ ...edit, name: e.target.value })} />
            </div>
            <div className="field">
              <label htmlFor="wc-items">候補（1 行に 1 つ）</label>
              <textarea id="wc-items" className="textarea" rows={12} value={edit.text} onChange={(e) => setEdit({ ...edit, text: e.target.value })} />
            </div>
            <div className="row-actions">
              <button type="button" className="btn primary" onClick={() => void save()} disabled={!edit.name.trim()}>
                保存
              </button>
              <button type="button" className="btn" onClick={() => setEdit(null)}>
                やめる
              </button>
              {!edit.isNew && (
                <button type="button" className="btn danger-text" style={{ marginLeft: "auto" }} onClick={() => void remove(edit.name)}>
                  削除
                </button>
              )}
            </div>
          </section>
        )}
      </div>
    </div>
  );
}
