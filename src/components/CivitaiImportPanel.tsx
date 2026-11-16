// Civitai から取り込む: Civitai のウィンドウで見ているモデル・画像のページから、要るモデル・プロンプト・設定を読み込む。
import { useEffect, useRef, useState } from "react";
import {
  api,
  BASE_MODELS,
  civitaiThumb,
  formatBytes,
  inTauri,
  mainFile,
  type BaseModel,
  type DownloadUpdate,
  type FirePreset,
  type ImageGen,
  type ImportResult,
  type ResolvedResource,
} from "../lib/api";

interface Props {
  /** Civitai のウィンドウの「Kiln に取り込む」で届いたページ */
  request: { url: string; nonce: number } | null;
  downloads: DownloadUpdate[];
  hasComfyDir: boolean;
  onUse: (preset: FirePreset) => void;
}

const KIND_LABEL: Record<string, string> = {
  Checkpoint: "モデル",
  LORA: "LoRA",
  TextualInversion: "Embedding",
  VAE: "VAE",
};

const modelPage = (modelId: number, versionId?: number | null) =>
  `https://civitai.com/models/${modelId}${versionId ? `?modelVersionId=${versionId}` : ""}`;

const baseLabel = (b: BaseModel | null) => BASE_MODELS.find((x) => x.value === b)?.label ?? "不明";

export function CivitaiImportPanel({ request, downloads, hasComfyDir, onUse }: Props) {
  const [url, setUrl] = useState("");
  const [result, setResult] = useState<ImportResult | null>(null);
  const [loading, setLoading] = useState(false);
  const [error, setError] = useState<string | null>(null);
  const [notice, setNotice] = useState<string | null>(null);
  const lastUrl = useRef<string | null>(null);

  async function load(target: string, quiet = false) {
    if (!target.trim()) return;
    setUrl(target);
    if (!quiet) {
      setLoading(true);
      setNotice(null);
    }
    setError(null);
    try {
      const r = await api.civitaiImport(target.trim());
      setResult(r);
      lastUrl.current = target.trim();
    } catch (e) {
      if (!quiet) setResult(null);
      setError(String(e));
    } finally {
      setLoading(false);
    }
  }

  // Civitai のウィンドウから届いたら読み込む
  useEffect(() => {
    if (request) load(request.url);
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [request]);

  // ダウンロードが終わったら、手持ちかどうかを調べ直す
  const doneCount = downloads.filter((d) => d.state === "done").length;
  useEffect(() => {
    if (doneCount > 0 && lastUrl.current) load(lastUrl.current, true);
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [doneCount]);

  async function open(target: string | null = null) {
    setError(null);
    try {
      await api.civitaiOpen(target);
    } catch (e) {
      setError(String(e));
    }
  }

  async function fromWindow() {
    setError(null);
    try {
      const current = await api.civitaiBrowserUrl();
      if (!current) {
        setError("Civitai のウィンドウが開いていません。「Civitai を開く」で開いてください");
        return;
      }
      load(current);
    } catch (e) {
      setError(String(e));
    }
  }

  return (
    <>
      <section className="card">
        <h2>Civitai から取り込む</h2>
        <p className="muted" style={{ margin: 0 }}>
          Civitai を Kiln のウィンドウで開き、モデルか画像のページで右下の「Kiln に取り込む」を押すと、ここに読み込みます。画像なら、使われたモデル・LoRA・プロンプト・シードなどの設定をまとめて焼成の画面に反映できます。
        </p>
        <div style={{ display: "flex", gap: 8, flexWrap: "wrap" }}>
          <button type="button" className="btn primary" onClick={() => open()} disabled={!inTauri()}>
            Civitai を開く
          </button>
          <button type="button" className="btn" onClick={fromWindow} disabled={loading || !inTauri()}>
            ウィンドウで見ているページを取り込む
          </button>
        </div>
        <form
          style={{ display: "flex", gap: 8, flexWrap: "wrap", alignItems: "flex-end" }}
          onSubmit={(e) => {
            e.preventDefault();
            load(url);
          }}
        >
          <div className="field" style={{ flex: "1 1 320px" }}>
            <label htmlFor="civ-url">ページの URL</label>
            <input
              id="civ-url"
              className="input"
              type="url"
              placeholder="https://civitai.com/images/… または https://civitai.com/models/…"
              value={url}
              onChange={(e) => setUrl(e.target.value)}
            />
          </div>
          <button type="submit" className="btn" disabled={loading || !url.trim()}>
            {loading ? "読み込み中…" : "取り込む"}
          </button>
        </form>
        {error && <p className="error" style={{ margin: 0 }}>{error}</p>}
        {notice && <p style={{ margin: 0, color: "var(--good)" }}>{notice}</p>}
      </section>

      {result?.kind === "image" && (
        <ImageResult
          result={result}
          hasComfyDir={hasComfyDir}
          downloads={downloads}
          onOpen={open}
          onError={setError}
          onNotice={setNotice}
          onUse={onUse}
        />
      )}
      {result?.kind === "model" && (
        <ModelResult
          result={result}
          hasComfyDir={hasComfyDir}
          downloads={downloads}
          onOpen={open}
          onError={setError}
          onUse={onUse}
          onImportImage={(id) => load(`https://civitai.com/images/${id}`)}
        />
      )}
    </>
  );
}

/** ダウンロード中・順番待ちの名前（同じものを二度押さないように） */
function busyNames(downloads: DownloadUpdate[]): Set<string> {
  return new Set(downloads.filter((d) => d.state === "waiting" || d.state === "downloading").map((d) => d.name));
}

function ImageResult({
  result,
  hasComfyDir,
  downloads,
  onOpen,
  onError,
  onNotice,
  onUse,
}: {
  result: Extract<ImportResult, { kind: "image" }>;
  hasComfyDir: boolean;
  downloads: DownloadUpdate[];
  onOpen: (url: string) => void;
  onError: (e: string | null) => void;
  onNotice: (n: string | null) => void;
  onUse: (preset: FirePreset) => void;
}) {
  const { image, resources, prompt, negative } = result;
  const [keepSeed, setKeepSeed] = useState(true);
  const [useNegative, setUseNegative] = useState(true);
  const [base, setBase] = useState<BaseModel>(result.baseModel ?? "sdxl");
  const [recipeName, setRecipeName] = useState<string | null>(null);
  useEffect(() => setBase(result.baseModel ?? "sdxl"), [result]);

  const busy = busyNames(downloads);
  const missing = resources.filter((r) => !r.local && r.model && r.versionId != null);
  const checkpoint = resources.find((r) => r.kind === "Checkpoint");
  const loras = resources.filter((r) => r.kind === "LORA");
  const lorasMissing = loras.filter((r) => !r.local);

  async function download(r: ResolvedResource) {
    if (!r.model || r.versionId == null) return;
    onError(null);
    try {
      await api.civitaiDownload(r.model, r.versionId);
    } catch (e) {
      onError(String(e));
    }
  }

  function apply() {
    onUse({
      label: "Civitai から取り込んだ設定",
      body: prompt,
      baseModel: base,
      checkpoint: checkpoint?.local ?? null,
      seed: keepSeed ? image.seed : null,
      size: image.width && image.height ? [image.width, image.height] : undefined,
      steps: image.steps,
      cfg: image.cfg,
      sampler: image.sampler,
      scheduler: image.scheduler,
      loras: loras.filter((r) => r.local).map((r) => ({ name: r.local as string, strength: r.weight })),
      negative: useNegative ? negative : "",
    });
  }

  async function saveRecipe() {
    if (!recipeName?.trim()) return;
    onError(null);
    const lines = [
      `Civitai: ${result.url}`,
      checkpoint ? `モデル: ${checkpoint.name}` : null,
      loras.length ? `LoRA: ${loras.map((r) => `${r.name}（${r.weight}）`).join("、")}` : null,
      [
        image.width && image.height ? `${image.width}×${image.height}` : null,
        image.seed != null ? `シード ${image.seed}` : null,
        image.steps ? `ステップ ${image.steps}` : null,
        image.cfg ? `CFG ${image.cfg}` : null,
        image.samplerRaw ? `サンプラー ${image.samplerRaw}` : null,
      ]
        .filter(Boolean)
        .join("・"),
      negative ? `ネガティブ: ${negative}` : null,
    ].filter(Boolean);
    try {
      await api.saveRecipe(null, { name: recipeName.trim(), body: prompt, baseModel: base, tags: ["civitai"], note: lines.join("\n"), rating: 0 });
      setRecipeName(null);
      onNotice(`レシピ帳に「${recipeName.trim()}」を保存しました`);
    } catch (e) {
      onError(String(e));
    }
  }

  const settingRows: [string, string][] = [
    ["大きさ", image.width && image.height ? `${image.width} × ${image.height}` : "—"],
    ["シード", image.seed != null ? String(image.seed) : "—"],
    ["ステップ", image.steps != null ? String(image.steps) : "—"],
    ["CFG", image.cfg != null ? String(image.cfg) : "—"],
    [
      "サンプラー",
      image.samplerRaw
        ? image.sampler
          ? `${image.samplerRaw}（ComfyUI では ${image.sampler}${image.scheduler ? `・${image.scheduler}` : ""}）`
          : `${image.samplerRaw}（読み替えられないため、焼成の画面の設定のまま）`
        : "—",
    ],
  ];
  if (image.clipSkip) settingRows.push(["Clip skip", `${image.clipSkip}（Kiln のワークフローでは反映しません）`]);

  return (
    <section className="card" aria-label="取り込んだ画像">
      <div style={{ display: "flex", gap: 16, flexWrap: "wrap" }}>
        {image.url && (
          <img
            src={civitaiThumb(image.url, 640)}
            alt=""
            style={{ width: 200, maxHeight: 300, objectFit: "contain", background: "var(--panel-2)", borderRadius: 12, flex: "0 0 auto" }}
          />
        )}
        <div style={{ flex: "1 1 280px", display: "flex", flexDirection: "column", gap: 10, minWidth: 0 }}>
          <h2>画像 #{image.imageId}</h2>
          <div style={{ display: "flex", gap: 6, flexWrap: "wrap" }}>
            {image.baseModel && <span className="chip">{image.baseModel}</span>}
            {image.username && <span className="chip">{image.username}</span>}
            <button type="button" className="btn" style={{ minHeight: 32 }} onClick={() => onOpen(result.url)}>
              Civitai で見る
            </button>
          </div>
          <dl className="civ-settings">
            {settingRows.map(([k, v]) => (
              <div key={k}>
                <dt>{k}</dt>
                <dd>{v}</dd>
              </div>
            ))}
          </dl>
        </div>
      </div>

      <div className="field">
        <span className="label-text">プロンプト</span>
        <div className="civ-text">{prompt || "（なし）"}</div>
      </div>
      <div className="field">
        <span className="label-text">ネガティブ</span>
        <div className="civ-text">{negative || "（なし）"}</div>
      </div>

      <h3 style={{ margin: 0, fontSize: 15 }}>使われたもの</h3>
      {resources.length === 0 ? (
        <p className="muted" style={{ margin: 0 }}>
          使われたモデルの情報が書かれていません。プロンプトと設定だけを反映します。
        </p>
      ) : (
        <ul className="model-list">
          {resources.map((r, i) => {
            const v = r.model?.versions.find((x) => x.id === r.versionId);
            const f = v ? mainFile(v) : undefined;
            const name = r.model?.name ?? r.name;
            return (
              <li key={`${r.kind}-${r.versionId ?? r.name}-${i}`} className="model-row">
                <div className="model-info">
                  <div className="model-name">
                    {name || "（名前なし）"}
                    {v && <span className="muted">（{v.name}）</span>}
                  </div>
                  <div className="model-meta">
                    <span className="chip">{KIND_LABEL[r.kind] ?? r.kind}</span>
                    {r.kind === "LORA" && <span>強さ {r.weight}</span>}
                    {v && <span>{v.baseModel}</span>}
                    {f && <span>{formatBytes(f.sizeKb * 1024)}</span>}
                    {r.local ? (
                      <span style={{ color: "var(--good)" }}>手持ちにあります</span>
                    ) : r.model ? (
                      <span style={{ color: "var(--warn)" }}>手持ちにありません</span>
                    ) : (
                      <span style={{ color: "var(--bad)" }}>{r.note ?? "Civitai で見つかりませんでした"}</span>
                    )}
                  </div>
                </div>
                <div className="model-actions">
                  {!r.local && r.model && (
                    <button type="button" className="btn" onClick={() => download(r)} disabled={!hasComfyDir || !f || busy.has(f.name)}>
                      {f && busy.has(f.name) ? "ダウンロード中" : "ダウンロードして配置"}
                    </button>
                  )}
                  {r.model && (
                    <button type="button" className="btn" onClick={() => onOpen(modelPage(r.model!.id, r.versionId))}>
                      Civitai で見る
                    </button>
                  )}
                </div>
              </li>
            );
          })}
        </ul>
      )}
      {missing.length > 1 && (
        <div>
          <button
            type="button"
            className="btn"
            disabled={!hasComfyDir}
            onClick={() => missing.forEach((r) => {
              const v = r.model?.versions.find((x) => x.id === r.versionId);
              const f = v ? mainFile(v) : undefined;
              if (f && !busy.has(f.name)) download(r);
            })}
          >
            足りないものをまとめてダウンロード（{missing.length} 件）
          </button>
        </div>
      )}
      {!hasComfyDir && <p className="muted" style={{ margin: 0 }}>ダウンロードには、設定で ComfyUI のインストール先を指定してください。</p>}

      <div style={{ display: "flex", gap: 14, flexWrap: "wrap", alignItems: "flex-end" }}>
        <div className="field">
          <label htmlFor="civ-base">ベースモデル</label>
          <select id="civ-base" className="select" value={base} onChange={(e) => setBase(e.target.value as BaseModel)}>
            {BASE_MODELS.map((b) => (
              <option key={b.value} value={b.value}>
                {b.label}
              </option>
            ))}
          </select>
        </div>
        <label style={{ display: "flex", alignItems: "center", gap: 6, minHeight: 40 }}>
          <input type="checkbox" checked={keepSeed} onChange={(e) => setKeepSeed(e.target.checked)} disabled={image.seed == null} />
          同じシードで焼く（1 枚だけ）
        </label>
        <label style={{ display: "flex", alignItems: "center", gap: 6, minHeight: 40 }}>
          <input type="checkbox" checked={useNegative} onChange={(e) => setUseNegative(e.target.checked)} disabled={!negative} />
          ネガティブも使う
        </label>
      </div>
      {(checkpoint && !checkpoint.local) || lorasMissing.length > 0 ? (
        <p className="muted" style={{ margin: 0, color: "var(--warn)" }}>
          {checkpoint && !checkpoint.local ? "モデルが手持ちにないため、焼成の画面のモデルは変えません。" : ""}
          {lorasMissing.length > 0 ? `手持ちにない LoRA（${lorasMissing.length} 件）は入れません。` : ""}
          ダウンロードが終わってから反映すると、そろった状態で焼けます。
        </p>
      ) : null}
      <div style={{ display: "flex", gap: 8, flexWrap: "wrap", alignItems: "center" }}>
        <button type="button" className="btn primary" onClick={apply} disabled={!prompt}>
          焼成の画面に反映
        </button>
        {recipeName === null ? (
          <button type="button" className="btn" onClick={() => setRecipeName(checkpoint?.name ? `${checkpoint.name} の作例` : `Civitai の画像 #${image.imageId}`)} disabled={!prompt}>
            レシピ帳に保存
          </button>
        ) : (
          <>
            <label htmlFor="civ-recipe" className="visually-hidden">
              レシピの名前
            </label>
            <input id="civ-recipe" className="input" style={{ maxWidth: 280 }} value={recipeName} onChange={(e) => setRecipeName(e.target.value)} autoFocus />
            <button type="button" className="btn" onClick={saveRecipe} disabled={!recipeName.trim()}>
              保存
            </button>
            <button type="button" className="btn" onClick={() => setRecipeName(null)}>
              やめる
            </button>
          </>
        )}
        <span className="muted">ベース: {baseLabel(base)}</span>
      </div>
    </section>
  );
}

function ModelResult({
  result,
  hasComfyDir,
  downloads,
  onOpen,
  onError,
  onUse,
  onImportImage,
}: {
  result: Extract<ImportResult, { kind: "model" }>;
  hasComfyDir: boolean;
  downloads: DownloadUpdate[];
  onOpen: (url: string) => void;
  onError: (e: string | null) => void;
  onUse: (preset: FirePreset) => void;
  onImportImage: (imageId: number) => void;
}) {
  const { model } = result;
  const [versionId, setVersionId] = useState(result.versionId);
  const [nsfw, setNsfw] = useState(true);
  const [examples, setExamples] = useState<ImageGen[] | null>(null);
  useEffect(() => setVersionId(result.versionId), [result]);

  const v = model.versions.find((x) => x.id === versionId) ?? model.versions[0];
  const f = v ? mainFile(v) : undefined;
  const local = v ? result.installed[String(v.id)] : undefined;
  const busy = f ? busyNames(downloads).has(f.name) : false;
  const kind = model.kind === "LORA" || model.kind === "LoCon" || model.kind === "DoRA" ? "LORA" : model.kind;

  useEffect(() => {
    if (!v) return;
    let alive = true;
    setExamples(null);
    api
      .civitaiExamples(v.id, nsfw)
      .then((list) => alive && setExamples(list))
      .catch(() => alive && setExamples([]));
    return () => {
      alive = false;
    };
  }, [v?.id, nsfw]);

  async function download() {
    if (!v) return;
    onError(null);
    try {
      await api.civitaiDownload(model, v.id);
    } catch (e) {
      onError(String(e));
    }
  }

  function use() {
    if (!local) return;
    if (kind === "Checkpoint") onUse({ checkpoint: local });
    else if (kind === "LORA") onUse({ addLora: { name: local, triggerWords: v?.trainedWords ?? [] } });
  }

  return (
    <section className="card" aria-label="取り込んだモデル">
      <div style={{ display: "flex", gap: 16, flexWrap: "wrap" }}>
        {v?.previewUrl && (
          <img src={civitaiThumb(v.previewUrl, 450)} alt="" style={{ width: 200, maxHeight: 300, objectFit: "cover", borderRadius: 12, flex: "0 0 auto" }} />
        )}
        <div style={{ flex: "1 1 280px", display: "flex", flexDirection: "column", gap: 10, minWidth: 0 }}>
          <h2>{model.name}</h2>
          <div style={{ display: "flex", flexWrap: "wrap", gap: 6 }}>
            {model.nsfw && <span className="chip" style={{ color: "var(--bad)" }}>NSFW</span>}
            <span className="chip">{model.kind}</span>
            {v && <span className="chip">{v.baseModel}</span>}
            <span className="chip" style={{ color: model.commercialOk ? "var(--good)" : "var(--warn)" }}>
              {model.commercialOk === null ? "商用利用は要確認" : model.commercialOk ? "商用利用可" : "商用利用不可"}
            </span>
          </div>
          <span className="muted">
            DL {model.downloads.toLocaleString()}
            {f ? `・${formatBytes(f.sizeKb * 1024)}` : ""}
            {model.creator ? `・${model.creator}` : ""}
          </span>
          {model.versions.length > 1 && (
            <select aria-label="版" className="select" value={v?.id} onChange={(e) => setVersionId(Number(e.target.value))}>
              {model.versions.map((x) => (
                <option key={x.id} value={x.id}>
                  {x.name}（{x.baseModel}）{result.installed[String(x.id)] ? "・手持ち" : ""}
                </option>
              ))}
            </select>
          )}
          {v && v.trainedWords.length > 0 && <span className="muted">トリガー語: {v.trainedWords.join(", ")}</span>}
          {local ? (
            <span style={{ color: "var(--good)" }}>手持ちにあります（{local}）</span>
          ) : (
            <span style={{ color: "var(--warn)" }}>手持ちにありません</span>
          )}
          <div style={{ display: "flex", gap: 8, flexWrap: "wrap" }}>
            {local ? (
              (kind === "Checkpoint" || kind === "LORA") && (
                <button type="button" className="btn primary" onClick={use}>
                  この素材で焼く
                </button>
              )
            ) : (
              <button type="button" className="btn primary" onClick={download} disabled={!hasComfyDir || !f || busy}>
                {busy ? "ダウンロード中" : "ダウンロードして配置"}
              </button>
            )}
            <button type="button" className="btn" onClick={() => onOpen(modelPage(model.id, v?.id))}>
              Civitai で見る
            </button>
          </div>
        </div>
      </div>

      <div style={{ display: "flex", gap: 12, alignItems: "center", flexWrap: "wrap" }}>
        <h3 style={{ margin: 0, fontSize: 15 }}>作例（プロンプトが公開されているもの）</h3>
        <label style={{ display: "flex", alignItems: "center", gap: 6 }}>
          <input type="checkbox" checked={nsfw} onChange={(e) => setNsfw(e.target.checked)} />
          NSFW も含める
        </label>
      </div>
      {examples === null ? (
        <p className="muted" style={{ margin: 0 }}>読み込み中…</p>
      ) : examples.length === 0 ? (
        <p className="muted" style={{ margin: 0 }}>プロンプトが公開されている作例はありませんでした。</p>
      ) : (
        <div className="tile-grid" style={{ gridTemplateColumns: "repeat(auto-fill, minmax(160px, 1fr))" }}>
          {examples.map((ex) => (
            <figure key={ex.imageId} className="civ-example">
              <img src={civitaiThumb(ex.url, 320)} alt="" loading="lazy" />
              <figcaption title={ex.prompt}>{ex.prompt}</figcaption>
              <button type="button" className="btn" style={{ minHeight: 34 }} onClick={() => onImportImage(ex.imageId)}>
                取り込む
              </button>
            </figure>
          ))}
        </div>
      )}
    </section>
  );
}
