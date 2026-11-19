// 窯出しの「夜なべ」: 寝ている間に焼いた組み合わせを朝に見る。
// - チェックする: 1 枚ずつ大きく出し、1〜5 のキー（またはボタン）で★を付けると次へ進む。0 で★を外す、← → で前後。
//   A（または「飽きた」）は、似た画像が続いて見飽きたときの印。★を付けずに次へ進み、良い・悪いには数えず、次の夜なべでその要素を少し選びにくくする。
//   ★の理由（キャラが似ていない・破綻など）の札も付けられ、結果に要素ごとの数を出す（images.marks。2026-11-19）
//   「おすすめ順」なら、★を付けると分かることが多い順（まだ見込みの幅が広い LoRA・強さ・言葉を含む画像から。explore::rating_order）
// - 結果: ★から、良かった組み合わせ・LoRA・強さ・言葉を見込みの高い順に並べる。「この組み合わせで焼く」で焼成の画面へ
// 数え方は kiln-core の explore.rs（良い: ★4 以上、悪い: ★2 以下とひび割れ、★3 は半分ずつ。見た夜なべの★のない焼き上がりは★3 と同じ）。
import { useCallback, useEffect, useMemo, useState } from "react";
import { openMenu, toast } from "./Overlay";
import { Icon } from "./icons";
import { useFitHeight } from "../lib/useFitHeight";
import { BORED, EXPLORE_MARKS, GOD, starText } from "./OutDetail";

export { BORED, EXPLORE_MARKS };
import { api, fileUrl, type Combo, type ExploreBase, type ExploreImage, type ExploreRun, type ExploreStats, type FactorStat, type FirePreset } from "../lib/api";

const shortName = (n: string) => n.split(/[\\/]/).pop()?.replace(/\.safetensors$/i, "") ?? n;
const fmtDate = (sec: number) => {
  const d = new Date(sec * 1000);
  return `${d.getMonth() + 1}/${d.getDate()} ${String(d.getHours()).padStart(2, "0")}:${String(d.getMinutes()).padStart(2, "0")}`;
};

function ComboChips({ combo }: { combo: Combo }) {
  return (
    <span className="exr-chips">
      {combo.loras.length === 0 && <span className="chip">LoRA なし</span>}
      {combo.loras.map((l) => (
        <span key={l.name} className="chip exr-chip-lora" title={l.name}>
          {shortName(l.name)} <strong>{l.strength}</strong>
        </span>
      ))}
      {combo.words.map(([g, w]) => (
        <span key={g} className="chip exr-chip-word" title={g}>
          {g}: {w}
        </span>
      ))}
    </span>
  );
}

function Stars({ value, onRate }: { value: number; onRate: (r: number) => void }) {
  return (
    <span className="exr-stars" role="group" aria-label="★">
      {[1, 2, 3, 4, 5].map((n) => (
        <button key={n} type="button" className={`exr-star${n <= value ? " on" : ""}`} aria-label={`★${n}`} aria-pressed={n === value} onClick={() => onRate(n === value ? 0 : n)} title={`★${n}（キーの ${n}）`}>
          ★
        </button>
      ))}
      <button type="button" className={`exr-star exr-god${value >= GOD ? " on" : ""}`} aria-label="神" aria-pressed={value >= GOD} onClick={() => onRate(value >= GOD ? 0 : GOD)} title="神: ★5 を超えるとっておき（キーの 6）。夜なべでは★5 の 2 倍「良い」に数えます">
        神
      </button>
    </span>
  );
}

/** 「飽きた」の印（kiln-core の explore::BORED と同じ） */

function StatRow({ s, label }: { s: FactorStat; label: string }) {
  const lo = Math.round(s.lo * 100);
  const hi = Math.round(s.hi * 100);
  return (
    <div className="exr-stat" title={`${s.key}（見込み ${Math.round(s.score * 100)}%、90% の幅 ${lo}〜${hi}%）`}>
      <span className="exr-stat-name">{label}</span>
      <span className="exr-bar" aria-hidden="true">
        <span style={{ width: `${Math.round(s.score * 100)}%` }} />
        <span className="exr-range" style={{ left: `${lo}%`, width: `${Math.max(1, hi - lo)}%` }} />
      </span>
      <span className="exr-stat-num">
        {Math.round(s.score * 100)}%
        <span className="muted">
          <span className="exr-nb">（{lo}〜{hi}%）</span>
          {s.avgRating != null && <span className="exr-nb">★{s.avgRating.toFixed(1)}・</span>}
          <span className="exr-nb">
            ★{s.rated} / {s.images} 枚
          </span>
          {s.cracked > 0 && <span className="exr-nb">・ひび割れ {s.cracked}</span>}
          {s.bored > 0 && <span className="exr-nb">・飽きた {s.bored}</span>}
          {s.marks
            .filter(([m]) => m !== BORED)
            .slice(0, 3)
            .map(([m, n]) => (
              <span key={m} className="exr-nb exr-mark-count">
                ・{m} {n}
              </span>
            ))}
        </span>
      </span>
    </div>
  );
}

/** チェックする順（この PC の WebView に覚える。読めなくても動く） */
const ORDER_KEY = "kiln.explore.order";
function loadOrder(): "smart" | "time" {
  try {
    return localStorage.getItem(ORDER_KEY) === "time" ? "time" : "smart";
  } catch {
    return "smart";
  }
}
/** おすすめの最初の何枚に★を付けるとよいか */
const FIRST = 20;

const KIND_TITLE: Record<"lora" | "strength" | "word", string> = { lora: "LoRA", strength: "LoRA と強さ", word: "言葉" };

export function ExploreReview({ onUse, active }: { onUse: (preset: FirePreset) => void; active: boolean }) {
  const [runs, setRuns] = useState<ExploreRun[] | null>(null);
  // null は「すべての夜なべ」
  const [runId, setRunId] = useState<number | null | undefined>(undefined);
  const [view, setView] = useState<"check" | "result">("check");
  const [images, setImages] = useState<ExploreImage[]>([]);
  const [onlyUnrated, setOnlyUnrated] = useState(true);
  const [showCracked, setShowCracked] = useState(false);
  // おすすめ順（★を付けると分かることが多い順）か、焼いた順か
  const [order, setOrder] = useState<"smart" | "time">(loadOrder);
  const [smartIds, setSmartIds] = useState<number[] | null>(null);
  const [queue, setQueue] = useState<ExploreImage[]>([]);
  const [index, setIndex] = useState(0);
  const [stats, setStats] = useState<ExploreStats | null>(null);
  // この画面で付けた★（画像 id → ★）
  const [ratings, setRatings] = useState<Record<number, number>>({});
  // この画面で付けた印（画像 id → 印）
  const [marks, setMarksState] = useState<Record<number, string[]>>({});
  const [error, setError] = useState<string | null>(null);

  const loadRuns = useCallback(() => {
    api
      .exploreRuns()
      .then((r) => {
        setRuns(r);
        setRunId((cur) => (cur === undefined ? (r[0]?.runId ?? null) : cur));
      })
      .catch((e) => setError(String(e)));
  }, []);
  useEffect(() => {
    if (active) loadRuns();
  }, [active, loadRuns]);

  useEffect(() => {
    if (runId === undefined) return;
    api
      .exploreImages(runId)
      .then((l) => {
        setRatings({});
        setMarksState({});
        setImages(l);
      })
      .catch((e) => setError(String(e)));
  }, [runId]);
  // おすすめ順は、画像を読み込んだときに裏で並べてもらう（★を付けても並べ直さない）
  useEffect(() => {
    if (runId === undefined || order !== "smart") return;
    let alive = true;
    api
      .exploreRatingOrder(runId)
      .then((ids) => alive && setSmartIds(ids))
      .catch(() => alive && setSmartIds(null));
    return () => {
      alive = false;
    };
  }, [runId, order, images]);
  // 見る列は、読み込んだときと絞り方・並びを変えたときだけ作り直す（★を付けても列から消さない。位置がずれないように）
  useEffect(() => {
    let list = images.filter((i) => (showCracked || i.verdict !== "cracked") && (!onlyUnrated || (i.rating === 0 && !i.marks.includes(BORED))));
    if (order === "smart" && smartIds) {
      // おすすめの順に並べ、おすすめに入らないもの（★のあるもの・ひび割れ）は焼いた順であとに
      const rank = new Map(smartIds.map((id, k) => [id, k]));
      list = [...list].sort((a, b) => (rank.get(a.id) ?? Number.MAX_SAFE_INTEGER) - (rank.get(b.id) ?? Number.MAX_SAFE_INTEGER) || a.createdAt - b.createdAt || a.id - b.id);
    }
    setQueue(list);
    setIndex(0);
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [images, onlyUnrated, showCracked, order, smartIds]);

  const loadStats = useCallback(() => {
    if (runId === undefined) return;
    api
      .exploreStats(runId)
      .then(setStats)
      .catch((e) => setError(String(e)));
  }, [runId]);
  useEffect(() => {
    if (view === "result") loadStats();
  }, [view, loadStats]);

  const cur = queue[index] ?? null;
  const rate = useCallback(
    async (img: ExploreImage, rating: number, advance: boolean) => {
      try {
        await api.setImageRating(img.id, rating);
      } catch (e) {
        toast(`★を付けられません: ${String(e)}`, "bad");
        return;
      }
      // images を替えると列を作り直すので、★は別に持つ
      const before = ratings[img.id] ?? img.rating;
      setRatings((m) => ({ ...m, [img.id]: rating }));
      setRuns((r) => r?.map((x) => (x.runId === img.runId ? { ...x, rated: x.rated + (before === 0 && rating > 0 ? 1 : before > 0 && rating === 0 ? -1 : 0) } : x)) ?? r);
      if (advance) setIndex((i) => Math.min(i + 1, queue.length));
    },
    [queue.length, ratings],
  );
  const ratingOf = (img: ExploreImage) => ratings[img.id] ?? img.rating;
  const marksOf = useCallback((img: ExploreImage) => marks[img.id] ?? img.marks, [marks]);
  /** 印を付け直す（advance なら次へ） */
  const setMarks = useCallback(
    async (img: ExploreImage, next: string[], advance: boolean) => {
      try {
        await api.setImageMarks(img.id, next);
      } catch (e) {
        toast(`印を付けられません: ${String(e)}`, "bad");
        return;
      }
      setMarksState((m) => ({ ...m, [img.id]: next }));
      if (advance) setIndex((i) => Math.min(i + 1, queue.length));
    },
    [queue.length],
  );
  /** 「飽きた」を付けて次へ（付いていれば外す） */
  const toggleBored = useCallback(
    (img: ExploreImage) => {
      const now = marksOf(img);
      const on = now.includes(BORED);
      void setMarks(img, on ? now.filter((m) => m !== BORED) : [...now, BORED], !on);
    },
    [marksOf, setMarks],
  );
  const toggleMark = (img: ExploreImage, m: string) => {
    const now = marksOf(img);
    void setMarks(img, now.includes(m) ? now.filter((x) => x !== m) : [...now, m], false);
  };

  // キー: 1〜5 で★を付けて次へ、0 で外す、← → で前後
  useEffect(() => {
    if (!active || view !== "check") return;
    const onKey = (e: KeyboardEvent) => {
      const t = e.target instanceof Element ? e.target : null;
      if (t?.closest("input, textarea, select, [contenteditable='true']") || e.ctrlKey || e.altKey || e.metaKey) return;
      if (document.querySelector("dialog[open]")) return;
      if (/^[0-6]$/.test(e.key) && cur) {
        e.preventDefault();
        void rate(cur, Number(e.key), e.key !== "0");
      } else if ((e.key === "a" || e.key === "A") && cur) {
        e.preventDefault();
        toggleBored(cur);
      } else if (e.key === "ArrowRight") {
        e.preventDefault();
        setIndex((i) => Math.min(i + 1, queue.length));
      } else if (e.key === "ArrowLeft") {
        e.preventDefault();
        setIndex((i) => Math.max(0, i - 1));
      }
    };
    window.addEventListener("keydown", onKey);
    return () => window.removeEventListener("keydown", onKey);
  }, [active, view, cur, queue.length, rate, toggleBored]);

  const run = runs?.find((r) => r.runId === runId) ?? null;
  const base: ExploreBase | null = useMemo(() => {
    try {
      return run ? ((JSON.parse(run.explore) as { base: ExploreBase }).base ?? null) : null;
    } catch {
      return null;
    }
  }, [run]);

  /** この組み合わせで焼く（夜なべのもとの焼き方に、組み合わせの LoRA と言葉を入れる） */
  async function useCombo(combo: Combo) {
    // 「すべて」のときは、その組み合わせをいちばん最近に焼いた回のもとの焼き方を使う
    let b = base;
    if (!b) {
      const img = [...images].reverse().find((i) => JSON.stringify(i.combo) === JSON.stringify(combo));
      const r = runs?.find((x) => x.runId === (img?.runId ?? runs?.[0]?.runId));
      try {
        b = r ? (JSON.parse(r.explore) as { base: ExploreBase }).base : null;
      } catch {
        b = null;
      }
    }
    if (!b) {
      toast("もとの焼き方が分かりません", "bad");
      return;
    }
    const body = await api.exploreApply(b.positive, combo).catch(() => b!.positive);
    const fixed = b.loras.filter((l) => !combo.loras.some((c) => c.name.toLowerCase() === l.name.toLowerCase()));
    onUse({
      label: "夜なべの組み合わせ",
      body,
      checkpoint: b.checkpoint,
      size: [b.width, b.height],
      steps: b.steps,
      cfg: b.cfg,
      sampler: b.sampler,
      scheduler: b.scheduler,
      loras: [...fixed, ...combo.loras.map((l) => ({ name: l.name, strength: l.strength }))],
      seed: null,
    });
  }

  // 一覧カードは窓の高さに収め、中だけをスクロールする
  const fitRuns = useFitHeight();
  // 右の欄（チェックする・結果）も窓の高さに収め、見出しの下だけをスクロールする（2026-11-20）
  const fitMain = useFitHeight();
  // 閉じているまとまり（未評価・評価済み）。評価済みは最初は閉じておく（2026-11-20）
  const [closedRunGroups, setClosedRunGroups] = useState<Set<string>>(() => new Set(["done"]));
  const toggleRunGroup = (k: string) =>
    setClosedRunGroups((prev) => {
      const next = new Set(prev);
      if (next.has(k)) next.delete(k);
      else next.add(k);
      return next;
    });

  if (error) return <p className="error">{error}</p>;
  if (runs === null) return <p className="muted">読み込んでいます…</p>;
  if (runs.length === 0)
    return (
      <section className="card exr-empty">
        <h2>夜なべはまだありません</h2>
        <p className="muted">
          焼成の画面の「焼き方」で「夜なべ」に印を付け、試す LoRA・強さ・言葉の組を決めて「夜なべを始める」を押すと、寝ている間に組み合わせを変えながら焼きます。朝にここで★を付けると、良かった組み合わせが分かり、次の夜なべでは良いものを多めに試します。
        </p>
      </section>
    );

  // 夜なべの一覧を、まだ見ていない焼き上がりがある回（焼いている回も）と、見終わった回に分ける
  const runGroups = [
    { key: "todo", label: "未評価", empty: "まだ見ていない夜なべはありません。", runs: runs.filter((r) => r.left > 0 || r.status === "running") },
    { key: "done", label: "評価済み", empty: "見終わった夜なべはまだありません。", runs: runs.filter((r) => !(r.left > 0 || r.status === "running")) },
  ];
  const ratedHere = images.filter((i) => ratingOf(i) > 0).length;
  const boredHere = images.filter((i) => marksOf(i).includes(BORED)).length;
  // おすすめの最初の FIRST 枚のうち、★を付けた枚数
  const firstIds = order === "smart" && smartIds ? smartIds.slice(0, FIRST) : [];
  const firstDone = firstIds.filter((id) => {
    const img = images.find((i) => i.id === id);
    return img ? ratingOf(img) > 0 : false;
  }).length;
  return (
    <div className="exr">
      <aside className="card exr-runs" aria-label="夜なべの一覧" ref={fitRuns}>
        <h2 className="exr-runs-title">夜なべ</h2>
        <div className="exr-runs-scroll">
        {runGroups.map((g) => {
          const closed = closedRunGroups.has(g.key);
          return (
            <section key={g.key} className={`exr-run-group${closed ? " closed" : ""}`} aria-label={g.label}>
              <button type="button" className="exr-run-group-head" aria-expanded={!closed} onClick={() => toggleRunGroup(g.key)}>
                <Icon name="chevron" size={16} className="exr-run-group-chevron" />
                {g.label}
                <span className="day-count">{g.runs.length}</span>
              </button>
              {!closed &&
                (g.runs.length === 0 ? (
                  <p className="muted exr-run-group-empty">{g.empty}</p>
                ) : (
                  <ul>
                    {g.runs.map((r) => (
                      <li key={r.runId}>
                        <button type="button" className={`exr-run${runId === r.runId ? " on" : ""}`} onClick={() => setRunId(r.runId)} title={r.prompt}>
                          <strong>{fmtDate(r.createdAt)}</strong>
                          <span className="muted">
                            {r.images} 枚・★{r.rated}
                            {r.left > 0 ? `・まだ ${r.left} 枚` : ""}
                            {r.status === "running" ? "・焼いています" : ""}
                          </span>
                          <span className="exr-run-prompt">{r.prompt}</span>
                        </button>
                      </li>
                    ))}
                  </ul>
                ))}
            </section>
          );
        })}
        <ul>
          <li>
            <button type="button" className={`exr-run${runId === null ? " on" : ""}`} onClick={() => setRunId(null)}>
              <strong>すべての夜なべ</strong>
              <span className="muted">{runs.reduce((a, r) => a + r.images, 0)} 枚・★{runs.reduce((a, r) => a + r.rated, 0)}</span>
            </button>
          </li>
        </ul>
        </div>
      </aside>

      <section className="card exr-main" ref={fitMain}>
        <div className="exr-head">
          <div role="tablist" aria-label="夜なべの見方" className="segmented">
            <button type="button" role="tab" aria-selected={view === "check"} aria-pressed={view === "check"} onClick={() => setView("check")}>
              チェックする
            </button>
            <button type="button" role="tab" aria-selected={view === "result"} aria-pressed={view === "result"} onClick={() => setView("result")}>
              結果
            </button>
          </div>
          <span className="muted">
            ★を付けた {ratedHere} / {images.length} 枚{boredHere > 0 ? `・飽きた ${boredHere} 枚` : ""}
          </span>
        </div>

        <div className={`exr-body${view === "check" ? " checking" : ""}`}>
        {view === "check" ? (
          <>
            <div className="exr-filters">
              <label className="check-line">
                <input type="checkbox" checked={onlyUnrated} onChange={(e) => setOnlyUnrated(e.target.checked)} />
                まだ★も「飽きた」もないものだけ
              </label>
              <label className="check-line">
                <input type="checkbox" checked={showCracked} onChange={(e) => setShowCracked(e.target.checked)} />
                ひび割れも見る
              </label>
              <label className="check-line" title="まだ見込みの幅が広い LoRA・強さ・言葉を含む画像から出します（同じ組み合わせが続かないように）">
                <input
                  type="checkbox"
                  checked={order === "smart"}
                  onChange={(e) => {
                    const v = e.target.checked ? "smart" : "time";
                    setOrder(v);
                    try {
                      localStorage.setItem(ORDER_KEY, v);
                    } catch {
                      /* 覚えられなくても困らない */
                    }
                  }}
                />
                おすすめ順（★を付けると分かることが多い順）
              </label>
              <span className="muted">キー: 1〜5 で★を付けて次へ・6 で神・0 で外す・A で「飽きた」・← → で前後</span>
            </div>
            {order === "smart" && firstIds.length > 0 && (
              <p className="muted exr-hint" role="status">
                ★を付けると、まだはっきりしない LoRA・強さ・言葉が早く分かる画像から出します。最初の {firstIds.length} 枚だけでも★を付けると、結果がかなり確かになります（いま {firstDone} / {firstIds.length} 枚）。
              </p>
            )}
            {cur ? (
              <div className="exr-check">
                <div
                  className="exr-stage"
                  onContextMenu={(e) =>
                    openMenu(e, [
                      ...[GOD, 5, 4, 3, 2, 1].map((n) => ({ label: `${starText(n)} にして次へ`, onSelect: () => void rate(cur, n, true) })),
                      { label: "★を外す", onSelect: () => void rate(cur, 0, false), disabled: ratingOf(cur) === 0 },
                      { label: marksOf(cur).includes(BORED) ? "「飽きた」を外す" : "飽きた（似た画像が続く）にして次へ", onSelect: () => toggleBored(cur) },
                      "separator",
                      { label: "この組み合わせで焼く", onSelect: () => void useCombo(cur.combo) },
                      { label: "本文をコピー", onSelect: () => void navigator.clipboard.writeText(cur.positive).then(() => toast("本文をコピーしました", "good")) },
                    ])
                  }
                >
                  <img src={fileUrl(cur.path)} alt={`夜なべの ${index + 1} 枚目`} />
                  {cur.verdict === "cracked" && <span className="exr-cracked">ひび割れ</span>}
                </div>
                <div className="exr-bar-row">
                  <button type="button" className="btn" onClick={() => setIndex((i) => Math.max(0, i - 1))} disabled={index === 0}>
                    ← 前へ
                  </button>
                  <div className="exr-now">
                    <span className="muted">
                      {index + 1} / {queue.length}
                    </span>
                    <Stars value={ratingOf(cur)} onRate={(r) => void rate(cur, r, r > 0)} />
                  </div>
                  <button type="button" className="btn" onClick={() => setIndex((i) => Math.min(i + 1, queue.length))}>
                    次へ →
                  </button>
                </div>
                <div className="exr-marks" role="group" aria-label="印">
                  <button
                    type="button"
                    className="btn small exr-bored"
                    aria-pressed={marksOf(cur).includes(BORED)}
                    onClick={() => toggleBored(cur)}
                    title="似た画像が続いて見飽きたとき（キーの A）。★を付けずに次へ進みます。良い・悪いには数えず、次の夜なべでこの LoRA・強さ・言葉を少し選びにくくして、ほかの組み合わせを多めに試します"
                  >
                    飽きた（A）
                  </button>
                  <span className="muted exr-marks-label">★の理由:</span>
                  {EXPLORE_MARKS.map((m) => (
                    <button key={m} type="button" className="chip exr-mark" aria-pressed={marksOf(cur).includes(m)} onClick={() => toggleMark(cur, m)} title="★といっしょに付けておくと、結果の画面で LoRA・言葉ごとに数えます">
                      {m}
                    </button>
                  ))}
                </div>
                <ComboChips combo={cur.combo} />
              </div>
            ) : (
              <div className="exr-done">
                <p>{queue.length === 0 ? (onlyUnrated ? "★を付けていない画像はありません。" : "見る画像がありません。") : "最後まで見ました。"}</p>
                <div className="row-actions">
                  {queue.length > 0 && (
                    <button type="button" className="btn" onClick={() => setIndex(0)}>
                      最初から見直す
                    </button>
                  )}
                  <button type="button" className="btn primary" onClick={() => setView("result")}>
                    結果を見る
                  </button>
                </div>
              </div>
            )}
          </>
        ) : !stats ? (
          <p className="muted">数えています…</p>
        ) : (
          <div className="exr-result">
            <p className="muted exr-how">
              見込み = ★4 以上を「良い」（神は 2 倍）、★2 以下と棄却（ひび割れ）を「悪い」、★3 を半分ずつとして、良い割合を少ないうちは 50% に寄せて見積もったもの。かっこと細い線は 90% の幅です。★のない焼き上がりは、その夜なべを見た（★を付けたか棄却した画像が 1 枚でもある）なら棄却せずに残したものとして★3 と同じに数え、まだ見ていない夜なべでは数えません。「飽きた」を付けた画像は良い・悪いに数えず、次の夜なべでその LoRA・強さ・言葉を少し選びにくくします（付けた数が多いほど）。★の理由は、LoRA・言葉ごとに多いものを 3 つまで出します。次の夜なべで「良かったものを多めに試す」にすると、見込みの高いものほど選ばれやすくなります。
            </p>
            <h3>良かった組み合わせ</h3>
            {stats.combos.length === 0 ? (
              <p className="muted">★を付けると、ここに並びます。</p>
            ) : (
              <ol className="exr-combos">
                {stats.combos.map(({ stat, combo }) => (
                  <li key={stat.key} className="exr-combo">
                    <ComboChips combo={combo} />
                    <StatRow s={stat} label="" />
                    <button type="button" className="btn small" onClick={() => void useCombo(combo)}>
                      この組み合わせで焼く
                    </button>
                  </li>
                ))}
              </ol>
            )}
            <div className="exr-factors">
              {(["lora", "strength", "word"] as const).map((k) => {
                const rows = stats.factors.filter((f) => f.kind === k);
                if (rows.length === 0) return null;
                return (
                  <div key={k}>
                    <h3>{KIND_TITLE[k]}</h3>
                    {rows.map((s) => (
                      <StatRow key={s.key} s={s} label={k === "word" ? s.key.replace("=", ": ") : k === "strength" ? s.key.replace("@", " ") : s.key} />
                    ))}
                  </div>
                );
              })}
            </div>
          </div>
        )}
        </div>
      </section>
    </div>
  );
}
