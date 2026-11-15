/**
 * ComfyUI を入れるボタンと進み具合。実際に取るのは Rust 側（comfy_setup.rs）で、
 * 公式の配布元（GitHub Releases）のポータブル版と 7zr.exe だけ。SHA-256 を確かめてから展開する。
 */
import { useEffect, useState } from "react";
import { invoke } from "@tauri-apps/api/core";
import { listen } from "@tauri-apps/api/event";

interface Progress {
  stage: "download" | "verify" | "extract" | "install";
  done: number;
  total: number;
}

interface Status {
  installed: string | null;
  installing: boolean;
  nvidia: boolean;
}

export interface ComfyInstalled {
  dir: string;
  cpu: boolean;
  version: string;
}

const size = (n: number) => (n >= 1024 ** 3 ? `${(n / 1024 ** 3).toFixed(1)} GB` : `${Math.round(n / 1024 ** 2)} MB`);

function progressText(p: Progress | null): string {
  if (!p) return "配布元を確かめています…";
  if (p.stage === "download") return `取っています… ${size(p.done)} / ${size(p.total)}`;
  if (p.stage === "verify") return "配布元の情報と照らし合わせています…";
  return "展開しています…（数分かかります）";
}

export function ComfySetup({ onDone }: { onDone: (r: ComfyInstalled) => void }) {
  const [status, setStatus] = useState<Status | null>(null);
  const [latest, setLatest] = useState<{ version: string; bytes: number } | null>(null);
  const [busy, setBusy] = useState(false);
  const [progress, setProgress] = useState<Progress | null>(null);
  const [error, setError] = useState("");

  useEffect(() => {
    invoke<Status>("comfy_setup_status")
      .then((s) => {
        setStatus(s);
        setBusy(s.installing);
      })
      .catch(() => {});
    invoke<{ version: string; bytes: number }>("comfy_setup_latest")
      .then(setLatest)
      .catch(() => setLatest(null));
  }, []);

  useEffect(() => {
    if (!busy) return;
    const un = listen<Progress>("comfy-setup", (e) => setProgress(e.payload));
    return () => {
      void un.then((f) => f());
    };
  }, [busy]);

  async function install() {
    setBusy(true);
    setError("");
    setProgress(null);
    try {
      onDone(await invoke<ComfyInstalled>("comfy_setup_install"));
    } catch (e) {
      setError(String(e));
    } finally {
      setBusy(false);
      setProgress(null);
    }
  }

  // Kiln が前に入れたものがあれば、入れ直さずにそれを使う
  if (status?.installed && !busy) {
    const dir = status.installed;
    return (
      <div style={{ display: "flex", alignItems: "center", gap: 8, flexWrap: "wrap" }}>
        <span className="muted" style={{ flex: 1 }}>
          Kiln のデータのフォルダに ComfyUI があります（{dir}）。
        </span>
        <button type="button" className="btn" onClick={() => onDone({ dir, cpu: !status.nvidia, version: "" })}>
          これを使う
        </button>
      </div>
    );
  }

  return (
    <div style={{ display: "flex", flexDirection: "column", gap: 6 }}>
      {busy ? (
        <>
          <div style={{ display: "flex", alignItems: "center", gap: 8 }}>
            <span className="muted" style={{ flex: 1 }}>
              {progressText(progress)}
            </span>
            {progress?.stage === "download" && (
              <button type="button" className="btn" onClick={() => void invoke("comfy_setup_cancel")}>
                やめる
              </button>
            )}
          </div>
          {progress?.stage === "download" && progress.total > 0 && <progress max={progress.total} value={progress.done} style={{ width: "100%" }} />}
        </>
      ) : (
        <>
          <div>
            <button type="button" className="btn" onClick={() => void install()}>
              ComfyUI を入れる{latest ? `（${latest.version}・${size(latest.bytes)}）` : ""}
            </button>
          </div>
          <span className="muted">
            公式の配布元からポータブル版を取って、Kiln のデータのフォルダ（.ksanhub\Kiln\ComfyUI）に入れます。展開すると約 6GB になります。
            {status && !status.nvidia && " NVIDIA の GPU が見つからないため、CPU で動かします（とても遅くなります）。"}
            入れ終わると、インストール先が自動で入ります。
          </span>
        </>
      )}
      {error && (
        <span role="alert" style={{ color: "var(--bad)", fontSize: 13 }}>
          {error}
        </span>
      )}
    </div>
  );
}
