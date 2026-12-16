// 進み具合の一覧: モデルのダウンロード・作例の保存・モデルの移動（ON/OFF）。サイトの画面と素材の画面で使う。
import { api, formatBytes, type DownloadUpdate, type MoveUpdate, type SaveUpdate } from "../../lib/api";
import { openRefViewer } from "../RefViewer";

interface Props {
  downloads: DownloadUpdate[];
  refJobs?: SaveUpdate[];
  moves?: MoveUpdate[];
  /** 終わったものを一覧から消す */
  onClearDone?: () => void;
}

const DL_LABEL: Record<DownloadUpdate["state"], string> = {
  waiting: "順番待ち",
  downloading: "",
  done: "配置済み",
  error: "失敗",
  cancelled: "中止",
};

function Bar({ value, color, label }: { value: number; color: string; label: string }) {
  return (
    <div className="act-bar" role="progressbar" aria-label={label} aria-valuemin={0} aria-valuemax={100} aria-valuenow={Math.round(value)}>
      <div style={{ width: `${Math.max(0, Math.min(100, value))}%`, background: color }} />
    </div>
  );
}

export function isLive(x: DownloadUpdate | SaveUpdate | MoveUpdate): boolean {
  return x.state === "waiting" || x.state === "downloading" || x.state === "running" || x.state === "moving";
}

export function ActivityList({ downloads, refJobs = [], moves = [], onClearDone }: Props) {
  const total = downloads.length + refJobs.length + moves.length;
  const finished = [...downloads, ...refJobs, ...moves].filter((x) => !isLive(x)).length;
  if (total === 0) {
    return <p className="muted" style={{ margin: 0 }}>進めているものはありません。ダウンロード・作例の保存・モデルの移動（ON/OFF）の進み具合がここに出ます。</p>;
  }
  return (
    <div className="act-list">
      {moves.map((m) => {
        const pct = m.total ? (m.copied / m.total) * 100 : 0;
        const color = m.state === "done" ? "var(--good)" : m.state === "error" ? "var(--bad)" : "var(--accent)";
        const what = m.toArchive ? "OFF（退避先へ移す）" : "ON（ComfyUI へ戻す）";
        const label = { waiting: "順番待ち", moving: `${Math.round(pct)}%`, done: "済み", error: "失敗" }[m.state];
        return (
          <div key={`mv-${m.key}`} className="act-item">
            <div className="act-head">
              <strong>{m.name}</strong>
              <span style={{ color }}>{label}</span>
            </div>
            <span className="muted">
              {what}・{formatBytes(m.total)}
            </span>
            {m.state !== "done" && <Bar value={m.state === "error" ? 100 : pct} color={color} label={`${m.name}の移動`} />}
            {m.message && <span className="act-msg bad">{m.message}</span>}
          </div>
        );
      })}
      {refJobs.map((j) => {
        const pct = j.total ? (j.done / j.total) * 100 : 0;
        const color = j.state === "done" ? "var(--good)" : j.state === "error" ? "var(--bad)" : "var(--accent)";
        const label = { running: j.total ? `${j.done}/${j.total}` : "集めています", done: "保存済み", error: "失敗", cancelled: "中止" }[j.state];
        return (
          <div key={j.key} className="act-item">
            <div className="act-head">
              <strong>作例: {j.label}</strong>
              <span style={{ color }}>{label}</span>
            </div>
            <span className="muted">
              新しく {j.saved} 枚・保存済みだった {j.skipped} 枚{j.failed ? `・失敗 ${j.failed} 件` : ""}
            </span>
            {j.state === "running" && <Bar value={pct} color={color} label={`${j.label}の保存`} />}
            {j.message && j.state !== "running" && <span className={`act-msg${j.state === "error" ? " bad" : ""}`}>{j.message}</span>}
            {j.state === "running" && (
              <button type="button" className="btn small" onClick={() => api.refsCancel(j.key).catch(() => {})}>
                中止
              </button>
            )}
            {j.state !== "running" && j.saved + j.skipped > 0 && (
              <button
                type="button"
                className="btn small"
                onClick={() => openRefViewer({ startSourceId: j.imageIds[0] != null ? String(j.imageIds[0]) : null, scope: { label: `「${j.label}」の保存`, sourceIds: j.imageIds.map(String) } })}
                title="この保存で入れた作例を、ビュワーで見ます"
              >
                作例を見る
              </button>
            )}
          </div>
        );
      })}
      {downloads.map((d) => {
        const pct = d.total ? (d.received / d.total) * 100 : 0;
        const color = d.state === "done" ? "var(--good)" : d.state === "error" ? "var(--bad)" : "var(--accent)";
        return (
          <div key={d.key} className="act-item">
            <div className="act-head">
              <strong>{d.name}</strong>
              <span style={{ color }}>{d.state === "downloading" ? `${Math.round(pct)}%` : DL_LABEL[d.state]}</span>
            </div>
            {(d.state === "downloading" || d.state === "waiting") && <Bar value={pct} color={color} label={`${d.name}のダウンロード`} />}
            <span className="muted act-path">{d.dest}</span>
            {d.message && <span className={`act-msg${d.state === "error" ? " bad" : ""}`}>{d.message}</span>}
            {(d.state === "waiting" || d.state === "downloading") && (
              <button type="button" className="btn small" onClick={() => api.civitaiCancel(d.key).catch(() => {})}>
                中止
              </button>
            )}
          </div>
        );
      })}
      {onClearDone && finished > 0 && (
        <button type="button" className="btn small" onClick={onClearDone}>
          終わったもの（{finished} 件）を一覧から消す
        </button>
      )}
    </div>
  );
}
