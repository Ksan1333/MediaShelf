// ろくろ: 焼いた画像・作例・手持ちの画像を、短い動画にする（Wan 2.2）。焼成の画面と同じ 1・2・3 の並び。
import { useCallback, useEffect, useMemo, useRef, useState } from "react";
import { open as openDialog } from "@tauri-apps/plugin-dialog";
import {
  api,
  fileUrl,
  formatBytes,
  inTauri,
  onEvent,
  TIERS,
  type Clip,
  type DownloadUpdate,
  type MotionIdea,
  type OutItem,
  type RokuroItem,
  type RokuroPlan,
  type RokuroSetupStatus,
  type RokuroUpdate,
  type Settings,
  type StepProgress,
  type Tier,
  type Orientation,
} from "../lib/api";
import { PageHeader } from "../components/PageHeader";
import { LoadMore } from "../components/LoadMore";
import { ClipCard, ClipDetail, useClipOps } from "../components/ClipsPanel";
import { openMenu, toast } from "../components/Overlay";

/** ほかの画面から渡す、動かす画像 */
export interface RokuroSource {
  kind: "image" | "ref" | "file";
  id: number | null;
  path: string;
  prompt: string | null;
}

interface Item extends RokuroSource {
  key: string;
  motion: string;
  ideas: MotionIdea[] | null;
  suggesting: boolean;
  plan: RokuroPlan | null;
  error: string | null;
}

/** 動きのひな形（押すと動きの欄に足す） */
const MOTION_CHIPS: { label: string; text: string }[] = [
  { label: "カメラが寄る", text: "The camera slowly pushes in." },
  { label: "カメラが引く", text: "The camera slowly pulls back." },
  { label: "カメラが回り込む", text: "The camera slowly orbits around the subject." },
  { label: "横に流す", text: "The camera pans slowly to the right." },
  { label: "髪と服が風に揺れる", text: "A gentle breeze moves the hair and clothes." },
  { label: "まばたき・ほほえむ", text: "The subject blinks and smiles softly." },
  { label: "振り向く", text: "The subject turns their head toward the camera." },
  { label: "雨・雪が降る", text: "Rain falls steadily in the background." },
  { label: "光がゆらぐ", text: "Soft light flickers and shifts across the scene." },
  { label: "ほぼ止める", text: "Very subtle motion, the scene stays almost still." },
];

/** 焼き上がり・作例を選ぶ欄で、1 回に読む件数 */
const PICK_PAGE = 60;

/**
 * 回している間のろくろ。台が回り、その上で回している画像（土）がゆっくり形を変える。
 * 冷めるのを待つ間は台をゆっくりにする。動きを減らす設定なら回さない。
 */
function RokuroWheel({ image, phase, label, pct }: { image: string | null; phase: RokuroUpdate["phase"]; label: string; pct: number | null }) {
  const slow = phase === "paused";
  return (
    <div className={`rokuro-wheel${slow ? " slow" : ""}`} role="img" aria-label={`${label}${pct != null ? `（${pct}%）` : ""}`}>
      <div className="rokuro-wheel-stage">
        <div className="rokuro-clay">{image ? <img src={fileUrl(image)} alt="" /> : <span className="rokuro-clay-plain" />}</div>
        <div className="rokuro-disc" aria-hidden="true">
          <div className="rokuro-disc-top" />
        </div>
        <div className="rokuro-base" aria-hidden="true" />
        <span className="rokuro-chip c1" aria-hidden="true" />
        <span className="rokuro-chip c2" aria-hidden="true" />
        <span className="rokuro-chip c3" aria-hidden="true" />
      </div>
      <div className="rokuro-wheel-text">
        <strong>{label}</strong>
        {pct != null && <span className="muted">{pct}%</span>}
      </div>
    </div>
  );
}

const PHASE_TEXT: Record<RokuroUpdate["phase"], string> = {
  preparing: "ろくろを準備しています…",
  suggesting: "動きの案を考えています…",
  throwing: "挽いています…",
  joining: "つないでいます…",
  paused: "冷めるのを待っています…",
  notice: "挽いています…",
  clip: "1 本できました",
  done: "挽き終えました",
  gave_up: "挽き上がりが足りないまま終えました",
  cancelled: "止めました",
  error: "止まりました",
};

// 段ごとの大きさ（長辺・短辺・正方形。kiln-core の rokuro.rs の段の既定と同じ）
const TIER_SIZES: Record<Tier, [number, number, number]> = { trial: [640, 352, 480], standard: [1280, 704, 960], high: [832, 480, 640] };
const ORIENTS: { value: Orientation; label: string }[] = [
  { value: "landscape", label: "横長" },
  { value: "portrait", label: "縦長" },
  { value: "square", label: "正方形" },
];

const fmtMin = (ms: number) => {
  const m = Math.round(ms / 60000);
  return m < 1 ? "1 分未満" : m < 60 ? `約 ${m} 分` : `約 ${Math.floor(m / 60)} 時間 ${m % 60} 分`;
};

let keySeq = 0;
const toItem = (s: RokuroSource): Item => ({ ...s, key: `i${++keySeq}`, motion: "", ideas: null, suggesting: false, plan: null, error: null });

export function RokuroScreen({
  settings,
  connected,
  onNeedComfy,
  downloads,
  incoming,
  active,
  onOpenKilnOut,
  onOpenSettings,
  videoMode = "img2vid",
  embedded = false,
}: {
  settings: Settings;
  /** ComfyUI を使える（つながっている・必要になったら Kiln が起動する） */
  connected: boolean;
  /** この画面を使い始めたときに呼ぶ（必要なときに起動する設定なら、ComfyUI を起動する） */
  onNeedComfy?: () => void;
  downloads: DownloadUpdate[];
  incoming: { items: RokuroSource[]; nonce: number } | null;
  active: boolean;
  onOpenKilnOut: () => void;
  onOpenSettings: () => void;
  /** 焼成の画面のタブ: img2vid（画像を動かす）・txt2vid（文だけから。試しと標準の段） */
  videoMode?: "img2vid" | "txt2vid";
  /** 焼成の画面のタブの中に出すとき、見出しを出さない */
  embedded?: boolean;
}) {
  const rs = settings.rokuro;
  const [setup, setSetup] = useState<RokuroSetupStatus | null>(null);
  const [installing, setInstalling] = useState<string | null>(null);
  const [items, setItems] = useState<Item[]>([]);
  const [sel, setSel] = useState(0);
  const [tier, setTier] = useState<Tier>(rs.tier);
  const [frames, setFrames] = useState<number>(TIERS.find((t) => t.value === rs.tier)?.defaultFrames ?? 49);
  const [count, setCount] = useState(rs.count);
  const [seed, setSeed] = useState<string>("");
  const [fast, setFast] = useState(false);
  const [jp, setJp] = useState("");
  const [translating, setTranslating] = useState(false);
  const [running, setRunning] = useState(false);
  const [update, setUpdate] = useState<RokuroUpdate | null>(null);
  const [progress, setProgress] = useState<StepProgress | null>(null);
  const [jobId, setJobId] = useState<number | null>(null);
  const [results, setResults] = useState<Clip[]>([]);
  const [openClip, setOpenClip] = useState<number | null>(null);
  const [pickerOpen, setPickerOpen] = useState(false);
  const [recent, setRecent] = useState<OutItem[]>([]);
  const [recentMore, setRecentMore] = useState(false);
  const [recentBusy, setRecentBusy] = useState(false);
  const [pickerEl, setPickerEl] = useState<HTMLDivElement | null>(null);
  // 回している画像（回し始めたときの並び。回している間に並びを変えても、絵がずれないように）
  const runPaths = useRef<string[]>([]);

  const tierInfo = TIERS.find((t) => t.value === tier) ?? TIERS[0];
  const cur = items[sel] ?? null;
  // txt2vid: 文と構図だけで挽く（画像を使わない。高画質の段は画像が要るので使えない）
  const textMode = videoMode === "txt2vid";
  const [textPrompt, setTextPrompt] = useState("");
  const [orient, setOrient] = useState<Orientation>("landscape");
  useEffect(() => {
    if (textMode && tier === "high") {
      setTier("standard");
      setFrames(TIERS.find((t) => t.value === "standard")?.defaultFrames ?? 121);
      setFast(false);
    }
  }, [textMode, tier]);

  // ---- 準備 ----
  const reloadSetup = useCallback(() => {
    api.rokuroSetupStatus().then(setSetup).catch(() => setSetup(null));
  }, []);
  useEffect(() => {
    if (active) reloadSetup();
  }, [active, reloadSetup]);
  const set = (key: string) => setup?.sets.find((s) => s.key === key);
  const needSet = tier === "high" ? set("high") : set("standard");
  const ready = !!needSet?.ready && (!fast || !!set("fast")?.ready);
  const rokuroDownloads = downloads.filter((d) => setup?.sets.some((s) => s.files.some((f) => f.name === d.name)));

  async function install(key: "standard" | "high" | "fast") {
    setInstalling(key);
    try {
      const started = await api.rokuroSetupInstall(key);
      toast(started.length > 0 ? `${started.length} 個のファイルを取り始めました（素材の画面でも進み具合を見られます）` : "要るファイルはそろっています", "good");
    } catch (e) {
      toast(String(e), "bad");
    } finally {
      setInstalling(null);
      reloadSetup();
    }
  }
  async function installGguf() {
    setInstalling("gguf");
    try {
      toast(await api.rokuroInstallGguf(), "good");
    } catch (e) {
      toast(String(e), "bad");
    } finally {
      setInstalling(null);
      reloadSetup();
    }
  }
  // ダウンロードが終わったら読み直す
  const doneCount = rokuroDownloads.filter((d) => d.state === "done").length;
  useEffect(() => {
    if (doneCount > 0) reloadSetup();
  }, [doneCount, reloadSetup]);

  // ---- 画像 ----
  const addSources = useCallback((sources: RokuroSource[]) => {
    if (sources.length === 0) return;
    setItems((list) => {
      const fresh = sources.filter((s) => !list.some((i) => i.path === s.path)).map(toItem);
      setSel(list.length);
      return [...list, ...fresh];
    });
  }, []);
  useEffect(() => {
    if (incoming) addSources(incoming.items);
  }, [incoming, addSources]);

  // 段・長さが変わったら、切り抜く枠と時間の目安を読み直す
  const planKey = items.map((i) => i.path).join("|");
  useEffect(() => {
    if (!inTauri()) return;
    let alive = true;
    for (const it of items) {
      api
        .rokuroPlan(it.path, tier, frames, fast)
        .then((plan) => alive && setItems((list) => list.map((x) => (x.key === it.key ? { ...x, plan, error: null } : x))))
        .catch((e) => alive && setItems((list) => list.map((x) => (x.key === it.key ? { ...x, plan: null, error: String(e) } : x))));
    }
    return () => {
      alive = false;
    };
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [planKey, tier, frames, fast]);

  const patch = (key: string, p: Partial<Item>) => setItems((list) => list.map((x) => (x.key === key ? { ...x, ...p } : x)));

  async function suggest(it: Item) {
    patch(it.key, { suggesting: true });
    try {
      const ideas = await api.rokuroSuggest(it.path, it.prompt);
      setItems((list) => list.map((x) => (x.key === it.key ? { ...x, ideas, suggesting: false, motion: x.motion || ideas[0]?.motion || "" } : x)));
    } catch (e) {
      patch(it.key, { suggesting: false });
      toast(String(e), "bad");
    }
  }
  // 足した画像は、設定で決めていれば案を自動で頼む（挽いている間は頼まない）
  useEffect(() => {
    if (!rs.auto_suggest || running || !settings.vision_model) return;
    const next = items.find((i) => i.ideas === null && !i.suggesting && !i.motion);
    if (next) void suggest(next);
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [items.length, running]);

  async function pickFiles() {
    try {
      const picked = await openDialog({ multiple: true, directory: false, filters: [{ name: "画像（PNG・JPEG・WebP）", extensions: ["png", "jpg", "jpeg", "webp"] }] });
      const list = Array.isArray(picked) ? picked : typeof picked === "string" ? [picked] : [];
      addSources(list.map((path) => ({ kind: "file", id: null, path, prompt: null })));
    } catch (e) {
      toast(`画像を選べませんでした: ${String(e)}`, "bad");
    }
  }
  // 焼き上がり・作例を、下までスクロールしたら次の分を読む（新しい順。読むたびに先頭から n 件を取り直す）
  const loadRecent = useCallback((n: number) => {
    setRecentBusy(true);
    api
      .outItems({ filter: "all", tags: [], day: null }, n + 1)
      .then((list) => {
        setRecentMore(list.length > n);
        setRecent(list.slice(0, n));
      })
      .catch(() => {
        setRecent([]);
        setRecentMore(false);
      })
      .finally(() => setRecentBusy(false));
  }, []);
  async function openPicker() {
    setPickerOpen((v) => !v);
    if (recent.length === 0) loadRecent(PICK_PAGE);
  }
  const fromOut = (it: OutItem): RokuroSource =>
    it.kind === "image" ? { kind: "image", id: it.id, path: it.path, prompt: it.positive } : { kind: "ref", id: it.id, path: it.filePath, prompt: it.prompt ?? null };

  async function translate() {
    if ((!cur && !textMode) || !jp.trim()) return;
    setTranslating(true);
    try {
      const idea = await api.rokuroTranslate(jp.trim());
      if (textMode) setTextPrompt(idea.motion);
      else if (cur) patch(cur.key, { motion: idea.motion });
      setJp("");
    } catch (e) {
      toast(String(e), "bad");
    } finally {
      setTranslating(false);
    }
  }

  // ---- 挽く ----
  useEffect(() => {
    api
      .rokuroCurrent()
      .then((id) => {
        if (id != null) {
          setRunning(true);
          setJobId(id);
        }
      })
      .catch(() => {});
  }, []);
  const loadResults = useCallback((id: number) => {
    api
      .listClips({ jobId: id, verdict: null, limit: 200 })
      .then(setResults)
      .catch(() => {});
  }, []);
  useEffect(
    () =>
      onEvent<RokuroUpdate>("rokuro-update", (u) => {
        setUpdate(u);
        setJobId(u.jobId);
        const end = u.phase === "done" || u.phase === "gave_up" || u.phase === "cancelled" || u.phase === "error";
        setRunning(!end);
        if (u.phase === "clip" || end) loadResults(u.jobId);
        if (end) setProgress(null);
        if (u.phase === "notice" && u.message) toast(u.message, "warn");
        if (end && u.message && u.phase !== "done") toast(u.message, u.phase === "cancelled" ? "info" : "bad");
      }),
    [loadResults],
  );
  useEffect(() => onEvent<StepProgress>("rokuro-progress", setProgress), []);

  const request = () => ({
    items: textMode
      ? [{ sourceKind: "text" as const, sourceId: null, sourcePath: "", sourcePrompt: null, parentClipId: null, motion: textPrompt.trim() }]
      : items.map<RokuroItem>((i) => ({ sourceKind: i.kind, sourceId: i.id, sourcePath: i.path, sourcePrompt: i.prompt, parentClipId: null, motion: i.motion.trim() })),
    orientation: textMode ? orient : null,
    tier,
    frames,
    count,
    seed: seed.trim() === "" ? null : Math.max(0, Math.floor(Number(seed)) || 0),
    steps: null,
    cfg: null,
    fast: fast && tier === "high",
    negative: null,
  });
  const sizeText = (() => {
    const t = TIER_SIZES[tier];
    return orient === "portrait" ? `${t[1]}×${t[0]}` : orient === "square" ? `${t[2]}×${t[2]}` : `${t[0]}×${t[1]}`;
  })();
  const nothing = textMode ? !textPrompt.trim() : items.length === 0;
  const blocked = nothing ? (textMode ? "どんな動画にするかを書いてください" : "動かす画像を足してください") : !ready ? "先に「ろくろを準備する」でモデルを入れてください" : !connected ? "ComfyUI に接続できません" : null;

  async function start() {
    if (blocked || running) return;
    try {
      const id = await api.rokuroStart(request());
      runPaths.current = textMode ? [] : items.map((i) => i.path);
      setJobId(id);
      setRunning(true);
      setResults([]);
      setUpdate(null);
    } catch (e) {
      toast(String(e), "bad");
    }
  }
  async function enqueue() {
    if (nothing) return;
    try {
      await api.rokuroEnqueue(request());
      toast("ろくろを予約に入れました（焼成の画面の予約の一覧に出ます）", "good");
    } catch (e) {
      toast(String(e), "bad");
    }
  }
  const startRef = useRef(start);
  startRef.current = start;
  useEffect(() => {
    if (!active) return;
    const onKey = (e: KeyboardEvent) => {
      if (!e.ctrlKey || e.key !== "Enter" || e.isComposing || e.repeat) return;
      e.preventDefault();
      void startRef.current();
    };
    window.addEventListener("keydown", onKey);
    return () => window.removeEventListener("keydown", onKey);
  }, [active]);

  const ops = useClipOps(() => jobId != null && loadResults(jobId));
  const estimate = useMemo(() => {
    const per = items.map((i) => i.plan?.estimateMs).find((x) => x != null);
    return per != null ? per * count * items.length : null;
  }, [items, count]);
  const pct = update && update.count > 0 ? Math.round(((update.item * update.count + update.shaped + (progress?.fraction ?? 0)) / (update.items * update.count)) * 100) : null;

  return (
    <>
      {!embedded && <PageHeader title="ろくろ" note="焼いた画像を、短い動画にする" />}
      {/* 使い始めたら（押す・入力欄に入る）、ComfyUI を起動する（必要なときに起動する設定のとき） */}
      <div className="stack wide rokuro-page" onPointerDownCapture={onNeedComfy} onFocusCapture={onNeedComfy}>
        {setup && !ready && (
          <section className="card rokuro-setup" aria-label="ろくろの準備">
            <h2 className="step-title">ろくろを準備する</h2>
            {!setup.hasModelsRoot ? (
              <p>
                動画のモデルは ComfyUI の models に入れます。先に設定で ComfyUI のインストール先を指定してください。{" "}
                <button type="button" className="btn" onClick={onOpenSettings}>
                  設定を開く
                </button>
              </p>
            ) : (
              <>
                <p className="muted">
                  動画のモデル（Wan 2.2）を Hugging Face から入れます。空き {setup.freeBytes != null ? formatBytes(setup.freeBytes) : "不明"}。
                </p>
                {setup.sets
                  .filter((s) => s.key !== "fast" || tier === "high")
                  .map((s) => (
                    <div key={s.key} className="rokuro-set">
                      <div>
                        <strong>{s.label}</strong>
                        <span className="muted">
                          {" "}
                          {s.ready ? "そろっています" : s.needBytes > 0 ? `あと ${formatBytes(s.needBytes)}` : s.files.some((f) => f.state === "off") ? "OFF（退避先）にあります" : ""}
                          {s.missingNodes.length > 0 && `・拡張ノードが要ります（${s.missingNodes.join("、")}）`}
                        </span>
                      </div>
                      {!s.ready && (
                        <div className="row-actions">
                          {s.files.some((f) => f.state !== "on") && (
                            <button type="button" className="btn soft" onClick={() => void install(s.key)} disabled={installing !== null}>
                              {installing === s.key ? "始めています…" : "モデルを入れる"}
                            </button>
                          )}
                          {s.missingNodes.length > 0 && (
                            <button type="button" className="btn" onClick={() => void installGguf()} disabled={installing !== null} title={`${setup.gguf.repo} の決めた版（${setup.gguf.commit.slice(0, 7)}）を入れます。入れたら ComfyUI を起動し直してください`}>
                              {installing === "gguf" ? "入れています…" : `${setup.gguf.name} を入れる`}
                            </button>
                          )}
                        </div>
                      )}
                    </div>
                  ))}
                {rokuroDownloads.length > 0 && (
                  <ul className="rokuro-dl">
                    {rokuroDownloads.map((d) => (
                      <li key={d.key}>
                        <span>{d.name}</span>
                        <progress value={d.received} max={d.total ?? undefined} aria-label={`${d.name} の進み具合`} />
                        <span className="muted">{d.state === "done" ? "済み" : d.state === "error" ? (d.message ?? "失敗") : d.total ? `${Math.round((d.received / d.total) * 100)}%` : formatBytes(d.received)}</span>
                      </li>
                    ))}
                  </ul>
                )}
              </>
            )}
          </section>
        )}

        <div className="rokuro-top">
          {/* txt2vid: 1. どんな動画にするか（文と構図） */}
          {textMode && (
            <section className="card">
              <h2 className="step-title">
                <span className="step">1</span>どんな動画にしますか？
              </h2>
              <div className="field">
                <label htmlFor="t2v-prompt">場面と動き（英語）</label>
                <textarea id="t2v-prompt" className="textarea" rows={5} value={textPrompt} onChange={(e) => setTextPrompt(e.target.value)} placeholder="例: A small paper boat drifts down a rainy street at dusk, the camera slowly follows it." />
              </div>
              <div className="field">
                <label htmlFor="t2v-jp">日本語で書いて英語にする</label>
                <div className="input-row">
                  <input
                    id="t2v-jp"
                    className="input"
                    value={jp}
                    onChange={(e) => setJp(e.target.value)}
                    onKeyDown={(e) => {
                      if (e.key === "Enter" && !e.nativeEvent.isComposing && !e.ctrlKey) void translate();
                    }}
                    placeholder="例: 夕方の雨の路地を、紙の舟がゆっくり流れていく"
                  />
                  <button type="button" className="btn" onClick={() => void translate()} disabled={translating || !jp.trim() || !settings.llm.model}>
                    {translating ? "訳しています…" : "英語にする"}
                  </button>
                </div>
              </div>
              <div className="chips-row" role="group" aria-label="動きのひな形">
                {MOTION_CHIPS.map((c) => (
                  <button key={c.label} type="button" className="chip chip-btn" onClick={() => setTextPrompt((t) => (t.trim() ? `${t.trim()} ${c.text}` : c.text))} title={c.text}>
                    {c.label}
                  </button>
                ))}
              </div>
              <div className="field">
                <span className="field-label" id="t2v-orient">
                  構図
                </span>
                <div role="group" aria-labelledby="t2v-orient" className="segmented">
                  {ORIENTS.map((o) => (
                    <button key={o.value} type="button" aria-pressed={orient === o.value} onClick={() => setOrient(o.value)}>
                      {o.label}
                    </button>
                  ))}
                </div>
                <span className="muted">{sizeText}。画像を使わず、文だけから挽きます（試しと標準の段）。</span>
              </div>
            </section>
          )}
          {/* 1. 動かす画像 */}
          {!textMode && (
          <section className="card">
            <h2 className="step-title">
              <span className="step">1</span>どの画像を動かしますか？
            </h2>
            <div className="row-actions">
              <button type="button" className="btn" onClick={() => void openPicker()} aria-expanded={pickerOpen}>
                焼き上がり・作例から選ぶ
              </button>
              <button type="button" className="btn" onClick={() => void pickFiles()}>
                ファイルから選ぶ
              </button>
              <button type="button" className="btn" onClick={onOpenKilnOut} title="窯出しで画像を右クリック →「ろくろに掛ける」でも足せます">
                窯出しを開く
              </button>
            </div>
            {pickerOpen && (
              <div className="rokuro-picker" role="list" aria-label="最近の焼き上がりと作例" ref={setPickerEl}>
                {recent.length === 0 && <p className="muted">焼き上がり・作例がありません</p>}
                {recent.map((it) => {
                  const src = fromOut(it);
                  const thumb = it.kind === "image" ? it.path : (it.thumbPath ?? it.filePath);
                  const added = items.some((i) => i.path === src.path);
                  return (
                    <button key={`${it.kind}-${it.id}`} type="button" role="listitem" className={`rokuro-pick${added ? " added" : ""}`} onClick={() => addSources([src])} title={added ? "足してあります" : "足す"}>
                      <img src={fileUrl(thumb)} alt="" loading="lazy" />
                    </button>
                  );
                })}
                {recentMore && <LoadMore root={pickerEl} busy={recentBusy} onMore={() => loadRecent(recent.length + PICK_PAGE)} label={`さらに読み込む（${recent.length} 件表示中）`} />}
              </div>
            )}
            {items.length === 0 ? (
              <p className="muted">画像を足すと、ここに並びます。切り抜く範囲（段の大きさに合わせて真ん中を使います）も見られます。</p>
            ) : (
              <div className="rokuro-items" role="listbox" aria-label="動かす画像">
                {items.map((it, i) => (
                  <div
                    key={it.key}
                    role="option"
                    aria-selected={i === sel}
                    className={`rokuro-item${i === sel ? " on" : ""}`}
                    onClick={() => setSel(i)}
                    onContextMenu={(e) =>
                      openMenu(e, [
                        { label: "この画像の動きを決める", onSelect: () => setSel(i) },
                        { label: "動きの案を出す（Vision LLM）", onSelect: () => void suggest(it), disabled: it.suggesting || running || !settings.vision_model },
                        { label: "この動きをほかの画像にも", onSelect: () => setItems((list) => list.map((x) => ({ ...x, motion: it.motion }))), disabled: !it.motion.trim() || items.length < 2 },
                        "separator",
                        { label: "先頭へ", onSelect: () => setItems((list) => [list[i], ...list.filter((_, j) => j !== i)]), disabled: i === 0 || running },
                        "separator",
                        {
                          label: "外す",
                          onSelect: () => {
                            setItems((list) => list.filter((x) => x.key !== it.key));
                            setSel((s) => Math.max(0, Math.min(s, items.length - 2)));
                          },
                          disabled: running,
                          danger: true,
                        },
                      ])
                    }
                  >
                    <div className="rokuro-frame">
                      <img src={fileUrl(it.path)} alt="" />
                      {it.plan && (
                        <span
                          className="rokuro-crop"
                          style={{
                            left: `${(it.plan.crop.x / it.plan.sourceWidth) * 100}%`,
                            top: `${(it.plan.crop.y / it.plan.sourceHeight) * 100}%`,
                            width: `${(it.plan.crop.width / it.plan.sourceWidth) * 100}%`,
                            height: `${(it.plan.crop.height / it.plan.sourceHeight) * 100}%`,
                          }}
                          aria-hidden="true"
                        />
                      )}
                    </div>
                    <div className="rokuro-item-meta">
                      <span>{it.plan ? `${it.plan.size.width}×${it.plan.size.height}` : it.error ? "読めません" : "…"}</span>
                      <span className="muted rokuro-item-motion">{it.suggesting ? "案を考えています…" : it.motion || "動きはまだ"}</span>
                    </div>
                    <button
                      type="button"
                      className="icon-btn rokuro-remove"
                      aria-label="外す"
                      title="外す"
                      onClick={(e) => {
                        e.stopPropagation();
                        setItems((list) => list.filter((x) => x.key !== it.key));
                        setSel((s) => Math.max(0, Math.min(s, items.length - 2)));
                      }}
                      disabled={running}
                    >
                      ×
                    </button>
                  </div>
                ))}
              </div>
            )}
          </section>
          )}

          {/* 2. 動かし方 */}
          <section className="card">
            <h2 className="step-title">
              <span className="step">2</span>動かし方
            </h2>
            {textMode ? null : cur ? (
              <>
                <div className="field">
                  <label htmlFor="rokuro-motion">動き（英語。選んでいる画像に使います）</label>
                  <textarea id="rokuro-motion" className="textarea" rows={3} value={cur.motion} onChange={(e) => patch(cur.key, { motion: e.target.value })} placeholder="例: The camera slowly pushes in, a gentle breeze moves the hair." />
                </div>
                <div className="row-actions">
                  <button type="button" className="btn soft" onClick={() => void suggest(cur)} disabled={cur.suggesting || running || !settings.vision_model} title={settings.vision_model ? "画像を見て、動きの案を 3 つ出します" : "設定で画像を見る LLM（Vision）を選ぶと使えます"}>
                    {cur.suggesting ? "考えています…" : "案を出す（Vision LLM）"}
                  </button>
                  {items.length > 1 && (
                    <button type="button" className="btn" onClick={() => setItems((list) => list.map((x) => ({ ...x, motion: cur.motion })))} disabled={!cur.motion.trim()}>
                      ほかの画像にも同じ動き
                    </button>
                  )}
                </div>
                {cur.ideas && cur.ideas.length > 0 && (
                  <div className="rokuro-ideas" role="list" aria-label="動きの案">
                    {cur.ideas.map((idea) => (
                      <button key={idea.motion} type="button" role="listitem" className={`rokuro-idea${cur.motion === idea.motion ? " on" : ""}`} onClick={() => patch(cur.key, { motion: idea.motion })}>
                        <strong>{idea.summaryJa}</strong>
                        <span className="muted">{idea.motion}</span>
                      </button>
                    ))}
                  </div>
                )}
                <div className="chips-row" role="group" aria-label="動きのひな形">
                  {MOTION_CHIPS.map((c) => (
                    <button key={c.label} type="button" className="chip chip-btn" onClick={() => patch(cur.key, { motion: cur.motion.trim() ? `${cur.motion.trim()} ${c.text}` : c.text })} title={c.text}>
                      {c.label}
                    </button>
                  ))}
                </div>
                <div className="field">
                  <label htmlFor="rokuro-jp">日本語で書いて英語にする</label>
                  <div className="input-row">
                    <input
                      id="rokuro-jp"
                      className="input"
                      value={jp}
                      onChange={(e) => setJp(e.target.value)}
                      onKeyDown={(e) => {
                        if (e.key === "Enter" && !e.nativeEvent.isComposing && !e.ctrlKey) void translate();
                      }}
                      placeholder="例: ゆっくり振り向いて、ほほえむ"
                    />
                    <button type="button" className="btn" onClick={() => void translate()} disabled={translating || !jp.trim() || !settings.llm.model}>
                      {translating ? "訳しています…" : "英語にする"}
                    </button>
                  </div>
                </div>
              </>
            ) : (
              <p className="muted">画像を選ぶと、動きを決められます。</p>
            )}
            <div className="field">
              <span className="field-label" id="rokuro-tier">
                段
              </span>
              <div role="group" aria-labelledby="rokuro-tier" className="segmented">
                {TIERS.map((t) => (
                  <button
                    key={t.value}
                    type="button"
                    disabled={textMode && t.value === "high"}
                    aria-pressed={tier === t.value}
                    onClick={() => {
                      setTier(t.value);
                      setFrames(t.defaultFrames);
                      if (t.value !== "high") setFast(false);
                    }}
                    title={textMode && t.value === "high" ? "高画質の段（I2V-A14B）は画像が要るので、文から動画では使えません" : t.note}
                  >
                    {t.label}
                  </button>
                ))}
              </div>
              <span className="muted">{tierInfo.note}</span>
            </div>
            <div className="grid-2">
              <div className="field">
                <label htmlFor="rokuro-frames">長さ</label>
                <select id="rokuro-frames" className="select" value={frames} onChange={(e) => setFrames(Number(e.target.value))}>
                  {tierInfo.frames.map((f) => (
                    <option key={f} value={f}>
                      {(f / tierInfo.fps).toFixed(1)} 秒（{f} コマ）
                    </option>
                  ))}
                </select>
              </div>
              <div className="field">
                <label htmlFor="rokuro-seed">シード（空なら毎回新しく）</label>
                <input id="rokuro-seed" className="input" inputMode="numeric" value={seed} onChange={(e) => setSeed(e.target.value.replace(/[^0-9]/g, ""))} placeholder="おまかせ" />
              </div>
            </div>
            {tier === "high" && (
              <label className="check-line">
                <input type="checkbox" checked={fast} onChange={(e) => setFast(e.target.checked)} />
                速く挽く（Lightning の LoRA で 4 ステップ。動きは少し大人しくなります）
              </label>
            )}
          </section>
        </div>

        {/* 3. 結果 */}
        {(results.length > 0 || running) && (
          <section className="card">
            <h2 className="step-title">
              <span className="step">3</span>挽き上がり
            </h2>
            {running && <RokuroWheel image={update ? (runPaths.current[update.item] ?? items[update.item]?.path ?? null) : (runPaths.current[0] ?? null)} phase={update?.phase ?? "preparing"} label={update ? PHASE_TEXT[update.phase] : "ろくろを回しています…"} pct={pct} />}
            {results.length === 0 ? (
              <p className="muted">1 本できるたびに、ここに並びます。</p>
            ) : (
              <div className="clip-grid">
                {results.map((c, i) => (
                  <ClipCard key={c.id} clip={c} ops={ops} onOpen={() => setOpenClip(i)} />
                ))}
              </div>
            )}
            <p className="muted">{textMode ? "へたり（止まっている・ちらつく）は、" : "へたり（止まっている・ちらつく・元の絵から離れた）は、"}窯出しの「動画」の「へたり」に入ります。</p>
          </section>
        )}
      </div>

      {/* 下の帯: 本数・ろくろを回す（挽いている間は進み具合と「止める」） */}
      <div className={`fire-bar${running ? " running" : ""}`} role="region" aria-label="ろくろを回す">
        <div className="fire-bar-inner">
          {running ? (
            <>
              <div className="bar-progress">
                <div className="bar-progress-text">
                  <strong>{update ? PHASE_TEXT[update.phase] : "ろくろを回しています…"}</strong>
                  {update && update.items > 0 && (
                    <span className="bar-count">
                      画像 {Math.min(update.item + 1, update.items)} / {update.items}・{update.shaped} / {update.count} 本{pct != null ? `・${pct}%` : ""}
                    </span>
                  )}
                  {update && (
                    <span className="muted">
                      試行 {update.attempts} / {update.maxAttempts}
                      {progress?.step != null && progress.steps != null ? `・ステップ ${progress.step} / ${progress.steps}` : ""}
                      {update.estimateMs != null ? `・1 本あたり${fmtMin(update.estimateMs)}` : ""}
                    </span>
                  )}
                </div>
                <progress className="rokuro-progress" value={pct ?? undefined} max={100} aria-label="ろくろの進み具合" />
              </div>
              <button type="button" className="btn big stop-btn" onClick={() => void api.cancelRun(settings.comfy_url)}>
                止める
              </button>
            </>
          ) : (
            <>
              <div className="bar-field">
                <label htmlFor="rokuro-count">{textMode ? "本数" : "本数（1 枚ごと）"}</label>
                <input
                  id="rokuro-count"
                  className="input bar-number"
                  type="number"
                  min={1}
                  max={8}
                  value={count}
                  onChange={(e) => setCount(Math.max(1, Math.min(8, Math.floor(Number(e.target.value)) || 1)))}
                />
              </div>
              <div className="bar-main">
                <span className="bar-info muted">
                  {blocked ?? `${textMode ? `文から ${sizeText}` : `${items.length} 枚`} × ${count} 本・${tierInfo.label}・${(frames / tierInfo.fps).toFixed(1)} 秒${estimate != null ? `・${fmtMin(estimate)}` : ""}`}
                </span>
                <button type="button" className="btn" onClick={() => void enqueue()} disabled={nothing} title="今すぐではなく、予約に入れます（窯が空いたら順に挽きます）">
                  予約に入れる
                </button>
                <button type="button" className="btn primary big" onClick={() => void start()} disabled={blocked !== null} title="Ctrl+Enter でも回せます">
                  ろくろを回す
                </button>
              </div>
            </>
          )}
        </div>
      </div>
      {openClip != null && results[openClip] && <ClipDetail clips={results} index={openClip} ops={ops} onIndex={setOpenClip} onClose={() => setOpenClip(null)} />}
    </>
  );
}
