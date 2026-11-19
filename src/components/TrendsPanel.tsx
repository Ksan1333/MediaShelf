// 傾向: ★の高い画像に共通する設定とタグと、LoRA ごとの棄却率・相性の悪い組み合わせ。
// 件数が少ないうちは偶然の偏りが大きいので、件数を必ず添える。
import { useEffect, useState } from "react";
import { api, type BadPair, type FirePreset, type LoraCompat, type TrendGroup, type Trends } from "../lib/api";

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

const pct = (r: number | null) => (r === null ? "—" : `${Math.round(r * 100)}%`);

/** 最初に見せる LoRA の数（残りは「すべて見る」で） */
const LORA_ROWS = 10;

/** LoRA ごとの棄却率（ひび割れ・素焼きになった割合）。棄却されやすいものは赤い棒で、先に並べる */
function LoraRejects({ compat }: { compat: LoraCompat }) {
  const [all, setAll] = useState(false);
  if (compat.loras.length === 0) return null;
  const rows = all ? compat.loras : compat.loras.slice(0, LORA_ROWS);
  return (
    <section className="card" aria-labelledby="lora-reject-title">
      <h2 id="lora-reject-title">LoRA ごとの棄却率</h2>
      <p className="muted" style={{ margin: 0 }}>
        その LoRA を入れて焼いた画像のうち、ひび割れ・素焼きになった割合です。全体の棄却率は {pct(compat.baseRate)}（{compat.total.toLocaleString()} 枚中{" "}
        {compat.rejected.toLocaleString()} 枚）。5 枚以上焼いて、棄却率が半分以上かつ全体より 20 ポイント以上高いものを「棄却されやすい」としています。
      </p>
      <div className="compat-list">
        {rows.map((l) => (
          <div key={l.key} className={`bar-row compat-row${l.bad ? " bad" : ""}`}>
            <span className="name" title={l.name}>
              {l.name}
            </span>
            <span className="bar" aria-hidden="true">
              <span style={{ width: `${l.rate * 100}%` }} />
            </span>
            <span className="muted" style={{ whiteSpace: "nowrap" }}>
              {l.bad && <strong className="compat-flag">棄却されやすい</strong>}
              棄却 {pct(l.rate)}・{l.rejected} / {l.count} 枚
            </span>
          </div>
        ))}
      </div>
      {compat.loras.length > LORA_ROWS && (
        <div>
          <button type="button" className="btn" onClick={() => setAll((v) => !v)} aria-expanded={all}>
            {all ? "上位だけにする" : `すべて見る（${compat.loras.length} 件）`}
          </button>
        </div>
      )}
    </section>
  );
}

function pairTitle(p: BadPair) {
  return p.kind === "model" ? `モデル「${p.a}」× LoRA「${p.b}」` : `LoRA「${p.a}」×「${p.b}」`;
}

function pairAlone(p: BadPair) {
  return p.kind === "model"
    ? `LoRA をほかのモデルで使うと ${pct(p.bAlone)}・モデルをこの LoRA なしで使うと ${pct(p.aAlone)}`
    : `別々に使うと「${p.a}」${pct(p.aAlone)}・「${p.b}」${pct(p.bAlone)}`;
}

/** いっしょに使うと棄却されやすい組み合わせ（LoRA どうし・モデルと LoRA） */
function BadPairs({ compat }: { compat: LoraCompat }) {
  return (
    <section className="card" aria-labelledby="bad-pair-title">
      <h2 id="bad-pair-title">相性の悪い組み合わせ</h2>
      <p className="muted" style={{ margin: 0 }}>
        いっしょに 4 枚以上焼いて、棄却率が半分以上、しかも別々に使ったときより 25 ポイント以上高い組み合わせです。焼成の画面（夜なべも）でこの組み合わせを選ぶと、注意を出します。
      </p>
      {compat.badPairs.length === 0 ? (
        <p className="muted" style={{ margin: 0 }}>
          いまのところ見つかっていません。{compat.total < 30 ? "焼いた枚数が増えると見つけやすくなります。" : ""}
        </p>
      ) : (
        <ul className="compat-pairs">
          {compat.badPairs.map((p) => (
            <li key={`${p.kind}:${p.aKey}:${p.bKey}`}>
              <span className="compat-pair-name" title={pairTitle(p)}>
                {pairTitle(p)}
              </span>
              <span className="compat-pair-rate">
                いっしょだと棄却 <strong>{pct(p.rate)}</strong>（{p.rejected} / {p.count} 枚）
              </span>
              <span className="muted">{pairAlone(p)}</span>
            </li>
          ))}
        </ul>
      )}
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

      <LoraRejects compat={trends.compat} />
      <BadPairs compat={trends.compat} />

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
