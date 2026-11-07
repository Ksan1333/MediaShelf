// Kiln から起動した ComfyUI の状態・起動／停止・出力の末尾。
import { useEffect, useState } from "react";
import { api, inTauri, onEvent, type ProcStatus } from "../lib/api";

export const PROC_LABEL: Record<ProcStatus["state"], string> = {
  stopped: "Kiln からは起動していません",
  starting: "起動中…",
  running: "動いています（Kiln から起動）",
  stopping: "止めています…",
  crashed: "止まりました",
};

export function ComfyProcessPanel() {
  const [status, setStatus] = useState<ProcStatus | null>(null);
  const [plan, setPlan] = useState<string | null>(null);
  const [error, setError] = useState<string | null>(null);
  const [showLog, setShowLog] = useState(false);

  const refresh = () => {
    api.comfyProcess().then(setStatus).catch(() => {});
    api
      .comfyLaunchPlan()
      .then((p) => setPlan(p))
      .catch((e) => setPlan(`（起動できません: ${String(e).replace(/^Error: /, "")}）`));
  };

  useEffect(() => {
    if (!inTauri()) return;
    refresh();
    return onEvent<ProcStatus>("comfy-process", () => refresh());
  }, []);

  // ログを開いている間だけ、出力を2秒ごとに読み直す
  useEffect(() => {
    if (!showLog) return;
    const t = setInterval(() => api.comfyProcess().then(setStatus).catch(() => {}), 2000);
    return () => clearInterval(t);
  }, [showLog]);

  async function act(fn: () => Promise<unknown>) {
    setError(null);
    try {
      await fn();
    } catch (e) {
      setError(String(e));
    }
    refresh();
  }

  const alive = status?.state === "starting" || status?.state === "running";
  return (
    <div style={{ display: "grid", gap: 8 }}>
      <span>
        状態: <strong>{status ? PROC_LABEL[status.state] : "—"}</strong>
        {status?.state === "crashed" && status.code !== null && `（終了コード ${status.code}）`}
      </span>
      {status?.state === "crashed" && status.reason && <span className="error" style={{ margin: 0 }}>{status.reason}</span>}
      {plan && <span className="muted" style={{ wordBreak: "break-all" }}>起動するもの: {plan}</span>}
      <div style={{ display: "flex", gap: 8, flexWrap: "wrap" }}>
        {alive ? (
          <button type="button" className="btn" onClick={() => act(api.comfyStop)}>
            ComfyUI を止める
          </button>
        ) : (
          <button type="button" className="btn primary flame-btn" onClick={() => act(api.comfyStart)} disabled={status?.state === "stopping"}>
            ComfyUI を起動する
          </button>
        )}
        <button type="button" className="btn" aria-expanded={showLog} onClick={() => setShowLog((v) => !v)}>
          {showLog ? "出力を閉じる" : "出力を見る"}
        </button>
      </div>
      {error && <span className="error" style={{ margin: 0 }}>{error}</span>}
      {showLog && (
        <pre className="code" style={{ maxHeight: 240, overflow: "auto", margin: 0, whiteSpace: "pre-wrap" }}>
          {status?.log.length ? status.log.slice(-120).join("\n") : "（出力はまだありません）"}
        </pre>
      )}
    </div>
  );
}
