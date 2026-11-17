// 試し焼き（X/Y 比較）: 焼成画面の設定を土台に、1〜2 個の設定を変えながら総当たりで焼いて並べる。焼成画面の中に出す。
// 軸以外の設定（シードを含む）はすべてのマスで同じにするので、違いは軸の値だけから生まれる。
// 「始める」ボタンは、焼成画面の下の帯（actionSlot）に出す。
import { useCallback, useEffect, useMemo, useState, type MutableRefObject } from "react";
import { createPortal } from "react-dom";
import { Fold } from "./Fold";
import { ask, openMenu } from "./Overlay";
import {
  api,
  fileUrl,
  onEvent,
  type AxisKindName,
  type FirePreset,
  type StepProgress,
  type XyBase,
  type XyCellRecord,
  type XyPlan,
  type XyRecord,
  type XyUpdate,
} from "../lib/api";

const MAX_CELLS = 64;

const AXES: { value: AxisKindName; label: string; placeholder: string }[] = [
  { value: "steps", label: "ステップ数", placeholder: "20, 28, 36　または　20-40 (+10)" },
  { value: "cfg", label: "CFG", placeholder: "4, 5.5, 7　または　3-8 (+1)" },
  { value: "sampler", label: "サンプラー", placeholder: "euler_ancestral, dpmpp_2m" },
  { value: "scheduler", label: "スケジューラー", placeholder: "normal, karras" },
  { value: "checkpoint", label: "モデル", placeholder: "モデルを候補から足してください" },
  { value: "lora_strength", label: "LoRA の強さ", placeholder: "0.4, 0.7, 1.0　または　0-1 (+0.25)" },
  { value: "prompt_sr", label: "プロンプト置換", placeholder: "最初の語を各マスで置き換え（例: red dress, blue dress, kimono）" },
  { value: "seed", label: "シード", placeholder: "1, 2, 3　または　100-103" },
  { value: "width", label: "幅", placeholder: "768, 832, 896" },
  { value: "height", label: "高さ", placeholder: "1152, 1216" },
];

const axisLabel = (kind: AxisKindName) => AXES.find((a) => a.value === kind)?.label ?? kind;

const STATUS: Record<XyRecord["status"], string> = {
  running: "焼成中",
  done: "焼き終わり",
  cancelled: "中止",
  error: "止まりました",
};

interface AxisDraft {
  kind: AxisKindName;
  index: number;
  text: string;
}

interface Props {
  baseUrl: string;
  connected: boolean;
  /** 焼成画面の今の設定（本文が空なら null） */
  base: XyBase | null;
  /** 試し焼きのタブを開いているか */
  active: boolean;
  /** 本番の焼成が窯を使っている */
  kilnBusy: boolean;
  /** 「始める」「火を止める」を出す場所（焼成画面の下の帯） */
  actionSlot: HTMLElement | null;
  /** Ctrl+Enter で始められるときは、始める関数を入れておく */
  startRef: MutableRefObject<(() => void) | null>;
  /** マスの設定を本番の焼成へ */
  onSend: (preset: FirePreset) => void;
}

/** 軸の入力欄。値の一覧（範囲は展開済み）と誤りを返す。 */
function useAxisValues(draft: AxisDraft | null): { values: string[]; error: string | null } {
  const [state, setState] = useState<{ values: string[]; error: string | null }>({ values: [], error: null });
  useEffect(() => {
    if (!draft || !draft.text.trim()) {
      setState({ values: [], error: null });
      return;
    }
    let alive = true;
    const timer = setTimeout(() => {
      api
        .xyValues({ kind: draft.kind, index: draft.kind === "lora_strength" ? draft.index : undefined }, draft.text)
        .then((values) => alive && setState({ values, error: null }))
        .catch((e) => alive && setState({ values: [], error: String(e) }));
    }, 250);
    return () => {
      alive = false;
      clearTimeout(timer);
    };
  }, [draft]);
  return state;
}

function AxisEditor({
  title,
  draft,
  onChange,
  optional,
  loras,
  suggestions,
  values,
  error,
  disabled,
}: {
  title: string;
  draft: AxisDraft | null;
  onChange: (d: AxisDraft | null) => void;
  optional?: boolean;
  loras: string[];
  suggestions: Partial<Record<AxisKindName, string[]>>;
  values: string[];
  error: string | null;
  disabled: boolean;
}) {
  const id = title === "X 軸（横）" ? "x" : "y";
  const meta = AXES.find((a) => a.value === draft?.kind);
  const options = draft ? (suggestions[draft.kind] ?? []) : [];
  return (
    <div className="field" style={{ gap: 8 }}>
      <label htmlFor={`${id}-kind`}>{title}</label>
      <select
        id={`${id}-kind`}
        className="select"
        value={draft?.kind ?? ""}
        disabled={disabled}
        onChange={(e) => {
          const kind = e.target.value as AxisKindName | "";
          onChange(kind ? { kind, index: 0, text: draft?.kind === kind ? draft.text : "" } : null);
        }}
      >
        {optional && <option value="">使わない</option>}
        {AXES.map((a) => (
          <option key={a.value} value={a.value} disabled={a.value === "lora_strength" && loras.length === 0}>
            {a.label}
            {a.value === "lora_strength" && loras.length === 0 ? "（LoRA なし）" : ""}
          </option>
        ))}
      </select>
      {draft?.kind === "lora_strength" && loras.length > 1 && (
        <select
          className="select"
          aria-label="強さを変える LoRA"
          value={draft.index}
          disabled={disabled}
          onChange={(e) => onChange({ ...draft, index: Number(e.target.value) })}
        >
          {loras.map((name, i) => (
            <option key={name} value={i}>
              {name}
            </option>
          ))}
        </select>
      )}
      {draft && (
        <>
          <textarea
            className="textarea"
            style={{ minHeight: 64 }}
            aria-label={`${title}の値`}
            placeholder={meta?.placeholder}
            value={draft.text}
            disabled={disabled}
            onChange={(e) => onChange({ ...draft, text: e.target.value })}
          />
          {options.length > 0 && (
            <select
              className="select"
              aria-label="候補から足す"
              value=""
              disabled={disabled}
              onChange={(e) => {
                const v = e.target.value;
                if (!v) return;
                const cur = draft.text.trim();
                onChange({ ...draft, text: cur ? `${cur.replace(/,\s*$/, "")}, ${v}` : v });
              }}
            >
              <option value="">候補から足す…</option>
              {options.map((o) => (
                <option key={o} value={o}>
                  {o}
                </option>
              ))}
            </select>
          )}
          {error ? (
            <span className="error" style={{ margin: 0 }}>
              {error}
            </span>
          ) : (
            values.length > 0 && <span className="muted">{values.length} 個: {values.join(" / ")}</span>
          )}
          {draft.kind === "prompt_sr" && (
            <span className="muted">最初の値が本文中の置き換える語です。カンマを含めたいときは1行に1つずつ書いてください。</span>
          )}
        </>
      )}
    </div>
  );
}

export function TryOutPanel({ baseUrl, connected, base, active, kilnBusy, actionSlot, startRef, onSend }: Props) {
  const [seed, setSeed] = useState<number>(() => base?.params.seed ?? Math.floor(Math.random() * 2 ** 32));
  const [x, setX] = useState<AxisDraft | null>({ kind: "cfg", index: 0, text: "" });
  const [y, setY] = useState<AxisDraft | null>(null);
  const [history, setHistory] = useState<XyRecord[]>([]);
  const [current, setCurrent] = useState<XyRecord | null>(null);
  const [progress, setProgress] = useState<XyUpdate | null>(null);
  // 今のマスの進み具合（ComfyUI のステップから）
  const [step, setStep] = useState<StepProgress | null>(null);
  const [running, setRunning] = useState(false);
  const [selected, setSelected] = useState<XyCellRecord | null>(null);
  const [error, setError] = useState<string | null>(null);
  const [suggestions, setSuggestions] = useState<Partial<Record<AxisKindName, string[]>>>({});

  const xs = useAxisValues(x);
  const ys = useAxisValues(y);
  const loras = (base?.params.loras ?? []).map((l) => l.name);
  const cellCount = xs.values.length * (y ? ys.values.length : 1);

  // 焼成画面でシードを固定したら、それに合わせる（設定を変えるたびには変えない）
  const baseSeed = base?.params.seed;
  useEffect(() => {
    if (baseSeed !== undefined) setSeed(baseSeed);
  }, [baseSeed]);

  const reload = useCallback(() => {
    api.listXy().then(setHistory).catch(() => {});
  }, []);
  useEffect(reload, [reload]);

  // 候補（サンプラー・スケジューラー・モデル）を ComfyUI から取る
  useEffect(() => {
    if (!connected) return;
    api
      .samplerOptions(baseUrl)
      .then(([samplers, schedulers]) => setSuggestions((s) => ({ ...s, sampler: samplers, scheduler: schedulers })))
      .catch(() => {});
    api
      .listCheckpoints(baseUrl)
      .then((list) => setSuggestions((s) => ({ ...s, checkpoint: list })))
      .catch(() => {});
  }, [connected, baseUrl]);

  useEffect(() => onEvent<StepProgress>("xy-progress", setStep), []);
  useEffect(
    () =>
      onEvent<XyUpdate>("xy-update", (u) => {
        setProgress(u);
        const finished = !["firing", "paused"].includes(u.phase);
        setRunning(!finished);
        if (u.cell) {
          const cell = u.cell;
          setCurrent((cur) =>
            cur && cur.id === u.xyId
              ? { ...cur, cells: [...cur.cells.filter((c) => !(c.xi === cell.xi && c.yi === cell.yi)), cell] }
              : cur,
          );
        }
        if (finished) {
          setCurrent((cur) => (cur && cur.id === u.xyId ? { ...cur, status: u.phase as XyRecord["status"] } : cur));
          if (u.phase === "error" && u.message) setError(u.message);
          reload();
        }
      }),
    [reload],
  );

  async function start() {
    if (!base || !x) return;
    setError(null);
    setSelected(null);
    const plan: XyPlan = {
      base: { ...base.params, seed },
      x: { kind: x.kind, index: x.kind === "lora_strength" ? x.index : undefined, values: xs.values },
      y: y ? { kind: y.kind, index: y.kind === "lora_strength" ? y.index : undefined, values: ys.values } : null,
    };
    try {
      const id = await api.startXy(baseUrl, plan, base.variables, base.workflowId);
      setCurrent({ id, plan, status: "running", createdAt: Date.now() / 1000, cells: [] });
      setProgress({ xyId: id, phase: "firing", done: 0, total: cellCount, cell: null, message: null });
      setRunning(true);
    } catch (e) {
      setError(String(e));
    }
  }

  async function sendCell(rec: XyRecord, cell: XyCellRecord) {
    try {
      const p = await api.xyCellParams(rec.plan, cell.xi, cell.yi);
      onSend({
        label: "試し焼きのマスの設定",
        body: p.positive,
        checkpoint: p.checkpoint,
        seed: p.seed,
        size: [p.width, p.height],
        steps: p.steps,
        cfg: p.cfg,
        sampler: p.sampler_name,
        scheduler: p.scheduler,
        loras: p.loras ?? [],
      });
    } catch (e) {
      setError(String(e));
    }
  }

  async function remove(rec: XyRecord) {
    const ok = await ask({
      title: "試し焼きの記録を消しますか？",
      message: `${axisLabel(rec.plan.x.kind)}${rec.plan.y ? ` × ${axisLabel(rec.plan.y.kind)}` : ""}（${new Date(rec.createdAt * 1000).toLocaleString("ja-JP")}）の記録を消します。元に戻せません。`,
      ok: "消す",
      danger: true,
    });
    if (!ok) return;
    try {
      await api.deleteXy(rec.id);
      if (current?.id === rec.id) setCurrent(null);
      reload();
    } catch (e) {
      setError(String(e));
    }
  }

  const canStart = !!base && !!x && xs.values.length > 0 && !xs.error && (!y || (ys.values.length > 0 && !ys.error)) && cellCount <= MAX_CELLS;
  const ready = canStart && connected && !running && !kilnBusy;
  const hint = !connected ? "ComfyUI に接続すると焼けます" : !base ? "本文を入れると焼けます" : kilnBusy ? "本番の焼成が終わると焼けます" : null;
  const live = progress && current && progress.xyId === current.id ? progress : null;
  // 全体の進み具合: 焼き終えたマスに、今のマスの進み具合を足す（前のマス・別の試し焼きの知らせは使わない）
  const cellFrac = live && live.phase === "firing" && step && step.id === live.xyId && step.attempt === live.done ? step.fraction : 0;
  const overall = live && live.total > 0 ? Math.min(1, (live.done + cellFrac) / live.total) : 0;

  // Ctrl+Enter で始められるようにする（焼成画面がキーを受けて呼ぶ）
  useEffect(() => {
    startRef.current = active && ready ? start : null;
  });

  const actions = running ? (
    <>
      <div className="bar-progress">
        <div className="bar-progress-text">
          <strong>試し焼き中</strong>
          {live && (
            <span className="bar-count">
              {live.done} / {live.total} マス・{Math.floor(overall * 100)}%
            </span>
          )}
          {live?.phase === "paused" && <span className="muted">冷めるのを待っています</span>}
          {live?.phase === "firing" && cellFrac > 0 && <span className="muted">このマス {Math.floor(cellFrac * 100)}%</span>}
        </div>
        <div
          className="mini-meter"
          role="progressbar"
          aria-label="試し焼きの進み具合"
          aria-valuemin={0}
          aria-valuemax={100}
          aria-valuenow={Math.floor(overall * 100)}
          aria-valuetext={live ? `${live.done} / ${live.total} マス（${Math.floor(overall * 100)}%）` : "準備中"}
        >
          <span style={{ width: `${overall * 100}%` }} />
        </div>
      </div>
      <button type="button" className="btn big stop-btn" onClick={() => api.cancelRun(baseUrl)}>
        火を止める
      </button>
    </>
  ) : (
    <>
      <div className="bar-info">
        <span className={cellCount > MAX_CELLS ? "bad-text" : undefined}>
          {cellCount > MAX_CELLS
            ? `${cellCount} マスになります。${MAX_CELLS} マス以下にしてください`
            : cellCount === 0
              ? "変える設定の値を入れると、焼くマスの数が出ます"
              : `${cellCount} マスを同じシードで焼きます`}
        </span>
      </div>
      <div className="bar-main">
        {hint && <span className="bar-hint">{hint}</span>}
        <button type="button" className="btn primary big flame-btn" onClick={start} disabled={!ready}>
          試し焼きを始める{cellCount > 0 && cellCount <= MAX_CELLS ? `（${cellCount} マス）` : ""}
          <span className="kbd" aria-hidden="true">
            Ctrl+Enter
          </span>
        </button>
      </div>
    </>
  );

  return (
    <div className="tryout">
      <section className="card">
        <h2>変える設定</h2>
        <p className="muted" style={{ margin: 0 }}>
          上の「何を焼きますか？」と「焼き方」を土台に、ここで選んだ設定だけを変えて総当たりで焼き、表に並べます。品質ゲートは通しません。
        </p>
        <div className="tryout-axes">
          <AxisEditor title="X 軸（横）" draft={x} onChange={setX} loras={loras} suggestions={suggestions} values={xs.values} error={xs.error} disabled={running} />
          <AxisEditor
            title="Y 軸（縦）"
            draft={y}
            onChange={setY}
            optional
            loras={loras}
            suggestions={suggestions}
            values={ys.values}
            error={ys.error}
            disabled={running}
          />
        </div>
        <div className="field" style={{ maxWidth: 360 }}>
          <label htmlFor="xy-seed">シード（全マス共通）</label>
          <div style={{ display: "flex", gap: 8 }}>
            <input
              id="xy-seed"
              className="input"
              type="number"
              min={0}
              value={seed}
              disabled={running}
              onChange={(e) => setSeed(Math.max(0, Math.floor(Number(e.target.value) || 0)))}
            />
            <button type="button" className="btn" disabled={running} onClick={() => setSeed(Math.floor(Math.random() * 2 ** 32))}>
              変える
            </button>
          </div>
        </div>
        {cellCount > MAX_CELLS && (
          <p className="error" style={{ margin: 0 }}>
            {cellCount} マスになります。{MAX_CELLS} マス以下にしてください。
          </p>
        )}
      </section>
      {actionSlot && active && createPortal(actions, actionSlot)}
      {error && (
        <p className="error" role="alert">
          {error}
        </p>
      )}

      {current && <XyGrid record={current} progress={progress} selected={selected} onSelect={setSelected} />}

      {current && selected?.path && (
        <section className="card">
          <img className="detail-img" src={fileUrl(selected.path)} alt="選んだマスの画像" />
          <p className="muted" style={{ margin: 0 }}>
            {axisLabel(current.plan.x.kind)} {current.plan.x.values[selected.xi]}
            {current.plan.y && ` ・ ${axisLabel(current.plan.y.kind)} ${current.plan.y.values[selected.yi]}`}
          </p>
          <div>
            <button type="button" className="btn primary" onClick={() => sendCell(current, selected)}>
              この設定を本番の焼成に使う
            </button>
          </div>
        </section>
      )}

      <Fold id="tryout.history" title="試し焼きの記録" summary={history.length > 0 ? `${history.length} 件` : "まだありません"}>
        {history.length === 0 ? (
          <p className="muted" style={{ margin: 0 }}>
            まだありません。
          </p>
        ) : (
          <ul className="model-list">
            {history.map((h) => {
              const openRecord = () => {
                setCurrent(h);
                setSelected(null);
                setProgress(null);
              };
              return (
                <li
                  key={h.id}
                  className="model-row"
                  onContextMenu={(e) =>
                    openMenu(e, [
                      { label: "開く", onSelect: openRecord },
                      "separator",
                      { label: "消す", onSelect: () => remove(h), disabled: running, danger: true },
                    ])
                  }
                >
                  <div className="model-info">
                    <div className="model-name">
                      {axisLabel(h.plan.x.kind)}
                      {h.plan.y && ` × ${axisLabel(h.plan.y.kind)}`}
                    </div>
                    <div className="model-meta">
                      <span>{h.plan.x.values.length * (h.plan.y?.values.length ?? 1)} マス</span>
                      <span>{STATUS[h.status]}</span>
                      <span>{new Date(h.createdAt * 1000).toLocaleString("ja-JP")}</span>
                    </div>
                  </div>
                  <div className="model-actions">
                    <button type="button" className="btn" onClick={openRecord}>
                      開く
                    </button>
                    <button type="button" className="btn" onClick={() => remove(h)} disabled={running}>
                      消す
                    </button>
                  </div>
                </li>
              );
            })}
          </ul>
        )}
      </Fold>
    </div>
  );
}

function XyGrid({
  record,
  progress,
  selected,
  onSelect,
}: {
  record: XyRecord;
  progress: XyUpdate | null;
  selected: XyCellRecord | null;
  onSelect: (c: XyCellRecord) => void;
}) {
  const { x, y } = record.plan;
  const rows = y ? y.values : [""];
  const byPos = useMemo(() => new Map(record.cells.map((c) => [`${c.xi}-${c.yi}`, c])), [record.cells]);
  const live = progress && progress.xyId === record.id ? progress : null;
  const ratio = `${record.plan.base.width} / ${record.plan.base.height}`;

  return (
    <section className="card">
      <div style={{ display: "flex", justifyContent: "space-between", alignItems: "baseline", gap: 8, flexWrap: "wrap" }}>
        <h2>
          {axisLabel(x.kind)}
          {y && ` × ${axisLabel(y.kind)}`}
        </h2>
        <span className="muted">
          {live ? `${live.done} / ${live.total} マス${live.phase === "paused" ? "・冷めるのを待っています" : ""}` : STATUS[record.status]}
        </span>
      </div>
      <div className="xy-scroll">
        <table className="xy-grid">
          <thead>
            <tr>
              <th scope="col">
                <span className="visually-hidden">{y ? axisLabel(y.kind) : ""}</span>
              </th>
              {x.values.map((v) => (
                <th key={v} scope="col">
                  {v}
                </th>
              ))}
            </tr>
          </thead>
          <tbody>
            {rows.map((rv, yi) => (
              <tr key={`${yi}-${rv}`}>
                <th scope="row">{rv}</th>
                {x.values.map((xv, xi) => {
                  const cell = byPos.get(`${xi}-${yi}`);
                  const label = `${axisLabel(x.kind)} ${xv}${y ? `、${axisLabel(y.kind)} ${rv}` : ""}`;
                  return (
                    <td key={`${xi}-${xv}`}>
                      {cell?.path ? (
                        <button
                          type="button"
                          className="xy-cell"
                          style={{ aspectRatio: ratio }}
                          aria-pressed={selected?.xi === xi && selected?.yi === yi}
                          aria-label={`${label}の画像を開く`}
                          onClick={() => onSelect(cell)}
                        >
                          <img src={fileUrl(cell.path)} alt="" loading="lazy" />
                        </button>
                      ) : (
                        <div className="xy-cell empty" style={{ aspectRatio: ratio }} title={cell?.error ?? undefined}>
                          {cell?.error ? "焼けませんでした" : record.status === "running" ? "焼成待ち" : "—"}
                        </div>
                      )}
                    </td>
                  );
                })}
              </tr>
            ))}
          </tbody>
        </table>
      </div>
    </section>
  );
}
