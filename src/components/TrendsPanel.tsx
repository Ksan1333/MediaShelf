// 分析（傾向）: 残した・棄却したも使い、要素ごとの効き目（いっしょに使ったほかの要素から切り分けた見積もり）・LoRA の強さ・
// 崩れやすい言葉・移り変わり・LLM の要点と、★の高い画像に共通する設定とタグ、LoRA ごとの棄却率・相性の悪い組み合わせ。
// 見積もりは kiln-core の insight.rs、集計は trend.rs・compat.rs。件数が少ないうちは偶然の偏りが大きいので、件数と幅を必ず添える。
import { useEffect, useState } from "react";
import { api, type BadPair, type Effect, type EffectModel, type FeatureKind, type FirePreset, type LoraCompat, type Period, type StrengthRow, type TrendGroup, type Trends, type TrendSummary } from "../lib/api";

const fmt = (n: number | null, digits = 1) => (n === null ? "—" : Number.isInteger(n) ? String(n) : n.toFixed(digits));
const shortName = (n: string) => n.split(/[\\/]/).pop()?.replace(/\.safetensors$/i, "") ?? n;
const pct = (r: number | null) => (r === null ? "—" : `${Math.round(r * 100)}%`);
const ratio = (n: number, of: number) => (of > 0 ? pct(n / of) : "—");
/** ポイント（-1〜1 を -100〜+100 に） */
const pts = (v: number) => {
  const n = Math.round(v * 100);
  return `${n > 0 ? "+" : n < 0 ? "−" : "±"}${Math.abs(n)}`;
};

const KIND_LABEL: Record<FeatureKind, string> = {
  model: "モデル",
  lora: "LoRA",
  strength: "強さ",
  sampler: "サンプラー",
  steps: "ステップ数",
  cfg: "CFG",
  size: "解像度",
  tag: "言葉",
};

/** 覚えておくもの（この PC の WebView だけ。読めなくても動く） */
const MODEL_KEY = "kiln.trends.model";
const SUMMARY_KEY = "kiln.trends.summary";
function load<T>(key: string): T | null {
  try {
    const v = localStorage.getItem(key);
    return v ? (JSON.parse(v) as T) : null;
  } catch {
    return null;
  }
}
function save(key: string, value: unknown) {
  try {
    if (value === null) localStorage.removeItem(key);
    else localStorage.setItem(key, JSON.stringify(value));
  } catch {
    /* 覚えられなくても困らない */
  }
}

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
            ★{threshold}以上 {g.high} / {g.count} 枚・残る {Math.round((g.fired / g.count) * 100)}%
            {g.avgRating !== null && `・平均★${g.avgRating.toFixed(1)}`}
          </span>
        </div>
      ))}
    </section>
  );
}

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
        その LoRA を入れて焼いた画像のうち、ひび割れ・素焼きになった割合です（ほかの要素の影響は分けていない、そのままの割合）。全体の棄却率は {pct(compat.baseRate)}（
        {compat.total.toLocaleString()} 枚中 {compat.rejected.toLocaleString()} 枚）。5 枚以上焼いて、棄却率が半分以上かつ全体より 20 ポイント以上高いものを「棄却されやすい」としています。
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

// ---- 効き目（insight.rs） ----

/** 効き目の棒: 真ん中が 0、左右の端が ±50 ポイント。細い線は 90% の幅 */
function EffectBar({ e }: { e: Effect }) {
  const at = (v: number) => Math.max(0, Math.min(100, 50 + v * 100));
  const fill = Math.min(50, Math.abs(e.delta) * 100);
  return (
    <span className="eff-bar" aria-hidden="true">
      <span className="eff-range" style={{ left: `${at(e.lo)}%`, width: `${Math.max(0.5, at(e.hi) - at(e.lo))}%` }} />
      <span className={`eff-fill ${e.delta >= 0 ? "up" : "down"}`} style={e.delta >= 0 ? { left: "50%", width: `${fill}%` } : { right: "50%", width: `${fill}%` }} />
    </span>
  );
}

/** 要素の名前。LoRA の強さは、名前が長くても強さが見えるよう分けて出す（key は「LoRA@強さ」、label は「名前 強さ」） */
function EffectName({ e }: { e: Effect }) {
  if (e.kind === "strength") {
    const at = e.key.lastIndexOf("@");
    const s = at >= 0 ? e.key.slice(at + 1) : "";
    if (s && e.label.endsWith(` ${s}`)) {
      return (
        <span className="eff-name eff-name-split">
          <span>{e.label.slice(0, -s.length - 1)}</span>
          <strong>{s}</strong>
        </span>
      );
    }
  }
  return <span className="eff-name">{e.label}</span>;
}

function EffectList({ effects, what, empty }: { effects: Effect[]; what: string; empty: string }) {
  if (effects.length === 0) return <p className="muted eff-empty">{empty}</p>;
  return (
    <ul className="eff-list">
      {effects.map((e) => (
        <li
          key={`${e.kind}:${e.key}`}
          className="eff-row"
          title={`${KIND_LABEL[e.kind]}「${e.label}」: ${what} ${pts(e.delta)} ポイント（90% の幅 ${pts(e.lo)}〜${pts(e.hi)}）。この要素を含む ${e.count} 枚の実際の割合は ${pct(e.rawRate)}`}
        >
          <span className="eff-kind">{KIND_LABEL[e.kind]}</span>
          <EffectName e={e} />
          <EffectBar e={e} />
          <span className="eff-num">
            <strong className={e.delta >= 0 ? "eff-up" : "eff-down"}>{pts(e.delta)}</strong>
            <span className="muted">
              （{pts(e.lo)}〜{pts(e.hi)}）・{e.count} 枚
            </span>
          </span>
        </li>
      ))}
    </ul>
  );
}

/** はっきりしたものを上がる・下がるに分け、はっきりしないものはたたむ */
function EffectColumns({ model, kinds, what, up, down, noun }: { model: EffectModel; kinds: (k: FeatureKind) => boolean; what: string; up: string; down: string; noun: string }) {
  const list = model.effects.filter((e) => kinds(e.kind));
  const sureUp = list.filter((e) => e.sure && e.delta > 0).slice(0, 10);
  const sureDown = list.filter((e) => e.sure && e.delta < 0).slice(0, 10);
  const unsure = list
    .filter((e) => !e.sure && e.count >= 5)
    .sort((a, b) => Math.abs(b.delta) - Math.abs(a.delta))
    .slice(0, 12);
  return (
    <>
      <div className="eff-cols">
        <div>
          <h3>{up}</h3>
          <EffectList effects={sureUp} what={what} empty={`はっきりした${noun}はまだありません。`} />
        </div>
        <div>
          <h3>{down}</h3>
          <EffectList effects={sureDown} what={what} empty={`はっきりした${noun}はまだありません。`} />
        </div>
      </div>
      {unsure.length > 0 && (
        <details className="eff-more">
          <summary>まだはっきりしないが、差の大きいもの（{unsure.length} 件）</summary>
          <EffectList effects={unsure} what={what} empty="" />
        </details>
      )}
    </>
  );
}

function StrengthRows({ rows }: { rows: StrengthRow[] }) {
  const [all, setAll] = useState(false);
  const shown = all ? rows : rows.slice(0, 8);
  return (
    <>
      <ul className="str-list">
        {shown.map((r) => (
          <li key={r.key} className="str-row">
            <span className="str-name" title={r.key}>
              {r.name}
            </span>
            <span className="str-cells">
              {r.cells.map((c) => (
                <span key={c.strength} className={`str-cell${r.clear && c.strength === r.best ? " best" : ""}`} title={`強さ ${c.strength}: ${c.count} 枚のうち ${c.kept} 枚が残った（★を付けた ${c.rated}・★の高い ${c.high}）`}>
                  <span className="str-s">{c.strength}</span>
                  <span className="bar" aria-hidden="true">
                    <span style={{ width: `${(c.kept / c.count) * 100}%` }} />
                  </span>
                  <span className="muted">
                    {ratio(c.kept, c.count)}・{c.count} 枚
                  </span>
                </span>
              ))}
            </span>
            <span className="str-verdict">{r.clear ? <strong className="eff-up">{r.best} が残りやすい</strong> : <span className="muted">差はまだはっきりしない</span>}</span>
          </li>
        ))}
      </ul>
      {rows.length > 8 && (
        <div>
          <button type="button" className="btn" onClick={() => setAll((v) => !v)} aria-expanded={all}>
            {all ? "上位だけにする" : `すべて見る（${rows.length} 件）`}
          </button>
        </div>
      )}
    </>
  );
}

const WEEK = "日月火水木金土";
function dayLabel(p: Period) {
  const d = new Date(p.start * 1000);
  return `${d.getMonth() + 1}/${d.getDate()}（${WEEK[d.getDay()]}）`;
}
function nightLabel(p: Period) {
  const d = new Date(p.start * 1000);
  return `${d.getMonth() + 1}/${d.getDate()} ${String(d.getHours()).padStart(2, "0")}:${String(d.getMinutes()).padStart(2, "0")}`;
}

function PeriodTable({ rows, label, threshold, caption }: { rows: Period[]; label: (p: Period) => string; threshold: number; caption: string }) {
  return (
    <table className="table trends-periods">
      <caption className="visually-hidden">{caption}</caption>
      <thead>
        <tr>
          <th scope="col">{caption}</th>
          <th scope="col">枚数</th>
          <th scope="col">残る率</th>
          <th scope="col">★を付けた</th>
          <th scope="col">★{threshold}以上</th>
        </tr>
      </thead>
      <tbody>
        {rows.map((p) => (
          <tr key={p.key}>
            <th scope="row">{label(p)}</th>
            <td>
              {p.count}
              {p.nights > 0 && p.nights < p.count && <span className="muted">（夜なべ {p.nights}）</span>}
              {p.nights > 0 && p.nights === p.count && <span className="muted">（夜なべ）</span>}
            </td>
            <td>
              <span className="period-rate">
                <span className="bar" aria-hidden="true">
                  <span style={{ width: `${(p.kept / Math.max(1, p.count)) * 100}%` }} />
                </span>
                {ratio(p.kept, p.count)}
              </span>
            </td>
            <td>{p.rated}</td>
            <td>{p.high}</td>
          </tr>
        ))}
      </tbody>
    </table>
  );
}

interface SavedSummary {
  model: string | null;
  threshold: number;
  total: number;
  at: number;
  summary: TrendSummary;
}

/** LLM に要点と次に試すことを書いてもらう（押したときだけ。前に書いたものは覚えておく） */
function LlmSummary({ trends }: { trends: Trends }) {
  const [saved, setSaved] = useState<SavedSummary | null>(() => load<SavedSummary>(SUMMARY_KEY));
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState<string | null>(null);
  const mine = saved && saved.model === trends.model && saved.threshold === trends.threshold ? saved : null;
  async function write() {
    setBusy(true);
    setError(null);
    try {
      const summary = await api.trendSummary(trends.threshold, trends.model);
      const next: SavedSummary = { model: trends.model, threshold: trends.threshold, total: trends.total, at: Date.now(), summary };
      setSaved(next);
      save(SUMMARY_KEY, next);
    } catch (e) {
      setError(String(e));
    } finally {
      setBusy(false);
    }
  }
  const when = mine ? new Date(mine.at) : null;
  return (
    <section className="card trends-llm" aria-labelledby="trends-llm-title" aria-busy={busy}>
      <div className="trends-card-head">
        <h2 id="trends-llm-title">要点と次に試すこと（LLM）</h2>
        <button type="button" className="btn small primary" onClick={() => void write()} disabled={busy}>
          {busy ? "書いています…" : mine ? "書き直す" : "LLM に書いてもらう"}
        </button>
      </div>
      {mine ? (
        <>
          <div className="trends-llm-body">
            <div>
              <h3>要点</h3>
              <ul>
                {mine.summary.points.map((p, i) => (
                  <li key={i}>{p}</li>
                ))}
              </ul>
            </div>
            {mine.summary.next.length > 0 && (
              <div>
                <h3>次に試すこと</h3>
                <ul>
                  {mine.summary.next.map((p, i) => (
                    <li key={i}>{p}</li>
                  ))}
                </ul>
              </div>
            )}
          </div>
          <p className="muted trends-note">
            {when && `${when.getMonth() + 1}/${when.getDate()} ${String(when.getHours()).padStart(2, "0")}:${String(when.getMinutes()).padStart(2, "0")} に、下の集計だけから書いたものです`}
            {mine.total !== trends.total ? `（そのあと枚数が ${mine.total} → ${trends.total} 枚に変わりました）` : ""}。LLM は数字を読み違えることがあるので、下の表で確かめてください。
          </p>
          <details className="eff-more">
            <summary>LLM に渡した集計</summary>
            <pre className="trends-facts">{mine.summary.facts}</pre>
          </details>
        </>
      ) : (
        <p className="muted trends-note">下の集計（はっきり効いているもの・LoRA の強さ・日ごとの移り変わりなど）を、設定の LLM に読ませて、要点と次に試すことを書いてもらいます。押したときだけ動きます。焼成中（夜なべも）は使えません。</p>
      )}
      {error && <p className="error">{error}</p>}
    </section>
  );
}

export function TrendsPanel({ onUse }: { onUse: (preset: FirePreset) => void }) {
  const [threshold, setThreshold] = useState(4);
  const [model, setModel] = useState<string | null>(() => load<string>(MODEL_KEY));
  const [trends, setTrends] = useState<Trends | null>(null);
  const [loading, setLoading] = useState(true);
  const [error, setError] = useState<string | null>(null);

  useEffect(() => {
    let alive = true;
    setLoading(true);
    api
      .trends(threshold, model)
      .then((t) => {
        if (!alive) return;
        // 覚えていたモデルがもうなければ、すべてのモデルに戻す
        if (model && !t.models.some((g) => g.key === model)) {
          setModel(null);
          save(MODEL_KEY, null);
          return;
        }
        setTrends(t);
        setError(null);
      })
      .catch((e) => alive && setError(String(e)))
      .finally(() => alive && setLoading(false));
    return () => {
      alive = false;
    };
  }, [threshold, model]);

  if (error) return <p className="error">{error}</p>;
  if (!trends) return <p className="muted">数えています…</p>;
  const s = trends.suggestion;
  const ins = trends.insight;
  const models = trends.models.filter((g) => g.key !== "（不明）");
  const allCount = trends.models.reduce((a, g) => a + g.count, 0);
  const notTag = (k: FeatureKind) => k !== "tag";
  const isTag = (k: FeatureKind) => k === "tag";

  return (
    <div className="trends" aria-busy={loading}>
      <section className="card trends-head">
        <div className="trends-controls">
          <h2>分析</h2>
          <label className="muted trends-pick">
            モデル
            <select
              className="select"
              value={model ?? ""}
              onChange={(e) => {
                const v = e.target.value || null;
                setModel(v);
                save(MODEL_KEY, v);
              }}
            >
              <option value="">すべてのモデル（{allCount} 枚）</option>
              {models.map((g) => (
                <option key={g.key} value={g.key}>
                  {shortName(g.key)}（{g.count} 枚）
                </option>
              ))}
            </select>
          </label>
          <label className="muted trends-pick">
            ★
            <select className="select" value={threshold} onChange={(e) => setThreshold(Number(e.target.value))}>
              {[3, 4, 5].map((n) => (
                <option key={n} value={n}>
                  {n}
                </option>
              ))}
            </select>
            以上を「高い」とする
          </label>
          {loading && <span className="muted">数え直しています…</span>}
        </div>
        <p className="trends-sum">
          {trends.model ? `「${shortName(trends.model)}」の ` : ""}
          {trends.total.toLocaleString()} 枚: 残した {trends.kept.toLocaleString()}（{ratio(trends.kept, trends.total)}）・棄却 {(trends.total - trends.kept).toLocaleString()}・★を付けた {trends.rated}（★{trends.threshold}以上 {trends.high}）
        </p>
        <p className="muted trends-note">
          棄却（ひび割れ・素焼き）は★1 と同じ「悪い」として数えます（画像の★は変えません）。
          {trends.unseen > 0 ? `まだ見ていない夜なべの ${trends.unseen} 枚（★も棄却もしていない回の、★のない焼き上がり）は数えていません。` : ""}
          {!trends.model && models.length > 1 ? "モデルを選ぶと、そのモデルの画像だけで数えます（モデルによって良い設定が違うため）。" : ""}
        </p>
      </section>

      <LlmSummary key={`${trends.model}:${trends.threshold}`} trends={trends} />

      <section className="card" aria-labelledby="eff-keep-title">
        <h2 id="eff-keep-title">残りやすさに効いているもの</h2>
        <p className="muted trends-note">
          いっしょに使ったほかの要素（モデル・LoRA・強さ・サンプラー・ステップ数・CFG・解像度・言葉）の影響を分けて見積もった、残る率の上がり下がりです（全体 {pct(ins.keep.baseRate)}・{ins.keep.rows} 枚から何ポイント）。かっこは 90% の幅で、幅が 0 をまたがない「はっきり」したものを並べます。因果までは分かりません。言葉は下の別の欄に出します。
        </p>
        {ins.keep.effects.length === 0 ? (
          <p className="muted">画像が 20 枚以上たまると見積もります。</p>
        ) : (
          <EffectColumns model={ins.keep} kinds={notTag} what="残る率" up="残りやすくするもの" down="崩れやすく（棄却されやすく）するもの" noun="もの" />
        )}
      </section>

      <section className="card" aria-labelledby="eff-like-title">
        <h2 id="eff-like-title">★の高さに効いているもの</h2>
        {ins.like ? (
          <>
            <p className="muted trends-note">
              ★を付けた {ins.like.rows} 枚だけで、★{trends.threshold}以上を良い・★{trends.threshold - 1}を半分・それより下を悪いとして見積もったものです（良い割合は全体で {pct(ins.like.baseRate)}）。★を付けた枚数が少ないうちは、はっきりしたものは出にくくなります。
            </p>
            <EffectColumns model={ins.like} kinds={() => true} what="良い割合" up="★が高くなりやすいもの" down="★が低くなりやすいもの" noun="もの" />
          </>
        ) : (
          <p className="muted trends-note">
            ★を付けた画像が 20 枚以上（★{trends.threshold}以上とそれより下の両方）たまると見積もります（いま {trends.rated} 枚）。
          </p>
        )}
      </section>

      {ins.strengths.length > 0 && (
        <section className="card" aria-labelledby="eff-str-title">
          <h2 id="eff-str-title">LoRA の強さごとの残る率</h2>
          <p className="muted trends-note">
            夜なべで強さを変えて焼いた LoRA の、強さごとの残った割合です（ふだんの焼成は強さを記録していないので入りません）。いちばん残りやすい強さと残りにくい強さの 90% の幅が重ならないときだけ「残りやすい」と出します。
          </p>
          <StrengthRows rows={ins.strengths} />
        </section>
      )}

      <section className="card" aria-labelledby="eff-tag-title">
        <h2 id="eff-tag-title">崩れやすい言葉・残りやすい言葉</h2>
        <p className="muted trends-note">本文の言葉（タグ）ごとの、残る率の上がり下がりです（上と同じ見積もり。品質タグは使わず、LoRA のトリガー語は LoRA にまとめています。9 割以上の画像に入れている言葉と、1girl・solo・1boy など何人描くかの言葉は出しません。人物の絵はそもそも崩れやすいので、人数の言葉が崩れやすく見えてしまうためです）。</p>
        {ins.keep.effects.length === 0 ? (
          <p className="muted">画像が 20 枚以上たまると見積もります。</p>
        ) : (
          <EffectColumns model={ins.keep} kinds={isTag} what="残る率" up="残りやすい言葉" down="崩れやすい言葉" noun="言葉" />
        )}
      </section>

      {ins.days.length > 0 && (
        <section className="card" aria-labelledby="trends-days-title">
          <h2 id="trends-days-title">移り変わり</h2>
          <PeriodTable rows={ins.days.slice(-14)} label={dayLabel} threshold={trends.threshold} caption="日" />
          {ins.nights.length > 0 && (
            <>
              <h3>夜なべの回ごと</h3>
              <PeriodTable rows={ins.nights.slice(-12)} label={nightLabel} threshold={trends.threshold} caption="始めた日時" />
            </>
          )}
        </section>
      )}

      <LoraRejects compat={trends.compat} />
      <BadPairs compat={trends.compat} />

      <section className="card">
        <h2>★の高い画像の傾向</h2>
        <p className="muted" style={{ margin: 0 }}>
          全体と比べて★{trends.threshold}以上の画像に多いものを並べています（そのままの割合）。偶然の偏りもあるので、件数とあわせて見てください。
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

      {!trends.model && <Groups title="モデル" groups={trends.checkpoints} threshold={trends.threshold} />}
      <Groups title="サンプラー" groups={trends.samplers} threshold={trends.threshold} />
      <Groups title="ステップ数" groups={trends.stepGroups} threshold={trends.threshold} />
      <Groups title="CFG" groups={trends.cfgGroups} threshold={trends.threshold} />
      <Groups title="LoRA" groups={trends.loras} threshold={trends.threshold} />
      <Groups title="解像度" groups={trends.sizes} threshold={trends.threshold} />
    </div>
  );
}
