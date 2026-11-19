// 2枚の比較: 並べる／重ねる（境目をずらして見る）表示と、設定・タグの違い。
import { useState } from "react";
import { fileUrl, VERDICT_LABEL, type ImageRecord } from "../lib/api";
import { tagDiff } from "./RevisePanel";
import { GOD } from "./OutDetail";

type Mode = "side" | "overlay";

function rowsOf(img: ImageRecord): [string, string][] {
  return [
    ["判定", VERDICT_LABEL[img.verdict]],
    ["★", img.rating >= GOD ? "神" : img.rating ? "★".repeat(img.rating) : "なし"],
    ["シード", img.seed?.toString() ?? "不明"],
    ["解像度", `${img.width}×${img.height}`],
    ["モデル", img.checkpoint ?? "不明"],
    ["サンプラー", img.sampler ? `${img.sampler}${img.scheduler ? ` / ${img.scheduler}` : ""}` : "不明"],
    ["ステップ数", img.steps?.toString() ?? "不明"],
    ["CFG", img.cfg?.toString() ?? "不明"],
    ["LoRA", img.loras.length ? img.loras.join(", ") : "なし"],
  ];
}

function TagChips({ label, tags, tone }: { label: string; tags: string[]; tone: "a" | "b" }) {
  if (tags.length === 0) return null;
  return (
    <div style={{ display: "flex", flexWrap: "wrap", gap: 6, alignItems: "center", fontSize: 13 }}>
      <span className="muted" style={{ minWidth: 64 }}>
        {label}
      </span>
      {tags.map((t) => (
        <span key={t} className="chip" style={{ color: tone === "a" ? "var(--accent)" : "var(--good)" }}>
          {t}
        </span>
      ))}
    </div>
  );
}

export function ComparePanel({ a, b, onClose }: { a: ImageRecord; b: ImageRecord; onClose: () => void }) {
  const [mode, setMode] = useState<Mode>("side");
  const [split, setSplit] = useState(50);
  const ra = rowsOf(a);
  const rb = rowsOf(b);
  const prompt = tagDiff(a.positive, b.positive);
  const detected = a.tags.length && b.tags.length ? tagDiff(a.tags.join(", "), b.tags.join(", ")) : null;

  return (
    <>
      <section className="card">
        <div style={{ display: "flex", justifyContent: "space-between", alignItems: "center", gap: 12, flexWrap: "wrap" }}>
          <h2>2枚を比べる</h2>
          <div style={{ display: "flex", gap: 8, alignItems: "center" }}>
            <div className="segmented" role="group" aria-label="比べ方" style={{ gridTemplateColumns: "repeat(2, minmax(0, 1fr))", minWidth: 200 }}>
              <button type="button" aria-pressed={mode === "side"} onClick={() => setMode("side")}>
                並べる
              </button>
              <button type="button" aria-pressed={mode === "overlay"} onClick={() => setMode("overlay")}>
                重ねる
              </button>
            </div>
            <button type="button" className="btn" onClick={onClose}>
              比べるのをやめる
            </button>
          </div>
        </div>

        {mode === "side" ? (
          <div className="grid-2">
            {[a, b].map((img, i) => (
              <figure key={img.id} style={{ margin: 0, display: "grid", gap: 6 }}>
                <img className="detail-img" src={fileUrl(img.path)} alt={`${i === 0 ? "A" : "B"} の画像`} />
                <figcaption className="muted">{i === 0 ? "A" : "B"}</figcaption>
              </figure>
            ))}
          </div>
        ) : (
          <>
            <div className="compare-overlay" style={{ aspectRatio: `${a.width} / ${a.height}` }}>
              <img src={fileUrl(a.path)} alt="A の画像" />
              <img src={fileUrl(b.path)} alt="B の画像" style={{ clipPath: `inset(0 0 0 ${split}%)` }} />
              <span className="compare-line" style={{ left: `${split}%` }} aria-hidden="true" />
            </div>
            <label className="muted" style={{ display: "grid", gap: 6 }}>
              境目（左が A、右が B）
              <input type="range" min={0} max={100} value={split} onChange={(e) => setSplit(Number(e.target.value))} />
            </label>
            {(a.width !== b.width || a.height !== b.height) && (
              <span className="muted">解像度が違うため、B は A の大きさに合わせて表示しています。</span>
            )}
          </>
        )}
      </section>

      <section className="card">
        <h2>設定の違い</h2>
        <table className="table">
          <thead>
            <tr>
              <th scope="col">
                <span className="visually-hidden">項目</span>
              </th>
              <th scope="col">A</th>
              <th scope="col">B</th>
            </tr>
          </thead>
          <tbody>
            {ra.map(([label, va], i) => {
              const vb = rb[i][1];
              const diff = va !== vb;
              return (
                <tr key={label} style={diff ? { fontWeight: 700 } : { color: "var(--sub)" }}>
                  <th scope="row">
                    {label}
                    {diff && <span className="visually-hidden">（違う）</span>}
                  </th>
                  <td>{va}</td>
                  <td>{vb}</td>
                </tr>
              );
            })}
          </tbody>
        </table>
        <span className="muted">違う項目を太字にしています。</span>
      </section>

      <section className="card">
        <h2>タグの違い</h2>
        {prompt.removed.length === 0 && prompt.added.length === 0 ? (
          <p className="muted" style={{ margin: 0 }}>
            本文は同じです。
          </p>
        ) : (
          <>
            <TagChips label="A だけ" tags={prompt.removed} tone="a" />
            <TagChips label="B だけ" tags={prompt.added} tone="b" />
          </>
        )}
        {detected && (detected.removed.length > 0 || detected.added.length > 0) && (
          <>
            <h3 style={{ margin: "8px 0 0", fontSize: 14 }}>タガーが見つけたもの</h3>
            <TagChips label="A だけ" tags={detected.removed} tone="a" />
            <TagChips label="B だけ" tags={detected.added} tone="b" />
          </>
        )}
      </section>
    </>
  );
}
