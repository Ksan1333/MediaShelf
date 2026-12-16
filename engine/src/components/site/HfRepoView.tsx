// サイトの画面の右の欄: Hugging Face のリポジトリのファイルの一覧と、ダウンロードして配置。
import { useEffect, useState } from "react";
import { toast } from "../Overlay";
import { api, formatBytes, MODEL_BASES, MODEL_KINDS, type DownloadUpdate, type HfFile, type HfRepo } from "../../lib/api";

interface Props {
  repo: string;
  /** ページで選ばれた（「Kiln で配置」を押した）ファイル */
  focus: string | null;
  hasComfyDir: boolean;
  downloads: DownloadUpdate[];
  /** 手持ち（ON・OFF）の Hugging Face のファイル（"持ち主/名前/ファイル"） */
  hfOn: Set<string>;
  hfOff: Set<string>;
}

const isSafe = (f: HfFile) => f.path.toLowerCase().endsWith(".safetensors");

/** ファイルの名前と大きさから、配置する種類の見当をつける */
function guessKind(repo: HfRepo, f: HfFile | undefined): string {
  const tags = repo.model.tags.join(" ").toLowerCase();
  const name = `${repo.model.id} ${f?.path ?? ""}`.toLowerCase();
  if (/lora/.test(name) || /lora/.test(tags)) return "LORA";
  if (/\bvae\b|[_-]vae/.test(name)) return "VAE";
  if (/text[_-]?encoder|\bclip_[lg]\b|t5xxl|umt5/.test(name)) return "TextEncoder";
  if (/upscal|esrgan|\b\dx[_-]/.test(name)) return "Upscaler";
  if (/controlnet/.test(name)) return "Controlnet";
  if (f && f.size > 0 && f.size < 400 * 1024 * 1024) return "LORA";
  return "Checkpoint";
}

export function HfRepoView({ repo: id, focus, hasComfyDir, downloads, hfOn, hfOff }: Props) {
  const [repo, setRepo] = useState<HfRepo | null>(null);
  const [error, setError] = useState<string | null>(null);
  const [kind, setKind] = useState("Checkpoint");
  const [base, setBase] = useState("");

  useEffect(() => {
    let alive = true;
    setRepo(null);
    setError(null);
    api
      .hfRepo(id)
      .then((r) => {
        if (!alive) return;
        setRepo(r);
        setBase(MODEL_BASES.includes(r.model.baseModel) ? r.model.baseModel : "");
        setKind(guessKind(r, r.files.find((f) => f.path === focus) ?? r.files[0]));
      })
      .catch((e) => alive && setError(String(e)));
    return () => {
      alive = false;
    };
  }, [id]);

  // ページで別のファイルが選ばれたら、種類の見当をつけ直す
  useEffect(() => {
    if (repo && focus) setKind(guessKind(repo, repo.files.find((f) => f.path === focus)));
  }, [focus]);

  async function download(f: HfFile) {
    if (!repo) return;
    try {
      await api.hfDownload({ repo: repo.model.id, path: f.path, kind, baseModel: base, sha256: f.sha256, license: repo.model.license });
      toast(`「${f.path}」のダウンロードを始めました（${formatBytes(f.size)}）`, "good");
    } catch (e) {
      toast(String(e), "bad");
    }
  }

  if (error) return <p className="error">{error}</p>;
  if (!repo) {
    return (
      <p className="muted" style={{ margin: 0 }}>
        「{id}」のファイルの一覧を読み込んでいます…
      </p>
    );
  }
  const m = repo.model;
  // 選んだファイルを先に
  const files = [...repo.files].sort((a, b) => Number(b.path === focus) - Number(a.path === focus));
  return (
    <section className="side-sec" aria-label="Hugging Face のリポジトリ">
      <h3 className="side-title" style={{ overflowWrap: "anywhere" }}>
        {m.id}
      </h3>
      <div className="chips">
        {m.baseModel && <span className="chip">{m.baseModel}</span>}
        <span className="chip">{m.license ? `ライセンス: ${m.license}` : "ライセンスは要確認"}</span>
        {m.gated && <span className="chip warn-chip">利用条件への同意が必要</span>}
      </div>
      <span className="muted">
        DL {m.downloads.toLocaleString()}・いいね {m.likes.toLocaleString()}
      </span>
      <div className="side-row2">
        <div className="field">
          <label htmlFor="hf-kind">配置する種類</label>
          <select id="hf-kind" className="select" value={kind} onChange={(e) => setKind(e.target.value)}>
            {MODEL_KINDS.map((k) => (
              <option key={k.value} value={k.value}>
                {k.label}
              </option>
            ))}
          </select>
        </div>
        <div className="field">
          <label htmlFor="hf-base">ベースモデル</label>
          <select id="hf-base" className="select" value={base} onChange={(e) => setBase(e.target.value)}>
            {MODEL_BASES.map((b) => (
              <option key={b} value={b}>
                {b || "わからない"}
              </option>
            ))}
          </select>
        </div>
      </div>
      {files.length === 0 ? (
        <p className="muted" style={{ margin: 0 }}>
          モデルのファイル（.safetensors など）がありません。
        </p>
      ) : (
        <ul className="res-list">
          {files.map((f) => {
            const key = `${m.id}/${f.path}`;
            const live = downloads.find((d) => d.key === `hf:${key}` && (d.state === "waiting" || d.state === "downloading"));
            const on = hfOn.has(key);
            const off = hfOff.has(key);
            return (
              <li key={f.path} className={`res-row${f.path === focus ? " focus" : ""}`}>
                <strong style={{ overflowWrap: "anywhere", fontSize: 14 }}>{f.path}</strong>
                <div className="model-meta">
                  <span>{formatBytes(f.size)}</span>
                  {!isSafe(f) && <span style={{ color: "var(--bad)" }}>safetensors 以外</span>}
                  {f.path.includes("/") && <span>部品（diffusers 形式）</span>}
                  {on && <span style={{ color: "var(--good)" }}>手持ち（ON）</span>}
                  {off && <span className="off-text">退避中（OFF）</span>}
                </div>
                {!on && !off && (
                  <div className="side-actions">
                    <button type="button" className="btn small primary" onClick={() => download(f)} disabled={!hasComfyDir || !!live}>
                      {live ? (live.state === "downloading" && live.total ? `${Math.round((live.received / live.total) * 100)}%` : "順番待ち") : "ダウンロードして配置"}
                    </button>
                  </div>
                )}
              </li>
            );
          })}
        </ul>
      )}
      <span className="muted">
        ComfyUI でそのまま使えるのは、ふつう直下の1ファイル（.safetensors）です。フォルダの中のファイル（unet/ など）は diffusers 形式の部品で、単体では読み込めないことがあります。利用条件への同意が要るモデルは、このページで同意してから、設定の「接続」でトークンを登録してください。
      </span>
      {!hasComfyDir && <span className="muted">ダウンロードには、設定で ComfyUI のインストール先を指定してください。</span>}
    </section>
  );
}
