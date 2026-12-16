// 分析（傾向）: 残した・棄却したも使い、要素ごとの効き目（いっしょに使ったほかの要素から切り分けた見積もり）・LoRA の強さ・
// 崩れやすい言葉・移り変わり・LLM の要点と、★の高い画像に共通する設定とタグ、LoRA ごとの成績・相性の悪い組み合わせ。
// 見積もりは kiln-core の insight.rs、集計は trend.rs・compat.rs。件数が少ないうちは偶然の偏りが大きいので、件数と幅を必ず添える。
// 2026-11-20: 縦に 15 枚並んでいたカードを、頭の数の札と 6 つのタブ（まとめ・効き目・LoRA・言葉・設定・移り変わり）に分け、
// 長い説明は「数え方」にたたんだ。LoRA には焼成の画面と同じジャンル（手で決めたもの → 自動で決めたもの）を添え、ジャンルごとにもまとめる。
// LoRA ごとの棄却率（compat）と LoRA ごとの★（trend の loras）は同じ画像から数えた同じ LoRA の数なので、1 つの表にした。
// 2026-11-20: 「LoRA ごとの成績」の名前を押すと開き、その LoRA で焼いた画像を★ごと（神・★5〜★1・★なし・棄却）に横一列に並べる
// （LoraShotsView。押すと窯出しのビュワーで開き、閉じたら★を付け直したものを並べ直す）。
import {
  createContext,
  Fragment,
  useCallback,
  useContext,
  useEffect,
  useId,
  useRef,
  useState,
  type KeyboardEvent as ReactKeyboardEvent,
  type MouseEvent as ReactMouseEvent,
  type ReactNode,
} from "react";
import { revealItemInDir } from "@tauri-apps/plugin-opener";
import { Icon } from "./icons";
import { fmtShot } from "./OutDetail";
import { openMenu, toast, type MenuItem } from "./Overlay";
import { copyText } from "./viewerKit";
import {
  api,
  fileUrl,
  thumbUrl,
  type BadPair,
  type Effect,
  type EffectModel,
  type FeatureKind,
  type FirePreset,
  type ImageRecord,
  type LoraShotRow,
  type LoraShots,
  type Period,
  type StrengthRow,
  type TrendGroup,
  type Trends,
  type TrendSummary,
} from "../lib/api";
import { compareGenres, genreLabel } from "../lib/genre";

/** 画像を窯出しのビュワーで開く（並べた画像・はじめの画像・閉じたとき）。窯出しの画面が渡す */
export type ViewImages = (images: ImageRecord[], startId: number, onClosed: () => void) => void;

const fmt = (n: number | null, digits = 1) => (n === null ? "—" : Number.isInteger(n) ? String(n) : n.toFixed(digits));
const shortName = (n: string) => n.split(/[\\/]/).pop()?.replace(/\.safetensors$/i, "") ?? n;
const pct = (r: number | null) => (r === null ? "—" : `${Math.round(r * 100)}%`);
const ratio = (n: number, of: number) => (of > 0 ? pct(n / of) : "—");
const num = (n: number) => n.toLocaleString();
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
const TAB_KEY = "kiln.trends.tab";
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

// ---- LoRA のジャンル ----

/** LoRA の名前の比べ方: フォルダー付きのパス（\ と /、大文字・小文字は同じとみなす）。手で決めたジャンル・効き目・強さの鍵と同じ */
const pathKey = (s: string) => s.trim().replace(/\\/g, "/").toLowerCase();
/** ファイル名の幹（フォルダーと拡張子を除いて小文字）。LoRA ごとの棄却率・相性の鍵（kiln-core の usage_key）と同じ */
const stemKey = (s: string) => {
  const f = (s.split(/[\\/]/).pop() ?? s).trim();
  const i = f.lastIndexOf(".");
  return (i > 0 ? f.slice(0, i) : f).toLowerCase();
};

type GenreOf = (name: string) => string | null;
const GenreCtx = createContext<GenreOf>(() => null);

/**
 * LoRA のジャンルを引く（手で決めたもの → モデルの情報から自動で決めたもの。焼成の画面と同じ）。
 * パスで見つからなければファイル名の幹で引く（幹が同じでジャンルの違う LoRA がフォルダー違いであるときは決めない）
 */
function useGenreOf(): GenreOf {
  const [index, setIndex] = useState<{ byPath: Map<string, string>; byStem: Map<string, string | null> } | null>(null);
  useEffect(() => {
    let alive = true;
    void Promise.all([api.localModels().catch(() => []), api.getLoraGenres().catch((): Record<string, string> => ({}))]).then(([models, manual]) => {
      if (!alive) return;
      const byPath = new Map<string, string>();
      for (const m of models) if (m.kind === "LORA" && m.genre) byPath.set(pathKey(m.name), m.genre);
      for (const [k, g] of Object.entries(manual)) if (g) byPath.set(pathKey(k), g);
      const byStem = new Map<string, string | null>();
      for (const [k, g] of byPath) {
        const s = stemKey(k);
        byStem.set(s, byStem.has(s) && byStem.get(s) !== g ? null : g);
      }
      setIndex({ byPath, byStem });
    });
    return () => {
      alive = false;
    };
  }, []);
  return useCallback((name: string) => (index ? (index.byPath.get(pathKey(name)) ?? index.byStem.get(stemKey(name)) ?? null) : null), [index]);
}

/** LoRA のジャンルの札（分からないものは「ジャンルなし」を点線の枠で） */
function GenreChip({ name }: { name: string }) {
  const g = useContext(GenreCtx)(name);
  return (
    <span className={`trends-genre${g ? "" : " none"}`} title={g ? `ジャンル: ${g}` : "ジャンルが分かりません（焼成の画面で、LoRA を右クリックして決められます）"}>
      {genreLabel(g)}
    </span>
  );
}

// ---- 共通の部品 ----

/** カードの頭: 見出し・右の操作・ひとことの説明・たたんだ「数え方」 */
function TrendCard({ id, title, aside, lead, how, children }: { id: string; title: string; aside?: ReactNode; lead?: ReactNode; how?: ReactNode; children?: ReactNode }) {
  return (
    <section className="card trends-card" aria-labelledby={id}>
      <div className="trends-card-head">
        <h2 id={id}>{title}</h2>
        {aside}
      </div>
      {lead && <p className="trends-lead">{lead}</p>}
      {how && (
        <details className="trends-how">
          <summary>数え方</summary>
          <p>{how}</p>
        </details>
      )}
      {children}
    </section>
  );
}

/** 割合の棒と数（表の中。棒は 0〜100%） */
function Meter({ value, tone = "accent", children }: { value: number; tone?: "accent" | "ash" | "bad" | "star"; children: ReactNode }) {
  return (
    <span className="trends-meter">
      <span className={`trends-meter-bar ${tone}`} aria-hidden="true">
        <span style={{ width: `${Math.max(0, Math.min(1, value)) * 100}%` }} />
      </span>
      <span className="trends-num">{children}</span>
    </span>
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

/** 要素の名前。LoRA の強さは、名前が長くても強さが見えるよう分けて出す（key は「LoRA@強さ」、label は「名前 強さ」）。LoRA にはジャンルを添える */
function EffectName({ e }: { e: Effect }) {
  const at = e.kind === "strength" ? e.key.lastIndexOf("@") : -1;
  const s = at >= 0 ? e.key.slice(at + 1) : "";
  const split = s !== "" && e.label.endsWith(` ${s}`);
  return (
    <span className="eff-name">
      <span className="eff-name-text">{split ? e.label.slice(0, -s.length - 1) : e.label}</span>
      {split && <strong className="eff-name-strength">{s}</strong>}
      {(e.kind === "lora" || e.kind === "strength") && <GenreChip name={at >= 0 ? e.key.slice(0, at) : e.key} />}
    </span>
  );
}

const effectTitle = (e: Effect, what: string) =>
  `${KIND_LABEL[e.kind]}「${e.label}」: ${what} ${pts(e.delta)} ポイント（90% の幅 ${pts(e.lo)}〜${pts(e.hi)}）。この要素を含む ${e.count} 枚の実際の割合は ${pct(e.rawRate)}`;

function EffectList({ effects, what, empty, kind = true }: { effects: Effect[]; what: string; empty: string; kind?: boolean }) {
  if (effects.length === 0) return <p className="muted eff-empty">{empty}</p>;
  return (
    <ul className={`eff-list${kind ? "" : " no-kind"}`}>
      {effects.map((e) => (
        <li key={`${e.kind}:${e.key}`} className="eff-row" title={effectTitle(e, what)}>
          {kind && <span className="eff-kind">{KIND_LABEL[e.kind]}</span>}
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

/** はっきりしたものを上がる・下がるに分け、はっきりしないものはたたむ（kind: 種類の札を出すか） */
function EffectColumns({ model, kinds, what, up, down, noun, kind = true }: { model: EffectModel; kinds: (k: FeatureKind) => boolean; what: string; up: string; down: string; noun: string; kind?: boolean }) {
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
          <EffectList effects={sureUp} what={what} kind={kind} empty={`はっきりした${noun}はまだありません。`} />
        </div>
        <div>
          <h3>{down}</h3>
          <EffectList effects={sureDown} what={what} kind={kind} empty={`はっきりした${noun}はまだありません。`} />
        </div>
      </div>
      {unsure.length > 0 && (
        <details className="eff-more">
          <summary>まだはっきりしないが、差の大きいもの（{unsure.length} 件）</summary>
          <EffectList effects={unsure} what={what} kind={kind} empty="" />
        </details>
      )}
    </>
  );
}

// ---- まとめ ----

/** 目立つものの 1 行（種類・名前・ポイント） */
function HighlightEffect({ e, what }: { e: Effect; what: string }) {
  return (
    <li title={effectTitle(e, what)}>
      <span className="eff-kind">{KIND_LABEL[e.kind]}</span>
      <EffectName e={e} />
      <strong className={`trends-num ${e.delta >= 0 ? "eff-up" : "eff-down"}`}>{pts(e.delta)}</strong>
    </li>
  );
}

function HighlightBox({ title, more, onMore, empty, children }: { title: string; more: string; onMore: () => void; empty: string; children: ReactNode[] }) {
  return (
    <div className="trends-hl-box">
      <div className="trends-hl-head">
        <h3>{title}</h3>
        <button type="button" className="trends-link" onClick={onMore}>
          {more}で詳しく
        </button>
      </div>
      {children.length > 0 ? <ul className="trends-hl-list">{children}</ul> : <p className="muted eff-empty">{empty}</p>}
    </div>
  );
}

/** はっきり効いているものの上位と、棄却されやすい LoRA（詳しくは各タブ） */
function Highlights({ t, onTab }: { t: Trends; onTab: (id: TabId) => void }) {
  const ins = t.insight;
  const keep = ins.keep.effects.filter((e) => e.sure && e.kind !== "tag");
  const up = keep.filter((e) => e.delta > 0).sort((a, b) => b.delta - a.delta).slice(0, 3);
  const down = keep.filter((e) => e.delta < 0).sort((a, b) => a.delta - b.delta).slice(0, 3);
  const like = (ins.like?.effects ?? []).filter((e) => e.sure && e.delta > 0).sort((a, b) => b.delta - a.delta).slice(0, 3);
  const bad = t.compat.loras.filter((l) => l.bad).slice(0, 3);
  const few = ins.keep.effects.length === 0 ? "画像が 20 枚以上たまると見積もります。" : "はっきりしたものはまだありません。";
  return (
    <TrendCard id="trends-hl-title" title="目立つもの" lead="はっきり効いているものの上位と、気をつけたい LoRA です。">
      <div className="trends-hl">
        <HighlightBox title="残りやすくするもの" more="効き目" onMore={() => onTab("effects")} empty={few}>
          {up.map((e) => (
            <HighlightEffect key={`${e.kind}:${e.key}`} e={e} what="残る率" />
          ))}
        </HighlightBox>
        <HighlightBox title="崩れやすくするもの" more="効き目" onMore={() => onTab("effects")} empty={few}>
          {down.map((e) => (
            <HighlightEffect key={`${e.kind}:${e.key}`} e={e} what="残る率" />
          ))}
        </HighlightBox>
        <HighlightBox title="★が高くなりやすいもの" more="効き目" onMore={() => onTab("effects")} empty={ins.like ? "はっきりしたものはまだありません。" : `★を付けた画像が 20 枚以上たまると見積もります（いま ${t.rated} 枚）。`}>
          {like.map((e) => (
            <HighlightEffect key={`${e.kind}:${e.key}`} e={e} what="良い割合" />
          ))}
        </HighlightBox>
        <HighlightBox title="棄却されやすい LoRA" more="LoRA" onMore={() => onTab("lora")} empty="いまのところありません。">
          {[
            ...bad.map((l) => (
              <li key={l.key} title={`${l.name}: ${l.count} 枚のうち ${l.rejected} 枚を棄却`}>
                <span className="eff-kind">LoRA</span>
                <span className="eff-name">
                  <span className="eff-name-text">{l.name}</span>
                  <GenreChip name={l.key} />
                </span>
                <strong className="trends-num eff-down">棄却 {pct(l.rate)}</strong>
              </li>
            )),
            ...(t.compat.badPairs.length > 0
              ? [
                  <li key="pairs" className="trends-hl-note">
                    相性の悪い組み合わせが {t.compat.badPairs.length} 組あります
                  </li>,
                ]
              : []),
          ]}
        </HighlightBox>
      </div>
    </TrendCard>
  );
}

/** ★の高い画像に多い設定（焼成の画面へ入れられる） */
function Suggestion({ t, onUse }: { t: Trends; onUse: (preset: FirePreset) => void }) {
  const s = t.suggestion;
  const items: [string, string][] = s
    ? (
        [
          ["モデル", s.checkpoint && shortName(s.checkpoint)],
          ["サンプラー", s.sampler && `${s.sampler}${s.scheduler ? ` / ${s.scheduler}` : ""}`],
          ["ステップ数", s.steps !== null ? String(s.steps) : null],
          ["CFG", s.cfg !== null ? String(s.cfg) : null],
          ["大きさ", s.size && `${s.size[0]}×${s.size[1]}`],
        ] as [string, string | null][]
      ).filter((x): x is [string, string] => !!x[1])
    : [];
  return (
    <TrendCard
      id="trends-sug-title"
      title="★の高い画像に多い設定"
      aside={
        s && (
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
        )
      }
      lead={s ? "本文は変えずに、モデルとサンプリングの設定だけを焼成の画面に入れます。" : `★${t.threshold}以上の画像が 3 枚以上たまると、おすすめの設定とタグの傾向を出します（いま ${t.high} 枚）。窯出しで気に入った画像に★を付けてください。`}
    >
      {items.length > 0 && (
        <dl className="trends-sug">
          {items.map(([k, v]) => (
            <div key={k}>
              <dt>{k}</dt>
              <dd title={k === "モデル" ? (s?.checkpoint ?? undefined) : undefined}>{v}</dd>
            </div>
          ))}
        </dl>
      )}
    </TrendCard>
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
    <section className="card trends-card trends-llm" aria-labelledby="trends-llm-title" aria-busy={busy}>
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
          <p className="muted trends-lead">
            {when && `${when.getMonth() + 1}/${when.getDate()} ${String(when.getHours()).padStart(2, "0")}:${String(when.getMinutes()).padStart(2, "0")} に、ほかのタブの集計だけから書いたものです`}
            {mine.total !== trends.total ? `（そのあと枚数が ${mine.total} → ${trends.total} 枚に変わりました）` : ""}。LLM は数字を読み違えることがあるので、ほかのタブで確かめてください。
          </p>
          <details className="trends-how">
            <summary>LLM に渡した集計</summary>
            <pre className="trends-facts">{mine.summary.facts}</pre>
          </details>
        </>
      ) : (
        <p className="muted trends-lead">ほかのタブの集計（はっきり効いているもの・LoRA の強さ・日ごとの移り変わりなど）を、設定の LLM に読ませて、要点と次に試すことを書いてもらいます。押したときだけ動きます。焼成中（夜なべも）は使えません。</p>
      )}
      {error && <p className="error">{error}</p>}
    </section>
  );
}

// ---- LoRA ----

/** LoRA ごとの成績（trend の loras と compat の「棄却されやすい」を、ファイル名の幹で合わせる） */
interface LoraStat {
  raw: string;
  name: string;
  genre: string | null;
  count: number;
  kept: number;
  high: number;
  avg: number | null;
  bad: boolean;
}

type LoraSort = "reject" | "high" | "count";
const LORA_SORTS: { id: LoraSort; label: string; title: string }[] = [
  { id: "reject", label: "棄却が多い順", title: "棄却されやすいものを先に、棄却率の高い順" },
  { id: "high", label: "★が多い順", title: "★の高い画像の割合が高い順" },
  { id: "count", label: "使った順", title: "焼いた枚数の多い順" },
];
/** 最初に見せる LoRA の数（残りは「すべて見る」で） */
const LORA_ROWS = 12;

/** ジャンルで絞るときの値（undefined はすべて、"" はジャンルなし） */
type GenrePick = string | undefined;
const genreKey = (g: string | null) => g ?? "";

function LoraTab({ t, model, onView }: { t: Trends; model: string | null; onView?: ViewImages }) {
  const genreOf = useContext(GenreCtx);
  const [pick, setPick] = useState<GenrePick>(undefined);
  const [sort, setSort] = useState<LoraSort>("reject");
  const [all, setAll] = useState(false);
  // 画像を開いている LoRA（いくつでも開ける）
  const uid = useId();
  const [opened, setOpened] = useState<ReadonlySet<string>>(() => new Set());
  const toggle = (raw: string) =>
    setOpened((cur) => {
      const next = new Set(cur);
      if (next.has(raw)) next.delete(raw);
      else next.add(raw);
      return next;
    });
  const badBy = new Map(t.compat.loras.map((l) => [l.key, l]));
  const stats: LoraStat[] = t.loras.map((g) => {
    const c = badBy.get(stemKey(g.key));
    return { raw: g.key, name: c?.name ?? shortName(g.key), genre: genreOf(g.key), count: g.count, kept: g.fired, high: g.high, avg: g.avgRating, bad: c?.bad ?? false };
  });
  // ジャンルごと（延べ。同じジャンルの LoRA を 2 つ入れた画像は 2 回数える）
  const byGenre = new Map<string, { genre: string | null; loras: number; count: number; kept: number; high: number; bad: number }>();
  for (const s of stats) {
    const k = genreKey(s.genre);
    const a = byGenre.get(k) ?? { genre: s.genre, loras: 0, count: 0, kept: 0, high: 0, bad: 0 };
    a.loras += 1;
    a.count += s.count;
    a.kept += s.kept;
    a.high += s.high;
    a.bad += s.bad ? 1 : 0;
    byGenre.set(k, a);
  }
  const genres = [...byGenre.values()].sort((a, b) => compareGenres(a.genre, b.genre));
  const picked = pick === undefined ? null : genres.find((g) => genreKey(g.genre) === pick);
  const inPick = (g: string | null) => pick === undefined || genreKey(g) === pick;
  const order: Record<LoraSort, (a: LoraStat, b: LoraStat) => number> = {
    reject: (a, b) => Number(b.bad) - Number(a.bad) || a.kept / a.count - b.kept / b.count || b.count - a.count,
    high: (a, b) => b.high / b.count - a.high / a.count || b.count - a.count,
    count: (a, b) => b.count - a.count || b.high - a.high,
  };
  const rows = stats.filter((s) => inPick(s.genre)).sort(order[sort]);
  const shown = all ? rows : rows.slice(0, LORA_ROWS);
  const strengths = t.insight.strengths.filter((r) => inPick(genreOf(r.key)));
  const th = t.threshold;
  const c = t.compat;

  if (stats.length === 0) return <TrendCard id="trends-lora-none" title="LoRA" lead="LoRA を入れて焼いた画像はまだありません。" />;
  return (
    <>
      <TrendCard
        id="trends-genre-title"
        title="ジャンルごと"
        lead="LoRA を、焼成の画面と同じジャンル（手で決めたもの → 自動で決めたもの）ごとにまとめました。ジャンルを押すと、下の表と強さをそのジャンルだけにします。"
        how="枚数は延べです（そのジャンルの LoRA を入れて焼いた枚数の合計。同じジャンルの LoRA を 2 つ入れた画像は 2 回数えます）。ジャンルは、焼成の画面で LoRA を右クリックして変えられます。"
      >
        <table className="table trends-table">
          <thead>
            <tr>
              <th scope="col">ジャンル</th>
              <th scope="col" className="trends-r">LoRA</th>
              <th scope="col" className="trends-r">延べ枚数</th>
              <th scope="col">残る率</th>
              <th scope="col">★{th}以上</th>
              <th scope="col">棄却されやすい</th>
            </tr>
          </thead>
          <tbody>
            {genres.map((g) => {
              const k = genreKey(g.genre);
              const on = pick === k;
              return (
                <tr key={k} className={on ? "on" : undefined}>
                  <th scope="row">
                    <button type="button" className="trends-genre-pick" aria-pressed={on} onClick={() => setPick(on ? undefined : k)} title={on ? "絞り込みをやめる" : `「${genreLabel(g.genre)}」の LoRA だけにする`}>
                      <span className={`trends-genre${g.genre ? "" : " none"}`}>{genreLabel(g.genre)}</span>
                    </button>
                  </th>
                  <td className="trends-r trends-num">{g.loras}</td>
                  <td className="trends-r trends-num">{num(g.count)}</td>
                  <td>
                    <Meter value={g.kept / g.count}>{ratio(g.kept, g.count)}</Meter>
                  </td>
                  <td>
                    <Meter value={g.high / g.count} tone="star">
                      {ratio(g.high, g.count)}
                    </Meter>
                  </td>
                  <td className="trends-num">{g.bad > 0 ? <strong className="eff-down">{g.bad} 個</strong> : <span className="muted">—</span>}</td>
                </tr>
              );
            })}
          </tbody>
        </table>
      </TrendCard>

      <TrendCard
        id="trends-lora-title"
        title="LoRA ごとの成績"
        aside={
          <div className="trends-card-tools">
            {picked && (
              <button type="button" className="chip trends-filter" onClick={() => setPick(undefined)} title="ジャンルの絞り込みをやめる">
                {genreLabel(picked.genre)} だけ ✕
              </button>
            )}
            <div className="segmented trends-sort" role="group" aria-label="並べ方">
              {LORA_SORTS.map((s) => (
                <button key={s.id} type="button" aria-pressed={sort === s.id} title={s.title} onClick={() => setSort(s.id)}>
                  {s.label}
                </button>
              ))}
            </div>
          </div>
        }
        lead={`その LoRA を入れて焼いた画像の、そのままの割合です（ほかの要素の影響は分けていません）。全体の棄却率は ${pct(c.baseRate)}（${num(c.total)} 枚中 ${num(c.rejected)} 枚）。LoRA の名前を押すと、その LoRA で焼いた画像を★ごとに並べます。`}
        how="棄却は、ひび割れ・素焼きになった画像です。5 枚以上焼いて、棄却率が半分以上かつ全体より 20 ポイント以上高いものを「棄却されやすい」としています。ほかの要素の影響を分けた見積もりは「効き目」のタブにあります。名前を押して並べる画像は、表の枚数と同じものから、画像のファイルを消したものを除いたものです（ほかの LoRA と一緒に入れた画像も入ります）。"
      >
        <table className="table trends-table">
          <thead>
            <tr>
              <th scope="col">LoRA</th>
              <th scope="col" className="trends-r">枚数</th>
              <th scope="col">棄却</th>
              <th scope="col">★{th}以上</th>
              <th scope="col" className="trends-r">平均★</th>
            </tr>
          </thead>
          <tbody>
            {shown.map((s, i) => {
              const rej = s.count - s.kept;
              const open = opened.has(s.raw);
              const shotsId = `${uid}-shots-${i}`;
              return (
                <Fragment key={s.raw}>
                <tr className={[s.bad ? "bad" : "", open ? "open" : ""].filter(Boolean).join(" ") || undefined}>
                  <th scope="row">
                    <button
                      type="button"
                      className="trends-lora-open"
                      aria-expanded={open}
                      aria-controls={open ? shotsId : undefined}
                      title={`${s.raw}\n${open ? "押すと、画像をたたみます" : "押すと、この LoRA で焼いた画像を★ごとに並べます"}`}
                      onClick={() => toggle(s.raw)}
                    >
                      <Icon name="chevron" size={16} className="trends-lora-chev" />
                      <span className="eff-name">
                        <span className="eff-name-text">{s.name}</span>
                        <GenreChip name={s.raw} />
                      </span>
                    </button>
                  </th>
                  <td className="trends-r trends-num">{num(s.count)}</td>
                  <td>
                    <Meter value={rej / s.count} tone={s.bad ? "bad" : "ash"}>
                      {ratio(rej, s.count)}
                      <span className="muted">（{rej} 枚）</span>
                      {s.bad && <strong className="compat-flag">棄却されやすい</strong>}
                    </Meter>
                  </td>
                  <td>
                    <Meter value={s.high / s.count} tone="star">
                      {ratio(s.high, s.count)}
                      <span className="muted">（{s.high} 枚）</span>
                    </Meter>
                  </td>
                  <td className="trends-r trends-num">{s.avg !== null ? `★${s.avg.toFixed(1)}` : <span className="muted">—</span>}</td>
                </tr>
                {open && (
                  <tr className="trends-shots-row">
                    <td colSpan={5} id={shotsId}>
                      <LoraShotsView lora={s.raw} name={s.name} model={model} onView={onView} />
                    </td>
                  </tr>
                )}
                </Fragment>
              );
            })}
          </tbody>
        </table>
        {rows.length === 0 && <p className="muted eff-empty">このジャンルの LoRA はありません。</p>}
        {rows.length > LORA_ROWS && (
          <div>
            <button type="button" className="btn small" onClick={() => setAll((v) => !v)} aria-expanded={all}>
              {all ? "上位だけにする" : `すべて見る（${rows.length} 件）`}
            </button>
          </div>
        )}
      </TrendCard>

      {t.insight.strengths.length > 0 && (
        <TrendCard
          id="trends-str-title"
          title="LoRA の強さごとの残る率"
          aside={picked && <span className="muted">{genreLabel(picked.genre)}だけ</span>}
          lead="夜なべで強さを変えて焼いた LoRA の、強さごとの残った割合です。"
          how="ふだんの焼成は強さを記録していないので入りません。いちばん残りやすい強さと残りにくい強さの 90% の幅が重ならないときだけ「残りやすい」と出します。"
        >
          {strengths.length > 0 ? <StrengthRows rows={strengths} /> : <p className="muted eff-empty">このジャンルの LoRA はありません。</p>}
        </TrendCard>
      )}

      <BadPairs compat={c} />
    </>
  );
}

// ---- LoRA で焼いた画像を★ごとに（2026-11-20） ----

/** ★ごとの段の名前（6 = 神、1〜5 = ★、0 = ★なし、-1 = 棄却） */
const SHOT_STARS: Record<number, { label: string; title: string }> = {
  6: { label: "神", title: "神を付けた画像" },
  5: { label: "★5", title: "★5 を付けた画像" },
  4: { label: "★4", title: "★4 を付けた画像" },
  3: { label: "★3", title: "★3 を付けた画像" },
  2: { label: "★2", title: "★2 を付けた画像" },
  1: { label: "★1", title: "★1 を付けた画像" },
  0: { label: "★なし", title: "★をまだ付けていない焼き上がり" },
  [-1]: { label: "棄却", title: "ひび割れ・素焼きになった画像（★を付けたものは、その★の段に並べます）" },
};
/** はじめに★ごとに並べる枚数と、「もっと見る」で足す枚数 */
const SHOTS_FIRST = 30;
const SHOTS_MORE = 60;

function LoraShotsView({ lora, name, model, onView }: { lora: string; name: string; model: string | null; onView?: ViewImages }) {
  const [data, setData] = useState<LoraShots | null>(null);
  const [error, setError] = useState<string | null>(null);
  const [loadingStar, setLoadingStar] = useState<number | null>(null);
  // ビュワーを閉じたら読み直す（★を付け直した画像は、新しい★の段へ）。「もっと見る」で読んだ枚数までは読み直す
  const [nonce, setNonce] = useState(0);
  const want = useRef(SHOTS_FIRST);
  useEffect(() => {
    let alive = true;
    api
      .loraShots(lora, model, null, 0, want.current)
      .then((d) => {
        if (!alive) return;
        setData(d);
        setError(null);
      })
      .catch((e) => alive && setError(String(e)));
    return () => {
      alive = false;
    };
  }, [lora, model, nonce]);
  const reload = () => setNonce((n) => n + 1);

  async function loadMore(row: LoraShotRow) {
    setLoadingStar(row.star);
    try {
      const d = await api.loraShots(lora, model, row.star, row.images.length, SHOTS_MORE);
      const got = d.rows[0];
      if (got) want.current = Math.max(want.current, row.images.length + got.images.length);
      setData((cur) =>
        cur && {
          ...cur,
          rows: cur.rows.map((r) => {
            if (r.star !== row.star || !got) return r;
            const have = new Set(r.images.map((x) => x.id));
            return { ...r, count: got.count, images: [...r.images, ...got.images.filter((x) => !have.has(x.id))] };
          }),
        },
      );
    } catch (e) {
      toast(`画像を読めませんでした: ${String(e)}`, "bad");
    } finally {
      setLoadingStar(null);
    }
  }

  const view = (row: LoraShotRow, img: ImageRecord) => onView?.(row.images, img.id, reload);
  const shotMenu = (e: ReactMouseEvent, row: LoraShotRow, img: ImageRecord) => {
    const items: MenuItem[] = [
      { label: "ビュワーで見る", onSelect: () => view(row, img), disabled: !onView },
      { label: "プロンプトをコピー", onSelect: () => copyText(img.positive, "プロンプト"), disabled: !img.positive },
      "separator",
      {
        label: "エクスプローラーで場所を開く",
        onSelect: () => void revealItemInDir(img.upscaled ?? img.path).catch((err) => toast(`エクスプローラーで開けませんでした: ${String(err)}`, "bad")),
      },
    ];
    openMenu(e, items);
  };

  if (error) return <p className="error trends-shots-note">{error}</p>;
  if (!data) return <p className="muted trends-shots-note">画像を読んでいます…</p>;
  if (data.rows.length === 0)
    return (
      <p className="muted trends-shots-note">
        {data.missing > 0 ? `この LoRA で焼いた画像は、ファイルを消したもの（${data.missing} 枚）だけです。` : "この LoRA で焼いた画像はありません。"}
      </p>
    );
  return (
    <div className="trends-shots" role="group" aria-label={`「${name}」で焼いた画像（★ごと）`}>
      {data.rows.map((row) => {
        const meta = SHOT_STARS[row.star] ?? { label: `★${row.star}`, title: "" };
        const tone = row.star >= 6 ? " god" : row.star > 0 ? " star" : row.star < 0 ? " ash" : "";
        return (
          <div key={row.star} className="trends-shot-row">
            <div className="trends-shot-head" title={meta.title}>
              <span className={`trends-shot-star${tone}`}>{meta.label}</span>
              <span className="trends-shot-count trends-num">{row.count} 枚</span>
            </div>
            <ul className="trends-shot-strip" aria-label={`${meta.label}（${row.count} 枚）`}>
              {row.images.map((img) => (
                <li key={img.id}>
                  <button
                    type="button"
                    className="trends-shot"
                    style={{ aspectRatio: img.width > 0 && img.height > 0 ? `${img.width} / ${img.height}` : "3 / 4" }}
                    title={`${meta.label}・${fmtShot(img.createdAt)}\n押すとビュワーで開きます（右クリックでほかの操作）`}
                    aria-label={`${meta.label}・${fmtShot(img.createdAt)} の画像をビュワーで開く`}
                    onClick={() => view(row, img)}
                    onContextMenu={(e) => shotMenu(e, row, img)}
                  >
                    {/* 縮小版を出す（作れなければ元の画像） */}
                    <img
                      src={thumbUrl(img.path)}
                      alt=""
                      loading="lazy"
                      decoding="async"
                      draggable={false}
                      onError={(e) => {
                        const el = e.currentTarget;
                        const full = fileUrl(img.path);
                        if (el.src !== full) el.src = full;
                      }}
                    />
                  </button>
                </li>
              ))}
              {row.images.length < row.count && (
                <li>
                  <button type="button" className="trends-shot-more" onClick={() => void loadMore(row)} disabled={loadingStar === row.star}>
                    {loadingStar === row.star ? (
                      "読んでいます…"
                    ) : (
                      <>
                        もっと見る
                        <span className="trends-shot-rest">あと {row.count - row.images.length} 枚</span>
                      </>
                    )}
                  </button>
                </li>
              )}
            </ul>
          </div>
        );
      })}
      {data.missing > 0 && <p className="muted trends-shots-note">画像のファイルを消した {data.missing} 枚は並べていません（表の枚数には入っています）。</p>}
    </div>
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
            <span className="eff-name str-name" title={r.key}>
              <span className="eff-name-text">{r.name}</span>
              <GenreChip name={r.key} />
            </span>
            <span className="str-cells">
              {r.cells.map((c) => (
                <span key={c.strength} className={`str-cell${r.clear && c.strength === r.best ? " best" : ""}`} title={`強さ ${c.strength}: ${c.count} 枚のうち ${c.kept} 枚が残った（★を付けた ${c.rated}・★の高い ${c.high}）`}>
                  <span className="str-s">{c.strength}</span>
                  <span className="trends-meter-bar accent" aria-hidden="true">
                    <span style={{ width: `${(c.kept / c.count) * 100}%` }} />
                  </span>
                  <span className="muted trends-num">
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
          <button type="button" className="btn small" onClick={() => setAll((v) => !v)} aria-expanded={all}>
            {all ? "上位だけにする" : `すべて見る（${rows.length} 件）`}
          </button>
        </div>
      )}
    </>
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

/** いっしょに使うと棄却されやすい組み合わせ（LoRA どうし・モデルと LoRA）。LoRA にはジャンルを添える */
function BadPairs({ compat }: { compat: Trends["compat"] }) {
  return (
    <TrendCard
      id="trends-pair-title"
      title="相性の悪い組み合わせ"
      lead="いっしょに使うと棄却されやすい組み合わせです。焼成の画面（夜なべも）でこの組み合わせを選ぶと、注意を出します。"
      how="いっしょに 4 枚以上焼いて、棄却率が半分以上、しかも別々に使ったときより 25 ポイント以上高い組み合わせです。"
    >
      {compat.badPairs.length === 0 ? (
        <p className="muted eff-empty">いまのところ見つかっていません。{compat.total < 30 ? "焼いた枚数が増えると見つけやすくなります。" : ""}</p>
      ) : (
        <ul className="compat-pairs">
          {compat.badPairs.map((p) => (
            <li key={`${p.kind}:${p.aKey}:${p.bKey}`}>
              <span className="compat-pair-name" title={pairTitle(p)}>
                <span className="compat-pair-kind">{p.kind === "model" ? "モデル" : "LoRA"}</span>
                <span className="compat-pair-item">{p.a}</span>
                {p.kind === "lora" && <GenreChip name={p.aKey} />}
                <span className="compat-pair-x">×</span>
                <span className="compat-pair-kind">LoRA</span>
                <span className="compat-pair-item">{p.b}</span>
                <GenreChip name={p.bKey} />
              </span>
              <span className="compat-pair-rate">
                いっしょだと棄却 <strong>{pct(p.rate)}</strong>（{p.rejected} / {p.count} 枚）
              </span>
              <span className="muted">{pairAlone(p)}</span>
            </li>
          ))}
        </ul>
      )}
    </TrendCard>
  );
}

// ---- 設定 ----

/** 設定ごとの数（★の高い画像の割合・残る率・平均★） */
function GroupTable({ id, title, groups, threshold }: { id: string; title: string; groups: TrendGroup[]; threshold: number }) {
  if (groups.length === 0) return null;
  return (
    <TrendCard id={id} title={title}>
      <table className="table trends-table">
        <thead>
          <tr>
            <th scope="col">
              <span className="visually-hidden">{title}</span>
            </th>
            <th scope="col" className="trends-r">枚数</th>
            <th scope="col">★{threshold}以上</th>
            <th scope="col" className="trends-r">残る率</th>
            <th scope="col" className="trends-r">平均★</th>
          </tr>
        </thead>
        <tbody>
          {groups.slice(0, 8).map((g) => (
            <tr key={g.key}>
              <th scope="row" className="trends-group-name" title={g.key}>
                {g.key}
              </th>
              <td className="trends-r trends-num">{num(g.count)}</td>
              <td>
                <Meter value={g.high / g.count} tone="star">
                  {ratio(g.high, g.count)}
                  <span className="muted">（{g.high} 枚）</span>
                </Meter>
              </td>
              <td className="trends-r trends-num">{ratio(g.fired, g.count)}</td>
              <td className="trends-r trends-num">{g.avgRating !== null ? `★${g.avgRating.toFixed(1)}` : <span className="muted">—</span>}</td>
            </tr>
          ))}
        </tbody>
      </table>
    </TrendCard>
  );
}

function SettingsTab({ t }: { t: Trends }) {
  const groups = t.checkpoints.length + t.samplers.length + t.stepGroups.length + t.cfgGroups.length + t.sizes.length;
  if (groups === 0 && t.steps.highMedian === null && t.cfg.highMedian === null)
    return <TrendCard id="trends-set-none" title="設定" lead="焼いた画像がたまると、モデル・サンプラー・ステップ数・CFG・解像度ごとの★と残る率を出します。" />;
  return (
    <>
      <p className="trends-lead trends-tab-lead">
        全体と比べて★{t.threshold}以上の画像に多いものを、設定ごとに数えています（そのままの割合）。偶然の偏りもあるので、枚数とあわせて見てください。
      </p>
      {(t.steps.highMedian !== null || t.cfg.highMedian !== null) && (
        <TrendCard id="trends-stepcfg-title" title="ステップ数と CFG">
          <table className="table trends-table">
            <thead>
              <tr>
                <th scope="col">
                  <span className="visually-hidden">項目</span>
                </th>
                <th scope="col" className="trends-r">★の高い画像（中央値）</th>
                <th scope="col" className="trends-r">その範囲</th>
                <th scope="col" className="trends-r">全体（中央値）</th>
              </tr>
            </thead>
            <tbody>
              {(
                [
                  ["ステップ数", t.steps],
                  ["CFG", t.cfg],
                ] as const
              ).map(([label, st]) => (
                <tr key={label}>
                  <th scope="row">{label}</th>
                  <td className="trends-r trends-num">{fmt(st.highMedian)}</td>
                  <td className="trends-r trends-num">
                    {fmt(st.highMin)}〜{fmt(st.highMax)}
                  </td>
                  <td className="trends-r trends-num">{fmt(st.allMedian)}</td>
                </tr>
              ))}
            </tbody>
          </table>
        </TrendCard>
      )}
      <div className="trends-grid">
        {!t.model && <GroupTable id="trends-g-model" title="モデル" groups={t.checkpoints} threshold={t.threshold} />}
        <GroupTable id="trends-g-sampler" title="サンプラー" groups={t.samplers} threshold={t.threshold} />
        <GroupTable id="trends-g-steps" title="ステップ数" groups={t.stepGroups} threshold={t.threshold} />
        <GroupTable id="trends-g-cfg" title="CFG" groups={t.cfgGroups} threshold={t.threshold} />
        <GroupTable id="trends-g-size" title="解像度" groups={t.sizes} threshold={t.threshold} />
      </div>
    </>
  );
}

// ---- 移り変わり ----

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
    <table className="table trends-table trends-periods">
      <caption className="visually-hidden">{caption}</caption>
      <thead>
        <tr>
          <th scope="col">{caption}</th>
          <th scope="col" className="trends-r">枚数</th>
          <th scope="col">残る率</th>
          <th scope="col" className="trends-r">★を付けた</th>
          <th scope="col" className="trends-r">★{threshold}以上</th>
        </tr>
      </thead>
      <tbody>
        {rows.map((p) => (
          <tr key={p.key}>
            <th scope="row">{label(p)}</th>
            <td className="trends-r trends-num">
              {p.count}
              {p.nights > 0 && p.nights < p.count && <span className="muted">（夜なべ {p.nights}）</span>}
              {p.nights > 0 && p.nights === p.count && <span className="muted">（夜なべ）</span>}
            </td>
            <td>
              <Meter value={p.kept / Math.max(1, p.count)}>{ratio(p.kept, p.count)}</Meter>
            </td>
            <td className="trends-r trends-num">{p.rated}</td>
            <td className="trends-r trends-num">{p.high}</td>
          </tr>
        ))}
      </tbody>
    </table>
  );
}

// ---- 画面 ----

const TABS = [
  { id: "summary", label: "まとめ" },
  { id: "effects", label: "効き目" },
  { id: "lora", label: "LoRA" },
  { id: "words", label: "言葉" },
  { id: "settings", label: "設定" },
  { id: "time", label: "移り変わり" },
] as const;
type TabId = (typeof TABS)[number]["id"];
const isTab = (v: unknown): v is TabId => TABS.some((x) => x.id === v);

/** 頭の数の札（ラベル・値・補足） */
function Kpi({ label, value, sub }: { label: string; value: string; sub?: string }) {
  return (
    <div className="trends-kpi">
      <span className="trends-kpi-label">{label}</span>
      <strong className="trends-kpi-value">{value}</strong>
      {sub && <span className="trends-kpi-sub">{sub}</span>}
    </div>
  );
}

export function TrendsPanel({ onUse, onView }: { onUse: (preset: FirePreset) => void; onView?: ViewImages }) {
  const [threshold, setThreshold] = useState(4);
  const [model, setModel] = useState<string | null>(() => load<string>(MODEL_KEY));
  const [tab, setTabState] = useState<TabId>(() => {
    const v = load<string>(TAB_KEY);
    return isTab(v) ? v : "summary";
  });
  const [trends, setTrends] = useState<Trends | null>(null);
  const [loading, setLoading] = useState(true);
  const [error, setError] = useState<string | null>(null);
  const genreOf = useGenreOf();
  const setTab = (id: TabId) => {
    setTabState(id);
    save(TAB_KEY, id);
  };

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
  const t = trends;
  const ins = t.insight;
  const models = t.models.filter((g) => g.key !== "（不明）");
  const allCount = t.models.reduce((a, g) => a + g.count, 0);
  const rejected = t.total - t.kept;
  const notTag = (k: FeatureKind) => k !== "tag";
  const isTagKind = (k: FeatureKind) => k === "tag";

  // タブは ← → でも移る（WAI-ARIA のタブと同じ）
  const onTabKey = (e: ReactKeyboardEvent) => {
    if (e.key !== "ArrowRight" && e.key !== "ArrowLeft" && e.key !== "Home" && e.key !== "End") return;
    e.preventDefault();
    const i = TABS.findIndex((x) => x.id === tab);
    const n = e.key === "Home" ? 0 : e.key === "End" ? TABS.length - 1 : (i + (e.key === "ArrowRight" ? 1 : -1) + TABS.length) % TABS.length;
    setTab(TABS[n].id);
    (e.currentTarget.querySelectorAll<HTMLElement>("[role=tab]")[n] ?? null)?.focus();
  };

  let body: ReactNode;
  if (tab === "summary") {
    body = (
      <>
        <Highlights t={t} onTab={setTab} />
        <Suggestion t={t} onUse={onUse} />
        <LlmSummary key={`${t.model}:${t.threshold}`} trends={t} />
      </>
    );
  } else if (tab === "effects") {
    body = (
      <>
        <TrendCard
          id="eff-keep-title"
          title="残りやすさに効いているもの"
          lead={`ほかの要素の影響を分けて見積もった、残る率の上がり下がりです（全体 ${pct(ins.keep.baseRate)}・${num(ins.keep.rows)} 枚から何ポイント）。`}
          how="いっしょに使ったほかの要素（モデル・LoRA・強さ・サンプラー・ステップ数・CFG・解像度・言葉）の影響を分けて見積もっています。かっこは 90% の幅で、幅が 0 をまたがない「はっきり」したものを並べます。因果までは分かりません。言葉は「言葉」のタブに出します。"
        >
          {ins.keep.effects.length === 0 ? (
            <p className="muted eff-empty">画像が 20 枚以上たまると見積もります。</p>
          ) : (
            <EffectColumns model={ins.keep} kinds={notTag} what="残る率" up="残りやすくするもの" down="崩れやすく（棄却されやすく）するもの" noun="もの" />
          )}
        </TrendCard>
        <TrendCard
          id="eff-like-title"
          title="★の高さに効いているもの"
          lead={
            ins.like
              ? `★を付けた ${num(ins.like.rows)} 枚だけで、★${t.threshold}以上を「良い」として見積もったものです（良い割合は全体で ${pct(ins.like.baseRate)}）。`
              : `★を付けた画像が 20 枚以上（★${t.threshold}以上とそれより下の両方）たまると見積もります（いま ${t.rated} 枚）。`
          }
          how={ins.like ? `★${t.threshold}以上を良い・★${t.threshold - 1}を半分・それより下を悪いとして、上と同じように見積もります。★を付けた枚数が少ないうちは、はっきりしたものは出にくくなります。` : undefined}
        >
          {ins.like && <EffectColumns model={ins.like} kinds={() => true} what="良い割合" up="★が高くなりやすいもの" down="★が低くなりやすいもの" noun="もの" />}
        </TrendCard>
      </>
    );
  } else if (tab === "lora") {
    body = <LoraTab t={t} model={model} onView={onView} />;
  } else if (tab === "words") {
    body = (
      <>
        <TrendCard
          id="eff-tag-title"
          title="崩れやすい言葉・残りやすい言葉"
          lead="本文の言葉（タグ）ごとの、残る率の上がり下がりです（「効き目」と同じ見積もり）。"
          how="品質タグは使わず、LoRA のトリガー語は LoRA にまとめています。9 割以上の画像に入れている言葉と、1girl・solo・1boy など何人描くかの言葉は出しません。人物の絵はそもそも崩れやすいので、人数の言葉が崩れやすく見えてしまうためです。"
        >
          {ins.keep.effects.length === 0 ? (
            <p className="muted eff-empty">画像が 20 枚以上たまると見積もります。</p>
          ) : (
            <EffectColumns model={ins.keep} kinds={isTagKind} what="残る率" up="残りやすい言葉" down="崩れやすい言葉" noun="言葉" kind={false} />
          )}
        </TrendCard>
        <TrendCard
          id="trends-tags-title"
          title="★の高い画像によく出るタグ"
          lead={t.likedTags.length > 0 ? "×の数字は、全体に比べて何倍よく出るかです。本文に入れたタグから数えています。" : `★${t.threshold}以上の画像が 3 枚以上たまると出します（いま ${t.high} 枚）。`}
        >
          {t.likedTags.length > 0 && (
            <div className="trends-tags">
              {t.likedTags.map((x) => (
                <span key={x.tag} className="chip" title={`★の高い画像 ${x.high} 枚 / 全体 ${x.all} 枚`}>
                  {x.tag}
                  <strong className="trends-num">×{x.lift.toFixed(1)}</strong>
                </span>
              ))}
            </div>
          )}
        </TrendCard>
      </>
    );
  } else if (tab === "settings") {
    body = <SettingsTab t={t} />;
  } else {
    body =
      ins.days.length === 0 ? (
        <TrendCard id="trends-days-title" title="移り変わり" lead="焼いた画像がたまると、日ごと・夜なべの回ごとの残る率と★を出します。" />
      ) : (
        <div className="trends-grid wide">
          <TrendCard id="trends-days-title" title="日ごと" lead="直近 14 日です。">
            <PeriodTable rows={ins.days.slice(-14)} label={dayLabel} threshold={t.threshold} caption="日" />
          </TrendCard>
          {ins.nights.length > 0 && (
            <TrendCard id="trends-nights-title" title="夜なべの回ごと" lead="直近 12 回です。">
              <PeriodTable rows={ins.nights.slice(-12)} label={nightLabel} threshold={t.threshold} caption="始めた日時" />
            </TrendCard>
          )}
        </div>
      );
  }

  return (
    <GenreCtx.Provider value={genreOf}>
      <div className="trends" aria-busy={loading}>
        <section className="card trends-head" aria-labelledby="trends-title">
          <div className="trends-controls">
            <h2 id="trends-title">全体</h2>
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
          <div className="trends-kpis">
            <Kpi label={t.model ? `「${shortName(t.model)}」の画像` : "数えた画像"} value={`${num(t.total)} 枚`} sub={t.unseen > 0 ? `まだ見ていない夜なべの ${num(t.unseen)} 枚は除く` : undefined} />
            <Kpi label="残る率" value={ratio(t.kept, t.total)} sub={`残した ${num(t.kept)} 枚`} />
            <Kpi label="棄却" value={`${num(rejected)} 枚`} sub={`ひび割れ・素焼き ${ratio(rejected, t.total)}`} />
            <Kpi label="★を付けた" value={`${num(t.rated)} 枚`} sub={`数えた画像の ${ratio(t.rated, t.total)}`} />
            <Kpi label={`★${t.threshold}以上`} value={`${num(t.high)} 枚`} sub={`★を付けた画像の ${ratio(t.high, t.rated)}`} />
          </div>
          <details className="trends-how">
            <summary>数え方</summary>
            <p>
              棄却（ひび割れ・素焼き）は★1 と同じ「悪い」として数えます（画像の★は変えません）。まだ見ていない夜なべの、★のない焼き上がり（★も棄却もしていない回）は数えません。モデルを選ぶと、そのモデルの画像だけで数えます（モデルによって良い設定が違うため）。LoRA には、焼成の画面と同じジャンルを添えています。
            </p>
          </details>
        </section>

        <div className="segmented trends-tabs" role="tablist" aria-label="分析の見方" onKeyDown={onTabKey}>
          {TABS.map((x) => (
            <button
              key={x.id}
              type="button"
              role="tab"
              id={`trends-tab-${x.id}`}
              aria-selected={tab === x.id}
              aria-controls="trends-panel"
              tabIndex={tab === x.id ? 0 : -1}
              onClick={() => setTab(x.id)}
            >
              {x.label}
            </button>
          ))}
        </div>

        <div id="trends-panel" className="trends-panel" role="tabpanel" aria-labelledby={`trends-tab-${tab}`}>
          {body}
        </div>
      </div>
    </GenreCtx.Provider>
  );
}
