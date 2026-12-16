// バックアップと復元（設定画面）。復元の前には、今のデータを自動でバックアップする。
import { useEffect, useState } from "react";
import { api, formatBytes, type BackupEntry } from "../lib/api";

const dateText = (secs: number) => new Date(secs * 1000).toLocaleString("ja-JP");

export function BackupPanel({ onRestored }: { onRestored: () => void }) {
  const [list, setList] = useState<BackupEntry[]>([]);
  const [location, setLocation] = useState("");
  const [includeImages, setIncludeImages] = useState(false);
  const [includeVideos, setIncludeVideos] = useState(false);
  const [busy, setBusy] = useState(false);
  const [confirming, setConfirming] = useState<BackupEntry | null>(null);
  const [message, setMessage] = useState<{ ok: boolean; text: string } | null>(null);

  const reload = () => {
    api.backupList().then(setList).catch(() => setList([]));
    api.backupLocation().then(setLocation).catch(() => {});
  };
  useEffect(reload, []);

  async function create() {
    setBusy(true);
    setMessage(null);
    try {
      const b = await api.backupCreate(includeImages, includeVideos);
      setMessage({ ok: true, text: `バックアップを作りました（${formatBytes(b.manifest.bytes)}）: ${b.dir}` });
      reload();
    } catch (e) {
      setMessage({ ok: false, text: String(e) });
    } finally {
      setBusy(false);
    }
  }

  async function restore(entry: BackupEntry) {
    setBusy(true);
    setMessage(null);
    try {
      const r = await api.backupRestore(entry.dir);
      setMessage({
        ok: true,
        text: `復元しました。画像 ${r.imagesCopied} 枚を戻し、${r.pathsRebased} 件の画像の場所を付け替えました。復元前のデータは ${r.safetyBackup} に残しています。`,
      });
      setConfirming(null);
      reload();
      onRestored();
    } catch (e) {
      setMessage({ ok: false, text: String(e) });
    } finally {
      setBusy(false);
    }
  }

  return (
    <>
      <p className="muted" style={{ margin: 0 }}>
        設定・レシピ・キャラクター・ワイルドカード・判定の記録・学習した破綻スコア・ワークフローをまとめて保存します。Civitai の API トークンは OS
        の資格情報ストアにあるため含まれません。置き場: <span style={{ wordBreak: "break-all" }}>{location || "—"}</span>
      </p>
      <label style={{ display: "flex", gap: 10, alignItems: "center", fontSize: 14 }}>
        <input type="checkbox" checked={includeImages} onChange={(e) => setIncludeImages(e.target.checked)} style={{ width: 20, height: 20 }} />
        焼いた画像も含める（枚数が多いと大きく、時間がかかります）
      </label>
      <label style={{ display: "flex", gap: 10, alignItems: "center", fontSize: 14 }}>
        <input type="checkbox" checked={includeVideos} onChange={(e) => setIncludeVideos(e.target.checked)} style={{ width: 20, height: 20 }} />
        ろくろの動画も含める（動画は 1 本で数 MB〜数十 MB あります。動画の記録は含めなくても保存されます）
      </label>
      <div>
        <button type="button" className="btn primary" onClick={create} disabled={busy}>
          {busy && !confirming ? "作っています…" : "今すぐバックアップ"}
        </button>
      </div>
      {message && (
        <span className={message.ok ? "muted" : "error"} style={{ margin: 0, wordBreak: "break-all" }} role="status">
          {message.text}
        </span>
      )}
      {list.length > 0 && (
        <ul style={{ margin: 0, padding: 0, listStyle: "none", display: "grid", gap: 8 }}>
          {list.slice(0, 10).map((b) => (
            <li key={b.dir} style={{ display: "grid", gap: 6 }}>
              <div style={{ display: "flex", justifyContent: "space-between", gap: 8, alignItems: "center" }}>
                <span style={{ fontSize: 14 }}>
                  {dateText(b.manifest.createdAt)}・画像の記録 {b.manifest.imageCount} 件{b.manifest.includesImages ? `・画像 ${b.manifest.imageFiles} 枚` : "（画像なし）"}{b.manifest.includesVideos ? `・動画 ${b.manifest.videoFiles ?? 0} 本` : ""}・
                  {formatBytes(b.manifest.bytes)}
                  {b.dir.endsWith("before-restore") && "・復元前の自動保存"}
                </span>
                <button type="button" className="btn" onClick={() => setConfirming(b)} disabled={busy}>
                  復元
                </button>
              </div>
              {confirming?.dir === b.dir && (
                <div className="card" style={{ background: "var(--panel-2)", padding: 14 }} role="alert">
                  <strong style={{ fontSize: 14 }}>今の設定と記録を、このバックアップの内容で置き換えます。</strong>
                  <span className="muted">
                    置き換える前に、今のデータを自動でバックアップします。画像ファイルは消さず、足りないものだけ戻します。
                  </span>
                  <div style={{ display: "flex", gap: 8 }}>
                    <button type="button" className="btn primary" onClick={() => restore(b)} disabled={busy}>
                      {busy ? "復元しています…" : "置き換えて復元する"}
                    </button>
                    <button type="button" className="btn" onClick={() => setConfirming(null)} disabled={busy}>
                      やめる
                    </button>
                  </div>
                </div>
              )}
            </li>
          ))}
        </ul>
      )}
    </>
  );
}
