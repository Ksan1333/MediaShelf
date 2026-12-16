// 焼成の画面の窯のカードに出す、窯出しのアップスケールの順番待ち（いまの 1 枚の小さな絵・何枚目か・進み具合・残りをやめる）。
// アップスケールは焼成と同じ ComfyUI を使うので、窯の中のこととして見せる（2026-11-18。前は窯出しで押しても、焼成の画面には何も出なかった）。
import { api, fileUrl, type UpscaleStatus } from "../lib/api";
import { upscaleText } from "../lib/kiln";
import { toast } from "./Overlay";

export function UpscaleQueueView({ status, factor, onOpenKilnOut }: { status: UpscaleStatus; factor: number; onOpenKilnOut: () => void }) {
  const finished = status.done + status.failed;
  const pct = status.total > 0 ? Math.round((finished / status.total) * 100) : 0;
  const left = status.pending.length;
  const counts = [finished > 0 ? `済んだ ${status.done} 枚` : "", status.failed > 0 ? `できなかった ${status.failed} 枚` : "", left > 0 ? `待ち ${left} 枚` : ""].filter(Boolean).join("・");
  return (
    <div className="upq" role="status">
      <div className="upq-row">
        <span className={`upq-thumb${status.current != null ? " busy" : ""}`} aria-hidden="true">
          {status.currentPath && <img src={fileUrl(status.currentPath)} alt="" />}
        </span>
        <div className="upq-text">
          <strong>{upscaleText(status)}</strong>
          <span className="muted">
            窯出しで押した画像を、1 枚ずつ焼き直さずに ×{factor} に大きくしています{counts ? `（${counts}）` : ""}。済んだ画像は窯出しで大きいほうに替わります。
          </span>
        </div>
      </div>
      <div className="upq-bar" role="progressbar" aria-label="アップスケールの進み具合" aria-valuemin={0} aria-valuemax={status.total} aria-valuenow={finished}>
        <span style={{ width: `${pct}%` }} />
      </div>
      <div className="row-actions">
        {left > 0 && (
          <button type="button" className="btn" onClick={() => api.cancelUpscale().catch((e) => toast(String(e), "bad"))} title="待っている分をやめます（いまの 1 枚は最後までします）">
            残りの {left} 枚をやめる
          </button>
        )}
        <button type="button" className="btn soft" onClick={onOpenKilnOut}>
          窯出しで見る
        </button>
      </div>
    </div>
  );
}
