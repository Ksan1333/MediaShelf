// 作業フォルダ: 焼いた画像・書き出し・バックアップの置き場。変えるときは、これまでの画像も移せる。
import { useEffect, useState } from "react";
import { api } from "../lib/api";
import { PathField } from "./PathField";

export function WorkDirPanel() {
  const [current, setCurrent] = useState("");
  const [fallback, setFallback] = useState("");
  const [next, setNext] = useState("");
  const [move, setMove] = useState(true);
  const [busy, setBusy] = useState(false);
  const [message, setMessage] = useState<{ ok: boolean; text: string } | null>(null);

  const reload = () =>
    api
      .workDirInfo()
      .then(([w, d]) => {
        setCurrent(w);
        setFallback(d);
        setNext(w);
      })
      .catch(() => {});
  useEffect(() => {
    reload();
  }, []);

  async function apply() {
    setBusy(true);
    setMessage(null);
    try {
      const r = await api.setWorkDir(next, move);
      setMessage({
        ok: true,
        text:
          `作業フォルダを ${r.workDir} にしました。` +
          (move ? ` 画像 ${r.moved} 枚を移しました。` : " これまでの画像は元の場所のまま表示されます。") +
          (r.left ? ` 移し先に同じ名前があった ${r.left} 枚は、元の場所に残しています。` : ""),
      });
      reload();
    } catch (e) {
      setMessage({ ok: false, text: String(e) });
    } finally {
      setBusy(false);
    }
  }

  const changed = next.trim() !== current && !(next.trim() === "" && current === fallback);
  return (
    <>
      <p className="muted" style={{ margin: 0 }}>
        焼いた画像（images）、書き出し（exports）、バックアップ（backups）をこのフォルダの中に置きます。書き出し先とバックアップの置き場を個別に決めた場合は、そちらが優先です。設定と記録（データベース）は、アプリのデータフォルダに置いたままです。
      </p>
      <PathField id="work-dir" label="作業フォルダ" value={next} onChange={setNext} placeholder={fallback} />
      <label style={{ display: "flex", gap: 10, alignItems: "center", fontSize: 14 }}>
        <input type="checkbox" checked={move} onChange={(e) => setMove(e.target.checked)} style={{ width: 20, height: 20 }} />
        これまでの画像も新しいフォルダへ移す（同じドライブならすぐ終わります）
      </label>
      <div style={{ display: "flex", gap: 8, flexWrap: "wrap" }}>
        <button type="button" className="btn primary" onClick={apply} disabled={busy || !changed}>
          {busy ? "変えています…" : "作業フォルダを変える"}
        </button>
        {current !== fallback && (
          <button type="button" className="btn" onClick={() => setNext(fallback)} disabled={busy}>
            既定の場所に戻す
          </button>
        )}
      </div>
      {message && (
        <span className={message.ok ? "muted" : "error"} style={{ margin: 0, wordBreak: "break-all" }} role="status">
          {message.text}
        </span>
      )}
    </>
  );
}
