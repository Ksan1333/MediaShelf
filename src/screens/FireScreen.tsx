// 焼成画面: 本文を書く → 品質タグとネガティブを補う → 目標枚数そろうまで焼く。
// 本文はローカル LLM に考えてもらったり、改善案・バリエーションを出してもらったりできる。
import { PageHeader } from "../components/PageHeader";
import { useCallback, useEffect, useState } from "react";
import {
  api,
  BASE_MODELS,
  FALLBACK_SAMPLERS,
  FALLBACK_SCHEDULERS,
  fileUrl,
  onEvent,
  VERDICT_LABEL,
  type BaseModel,
  type Composed,
  type GatePreset,
  type Orientation,
  type CheckWarning,
  type FirePreset,
  type GenParams,
  type Character,
  type LoraSpec,
  type NegativePreset,
  type WorkflowInfo,
  type XyBase,
  type Recipe,
  type Placeholders,
  type RunRequest,
  type RunUpdate,
} from "../lib/api";
import { Fuse, Pot, type PotState } from "../components/kiln";
import { Fold } from "../components/Fold";
import { QueuePanel } from "../components/QueuePanel";
import { RecipePicker } from "../components/RecipePicker";
import { TryOutPanel } from "../components/TryOutPanel";
import { RevisePanel } from "../components/RevisePanel";

/** モデル名を比べるための形（区切りを / に、小文字に）。kiln-core の models::name_key と同じ。 */
const nameKey = (s: string) => s.trim().replace(/\\/g, "/").toLowerCase();

const ORIENTATIONS: { value: Orientation; label: string }[] = [
  { value: "portrait", label: "縦長" },
  { value: "landscape", label: "横長" },
  { value: "square", label: "正方形" },
];

const GATES: { value: GatePreset; label: string }[] = [
  { value: "strict", label: "厳しめ" },
  { value: "standard", label: "標準" },
  { value: "lenient", label: "ゆるめ" },
];

const PHASE_TEXT: Record<RunUpdate["phase"], string> = {
  firing: "焼成中",
  paused: "冷却待ち",
  notice: "焼成中",
  done: "焼き上がりがそろいました",
  gave_up: "試行の上限に達しました",
  cancelled: "中止しました",
  error: "止まりました",
};

interface Props {
  baseUrl: string;
  connected: boolean;
  defaultTarget: number;
  attemptsFactor: number;
  /** レシピ帳や窯出しから渡された内容（nonce が変わるたびに読み込む） */
  incoming: { preset: FirePreset; nonce: number } | null;
  /** 設定画面のネガティブのプリセット */
  negativePresets: NegativePreset[];
  /** この画面が表示されているか（表示されるたびにモデルの一覧を読み直す） */
  active: boolean;
  /** ComfyUI を起動する（つながっていないときに使う） */
  onStartComfy: () => void;
  /** ComfyUI を起動しているところか */
  comfyStarting: boolean;
}

export function FireScreen({ baseUrl, connected, defaultTarget, attemptsFactor, incoming, negativePresets, active, onStartComfy, comfyStarting }: Props) {
  const [presetNames, setPresetNames] = useState<string[]>([]);
  const [characters, setCharacters] = useState<Character[]>([]);
  // Civitai から取り込んだネガティブ（押して外せる）
  const [importedNegative, setImportedNegative] = useState<string | null>(null);
  const [useImportedNegative, setUseImportedNegative] = useState(true);
  const extraNegative = [
    ...negativePresets.filter((p) => presetNames.includes(p.name)).map((p) => p.tags),
    ...(importedNegative && useImportedNegative ? [importedNegative] : []),
  ].flatMap((tags) => tags.split(/[,\n]/).map((t) => t.trim()).filter(Boolean));
  const extraKey = extraNegative.join(",");
  const [request, setRequest] = useState("");
  const [drafting, setDrafting] = useState(false);
  const [draftNote, setDraftNote] = useState<string | null>(null);
  const [placeholders, setPlaceholders] = useState<Placeholders>({ variables: [], wildcards: [], missing: [] });
  const [variables, setVariables] = useState<Record<string, string>>({});
  const [saveName, setSaveName] = useState<string | null>(null);
  const [saved, setSaved] = useState<string | null>(null);
  const [keyTags, setKeyTags] = useState("");
  const [fixedSeed, setFixedSeed] = useState<number | null>(null);
  const [sizeOverride, setSizeOverride] = useState<[number, number] | null>(null);
  const [notice, setNotice] = useState<string | null>(null);
  const [loras, setLoras] = useState<LoraSpec[]>([]);
  const [availableLoras, setAvailableLoras] = useState<string[]>([]);
  const [loraToAdd, setLoraToAdd] = useState("");
  const [triggerWords, setTriggerWords] = useState<Record<string, string[]>>({});
  // 付随情報から分かるベースモデル（LoRA 名・チェックポイント名 → ベースモデル）
  const [loraBase, setLoraBase] = useState<Record<string, string>>({});
  const [ckptBase, setCkptBase] = useState<Record<string, string>>({});
  const [warnings, setWarnings] = useState<CheckWarning[]>([]);
  // 直近の焼成で棄却された理由（改善案の手がかり）
  const [issues, setIssues] = useState<string[]>([]);
  const [workflows, setWorkflows] = useState<WorkflowInfo[]>([]);
  const [workflowId, setWorkflowId] = useState<number | null>(null);
  const reloadWorkflows = () =>
    api
      .listWorkflows()
      .then((list) => {
        const usable = list.filter((w) => !w.error);
        setWorkflows(usable);
        setWorkflowId((cur) => (cur !== null && usable.some((w) => w.id === cur) ? cur : null));
      })
      .catch(() => {});
  useEffect(() => {
    reloadWorkflows();
  }, []);
  const [autoReasons, setAutoReasons] = useState<string[]>([]);
  async function autoSet() {
    try {
      const r = await api.autoSettings({ baseModel, orientation, checkpoint: checkpoint.trim(), checkpointBase: ckptBase[nameKey(checkpoint)] ?? null });
      setBaseModel(r.baseModel);
      setSteps(r.steps);
      setCfg(r.cfg);
      setSampler(r.sampler);
      setScheduler(r.scheduler);
      setSizeOverride(null);
      setAutoReasons(r.reasons);
    } catch (e) {
      setError(String(e));
    }
  }
  const workflow = workflows.find((w) => w.id === workflowId) ?? null;
  // 本文は空から始める（見本が入っていると、依頼文を書いても見本のまま焼いてしまう）
  const [body, setBody] = useState("");
  // 最後に本文を考えてもらったときの依頼文。今の依頼文と違えば、依頼文はまだ本文に反映されていない
  const [draftedFrom, setDraftedFrom] = useState("");
  const [baseModel, setBaseModel] = useState<BaseModel>("illustrious");
  const [orientation, setOrientation] = useState<Orientation>("portrait");
  const [checkpoints, setCheckpoints] = useState<string[]>([]);
  const [checkpoint, setCheckpoint] = useState("");
  const [steps, setSteps] = useState(28);
  const [cfg, setCfg] = useState(5.5);
  const [sampler, setSampler] = useState("euler_ancestral");
  const [scheduler, setScheduler] = useState("normal");
  const [samplers, setSamplers] = useState<string[]>(FALLBACK_SAMPLERS);
  const [schedulers, setSchedulers] = useState<string[]>(FALLBACK_SCHEDULERS);
  const [target, setTarget] = useState(4);
  const [maxAttempts, setMaxAttempts] = useState(20);
  const [gate, setGate] = useState<GatePreset>("standard");
  const [composed, setComposed] = useState<Composed | null>(null);
  const [size, setSize] = useState<[number, number]>([832, 1216]);
  const [running, setRunning] = useState(false);
  const [update, setUpdate] = useState<RunUpdate | null>(null);
  const [pots, setPots] = useState<{ state: PotState; image: string | null }[]>([]);
  const [error, setError] = useState<string | null>(null);

  // 本文やモデルが変わったら、補完結果と推奨解像度を更新する
  useEffect(() => {
    let alive = true;
    api
      .composePrompt(body, baseModel, extraKey ? extraKey.split(",") : [])
      .then((c) => alive && setComposed(c))
      .catch(() => alive && setComposed(null));
    api.recommendedSize(baseModel, orientation).then((s) => alive && setSize(s)).catch(() => {});
    return () => {
      alive = false;
    };
  }, [body, baseModel, orientation, extraKey]);

  // 設定画面の既定値を反映する
  useEffect(() => {
    if (running) return;
    setTarget(defaultTarget);
    setMaxAttempts(defaultTarget * attemptsFactor);
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [defaultTarget, attemptsFactor]);

  // レシピ帳・窯出しから渡された内容を読み込む
  useEffect(() => {
    if (!incoming) return;
    setMode("fire");
    applyPreset(incoming.preset);
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [incoming]);

  function applyPreset(p: FirePreset) {
    if (p.character) {
      applyCharacter(p.character);
      return;
    }
    if (p.addLora) {
      // 素材画面から LoRA を1つ足す（ほかの設定はそのまま）
      addLora(p.addLora.name, p.addLora.triggerWords);
      return;
    }
    // 素材画面・Civitai から来る名前は / 区切り。ComfyUI の一覧の書き方（Windows では \ 区切り）に合わせる
    const loraName = (raw: string) => availableLoras.find((a) => nameKey(a) === nameKey(raw)) ?? raw;
    if (p.body !== undefined) setBody(p.body);
    if (p.negative !== undefined) {
      setImportedNegative(p.negative.trim() || null);
      setUseImportedNegative(true);
      setNotice(p.negative.trim() ? "Civitai から取り込みました。取り込んだネガティブは「本文の道具」で外せます" : "Civitai から取り込みました");
    }
    if (p.loras) setLoras(p.loras.map((l) => ({ ...l, name: loraName(l.name) })));
    if (p.baseModel) setBaseModel(p.baseModel);
    if (p.checkpoint) {
      // 一覧にまだなければ（置いたばかりなど）そのまま入れ、焼成の画面を開いたときの読み直しで一覧の書き方に合わせる
      setCheckpoint(checkpoints.find((c) => nameKey(c) === nameKey(p.checkpoint as string)) ?? p.checkpoint);
    }
    if (p.steps) setSteps(p.steps);
    if (p.cfg) setCfg(p.cfg);
    if (p.sampler) setSampler(p.sampler);
    if (p.scheduler) setScheduler(p.scheduler);
    setSizeOverride(p.size ?? null);
    setFixedSeed(p.seed ?? null);
    if (p.seed != null) {
      // 同じ設定で再生成するときは1枚だけ焼く
      setTarget(1);
      setMaxAttempts(1);
    }
    setDraftNote(null);
    if (p.recipeId != null) api.useRecipe(p.recipeId).catch(() => {});
  }

  /** キャラクターシートを使う: 見た目のタグを本文の先頭に、LoRA とモデルを足す。 */
  async function applyCharacter(c: Character) {
    try {
      setBody(await api.prependTags(body, c.tags));
    } catch {
      setBody((b) => (b.trim() ? `${c.tags}, ${b}` : c.tags));
    }
    setBaseModel(c.baseModel);
    if (c.checkpoint) setCheckpoint(c.checkpoint);
    setLoras((cur) => [...cur.filter((l) => !c.loras.some((x) => x.name === l.name)), ...c.loras]);
    setNotice(`キャラクター「${c.name}」を使いました`);
  }

  /** LoRA を足し、トリガー語が本文になければ足す。 */
  function addLora(raw: string, words?: string[]) {
    if (!raw) return;
    // ComfyUI の一覧の書き方（Windows では \ 区切り）に合わせる
    const name = availableLoras.find((a) => nameKey(a) === nameKey(raw)) ?? raw;
    setLoras((cur) => (cur.some((l) => nameKey(l.name) === nameKey(name)) ? cur : [...cur, { name, strength: 0.8 }]));
    const triggers = (words ?? triggerWords[nameKey(name)] ?? []).filter(Boolean);
    if (triggers.length > 0) {
      setBody((b) => {
        const missing = triggers.filter((t) => !b.toLowerCase().includes(t.toLowerCase()));
        return missing.length === 0 ? b : `${missing.join(", ")}, ${b}`;
      });
    }
  }

  // 本文に含まれる {変数} と __ワイルドカード__ を調べる
  useEffect(() => {
    api.findPlaceholders(body).then(setPlaceholders).catch(() => {});
  }, [body]);

  async function draft() {
    if (!request.trim()) return;
    setDrafting(true);
    setError(null);
    try {
      const d = await api.llmDraft(request, baseModel);
      setBody(d.body);
      setDraftedFrom(request.trim());
      setDraftNote(d.note);
    } catch (e) {
      setError(String(e));
    } finally {
      setDrafting(false);
    }
  }

  async function saveRecipe() {
    if (!saveName?.trim()) return;
    try {
      await api.saveRecipe(null, { name: saveName.trim(), body, baseModel, tags: [], note: request.trim(), rating: 0 });
      setSaved(`レシピ帳に「${saveName.trim()}」を保存しました`);
      setSaveName(null);
    } catch (e) {
      setError(String(e));
    }
  }

  // 置かれているモデル・LoRA と、その付随情報（トリガー語・ベースモデル）を読み直す。
  // 先に ComfyUI が一覧を読み直すようにしておく（exFAT のドライブでは、そうしないと新しいモデルが出てこない）
  const [reloadingModels, setReloadingModels] = useState(false);
  const refreshModels = useCallback(async () => {
    if (!connected) return;
    setReloadingModels(true);
    await api.refreshModelDirs().catch(() => {});
    await Promise.all([
      api
        .listCheckpoints(baseUrl)
        .then((list) => {
          setCheckpoints(list);
          setCheckpoint((cur) => (cur ? (list.find((x) => nameKey(x) === nameKey(cur)) ?? list[0] ?? "") : (list[0] ?? "")));
        })
        .catch(() => {}),
      api.listLoras(baseUrl).then(setAvailableLoras).catch(() => {}),
      api
      .localModels()
      .then((list) => {
        const map: Record<string, string[]> = {};
        const lb: Record<string, string> = {};
        const cb: Record<string, string> = {};
        for (const m of list) {
          if (!m.sidecar) continue;
          if (m.kind === "LORA") {
            map[nameKey(m.name)] = m.sidecar.trainedWords;
            if (m.sidecar.baseModel) lb[nameKey(m.name)] = m.sidecar.baseModel;
          } else if (m.kind === "Checkpoint" && m.sidecar.baseModel) {
            cb[nameKey(m.name)] = m.sidecar.baseModel;
          }
        }
        setTriggerWords(map);
        setLoraBase(lb);
        setCkptBase(cb);
      })
      .catch(() => {}),
    ]);
    setReloadingModels(false);
  }, [connected, baseUrl]);

  // つないだとき、この画面を開いたときに読み直す（ほかの画面でモデルを入れたあとでも出るように）
  useEffect(() => {
    if (active) refreshModels();
  }, [active, refreshModels]);

  // 設定が変わるたびに、焼成前のチェックをやり直す
  useEffect(() => {
    const [width, height] = sizeOverride ?? size;
    const timer = setTimeout(() => {
      api
        .preflight({
          baseModel,
          checkpointBase: ckptBase[nameKey(checkpoint)] ?? null,
          positive: composed?.positive ?? body,
          width,
          height,
          steps,
          cfg,
          loras: loras.map((l) => ({ name: l.name, baseModel: loraBase[nameKey(l.name)] ?? null, triggerWords: triggerWords[nameKey(l.name)] ?? [] })),
        })
        .then(setWarnings)
        .catch(() => setWarnings([]));
    }, 300);
    return () => clearTimeout(timer);
  }, [baseModel, checkpoint, ckptBase, composed, body, size, sizeOverride, steps, cfg, loras, loraBase, triggerWords]);

  // ComfyUI で選べるサンプラーとスケジューラー
  useEffect(() => {
    if (!connected) return;
    api
      .samplerOptions(baseUrl)
      .then(([a, b]) => {
        if (a.length) setSamplers(a);
        if (b.length) setSchedulers(b);
      })
      .catch(() => {});
  }, [connected, baseUrl]);

  // 実行ループからの通知を受け取る
  useEffect(() => {
    api.isRunning().then(setRunning).catch(() => {});
    return onEvent<RunUpdate>("run-update", (u) => {
      if (u.phase === "notice") {
        setNotice(u.message);
        return;
      }
      // キューから別の焼成が始まったら、窯の中の表示をやり直す
      setUpdate((prev) => {
        if (prev && prev.runId !== u.runId) {
          setPots([]);
          setIssues([]);
        }
        return u;
      });
      if (u.last) {
        setPots((p) => [...p, { state: u.last!.verdict, image: u.last!.path ? fileUrl(u.last!.path) : null }]);
        if (u.last.verdict !== "fired") {
          const reasons = u.last.reasons;
          setIssues((cur) => [...cur, ...reasons.filter((r) => !cur.includes(r))].slice(-8));
        }
      } else if (u.phase === "firing" && u.message) {
        setPots((p) => [...p, { state: "cracked", image: null }]); // 生成自体の失敗
      }
      const finished = !["firing", "paused"].includes(u.phase);
      setRunning(!finished);
      if (u.phase === "error") setError(u.message);
    });
  }, []);

  /** 今の画面の設定を、焼成に渡す形にする（シードは呼び出し側で決める）。 */
  function currentParams(seed: number): GenParams | null {
    if (!composed) return null;
    const [width, height] = sizeOverride ?? size;
    return {
      positive: composed.positive,
      negative: composed.negative,
      seed,
      steps,
      cfg,
      sampler_name: sampler,
      scheduler,
      width,
      height,
      checkpoint: checkpoint.trim() || null,
      filename_prefix: "kiln",
      loras,
    };
  }

  // 焼き方: 本番（品質ゲートを通して枚数をそろえる）か、試し焼き（設定を変えて並べる）か
  const [mode, setMode] = useState<"fire" | "tryout">("fire");
  // 試し焼きは全マスを同じシードで焼く。固定シードがなければ、画面を開いたときに1つ決めておく
  const [tryoutSeed] = useState(() => Math.floor(Math.random() * 2 ** 32));
  const tryParams = body.trim() ? currentParams(fixedSeed ?? tryoutSeed) : null;
  const tryBase: XyBase | null = tryParams ? { params: tryParams, variables, workflowId, workflowName: workflow?.name ?? null } : null;

  /** 今の画面の設定から焼成の依頼を作る。 */
  function buildRequest(): RunRequest | null {
    const params = currentParams(0);
    if (!params) return null;
    return {
      baseUrl,
      params,
      target,
      maxAttempts,
      gate,
      keyTags: keyTags.split(",").map((t) => t.trim()).filter(Boolean),
      thermal: null,
      variables,
      fixedSeed,
      workflowId,
    };
  }

  const [queueAt, setQueueAt] = useState("");
  const [queueKey, setQueueKey] = useState(0);
  const [queued, setQueued] = useState<string | null>(null);

  async function enqueue() {
    const req = buildRequest();
    if (!req) return;
    setError(null);
    setQueued(null);
    const at = queueAt ? Math.floor(new Date(queueAt).getTime() / 1000) : null;
    if (at !== null && Number.isNaN(at)) {
      setError("開始時刻を読めません");
      return;
    }
    try {
      await api.enqueueRun(req, body.trim().slice(0, 60), at);
      setQueued(at ? `${new Date(at * 1000).toLocaleString("ja-JP")} から焼くよう予約しました` : "キューに入れました。窯が空きしだい焼きます");
      setQueueKey((k) => k + 1);
    } catch (e) {
      setError(String(e));
    }
  }

  async function start() {
    const req = buildRequest();
    if (!req) return;
    setError(null);
    setNotice(null);
    setPots([]);
    setIssues([]);
    setUpdate(null);
    try {
      await api.startRun(req);
      setRunning(true);
    } catch (e) {
      setError(String(e));
    }
  }

  const [pickerOpen, setPickerOpen] = useState(false);
  /** レシピの本文とベースモデルを読み込む。依頼文は残すが、本文はレシピのものを焼く */
  function pickRecipe(r: Recipe) {
    setBody(r.body);
    setBaseModel(r.baseModel);
    setSizeOverride(null);
    setDraftNote(null);
    setDraftedFrom(request.trim());
    setNotice(`レシピ「${r.name}」を読み込みました`);
    api.useRecipe(r.id).catch(() => {});
  }

  const notDrafted = request.trim() !== "" && request.trim() !== draftedFrom;
  const fired = update?.fired ?? 0;
  const rejected = (update?.cracked ?? 0) + (update?.bisque ?? 0);

  const ckptLabel = checkpoint ? checkpoint.replace(/\.(safetensors|ckpt)$/i, "").split(/[\\/]/).pop() : "未選択";
  const [w, h] = sizeOverride ?? size;

  const moreSummary = [
    loras.length > 0 ? `LoRA ${loras.length} 個` : "",
    `${steps} ステップ・CFG ${cfg}・${w}×${h}`,
    `上限 ${maxAttempts} 回`,
    queued ? "予約あり" : "",
  ]
    .filter(Boolean)
    .join("・");

  return (
    <>
      <PageHeader title="焼成" note="依頼文から本文を作って焼く" />
      <div className="stack wide">
        <div className="fire-top">
          {/* 1. 何を焼くか（依頼文 → 本文） */}
          <section className="card">
            <h2 className="step-title"><span className="step">1</span>何を焼きますか？</h2>
            <label htmlFor="request" className="visually-hidden">
              依頼文
            </label>
            <textarea
              id="request"
              className="textarea"
              rows={2}
              placeholder="例: 雨の夜の駅で、傘を差して電車を待つ女性。映画のワンシーンのような雰囲気で。"
              value={request}
              onChange={(e) => setRequest(e.target.value)}
              disabled={running || drafting}
            />
            <div style={{ display: "flex", gap: 10, flexWrap: "wrap", alignItems: "center" }}>
              <button type="button" className="btn primary" onClick={draft} disabled={running || drafting || !request.trim()}>
                {drafting ? "本文を考えています…" : "本文を考える（ローカルLLM）"}
              </button>
              <button type="button" className="btn" onClick={() => setPickerOpen(true)} disabled={running}>
                レシピから選ぶ
              </button>
              {draftNote && <span className="muted">LLM のメモ: {draftNote}</span>}
            </div>

            <div className="field body-field">
              <label htmlFor="body" style={{ fontWeight: 700, fontSize: 14, color: "var(--text)" }}>
                本文（このとおりに焼きます）
              </label>
              <textarea
                id="body"
                className="textarea"
                rows={3}
                placeholder="上の「本文を考える」で依頼文から作るか、ここに直接書きます（例: 1girl, holding umbrella, train station, night, rain）"
                value={body}
                onChange={(e) => setBody(e.target.value)}
                disabled={running}
              />
            </div>
            {notDrafted && (
              <p role="status" style={{ margin: 0, color: "var(--warn)", fontSize: 14 }}>
                {body.trim()
                  ? "依頼文はまだ本文に反映されていません。焼くのはこの本文です。依頼文どおりにするなら「本文を考える」を押してください。"
                  : "依頼文はまだ本文になっていません。「本文を考える」を押してください。"}
              </p>
            )}
            {placeholders.variables.length > 0 && (
              <div className="grid-2">
                {placeholders.variables.map((v) => (
                  <div key={v} className="field">
                    <label htmlFor={`var-${v}`}>{`{${v}}`} の値</label>
                    <input
                      id={`var-${v}`}
                      className="input"
                      value={variables[v] ?? ""}
                      onChange={(e) => setVariables((cur) => ({ ...cur, [v]: e.target.value }))}
                      disabled={running}
                    />
                  </div>
                ))}
              </div>
            )}
            {placeholders.wildcards.length > 0 && (
              <p className="muted" style={{ margin: 0 }}>
                1枚ごとに選び直す: {placeholders.wildcards.map((x) => `__${x}__`).join("、")}
                {placeholders.missing.length > 0 && (
                  <span style={{ color: "var(--warn)" }}>
                    （候補が未登録: {placeholders.missing.join("、")}。レシピ帳で登録してください）
                  </span>
                )}
              </p>
            )}

            {/* 本文を手直しする道具（ふだんは閉じておく） */}
            <details className="subfold">
              <summary>
                本文の道具
                <span className="muted">{[presetNames.length > 0 ? `ネガティブ +${presetNames.length}` : "", "キャラクター・改善案・レシピに保存"].filter(Boolean).join("・")}</span>
              </summary>
              <div className="subfold-body">
                <div style={{ display: "flex", gap: 8, flexWrap: "wrap", alignItems: "center" }}>
                  <label htmlFor="use-character" className="muted">
                    キャラクター
                  </label>
                  <select
                    id="use-character"
                    className="select"
                    style={{ width: "auto", minWidth: 180 }}
                    value=""
                    onFocus={() => api.listCharacters().then(setCharacters).catch(() => {})}
                    onChange={(e) => {
                      const c = characters.find((x) => x.id === Number(e.target.value));
                      if (c) applyCharacter(c);
                    }}
                    disabled={running}
                  >
                    <option value="">{characters.length ? "選んで本文に足す…" : "レシピ帳で作れます"}</option>
                    {characters.map((c) => (
                      <option key={c.id} value={c.id}>
                        {c.name}
                      </option>
                    ))}
                  </select>
                </div>
                {(negativePresets.length > 0 || importedNegative) && (
                  <div style={{ display: "flex", gap: 6, flexWrap: "wrap", alignItems: "center" }} role="group" aria-label="ネガティブに足すもの">
                    <span className="muted">ネガティブに足す:</span>
                    {negativePresets.map((p) => {
                      const on = presetNames.includes(p.name);
                      return (
                        <button
                          key={p.name}
                          type="button"
                          className="chip"
                          aria-pressed={on}
                          title={p.tags}
                          style={{ cursor: "pointer", border: on ? "1px solid var(--accent)" : "1px solid transparent", color: on ? "var(--accent)" : undefined }}
                          onClick={() => setPresetNames((cur) => (on ? cur.filter((n) => n !== p.name) : [...cur, p.name]))}
                          disabled={running}
                        >
                          {on ? "✓ " : ""}
                          {p.name}
                        </button>
                      );
                    })}
                    {importedNegative && (
                      <>
                        <button
                          type="button"
                          className="chip"
                          aria-pressed={useImportedNegative}
                          title={importedNegative}
                          style={{ cursor: "pointer", border: useImportedNegative ? "1px solid var(--accent)" : "1px solid transparent", color: useImportedNegative ? "var(--accent)" : undefined }}
                          onClick={() => setUseImportedNegative((on) => !on)}
                          disabled={running}
                        >
                          {useImportedNegative ? "✓ " : ""}
                          取り込んだネガティブ
                        </button>
                        <button
                          type="button"
                          className="chip"
                          style={{ cursor: "pointer" }}
                          aria-label="取り込んだネガティブを消す"
                          title="取り込んだネガティブを消す"
                          onClick={() => setImportedNegative(null)}
                          disabled={running}
                        >
                          ×
                        </button>
                      </>
                    )}
                  </div>
                )}
                <div style={{ display: "flex", gap: 8, flexWrap: "wrap", alignItems: "center" }}>
                  {saveName === null ? (
                    <button type="button" className="btn" onClick={() => { setSaveName(""); setSaved(null); }} disabled={!body.trim()}>
                      レシピ帳に保存
                    </button>
                  ) : (
                    <>
                      <label htmlFor="save-name" className="visually-hidden">
                        レシピの名前
                      </label>
                      <input id="save-name" className="input" style={{ flex: "1 1 180px" }} placeholder="レシピの名前" value={saveName} onChange={(e) => setSaveName(e.target.value)} />
                      <button type="button" className="btn primary" onClick={saveRecipe} disabled={!saveName.trim()}>
                        保存
                      </button>
                      <button type="button" className="btn" onClick={() => setSaveName(null)}>
                        やめる
                      </button>
                    </>
                  )}
                  {saved && <span style={{ color: "var(--good)", fontSize: 14 }}>{saved}</span>}
                </div>
                <RevisePanel body={body} baseModel={baseModel} issues={issues} disabled={running} onUse={setBody} />
              </div>
            </details>
          </section>

          {/* 2. 焼く（ふだん触るものだけ） */}
          <section className="card">
            <h2 className="step-title"><span className="step">2</span>焼き方</h2>
            <div className="field">
              <div style={{ display: "flex", justifyContent: "space-between", alignItems: "center", gap: 8 }}>
                <label htmlFor="ckpt">モデル</label>
                <button
                  type="button"
                  className="btn small"
                  onClick={refreshModels}
                  disabled={!connected || reloadingModels}
                  title="ComfyUI の models フォルダを読み直します（新しく入れたモデル・LoRA を出す）"
                >
                  {reloadingModels ? "読み直しています…" : "↻ モデルを読み直す"}
                </button>
              </div>
              {!connected ? (
                <div className="conn-hint" role="status">
                  <span>ComfyUI につながっていないので、モデルを選べません。起動すると一覧が出ます。</span>
                  <button type="button" className="btn primary" onClick={onStartComfy} disabled={comfyStarting}>
                    {comfyStarting ? "起動しています…（数十秒）" : "ComfyUI を起動する"}
                  </button>
                </div>
              ) : checkpoints.length > 0 ? (
                <select id="ckpt" className="select" value={checkpoint} onChange={(e) => setCheckpoint(e.target.value)} disabled={running}>
                  {!checkpoint && <option value="">選んでください</option>}
                  {checkpoint && !checkpoints.includes(checkpoint) && <option value={checkpoint}>{checkpoint}（ComfyUI に見つかりません）</option>}
                  {checkpoints.map((c) => (
                    <option key={c} value={c}>
                      {c}
                    </option>
                  ))}
                </select>
              ) : (
                <input id="ckpt" className="input" value={checkpoint} placeholder="例: anime-xl-v3.safetensors" onChange={(e) => setCheckpoint(e.target.value)} disabled={running} />
              )}
            </div>
            <div className="grid-2">
              <div className="field">
                <label htmlFor="base">ベースモデル</label>
                <select
                  id="base"
                  className="select"
                  value={baseModel}
                  onChange={(e) => {
                    setBaseModel(e.target.value as BaseModel);
                    setSizeOverride(null);
                  }}
                  disabled={running}
                >
                  {BASE_MODELS.map((b) => (
                    <option key={b.value} value={b.value}>
                      {b.label}
                    </option>
                  ))}
                </select>
              </div>
              <div className="field">
                <label htmlFor="orient">構図</label>
                <select
                  id="orient"
                  className="select"
                  value={orientation}
                  onChange={(e) => {
                    setOrientation(e.target.value as Orientation);
                    setSizeOverride(null);
                  }}
                  disabled={running}
                >
                  {ORIENTATIONS.map((o) => (
                    <option key={o.value} value={o.value}>
                      {o.label}
                    </option>
                  ))}
                </select>
              </div>
            </div>
            {warnings.length > 0 && (
              <div role="status" aria-label="焼成前のチェック" style={{ display: "flex", flexDirection: "column", gap: 6 }}>
                {warnings.map((x) => (
                  <p key={x.message} style={{ margin: 0, fontSize: 13, lineHeight: 1.6, color: x.level === "warn" ? "var(--warn)" : "var(--sub)" }}>
                    {x.level === "warn" ? "注意: " : "参考: "}
                    {x.message}
                  </p>
                ))}
              </div>
            )}
            {/* 細かい設定の今の値（変えるときは下の「そのほかの設定」） */}
            <dl className="settings-glance">
              <div>
                <dt>詳しい設定</dt>
                <dd>
                  {steps} ステップ・CFG {cfg}・{sampler}・{w}×{h}
                  {fixedSeed !== null && "・シード固定"}
                </dd>
              </div>
              <div>
                <dt>LoRA</dt>
                <dd>{loras.length > 0 ? loras.map((l) => `${l.name.split(/[\\/]/).pop()?.replace(/\.safetensors$/i, "")} ${l.strength}`).join("、") : "なし"}</dd>
              </div>
              {workflow && (
                <div>
                  <dt>ワークフロー</dt>
                  <dd>{workflow.name}</dd>
                </div>
              )}
            </dl>
          </section>
        </div>

        {/* 3. 焼く（本番か、試し焼きか） */}
        <div className="step-head">
          <h2 className="step-title"><span className="step">3</span>焼く</h2>
        </div>

        <div className="tabbed">
        {/* ブラウザのタブのように、下のカードとつなげて見せる */}
        <div role="tablist" aria-label="焼き方" className="chrome-tabs">
          <button type="button" role="tab" aria-selected={mode === "fire"} onClick={() => setMode("fire")}>
            本番で焼く
          </button>
          <button type="button" role="tab" aria-selected={mode === "tryout"} onClick={() => setMode("tryout")}>
            試し焼きで見比べる
          </button>
        </div>

        {mode === "fire" ? (
          <>
            <section className="card">
              <div className="fire-opts">
                  <div className="field fire-count">
                    <label htmlFor="target">焼き上がりの枚数</label>
                    <input
                      id="target"
                      className="input"
                      type="number"
                      min={1}
                      max={500}
                      value={target}
                      onChange={(e) => {
                        const n = Math.max(1, Number(e.target.value));
                        setTarget(n);
                        setMaxAttempts(n * 5);
                      }}
                      disabled={running}
                    />
                  </div>
                <div className="field fire-gate">
                  <span style={{ fontSize: 13, color: "var(--sub)" }}>品質ゲート（破綻や指示どおりでない画像を除く厳しさ）</span>
                  <div role="group" aria-label="品質ゲートの厳しさ" className="segmented">
                    {GATES.map((g) => (
                      <button key={g.value} type="button" aria-pressed={gate === g.value} onClick={() => setGate(g.value)} disabled={running}>
                        {g.label}
                      </button>
                    ))}
                  </div>
                </div>
              </div>
              <div className="fire-actions">
                {running ? (
                  <button type="button" className="btn big" onClick={() => api.cancelRun(baseUrl)}>
                    火を止める（中止）
                  </button>
                ) : (
                  <button type="button" className="btn primary big flame-btn" onClick={start} disabled={!composed || !connected || !body.trim()}>
                    火を入れる（{target} 枚焼く）
                  </button>
                )}
              </div>
              {!connected && <span className="muted">ComfyUI に接続すると焼けます。</span>}
              {!body.trim() && connected && !running && <span className="muted">本文を入れると焼けます。</span>}
              {error && (
                <p className="error" role="alert">
                  {error}
                </p>
              )}
            </section>

            {(update || running || pots.length > 0 || notice) && (
              <section className="card" aria-label="窯の中">
                <div style={{ display: "flex", justifyContent: "space-between", alignItems: "baseline", gap: 8 }}>
                  <h2>{update ? PHASE_TEXT[update.phase] : "窯の中"}</h2>
                  {update && (
                    <span style={{ fontSize: 22, fontWeight: 700 }}>
                      {fired} <span className="muted">/ {update.target}枚</span>
                    </span>
                  )}
                </div>
                {update && <Fuse value={fired} max={update.target} label="焼き上がりの枚数（導火線）" />}
                {(pots.length > 0 || running) && (
                  <div style={{ display: "flex", flexWrap: "wrap", gap: 6, minHeight: 34 }}>
                    {pots.map((x, i) => (
                      <Pot key={i} state={x.state} image={x.image} size={40} />
                    ))}
                    {running && update?.phase === "firing" && <Pot state="firing" size={40} />}
                  </div>
                )}
                {pots.some((x) => x.image) && <span className="muted">器にカーソルを合わせると、焼き上がった画像が見えます（窯出しでまとめて見られます）。</span>}
                <p className="muted" style={{ margin: 0 }}>
                  {update
                    ? `試行 ${fired + rejected} / 上限 ${update.maxAttempts}・棄却 ${rejected}（${VERDICT_LABEL.cracked} ${update.cracked}、${VERDICT_LABEL.bisque} ${update.bisque}）`
                    : "まだ何も焼いていません。"}
                </p>
                {update?.phase === "paused" && update.message && <p className="muted" style={{ margin: 0, color: "var(--warn)" }}>{update.message}</p>}
                {notice && <p className="muted" style={{ margin: 0, color: "var(--warn)" }}>{notice}</p>}
              </section>
            )}
          </>
        ) : (
          <TryOutPanel baseUrl={baseUrl} connected={connected} base={tryBase} onSend={(p) => {
            setMode("fire");
            applyPreset(p);
          }} />
        )}
        </div>

        {/* 4. そのほか（ふだんは閉じておく） */}
        <Fold id="fire.more" title="そのほかの設定" summary={moreSummary}>
          <section className="sub" aria-labelledby="more-composed">
            <h3 id="more-composed">できあがったプロンプト</h3>
            <p className="muted" style={{ margin: 0 }}>
              品質タグとネガティブは、LLM ではなくベースモデルごとのルールで付けます。
            </p>
            {composed ? (
              <>
                <span className="muted">ポジティブ</span>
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
          <section className="sub" aria-labelledby="more-lora">
            <h3 id="more-lora">LoRA</h3>
            {loras.map((l, i) => (
              <div key={l.name} style={{ display: "flex", gap: 8, alignItems: "center" }}>
                <span style={{ flex: 1, fontSize: 14, overflowWrap: "anywhere" }}>{l.name}</span>
                <label htmlFor={`lora-w-${i}`} className="visually-hidden">
                  {l.name} の強さ
                </label>
                <input
                  id={`lora-w-${i}`}
                  className="input"
                  type="number"
                  step={0.05}
                  min={-2}
                  max={2}
                  value={l.strength}
                  style={{ width: 84 }}
                  onChange={(e) => setLoras((cur) => cur.map((x, j) => (j === i ? { ...x, strength: Number(e.target.value) } : x)))}
                  disabled={running}
                />
                <button type="button" className="btn" style={{ minHeight: 40 }} aria-label={`${l.name} を外す`} onClick={() => setLoras((cur) => cur.filter((_, j) => j !== i))} disabled={running}>
                  外す
                </button>
              </div>
            ))}
            <div style={{ display: "flex", gap: 8 }}>
              <label htmlFor="lora-add" className="visually-hidden">
                足す LoRA
              </label>
              {availableLoras.length > 0 ? (
                <select id="lora-add" className="select" style={{ flex: 1, minWidth: 0 }} value={loraToAdd} onChange={(e) => setLoraToAdd(e.target.value)} disabled={running}>
                  <option value="">選んでください</option>
                  {availableLoras.filter((n) => !loras.some((l) => l.name === n)).map((n) => (
                    <option key={n} value={n}>
                      {n}
                    </option>
                  ))}
                </select>
              ) : (
                <input id="lora-add" className="input" style={{ flex: 1, minWidth: 0 }} placeholder="LoRA のファイル名" value={loraToAdd} onChange={(e) => setLoraToAdd(e.target.value)} disabled={running} />
              )}
              <button
                type="button"
                className="btn"
                onClick={() => {
                  addLora(loraToAdd.trim());
                  setLoraToAdd("");
                }}
                disabled={running || !loraToAdd.trim()}
              >
                追加
              </button>
            </div>
            <span className="muted">付随情報にトリガー語があれば、本文に自動で足します。</span>
          </section>
          <section className="sub" aria-labelledby="more-detail">
            <h3 id="more-detail">詳しい設定</h3>
            <div>
              <button type="button" className="btn" onClick={autoSet} disabled={running}>
                {ckptLabel} に合わせて自動で設定
              </button>
            </div>
            {autoReasons.length > 0 && (
              <ul className="muted" style={{ margin: 0, paddingLeft: 20, fontSize: 13 }}>
                {autoReasons.map((r) => (
                  <li key={r}>{r}</li>
                ))}
              </ul>
            )}
            <div className="grid-2">
              <div className="field">
                <label htmlFor="steps">ステップ数</label>
                <input id="steps" className="input" type="number" min={1} max={150} value={steps} onChange={(e) => setSteps(Number(e.target.value))} disabled={running} />
              </div>
              <div className="field">
                <label htmlFor="cfg">CFG</label>
                <input id="cfg" className="input" type="number" min={1} max={20} step={0.5} value={cfg} onChange={(e) => setCfg(Number(e.target.value))} disabled={running} />
              </div>
              <div className="field">
                <label htmlFor="sampler">サンプラー</label>
                <select id="sampler" className="select" value={sampler} onChange={(e) => setSampler(e.target.value)} disabled={running}>
                  {(samplers.includes(sampler) ? samplers : [sampler, ...samplers]).map((s) => (
                    <option key={s} value={s}>
                      {s}
                    </option>
                  ))}
                </select>
              </div>
              <div className="field">
                <label htmlFor="scheduler">スケジューラー</label>
                <select id="scheduler" className="select" value={scheduler} onChange={(e) => setScheduler(e.target.value)} disabled={running}>
                  {(schedulers.includes(scheduler) ? schedulers : [scheduler, ...schedulers]).map((s) => (
                    <option key={s} value={s}>
                      {s}
                    </option>
                  ))}
                </select>
              </div>
            </div>
            <p className="muted" style={{ margin: 0 }}>
              {sizeOverride ? `解像度 ${w} × ${h}（元の画像と同じ）` : `解像度 ${w} × ${h}（ベースモデルと構図から自動）`}
            </p>
            {fixedSeed !== null && (
              <div style={{ display: "flex", alignItems: "center", gap: 8, flexWrap: "wrap" }}>
                <span className="chip accent">シード固定 {fixedSeed}</span>
                <button type="button" className="btn" style={{ minHeight: 36 }} onClick={() => setFixedSeed(null)} disabled={running}>
                  固定をやめる
                </button>
              </div>
            )}
            <div className="field">
              <label htmlFor="workflow">ワークフロー</label>
              <select
                id="workflow"
                className="select"
                value={workflowId ?? ""}
                onFocus={reloadWorkflows}
                onChange={(e) => setWorkflowId(e.target.value ? Number(e.target.value) : null)}
                disabled={running}
              >
                <option value="">標準（txt2img）</option>
                {workflows.map((x) => (
                  <option key={x.id} value={x.id}>
                    {x.name}
                  </option>
                ))}
              </select>
              {workflow?.notes.map((n) => (
                <span key={n} className="muted">
                  {n}
                </span>
              ))}
              {workflows.length === 0 && <span className="muted">自作のワークフローは設定画面で読み込めます。</span>}
            </div>
          </section>
          <section className="sub" aria-labelledby="more-judge">
            <h3 id="more-judge">判定</h3>
            <div className="field">
              <label htmlFor="max">試行の上限（ここまで焼いてもそろわなければ止める）</label>
              <input id="max" className="input" type="number" min={target} value={maxAttempts} onChange={(e) => setMaxAttempts(Number(e.target.value))} disabled={running} />
            </div>
            <div className="field">
              <label htmlFor="keytags">外れたら素焼きにするタグ（カンマ区切り）</label>
              <input id="keytags" className="input" placeholder="例: umbrella, silver hair" value={keyTags} onChange={(e) => setKeyTags(e.target.value)} disabled={running} />
            </div>
            <span className="muted">
              真っ黒・単色はひび割れ、指示したタグが出ていなければ素焼きにします（タグ判定には ComfyUI の WD14 Tagger ノードが必要）。
            </span>
          </section>
          <section className="sub" aria-labelledby="more-queue">
            <h3 id="more-queue">予約（キュー）</h3>
            <div style={{ display: "flex", gap: 8, flexWrap: "wrap", alignItems: "flex-end" }}>
              <div className="field" style={{ flex: 1, minWidth: 180 }}>
                <label htmlFor="queue-at">開始時刻（空なら順番が来しだい）</label>
                <input id="queue-at" className="input" type="datetime-local" value={queueAt} onChange={(e) => setQueueAt(e.target.value)} />
              </div>
              <button type="button" className="btn" onClick={enqueue} disabled={!composed || !body.trim()}>
                キューに入れる
              </button>
            </div>
            {queued && <span className="muted">{queued}</span>}
            <QueuePanel refreshKey={queueKey} />
          </section>
        </Fold>
      </div>
      <RecipePicker open={pickerOpen} onClose={() => setPickerOpen(false)} onPick={pickRecipe} />
    </>
  );
}
