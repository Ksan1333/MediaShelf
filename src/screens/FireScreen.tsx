// 焼成画面（P0）: 本文を書く → 品質タグとネガティブを補う → ComfyUI で1枚焼く。
// ローカルLLMによる本文づくり・自動設定・目標枚数モードは P1 以降で追加する。
import { useEffect, useState } from "react";
import { api, randomSeed, type BaseModel, type Composed, type FiredImage, type Orientation } from "../lib/api";
import { Fuse, Pot, type PotState } from "../components/kiln";

const BASE_MODELS: { value: BaseModel; label: string }[] = [
  { value: "illustrious", label: "Illustrious系" },
  { value: "pony", label: "Pony系" },
  { value: "sdxl", label: "SDXL" },
  { value: "flux", label: "Flux系" },
  { value: "sd15", label: "SD 1.5" },
];

const ORIENTATIONS: { value: Orientation; label: string }[] = [
  { value: "portrait", label: "縦長" },
  { value: "landscape", label: "横長" },
  { value: "square", label: "正方形" },
];

interface Props {
  baseUrl: string;
}

export function FireScreen({ baseUrl }: Props) {
  const [body, setBody] = useState("1girl, holding umbrella, train station, night, rain, reflections, cinematic lighting");
  const [baseModel, setBaseModel] = useState<BaseModel>("illustrious");
  const [orientation, setOrientation] = useState<Orientation>("portrait");
  const [checkpoint, setCheckpoint] = useState("");
  const [steps, setSteps] = useState(28);
  const [cfg, setCfg] = useState(5.5);
  const [composed, setComposed] = useState<Composed | null>(null);
  const [size, setSize] = useState<[number, number]>([832, 1216]);
  const [firing, setFiring] = useState(false);
  const [result, setResult] = useState<FiredImage | null>(null);
  const [history, setHistory] = useState<PotState[]>([]);
  const [error, setError] = useState<string | null>(null);

  // 本文やモデルが変わったら、補完結果と推奨解像度を更新する
  useEffect(() => {
    let alive = true;
    api
      .composePrompt(body, baseModel)
      .then((c) => alive && setComposed(c))
      .catch(() => alive && setComposed(null));
    api
      .recommendedSize(baseModel, orientation)
      .then((s) => alive && setSize(s))
      .catch(() => {});
    return () => {
      alive = false;
    };
  }, [body, baseModel, orientation]);

  async function fire() {
    if (!composed) return;
    setFiring(true);
    setError(null);
    try {
      const img = await api.fireOnce(baseUrl, {
        positive: composed.positive,
        negative: composed.negative,
        seed: randomSeed(),
        steps,
        cfg,
        sampler_name: "euler_ancestral",
        scheduler: "normal",
        width: size[0],
        height: size[1],
        checkpoint: checkpoint.trim() || null,
        filename_prefix: "kiln",
      });
      setResult(img);
      // P0 では品質ゲートを通さないため、取得できた画像は「焼き上がり」として並べる
      setHistory((h) => [...h, "fired"]);
    } catch (e) {
      setError(String(e));
      setHistory((h) => [...h, "cracked"]);
    } finally {
      setFiring(false);
    }
  }

  return (
    <>
      <h1 className="page-title">焼成</h1>
      <div className="columns">
        <div className="col-main">
          <section className="card">
            <label htmlFor="body" style={{ fontWeight: 700 }}>
              何を焼きますか？
            </label>
            <textarea id="body" className="textarea" rows={3} value={body} onChange={(e) => setBody(e.target.value)} />
            <p className="muted" style={{ margin: 0 }}>
              今はタグを直接書きます。日本語の依頼からローカルLLMで本文を作る機能は次の段階で入ります。
            </p>
          </section>

          <section className="card">
            <h2>できあがったプロンプト</h2>
            {composed ? (
              <>
                <div style={{ display: "flex", gap: 8, flexWrap: "wrap", alignItems: "center" }}>
                  <span className="muted">ポジティブ</span>
                  {composed.added_quality.length > 0 && (
                    <span className="chip accent">自動追加: 品質タグ {composed.added_quality.length}</span>
                  )}
                </div>
                <p className="code">
                  {composed.added_quality.length > 0 && <span className="added">{composed.added_quality.join(", ")}, </span>}
                  {composed.positive.slice(composed.added_quality.length ? composed.added_quality.join(", ").length + 2 : 0)}
                </p>
                <div style={{ display: "flex", gap: 8, flexWrap: "wrap", alignItems: "center" }}>
                  <span className="muted">ネガティブ</span>
                  {composed.removed_from_negative.length > 0 && (
                    <span className="chip">本文と矛盾するため除外: {composed.removed_from_negative.join(", ")}</span>
                  )}
                </div>
                <p className="code" style={{ color: "var(--sub)" }}>
                  {composed.negative || "（このモデルではネガティブを使いません）"}
                </p>
              </>
            ) : (
              <p className="muted" style={{ margin: 0 }}>
                Kilnアプリの中で開くと、ここに補完結果が表示されます。
              </p>
            )}
          </section>

          {result && (
            <section className="card">
              <h2>窯出し</h2>
              <img className="result-img" src={result.dataUrl} alt="焼き上がった画像" />
              <p className="muted" style={{ margin: 0 }}>
                シード {result.summary?.seed ?? "不明"}・{result.summary?.width}×{result.summary?.height}・保存先 {result.path}
              </p>
            </section>
          )}
        </div>

        <div className="col-side">
          <section className="card">
            <h2>設定</h2>
            <div className="grid-2">
              <div className="field">
                <label htmlFor="base">ベースモデル</label>
                <select id="base" className="select" value={baseModel} onChange={(e) => setBaseModel(e.target.value as BaseModel)}>
                  {BASE_MODELS.map((b) => (
                    <option key={b.value} value={b.value}>
                      {b.label}
                    </option>
                  ))}
                </select>
              </div>
              <div className="field">
                <label htmlFor="orient">構図</label>
                <select id="orient" className="select" value={orientation} onChange={(e) => setOrientation(e.target.value as Orientation)}>
                  {ORIENTATIONS.map((o) => (
                    <option key={o.value} value={o.value}>
                      {o.label}
                    </option>
                  ))}
                </select>
              </div>
            </div>
            <div className="field">
              <label htmlFor="ckpt">モデルのファイル名（空ならワークフローの既定）</label>
              <input id="ckpt" className="input" value={checkpoint} placeholder="例: anime-xl-v3.safetensors" onChange={(e) => setCheckpoint(e.target.value)} />
            </div>
            <div className="grid-2">
              <div className="field">
                <label htmlFor="steps">ステップ数</label>
                <input id="steps" className="input" type="number" min={1} max={150} value={steps} onChange={(e) => setSteps(Number(e.target.value))} />
              </div>
              <div className="field">
                <label htmlFor="cfg">CFG</label>
                <input id="cfg" className="input" type="number" min={1} max={20} step={0.5} value={cfg} onChange={(e) => setCfg(Number(e.target.value))} />
              </div>
            </div>
            <p className="muted" style={{ margin: 0 }}>
              解像度 {size[0]} × {size[1]}（ベースモデルと構図から自動）
            </p>
            <button type="button" className="btn primary big flame-btn" onClick={fire} disabled={firing || !composed}>
              {firing ? "焼成中…" : "火を入れる（生成開始）"}
            </button>
            {error && <p className="error" role="alert">{error}</p>}
          </section>

          <section className="card">
            <h2>{firing ? "焼成中" : "窯の中"}</h2>
            {firing && <Fuse value={null} max={1} label="焼成の進み具合" />}
            <div style={{ display: "flex", flexWrap: "wrap", gap: 6, minHeight: 34 }}>
              {history.map((s, i) => (
                <Pot key={i} state={s} />
              ))}
              {firing && <Pot state="firing" />}
            </div>
            <p className="muted" style={{ margin: 0 }}>
              {history.length === 0 && !firing ? "まだ何も焼いていません。" : `試行 ${history.length + (firing ? 1 : 0)}回`}
            </p>
          </section>
        </div>
      </div>
    </>
  );
}
