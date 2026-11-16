// 傾向: ★の高い画像に共通する設定とタグ。件数が少ないうちは偶然の偏りが大きいので、件数を必ず添える。
import { useEffect, useState } from "react";
import { api, type FirePreset, type TrendGroup, type Trends } from "../lib/api";

const fmt = (n: number | null, digits = 1) => (n === null ? "—" : Number.isInteger(n) ? String(n) : n.toFixed(digits));

function Groups({ title, groups, threshold }: { title: string; groups: TrendGroup[]; threshold: number }) {
  if (groups.length === 0) return null;
  const max = Math.max(1, ...groups.map((g) => g.count));
  return (
    <section className="card">
      <h2>{title}</h2>
      {groups.slice(0, 8).map((g) => (
        <div key={g.key} className="bar-row">
          <span className="name" title={g.key}>
            {g.key}
          </span>
          <span className="bar" aria-hidden="true">
            <span style={{ width: `${(g.high / max) * 100}%` }} />
          </span>
          <span className="muted" style={{ whiteSpace: "nowrap" }}>
            ★{threshold}以上 {g.high} / {g.count} 枚・採用 {Math.round((g.fired / g.count) * 100)}%
            {g.avgRating !== null && `・平均★${g.avgRating.toFixed(1)}`}
          </span>
        </div>
      ))}
    </section>
  );
}

export function TrendsPanel({ onUse }: { onUse: (preset: FirePreset) => void }) {
  const [threshold, setThreshold] = useState(4);
  const [trends, setTrends] = useState<Trends | null>(null);
  const [error, setError] = useState<string | null>(null);

  useEffect(() => {
    api.trends(threshold).then(setTrends).catch((e) => setError(String(e)));
  }, [threshold]);

  if (error) return <p className="error">{error}</p>;
  if (!trends) return null;
  const s = trends.suggestion;

  return (
    <>
      <section className="card">
        <div style={{ display: "flex", justifyContent: "space-between", alignItems: "center", gap: 12, flexWrap: "wrap" }}>
          <h2>★の高い画像の傾向</h2>
          <label className="muted" style={{ display: "flex", alignItems: "center", gap: 8 }}>
            ★
            <select className="select" style={{ width: "auto" }} value={threshold} onChange={(e) => setThreshold(Number(e.target.value))}>
              {[3, 4, 5].map((n) => (
                <option key={n} value={n}>
                  {n}
                </option>
              ))}
            </select>
            以上を「高い」とする
          </label>
        </div>
        <p className="muted" style={{ margin: 0 }}>
          全 {trends.total} 枚のうち、★を付けたもの {trends.rated} 枚、★{trends.threshold}以上 {trends.high} 枚。
          全体と比べて★の高い画像に多いものを並べています。偶然の偏りもあるので、件数とあわせて見てください。
        </p>
        {trends.high < 3 && (
          <p className="muted" style={{ margin: 0 }}>
            ★{trends.threshold}以上の画像が 3 枚以上たまると、タグの傾向とおすすめの設定を出します。窯出しで気に入った画像に★を付けてください。
          </p>
        )}
      </section>

      {s && (
        <section className="card">
          <h2>★の高い画像に多い設定</h2>
          <p className="muted" style={{ margin: 0 }}>
            {[
              s.checkpoint,
              s.sampler && `${s.sampler}${s.scheduler ? ` / ${s.scheduler}` : ""}`,
              s.steps !== null && `${s.steps} ステップ`,
              s.cfg !== null && `CFG ${s.cfg}`,
              s.size && `${s.size[0]}×${s.size[1]}`,
            ]
              .filter(Boolean)
              .join("・")}
          </p>
          <div>
            <button
              type="button"
              className="btn primary flame-btn"
              onClick={() =>
                onUse({
                  label: "傾向の設定",
                  checkpoint: s.checkpoint,
                  sampler: s.sampler,
                  scheduler: s.scheduler,
                  steps: s.steps,
                  cfg: s.cfg,
                  size: s.size ?? undefined,
                })
              }
            >
              この設定を焼成画面へ
            </button>
          </div>
          <span className="muted">本文は変えずに、モデルとサンプリングの設定だけを入れます。</span>
        </section>
      )}

      {(trends.steps.highMedian !== null || trends.cfg.highMedian !== null) && (
        <section className="card">
          <h2>ステップ数と CFG</h2>
          <table className="table">
            <thead>
              <tr>
                <th scope="col">
                  <span className="visually-hidden">項目</span>
                </th>
                <th scope="col">★の高い画像（中央値）</th>
                <th scope="col">その範囲</th>
                <th scope="col">全体（中央値）</th>
              </tr>
            </thead>
            <tbody>
              {(
                [
                  ["ステップ数", trends.steps],
                  ["CFG", trends.cfg],
                ] as const
              ).map(([label, st]) => (
                <tr key={label}>
                  <th scope="row">{label}</th>
                  <td>{fmt(st.highMedian)}</td>
                  <td>
                    {fmt(st.highMin)}〜{fmt(st.highMax)}
                  </td>
                  <td>{fmt(st.allMedian)}</td>
                </tr>
              ))}
            </tbody>
          </table>
        </section>
      )}

      {trends.likedTags.length > 0 && (
        <section className="card">
          <h2>★の高い画像によく出るタグ</h2>
          <div style={{ display: "flex", flexWrap: "wrap", gap: 8 }}>
            {trends.likedTags.map((t) => (
              <span key={t.tag} className="chip" title={`★の高い画像 ${t.high} 枚 / 全体 ${t.all} 枚`}>
                {t.tag}　×{t.lift.toFixed(1)}
              </span>
            ))}
          </div>
          <span className="muted">×の数字は、全体に比べて何倍よく出るか。本文に入れたタグから数えています。</span>
        </section>
      )}

      <Groups title="モデル" groups={trends.checkpoints} threshold={trends.threshold} />
      <Groups title="サンプラー" groups={trends.samplers} threshold={trends.threshold} />
      <Groups title="LoRA" groups={trends.loras} threshold={trends.threshold} />
      <Groups title="解像度" groups={trends.sizes} threshold={trends.threshold} />
    </>
  );
}
