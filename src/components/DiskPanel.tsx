// ディスクの使い方と、棄却した画像の片付け（ごみ箱へ移す）。
import { useEffect, useState } from "react";
import { api, formatBytes, type DiskUsage } from "../lib/api";

const ROWS: { key: keyof Omit<DiskUsage, "imagesDir" | "videosDir" | "videos" | "slumpedVideos">; label: string }[] = [
  { key: "fired", label: "焼き上がり" },
  { key: "rejected", label: "ひび割れ・素焼き" },
  { key: "upscaled", label: "アップスケール後" },
  { key: "tryout", label: "試し焼き" },
  { key: "exports", label: "書き出し" },
  { key: "backups", label: "バックアップ" },
];
/** ろくろの動画（作業フォルダの videos。画像フォルダの外） */
const VIDEO_ROWS: { key: "videos" | "slumpedVideos"; label: string }[] = [
  { key: "videos", label: "ろくろの動画（へたり以外）" },
  { key: "slumpedVideos", label: "へたりの動画（★も採用もないもの）" },
];

export function DiskPanel() {
  const [usage, setUsage] = useState<DiskUsage | null>(null);
  const [days, setDays] = useState(7);
  const [preview, setPreview] = useState<{ images: number; bytes: number } | null>(null);
  const [busy, setBusy] = useState(false);
  const [message, setMessage] = useState<{ ok: boolean; text: string } | null>(null);
  const [slumped, setSlumped] = useState<[number, number] | null>(null);

  const reload = () => {
    api.diskUsage().then(setUsage).catch(() => setUsage(null));
    api.cleanSlumpedClips(false).then(setSlumped).catch(() => setSlumped(null));
  };
  useEffect(() => {
    reload();
  }, []);
  useEffect(() => {
    setPreview(null);
    const t = setTimeout(() => api.cleanRejected(days, false).then(setPreview).catch(() => {}), 200);
    return () => clearTimeout(t);
  }, [days]);

  async function clean() {
    setBusy(true);
    setMessage(null);
    try {
      const r = await api.cleanRejected(days, true);
      setMessage({
        ok: r.failed.length === 0,
        text: `${r.images} 枚（${formatBytes(r.bytes)}）をごみ箱へ移しました。${r.failed.length ? ` 移せなかったもの: ${r.failed.slice(0, 3).join(" / ")}` : ""}`,
      });
      setPreview(await api.cleanRejected(days, false));
      reload();
    } catch (e) {
      setMessage({ ok: false, text: String(e) });
    } finally {
      setBusy(false);
    }
  }

  /** へたりの動画（★も採用もないもの）をごみ箱へ */
  async function cleanSlumped() {
    setBusy(true);
    setMessage(null);
    try {
      const [n, bytes] = await api.cleanSlumpedClips(true);
      setMessage({ ok: true, text: `へたりの動画 ${n} 本（${formatBytes(bytes)}）をごみ箱へ移しました` });
      reload();
    } catch (e) {
      setMessage({ ok: false, text: String(e) });
    } finally {
      setBusy(false);
    }
  }

  return (
    <>
      {usage ? (
        <table className="table">
          <tbody>
            {ROWS.map((r) => (
              <tr key={r.key}>
                <th scope="row">{r.label}</th>
                <td>{usage[r.key].files.toLocaleString()} ファイル</td>
                <td style={{ textAlign: "right" }}>{formatBytes(usage[r.key].bytes)}</td>
              </tr>
            ))}
            <tr style={{ fontWeight: 700 }}>
              <th scope="row">画像フォルダ全体</th>
              <td>{usage.imagesTotal.files.toLocaleString()} ファイル</td>
              <td style={{ textAlign: "right" }}>{formatBytes(usage.imagesTotal.bytes)}</td>
            </tr>
            {VIDEO_ROWS.map((r) => (
              <tr key={r.key}>
                <th scope="row">{r.label}</th>
                <td>{usage[r.key].files.toLocaleString()} ファイル</td>
                <td style={{ textAlign: "right" }}>{formatBytes(usage[r.key].bytes)}</td>
              </tr>
            ))}
          </tbody>
        </table>
      ) : (
        <span className="muted">集計しています…</span>
      )}
      <div className="field">
        <label htmlFor="clean-days">棄却した画像の片付け（★を付けたものは残す）</label>
        <select id="clean-days" className="select" value={days} onChange={(e) => setDays(Number(e.target.value))}>
          {[0, 1, 7, 30, 90].map((d) => (
            <option key={d} value={d}>
              {d === 0 ? "すべて" : `${d} 日より前のもの`}
            </option>
          ))}
        </select>
      </div>
      <div style={{ display: "flex", gap: 8, alignItems: "center", flexWrap: "wrap" }}>
        <button type="button" className="btn" onClick={clean} disabled={busy || !preview || preview.images === 0}>
          {busy ? "移しています…" : preview ? `${preview.images} 枚（${formatBytes(preview.bytes)}）をごみ箱へ移す` : "数えています…"}
        </button>
        {slumped && slumped[0] > 0 && (
          <button type="button" className="btn" onClick={cleanSlumped} disabled={busy}>
            へたりの動画 {slumped[0]} 本（{formatBytes(slumped[1])}）をごみ箱へ移す
          </button>
        )}
      </div>
      <span className="muted">
        ファイルは OS のごみ箱へ移すので、間違えても戻せます。判定の記録とタグは、破綻スコアの学習と傾向分析のために残します。
      </span>
      {message && (
        <span className={message.ok ? "muted" : "error"} style={{ margin: 0 }} role="status">
          {message.text}
        </span>
      )}
    </>
  );
}
