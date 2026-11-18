// サイトの画面の右の欄: Civitai のモデル・画像・投稿のページの中身（ダウンロード・ON/OFF・作例に保存・焼成の画面に反映）。
import { useEffect, useState } from "react";
import { ModelThumbs } from "../ModelThumbs";
import { toast } from "../Overlay";
import { openRefViewer } from "../RefViewer";
import {
  api,
  BASE_MODELS,
  civitaiThumb,
  formatBytes,
  mainFile,
  previewsOf,
  type BaseModel,
  type DownloadUpdate,
  type FirePreset,
  type ImageGen,
  type ImportResult,
  type RefSaveRequest,
  type ResolvedResource,
  type SaveUpdate,
} from "../../lib/api";
import { baseLabel, missingOf, modelSearchUrl, presetFromImage, settingRows, type ImageImport } from "../../lib/civitai";
import { civitaiStill } from "../../lib/refs";

export interface PanelCtx {
  /** Civitai の接続先（https://civitai.red） */
  base: string;
  hasComfyDir: boolean;
  /** 退避先が決まっているか（OFF のまま入れられる） */
  hasArchive: boolean;
  downloads: DownloadUpdate[];
  refJobs: SaveUpdate[];
  /** 作例に保存済みの画像 */
  saved: Set<number>;
  onUse: (preset: FirePreset) => void;
  /** サイトの画面でページを開く */
  onOpenUrl: (url: string) => void;
  onSaveRefs: (req: RefSaveRequest) => void;
  /** モデルの ON（true）・OFF（false） */
  onToggle: (path: string, active: boolean) => void;
  /** 見せた画像（作例に保存済みかを調べる） */
  onSeen: (imageIds: number[]) => void;
  /** このページの中身を Civitai から取り直す */
  onReload: () => void;
  /** サイトで開いているモデルのページ（同じモデルなら「ページを開く」は出さない） */
  pageModelId: number | null;
}

const KIND_LABEL: Record<string, string> = {
  Checkpoint: "モデル",
  LORA: "LoRA",
  TextualInversion: "Embedding",
  VAE: "VAE",
};

const modelPage = (base: string, modelId: number, versionId?: number | null) => `${base}/models/${modelId}${versionId ? `?modelVersionId=${versionId}` : ""}`;

/** ダウンロード中・順番待ちのファイルの名前 */
function busyNames(downloads: DownloadUpdate[]): Set<string> {
  return new Set(downloads.filter((d) => d.state === "waiting" || d.state === "downloading").map((d) => d.name));
}

/** 保存しているところの画像 */
function savingIds(jobs: SaveUpdate[]): Set<number> {
  return new Set(jobs.filter((j) => j.state === "running").flatMap((j) => j.imageIds));
}

export function CivitaiView({ result, ctx }: { result: ImportResult; ctx: PanelCtx }) {
  if (result.kind === "model") return <ModelView result={result} ctx={ctx} />;
  if (result.kind === "image") return <ImageView result={result} ctx={ctx} />;
  return <PostView result={result} ctx={ctx} />;
}

/** Civitai の画像・動画の小さい版（動画は 1 コマの静止画に「▶ 動画」の印） */
function CivThumb({ g, width }: { g: ImageGen; width: number }) {
  if (g.media !== "video") return <img src={civitaiThumb(g.url, width)} alt="" loading="lazy" />;
  return (
    <span className="ref-media">
      <img src={civitaiStill(g.url, width)} alt="" loading="lazy" />
      <span className="ref-video-mark">▶ 動画</span>
    </span>
  );
}

/**
 * 作例に保存するボタン。whole（既定）なら、その画像の投稿をまるごと（同じ投稿の画像・動画・プロンプトと、投稿・投稿者の情報も）保存する。
 * 保存済みなら、作例のビュワーでその画像を見る。
 */
function SaveButton({ id, ctx, label = "作例に保存", whole = true, primary = false }: { id: number; ctx: PanelCtx; label?: string; whole?: boolean; primary?: boolean }) {
  const saved = ctx.saved.has(id);
  const saving = savingIds(ctx.refJobs).has(id);
  if (saved) {
    // 保存済みなら、作例のビュワーでその画像を見る
    return (
      <button type="button" className="btn small" onClick={() => openRefViewer({ startSourceId: String(id) })} title="保存済み。作例のビュワーで見ます">
        保存済み・見る
      </button>
    );
  }
  return (
    <button
      type="button"
      className={`btn small${primary ? " primary" : ""}`}
      disabled={saving}
      onClick={() => ctx.onSaveRefs({ imageIds: [id], wholePost: whole })}
      title={whole ? "この画像の投稿をまるごと（同じ投稿の画像・動画・プロンプトと、投稿・投稿者の情報も）作例に保存します" : "この 1 枚だけを作例に保存します"}
    >
      {saving ? "保存中…" : label}
    </button>
  );
}

function ModelView({ result, ctx }: { result: Extract<ImportResult, { kind: "model" }>; ctx: PanelCtx }) {
  const { model } = result;
  const [versionId, setVersionId] = useState(result.versionId);
  const [nsfw, setNsfw] = useState(true);
  const [toArchive, setToArchive] = useState(false);
  const [examples, setExamples] = useState<ImageGen[] | null>(null);
  useEffect(() => setVersionId(result.versionId), [result]);

  const v = model.versions.find((x) => x.id === versionId) ?? model.versions[0];
  const f = v ? mainFile(v) : undefined;
  const local = v ? result.installed[String(v.id)] : undefined;
  const offPath = v ? result.archived[String(v.id)] : undefined;
  const busy = f ? busyNames(ctx.downloads).has(`${model.name}（${v?.name}）`) : false;
  const kind = model.kind === "LORA" || model.kind === "LoCon" || model.kind === "DoRA" ? "LORA" : model.kind;

  useEffect(() => {
    if (!v) return;
    let alive = true;
    setExamples(null);
    api
      .civitaiExamples(v.id, nsfw)
      .then((list) => {
        if (!alive) return;
        setExamples(list);
        ctx.onSeen(list.map((x) => x.imageId));
      })
      .catch(() => alive && setExamples([]));
    return () => {
      alive = false;
    };
  }, [v?.id, nsfw]);

  async function download() {
    if (!v) return;
    try {
      await api.civitaiDownload(model, v.id, toArchive);
      toast(`「${model.name}」のダウンロードを始めました${f ? `（${formatBytes(f.sizeKb * 1024)}）` : ""}`, "good");
    } catch (e) {
      toast(String(e), "bad");
    }
  }

  function use() {
    if (!local) return;
    if (kind === "Checkpoint") ctx.onUse({ checkpoint: local });
    else if (kind === "LORA") ctx.onUse({ addLora: { name: local, triggerWords: v?.trainedWords ?? [] } });
  }

  return (
    <section className="side-sec" aria-label="モデル">
      {v?.previewUrl && <img className="side-hero" src={civitaiThumb(v.previewUrl, 450)} alt="" />}
      <h3 className="side-title">{model.name}</h3>
      <div className="chips">
        {model.nsfw && <span className="chip bad-chip">NSFW</span>}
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
              {x.name}（{x.baseModel}）{result.installed[String(x.id)] ? "・手持ち" : result.archived[String(x.id)] ? "・OFF" : ""}
            </option>
          ))}
        </select>
      )}
      {v && v.trainedWords.length > 0 && <span className="muted">トリガー語: {v.trainedWords.join(", ")}</span>}
      {local ? (
        <span className="state-line good">手持ちにあります（ON・{local}）</span>
      ) : offPath ? (
        <span className="state-line off">退避中（OFF）です。ComfyUI からは見えません</span>
      ) : busy ? (
        <span className="state-line">ダウンロードしています（進み具合で見られます）</span>
      ) : (
        <span className="state-line warn">手持ちにありません</span>
      )}
      <div className="side-actions">
        {local ? (
          (kind === "Checkpoint" || kind === "LORA") && (
            <button type="button" className="btn primary" onClick={use}>
              この素材で焼く
            </button>
          )
        ) : offPath ? (
          <button type="button" className="btn primary" onClick={() => ctx.onToggle(offPath, true)}>
            ON にする（ComfyUI に戻す）
          </button>
        ) : (
          <button type="button" className="btn primary" onClick={download} disabled={!ctx.hasComfyDir || !f || busy}>
            {busy ? "ダウンロード中" : toArchive ? "ダウンロードして退避先に置く" : "ダウンロードして配置"}
          </button>
        )}
        {ctx.pageModelId !== model.id && (
          <button type="button" className="btn" onClick={() => ctx.onOpenUrl(modelPage(ctx.base, model.id, v?.id))}>
            ページを開く
          </button>
        )}
      </div>
      {!local && !offPath && ctx.hasArchive && (
        <label className="check-line">
          <input type="checkbox" checked={toArchive} onChange={(e) => setToArchive(e.target.checked)} />
          すぐ使わないので、退避先（OFF）に置く
        </label>
      )}
      {!ctx.hasComfyDir && <span className="muted">ダウンロードには、設定で ComfyUI のインストール先を指定してください。</span>}

      <div className="side-sub">
        <h4>作例（プロンプトが公開されているもの）</h4>
        <label className="check-line">
          <input type="checkbox" checked={nsfw} onChange={(e) => setNsfw(e.target.checked)} />
          NSFW も含める
        </label>
      </div>
      {examples === null ? (
        <p className="muted" style={{ margin: 0 }}>
          読み込み中…
        </p>
      ) : examples.length === 0 ? (
        <p className="muted" style={{ margin: 0 }}>
          プロンプトが公開されている作例はありませんでした。
        </p>
      ) : (
        <div className="side-grid">
          {examples.map((ex) => (
            <figure key={ex.imageId} className="side-thumb">
              <button type="button" className="thumb-open" title="この画像のページを開く" onClick={() => ctx.onOpenUrl(`${ctx.base}/images/${ex.imageId}`)}>
                <CivThumb g={ex} width={320} />
              </button>
              <figcaption title={ex.prompt}>{ex.prompt}</figcaption>
              <SaveButton id={ex.imageId} ctx={ctx} label="保存" />
            </figure>
          ))}
        </div>
      )}
    </section>
  );
}

function ResourceRow({ r, ctx, busy }: { r: ResolvedResource; ctx: PanelCtx; busy: Set<string> }) {
  const v = r.model?.versions.find((x) => x.id === r.versionId);
  const f = v ? mainFile(v) : undefined;
  const name = r.model?.name ?? r.name;
  const downloading = !!(r.model && v && busy.has(`${r.model.name}（${v.name}）`));
  async function download() {
    if (!r.model || r.versionId == null) return;
    try {
      await api.civitaiDownload(r.model, r.versionId);
    } catch (e) {
      toast(String(e), "bad");
    }
  }
  return (
    <li className="res-row">
      <div className="res-name">
        <span className="chip">{KIND_LABEL[r.kind] ?? r.kind}</span>
        <strong title={name}>{name || "（名前なし）"}</strong>
      </div>
      <div className="model-meta">
        {r.kind === "LORA" && <span>強さ {r.weight}</span>}
        {v && <span>{v.baseModel}</span>}
        {f && <span>{formatBytes(f.sizeKb * 1024)}</span>}
        {r.local ? (
          <span style={{ color: "var(--good)" }}>手持ち（ON）</span>
        ) : r.archived ? (
          <span className="off-text">退避中（OFF）</span>
        ) : r.model ? (
          <span style={{ color: "var(--warn)" }}>手持ちにありません</span>
        ) : (
          <span style={{ color: "var(--bad)" }}>{r.note ?? "Civitai で見つかりませんでした"}</span>
        )}
      </div>
      <ModelThumbs urls={previewsOf(v)} name={name} />
      <div className="side-actions">
        {!r.local && r.archived && (
          <button type="button" className="btn small" onClick={() => ctx.onToggle(r.archived as string, true)}>
            ON にする
          </button>
        )}
        {!r.local && !r.archived && r.model && (
          <button type="button" className="btn small" onClick={download} disabled={!ctx.hasComfyDir || !f || downloading}>
            {downloading ? "ダウンロード中" : "ダウンロードして配置"}
          </button>
        )}
        {r.model && (
          <button type="button" className="btn small" onClick={() => ctx.onOpenUrl(modelPage(ctx.base, r.model!.id, r.versionId))}>
            ページを開く
          </button>
        )}
        {!r.model && !r.local && !r.archived && name && (
          <button type="button" className="btn small" onClick={() => ctx.onOpenUrl(modelSearchUrl(ctx.base, name))} title="名前しか書かれていないので、Civitai のモデルの検索で探します（同じ名前とは限りません）">
            サイトで探す
          </button>
        )}
      </div>
    </li>
  );
}

export function ImageView({ result, ctx, saveable = true }: { result: ImageImport; ctx: PanelCtx; saveable?: boolean }) {
  const { image, resources, prompt, negative } = result;
  const [keepSeed, setKeepSeed] = useState(true);
  const [useNegative, setUseNegative] = useState(true);
  const [base, setBase] = useState<BaseModel>(result.baseModel ?? "sdxl");
  const [recipeName, setRecipeName] = useState<string | null>(null);
  useEffect(() => setBase(result.baseModel ?? "sdxl"), [result]);

  const busy = busyNames(ctx.downloads);
  const missing = resources.filter((r) => !r.local && !r.archived && r.model && r.versionId != null);
  const { off, absent } = missingOf(result);
  const checkpoint = resources.find((r) => r.kind === "Checkpoint");
  const loras = resources.filter((r) => r.kind === "LORA");

  function apply() {
    ctx.onUse(presetFromImage(result, { base, keepSeed, useNegative }));
  }

  async function saveRecipe() {
    if (!recipeName?.trim()) return;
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
      toast(`窯出しの「レシピ」に「${recipeName.trim()}」を保存しました`, "good");
      setRecipeName(null);
    } catch (e) {
      toast(String(e), "bad");
    }
  }

  async function downloadMissing() {
    for (const r of missing) {
      const v = r.model?.versions.find((x) => x.id === r.versionId);
      if (!r.model || !v || busy.has(`${r.model.name}（${v.name}）`)) continue;
      try {
        await api.civitaiDownload(r.model, v.id);
      } catch (e) {
        toast(String(e), "bad");
      }
    }
  }

  return (
    <section className="side-sec" aria-label="画像">
      {image.url &&
        (image.media === "video" ? (
          <video className="side-hero contain side-hero-video" src={image.url} poster={civitaiStill(image.url, 640)} controls muted loop playsInline aria-label="動画" />
        ) : (
          <img className="side-hero contain" src={civitaiThumb(image.url, 640)} alt="" />
        ))}
      <h3 className="side-title">画像 #{image.imageId}</h3>
      <div className="chips">
        {image.baseModel && <span className="chip">{image.baseModel}</span>}
        {image.username && <span className="chip">{image.username}</span>}
        {image.postId && (
          <button type="button" className="chip chip-btn" onClick={() => ctx.onOpenUrl(`${ctx.base}/posts/${image.postId}`)}>
            投稿 #{image.postId} を開く
          </button>
        )}
      </div>
      {saveable && (
        <div className="side-actions">
          {ctx.saved.has(image.imageId) ? (
            <>
              <SaveButton id={image.imageId} ctx={ctx} />
              {image.postId && (
                <button
                  type="button"
                  className="btn small"
                  onClick={() => ctx.onSaveRefs({ postIds: [image.postId as number] })}
                  title="この投稿の、まだ保存していない画像・動画も作例に保存します"
                >
                  投稿の残りも保存
                </button>
              )}
            </>
          ) : image.postId ? (
            <>
              <SaveButton id={image.imageId} ctx={ctx} label="投稿ごと作例に保存" primary />
              <SaveButton id={image.imageId} ctx={ctx} label="この 1 枚だけ保存" whole={false} />
            </>
          ) : (
            <SaveButton id={image.imageId} ctx={ctx} primary />
          )}
        </div>
      )}
      {saveable && image.postId && !ctx.saved.has(image.imageId) && (
        <p className="muted" style={{ margin: 0 }}>
          投稿ごと保存すると、同じ投稿の画像・動画とプロンプト・設定、投稿の題名・説明・タグ、投稿者の名前・アイコンもまとめて保存します。
        </p>
      )}
      <dl className="civ-settings">
        {settingRows(image).map(([k, val]) => (
          <div key={k}>
            <dt>{k}</dt>
            <dd>{val}</dd>
          </div>
        ))}
      </dl>
      <div className="field">
        <span className="label-text">プロンプト</span>
        <div className="civ-text">{prompt || "（なし）"}</div>
      </div>
      <div className="field">
        <span className="label-text">ネガティブ</span>
        <div className="civ-text">{negative || "（なし）"}</div>
      </div>

      <h4 className="side-h4">使われたもの</h4>
      {resources.length === 0 ? (
        <p className="muted" style={{ margin: 0 }}>
          使われたモデルの情報が書かれていません。プロンプトと設定だけを反映します。
        </p>
      ) : (
        <ul className="res-list">
          {resources.map((r, i) => (
            <ResourceRow key={`${r.kind}-${r.versionId ?? r.name}-${i}`} r={r} ctx={ctx} busy={busy} />
          ))}
        </ul>
      )}
      {missing.length > 1 && (
        <button type="button" className="btn small" disabled={!ctx.hasComfyDir} onClick={downloadMissing}>
          足りないものをまとめてダウンロード（{missing.length} 件）
        </button>
      )}

      <div className="field">
        <label htmlFor="side-base">ベースモデル</label>
        <select id="side-base" className="select" value={base} onChange={(e) => setBase(e.target.value as BaseModel)}>
          {BASE_MODELS.map((b) => (
            <option key={b.value} value={b.value}>
              {b.label}
            </option>
          ))}
        </select>
      </div>
      <label className="check-line">
        <input type="checkbox" checked={keepSeed} onChange={(e) => setKeepSeed(e.target.checked)} disabled={image.seed == null} />
        同じシードで焼く（1 枚だけ）
      </label>
      <label className="check-line">
        <input type="checkbox" checked={useNegative} onChange={(e) => setUseNegative(e.target.checked)} disabled={!negative} />
        ネガティブも使う
      </label>
      {(off.length > 0 || absent.length > 0) && (
        <p className="muted" style={{ margin: 0, color: "var(--warn)" }}>
          {[off.length > 0 ? `退避中（OFF）のもの ${off.length} 件` : "", absent.length > 0 ? `手持ちにないもの ${absent.length} 件` : ""].filter(Boolean).join("と、")}
          があります。LoRA は焼成の画面に入れ、ON にする・ダウンロードが終わると自動で当てはまります（そろうまで焼けません）。モデル（Checkpoint）は入れず、焼成の画面で選んでいるモデルのままです。
        </p>
      )}
      <div className="side-actions">
        <button type="button" className="btn primary" onClick={apply} disabled={!prompt}>
          焼成の画面に反映
        </button>
        {recipeName === null && (
          <button type="button" className="btn" onClick={() => setRecipeName(checkpoint?.name ? `${checkpoint.name} の作例` : `Civitai の画像 #${image.imageId}`)} disabled={!prompt}>
            レシピに保存
          </button>
        )}
      </div>
      {recipeName !== null && (
        <div className="side-actions">
          <label htmlFor="side-recipe" className="visually-hidden">
            レシピの名前
          </label>
          <input id="side-recipe" className="input" style={{ flex: "1 1 160px" }} value={recipeName} onChange={(e) => setRecipeName(e.target.value)} autoFocus />
          <button type="button" className="btn" onClick={saveRecipe} disabled={!recipeName.trim()}>
            保存
          </button>
          <button type="button" className="btn" onClick={() => setRecipeName(null)}>
            やめる
          </button>
        </div>
      )}
      <span className="muted">ベース: {baseLabel(base)}</span>
    </section>
  );
}

function PostView({ result, ctx }: { result: Extract<ImportResult, { kind: "post" }>; ctx: PanelCtx }) {
  const images = result.images;
  const videos = images.filter((g) => g.media === "video").length;
  const savedCount = images.filter((g) => ctx.saved.has(g.imageId)).length;
  const withPrompt = images.filter((g) => g.prompt.trim()).length;
  return (
    <section className="side-sec" aria-label="投稿">
      <h3 className="side-title">投稿 #{result.postId}</h3>
      <span className="muted">
        画像 {images.length - videos} 枚{videos ? `・動画 ${videos} 本` : ""}（プロンプトあり {withPrompt} 件）・作例に保存済み {savedCount} 件
      </span>
      <div className="side-actions">
        <button type="button" className="btn primary" disabled={images.length === 0 || savedCount === images.length} onClick={() => ctx.onSaveRefs({ postIds: [result.postId] })}>
          {savedCount === images.length && images.length > 0 ? "すべて保存済み" : `投稿の${videos ? "画像・動画" : "画像"}をすべて作例に保存（${images.length - savedCount} 件）`}
        </button>
        {savedCount > 0 && (
          <button
            type="button"
            className="btn"
            onClick={() => openRefViewer({ scope: { label: `投稿 #${result.postId} だけ`, postId: String(result.postId) } })}
            title="この投稿から保存した作例を、ビュワーで見ます"
          >
            保存した作例を見る（{savedCount} 枚）
          </button>
        )}
      </div>
      {images.length === 0 ? (
        <div className="side-error">
          <p className="warn-text">
            この投稿の画像を Civitai から取れませんでした。投稿が非公開・審査中・削除済みか、Civitai が混み合っている可能性があります。
          </p>
          <button type="button" className="btn small" onClick={ctx.onReload}>
            もう一度読み込む
          </button>
        </div>
      ) : (
        <p className="muted" style={{ margin: 0 }}>
          画像・動画とプロンプト・設定、投稿の題名・説明・タグ、投稿者の名前・アイコンをまとめて保存し、窯出しの「作例」と窯出しの「作例」であとから見られます。画像を押すと、その画像のページを開きます。
        </p>
      )}
      <div className="side-grid">
        {images.map((g) => (
          <figure key={g.imageId} className="side-thumb">
            <button type="button" className="thumb-open" title="この画像のページを開く" onClick={() => ctx.onOpenUrl(`${ctx.base}/images/${g.imageId}`)}>
              <CivThumb g={g} width={320} />
            </button>
            <figcaption title={g.prompt || "プロンプトなし"}>{g.prompt || "（プロンプトなし）"}</figcaption>
            <SaveButton id={g.imageId} ctx={ctx} label="1 枚だけ保存" whole={false} />
          </figure>
        ))}
      </div>
    </section>
  );
}
