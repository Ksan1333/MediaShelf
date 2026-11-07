// 動作の確認: Kiln が使うものがそろっているかを一覧で確かめる。結果はコピーして共有できる。
import { useState } from "react";
import { api, type DoctorCheck } from "../lib/api";

const MARK: Record<DoctorCheck["level"], { text: string; color: string }> = {
  ok: { text: "OK", color: "var(--good)" },
  warn: { text: "注意", color: "var(--warn)" },
  ng: { text: "要対応", color: "var(--bad)" },
  skip: { text: "未確認", color: "var(--sub)" },
};

export function DoctorPanel() {
  const [checks, setChecks] = useState<DoctorCheck[] | null>(null);
  const [busy, setBusy] = useState(false);
  const [copied, setCopied] = useState(false);
  const [error, setError] = useState<string | null>(null);

  async function run() {
    setBusy(true);
    setCopied(false);
    setError(null);
    try {
      setChecks(await api.runDoctor());
    } catch (e) {
      setError(String(e));
    } finally {
      setBusy(false);
    }
  }

  async function copy() {
    if (!checks) return;
    const text = checks
      .map((c) => `[${MARK[c.level].text}] ${c.label}: ${c.detail}${c.fix ? `\n    → ${c.fix}` : ""}`)
      .join("\n");
    try {
      await navigator.clipboard.writeText(`Kiln 動作の確認（${new Date().toLocaleString("ja-JP")}）\n${text}`);
      setCopied(true);
    } catch (e) {
      setError(String(e));
    }
  }

  const ng = checks?.filter((c) => c.level === "ng").length ?? 0;
  const warn = checks?.filter((c) => c.level === "warn").length ?? 0;

  return (
    <>
      <p className="muted" style={{ margin: 0 }}>
        ComfyUI・モデル・ノード・LLM・GPU など、Kiln が使うものがそろっているかを確かめます。うまく動かないときは、まずここを見てください。
      </p>
      <div style={{ display: "flex", gap: 8, flexWrap: "wrap", alignItems: "center" }}>
        <button type="button" className="btn primary" onClick={run} disabled={busy}>
          {busy ? "確かめています…" : checks ? "もう一度確かめる" : "動作を確かめる"}
        </button>
        {checks && (
          <button type="button" className="btn" onClick={copy}>
            {copied ? "コピーしました" : "結果をコピー"}
          </button>
        )}
        {checks && (
          <strong style={{ color: ng ? "var(--bad)" : warn ? "var(--warn)" : "var(--good)" }}>
            {ng ? `要対応 ${ng} 件` : warn ? `焼成はできます（注意 ${warn} 件）` : "すべてそろっています"}
          </strong>
        )}
      </div>
      {error && <span className="error" style={{ margin: 0 }}>{error}</span>}
      {checks && (
        <ul style={{ margin: 0, padding: 0, listStyle: "none", display: "grid", gap: 10 }}>
          {checks.map((c) => (
            <li key={c.label} style={{ display: "grid", gridTemplateColumns: "64px 1fr", gap: 10, alignItems: "start" }}>
              <span style={{ fontWeight: 700, fontSize: 13, color: MARK[c.level].color }}>{MARK[c.level].text}</span>
              <div style={{ display: "grid", gap: 2, minWidth: 0 }}>
                <span style={{ fontSize: 14 }}>
                  {c.label}
                  <span className="muted" style={{ wordBreak: "break-all" }}>
                    {" "}
                    — {c.detail}
                  </span>
                </span>
                {c.fix && <span className="muted" style={{ fontSize: 13 }}>→ {c.fix}</span>}
              </div>
            </li>
          ))}
        </ul>
      )}
    </>
  );
}
