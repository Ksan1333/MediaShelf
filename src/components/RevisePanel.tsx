// 本文の改善案・バリエーション（ローカル LLM）。案は本文を置き換える前に、タグの増減で見比べられる。
import { useState } from "react";
import { api, type BaseModel, type Draft, type ReviseMode } from "../lib/api";

/** カンマ区切りのタグを比べ、足されたものと消えたものを返す。 */
export function tagDiff(before: string, after: string): { added: string[]; removed: string[] } {
  const norm = (t: string) => t.trim().toLowerCase().replace(/_/g, " ");
  const split = (s: string) => s.split(",").map((t) => t.trim()).filter(Boolean);
  const a = split(before);
  const b = split(after);
  const aSet = new Set(a.map(norm));
  const bSet = new Set(b.map(norm));
  return { added: b.filter((t) => !aSet.has(norm(t))), removed: a.filter((t) => !bSet.has(norm(t))) };
}

interface Props {
  body: string;
  baseModel: BaseModel;
  /** 直近の焼成で棄却された理由（改善案の手がかりにする） */
  issues: string[];
  disabled: boolean;
  onUse: (body: string) => void;
}

export function RevisePanel({ body, baseModel, issues, disabled, onUse }: Props) {
  const [open, setOpen] = useState(false);
  const [instruction, setInstruction] = useState("");
  const [busy, setBusy] = useState<ReviseMode | null>(null);
  const [items, setItems] = useState<Draft[]>([]);
  const [basis, setBasis] = useState("");
  const [error, setError] = useState<string | null>(null);
  const isTags = baseModel !== "flux";

  async function run(mode: ReviseMode) {
    setBusy(mode);
    setError(null);
    try {
      const out = await api.llmRevise({ mode, body, instruction, issues: mode === "improve" ? issues : [], count: 3 }, baseModel);
      setItems(out);
      setBasis(body);
    } catch (e) {
      setError(String(e));
    } finally {
      setBusy(null);
    }
  }

  if (!open) {
    return (
      <div>
        <button type="button" className="btn" onClick={() => setOpen(true)} disabled={disabled || !body.trim()}>
          LLM に改善案を聞く
        </button>
      </div>
    );
  }

  return (
    <div style={{ display: "grid", gap: 10, borderTop: "1px solid var(--line)", paddingTop: 12 }}>
      <div className="field">
        <label htmlFor="revise-wish">どう変えたいか（空でもよい）</label>
        <input
          id="revise-wish"
          className="input"
          placeholder="例: もっと夜っぽく、傘をはっきり描かせたい"
          value={instruction}
          onChange={(e) => setInstruction(e.target.value)}
          disabled={disabled}
        />
      </div>
      {issues.length > 0 && (
        <span className="muted">直前の焼成で棄却された理由（{issues.length}件）も改善案の手がかりにします。</span>
      )}
      <div style={{ display: "flex", gap: 8, flexWrap: "wrap" }}>
        <button type="button" className="btn primary flame-btn" onClick={() => run("improve")} disabled={disabled || busy !== null || !body.trim()}>
          {busy === "improve" ? "考えています…" : "改善案を出す"}
        </button>
        <button type="button" className="btn" onClick={() => run("variations")} disabled={disabled || busy !== null || !body.trim()}>
          {busy === "variations" ? "考えています…" : "バリエーションを出す"}
        </button>
        <button
          type="button"
          className="btn"
          onClick={() => {
            setOpen(false);
            setItems([]);
          }}
        >
          閉じる
        </button>
      </div>
      {error && (
        <p className="error" role="alert" style={{ margin: 0 }}>
          {error}
        </p>
      )}
      {items.map((d, i) => {
        const diff = isTags ? tagDiff(basis, d.body) : null;
        return (
          <div key={`${i}-${d.body}`} className="card" style={{ background: "var(--panel-2)", padding: 14, gap: 8 }}>
            {d.note && <strong style={{ fontSize: 14 }}>{d.note}</strong>}
            <p className="code" style={{ margin: 0 }}>
              {d.body}
            </p>
            {diff && (diff.added.length > 0 || diff.removed.length > 0) && (
              <div style={{ display: "flex", flexWrap: "wrap", gap: 6, fontSize: 13 }}>
                {diff.added.map((t) => (
                  <span key={`+${t}`} className="chip" style={{ color: "var(--good)" }}>
                    ＋{t}
                  </span>
                ))}
                {diff.removed.map((t) => (
                  <span key={`-${t}`} className="chip" style={{ color: "var(--bad)" }}>
                    −{t}
                  </span>
                ))}
              </div>
            )}
            <div>
              <button type="button" className="btn" onClick={() => onUse(d.body)} disabled={disabled}>
                この本文を使う
              </button>
            </div>
          </div>
        );
      })}
      {items.length > 0 && <span className="muted">LLM の案です。そのまま良くなるとは限らないので、試し焼きで見比べるのがおすすめです。</span>}
    </div>
  );
}
