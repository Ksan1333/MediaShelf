// 焼成画面: 本文を書く → 品質タグとネガティブを補う → 目標枚数そろうまで焼く。
// 本文はローカル LLM に考えてもらったり、改善案・バリエーションを出してもらったりできる。
// 依頼文だけ書いて「火を入れる」を押すと、本文（と構図）を LLM が考えてから焼く。モデルを選ぶと、そのモデルに合う設定にそろえる。
// 焼き上がったら、どう直すかを日本語で書いて「直してもう一度焼く」（LLM が本文を直す）。
// 「火を入れる」と進み具合は、画面の下の帯にいつも出しておく（どこまでスクロールしても届く。Ctrl+Enter でも焼ける）。
import { Fragment, useCallback, useEffect, useRef, useState } from "react";
import { open as openDialog } from "@tauri-apps/plugin-dialog";
import {
  api,
  civitaiThumb,
  previewsOf,
  inTauri,
  BASE_MODELS,
  FALLBACK_SAMPLERS,
  FALLBACK_SCHEDULERS,
  fileUrl,
  formatBytes,
  HIRES_LANCZOS,
  HIRES_LATENT,
  onEvent,
  shortModelName,
  VERDICT_LABEL,
  type BaseModel,
  type Composed,
  type DraftStyle,
  type GatePreset,
  type Recipe,
  type Orientation,
  type CheckWarning,
  type FirePreset,
  type GenParams,
  type Character,
  type HiresSpec,
  type LoraSpec,
  type NegativePreset,
  type WorkflowInfo,
  type Placeholders,
  type RunRequest,
  type Tier,
  TIERS,
  type RunUpdate,
  type RunUpscale,
  type StepProgress,
  type DownloadUpdate,
  type ModelPartsInfo,
  type PartFile,
  loraTriggerWords,
} from "../lib/api";
import { upscaleActive, upscaleText, useKilnActivity, useUpscaleQueue } from "../lib/kiln";
import { hiresSpecFrom, pickUpscaler } from "../lib/civitai";
import { Fuse, Pot, type PotState } from "../components/kiln";
import { Fold } from "../components/Fold";
import { ModelPicker } from "../components/ModelPicker";
import { loraFit } from "../lib/family";
import { ExplorePanel, addGroupsToWildcards, exploreLoraNames, loadExploreUi, toExplore, type ExploreUi } from "../components/ExplorePanel";
import { addTags, bodyHasTag, mainTrigger, removeTags, splitTags, triggerSets } from "../lib/triggers";
import { LoraWordsInput } from "../components/LoraWords";
import { RecipePicker } from "../components/RecipePicker";
import { ModelThumbs } from "../components/ModelThumbs";
import { ask, askText, openMenu, openMenuAt, toast, type MenuItem } from "../components/Overlay";
import { compareGenres, genreLabel, LORA_GENRES } from "../lib/genre";
import { onTextField } from "../components/appMenu";
import { QueueNote, QueuePanel } from "../components/QueuePanel";
import { UpscaleQueueView } from "../components/UpscaleQueue";
import { RefPicker } from "../components/RefPicker";
import { RevisePanel, tagDiff } from "../components/RevisePanel";
import { WordsFix } from "../components/WordsFix";
import { STYLE_LABEL, styleOf } from "../lib/modelStyle";

/** モデル名を比べるための形（区切りを / に、小文字に）。kiln-core の models::name_key と同じ。 */
const nameKey = (s: string) => s.trim().replace(/\\/g, "/").toLowerCase();
/** フォルダを除いたファイル名の形 */
const fileKey = (s: string) => nameKey(s).split("/").pop() ?? "";

/** 高解像度化の 2 回目の大きさ（8 の倍数）。kiln-core の workflow::HiresSpec::target_size と同じ */
function hiresSize(w: number, h: number, scale: number): [number, number] {
  const s = Math.min(4, Math.max(1, scale));
  const f = (v: number) => Math.max(64, Math.floor(Math.round(v * s) / 8) * 8);
  return [f(w), f(h)];
}

const clamp = (v: number, lo: number, hi: number) => (Number.isFinite(v) ? Math.min(hi, Math.max(lo, v)) : lo);

/** img2img の強さの既定値と下限（kiln-core の workflow::INIT_DENOISE_MIN） */
const INIT_DENOISE = 0.6;
const INIT_DENOISE_MIN = 0.05;

/** 別に読み込むもので選んだもの（空は選んでいない） */
interface PartsPick {
  te: string;
  type: string;
  vae: string;
}

const PARTS_STORE = "kiln.fire.parts";
const LAST_STORE = "kiln.fire.last";
/** 自分で書いたネガティブを使っている間の、プリセット・取り込んだネガティブの札の説明 */
const OWN_NEGATIVE_LOCK = "自分で書いたネガティブを使っている間は足せません（下の「ルールに戻す」で使えます）";

/** 焼成の画面の設定（再起動しても前回のまま始めるため、この PC の WebView に覚える）。シード・枚数・上限は覚えない */
interface LastFire {
  request: string;
  body: string;
  draftedFrom: string;
  draftedBody: string;
  baseModel: BaseModel;
  orientation: Orientation;
  orientationPicked: boolean;
  checkpoint: string;
  steps: number;
  cfg: number;
  sampler: string;
  scheduler: string;
  loras: LoraSpec[];
  clipSkip: number;
  hires: HiresSpec | null;
  hiresSource: string | null;
  gate: GatePreset;
  keyTags: string;
  variables: Record<string, string>;
  presetNames: string[];
  importedNegative: string | null;
  useImportedNegative: boolean;
  /** 自分で書いたネガティブ（null ならルールで作ったものを使う） */
  ownNegative: string | null;
  sizeOverride: [number, number] | null;
  handSize: boolean;
  initFull: null | "same" | "shrunk";
  initImage: { path: string; width: number; height: number; denoise: number } | null;
  upscaleAfter: boolean;
  workflowId: number | null;
  afterRokuro: boolean;
  afterTier: Tier;
  afterMotion: string;
}

/** 前回の設定を読む。項目ごとに、型が合わなければ捨てる（その項目は既定のまま） */
function parseLastFire(text: string | null): Partial<LastFire> {
  try {
    const raw = JSON.parse(text ?? "null") as Record<string, unknown> | null;
    if (!raw || typeof raw !== "object" || Array.isArray(raw)) return {};
    const out: Record<string, unknown> = {};
    const str = ["request", "body", "draftedFrom", "draftedBody", "baseModel", "orientation", "checkpoint", "sampler", "scheduler", "gate", "keyTags", "afterTier", "afterMotion"];
    const num = ["steps", "cfg", "clipSkip"];
    const bool = ["orientationPicked", "useImportedNegative", "handSize", "upscaleAfter", "afterRokuro"];
    for (const k of str) if (typeof raw[k] === "string") out[k] = raw[k];
    for (const k of num) if (typeof raw[k] === "number" && Number.isFinite(raw[k])) out[k] = raw[k];
    for (const k of bool) if (typeof raw[k] === "boolean") out[k] = raw[k];
    const pair = (v: unknown) => Array.isArray(v) && v.length === 2 && v.every((n) => typeof n === "number" && n > 0);
    if (Array.isArray(raw.loras)) out.loras = raw.loras.filter((l) => l && typeof l === "object" && typeof (l as LoraSpec).name === "string");
    if (Array.isArray(raw.presetNames)) out.presetNames = raw.presetNames.filter((n) => typeof n === "string");
    if (raw.variables && typeof raw.variables === "object" && !Array.isArray(raw.variables)) out.variables = raw.variables;
    if (raw.hires === null || (raw.hires && typeof raw.hires === "object" && !Array.isArray(raw.hires))) out.hires = raw.hires;
    if (raw.hiresSource === null || typeof raw.hiresSource === "string") out.hiresSource = raw.hiresSource;
    if (raw.importedNegative === null || typeof raw.importedNegative === "string") out.importedNegative = raw.importedNegative;
    if (raw.ownNegative === null || typeof raw.ownNegative === "string") out.ownNegative = raw.ownNegative;
    if (raw.sizeOverride === null || pair(raw.sizeOverride)) out.sizeOverride = raw.sizeOverride;
    if (raw.initFull === null || raw.initFull === "same" || raw.initFull === "shrunk") out.initFull = raw.initFull;
    if (raw.workflowId === null || typeof raw.workflowId === "number") out.workflowId = raw.workflowId;
    const init = raw.initImage as LastFire["initImage"] | undefined;
    if (
      init === null ||
      (init && typeof init.path === "string" && typeof init.width === "number" && typeof init.height === "number" && typeof init.denoise === "number")
    )
      out.initImage = init;
    return out as Partial<LastFire>;
  } catch {
    return {};
  }
}

function loadLastFire(): Partial<LastFire> {
  try {
    return parseLastFire(localStorage.getItem(LAST_STORE));
  } catch {
    return {};
  }
}

function saveLastFire(v: LastFire) {
  try {
    localStorage.setItem(LAST_STORE, JSON.stringify(v));
  } catch {
    /* 覚えられなくても焼ける */
  }
}

/** モデルごとに、前に選んだ別に読み込むもの（この PC の WebView に覚える） */
function loadPartsPick(model: string): Partial<PartsPick> | null {
  try {
    const all = JSON.parse(localStorage.getItem(PARTS_STORE) ?? "{}") as Record<string, Partial<PartsPick>>;
    return all[nameKey(model)] ?? null;
  } catch {
    return null;
  }
}

function savePartsPick(model: string, pick: PartsPick) {
  try {
    const all = JSON.parse(localStorage.getItem(PARTS_STORE) ?? "{}") as Record<string, PartsPick>;
    all[nameKey(model)] = pick;
    localStorage.setItem(PARTS_STORE, JSON.stringify(all));
  } catch {
    /* 覚えられなくても焼ける */
  }
}

/**
 * img2img: もとの画像の縦横比で、焼く大きさを決める（8 の倍数）。もとの画像がモデルに合う大きさ（推奨の画素数の
 * 0.6〜1.5 倍）ならそのまま、外れていれば推奨（ベースモデルと構図から決めた大きさ）と同じくらいの画素数にする。
 */
/** アップスケールした画像を img2img で仕上げ直すときに焼ける大きさの上限（画素数。SDXL で 2048 × 2048 ほど） */
const FULL_SIZE_MAX_PIXELS = 2048 * 2048;

/** アップスケールした画像を仕上げ直す大きさ: その画像の大きさ（上限を超えるときは縦横比のまま縮める）。8 の倍数。3 つめは縮めたか */
function fullSizeOf(iw: number, ih: number): [number, number, boolean] {
  const s = Math.min(1, Math.sqrt(FULL_SIZE_MAX_PIXELS / Math.max(1, iw * ih)));
  const r8 = (v: number) => Math.max(64, Math.round((v * s) / 8) * 8);
  return [r8(iw), r8(ih), s < 1];
}

function fitToImage(iw: number, ih: number, [aw, ah]: [number, number]): [number, number] {
  if (!(iw > 0 && ih > 0)) return [aw, ah];
  const target = aw * ah;
  const pixels = iw * ih;
  const scale = pixels >= target * 0.6 && pixels <= target * 1.5 ? 1 : Math.sqrt(target / pixels);
  const r8 = (v: number) => Math.max(64, Math.round((v * scale) / 8) * 8);
  return [r8(iw), r8(ih)];
}

const ORIENTATIONS: { value: Orientation; label: string }[] = [
  { value: "portrait", label: "縦長" },
  { value: "landscape", label: "横長" },
  { value: "square", label: "正方形" },
];

/** 焼く設定のうち、画面の値の代わりに使うもの（本文を考えた・直したすぐあとに焼くとき） */
interface ParamsOver {
  composed?: Composed | null;
  size?: [number, number] | null;
}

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
  /** 窯出し（焼いた画像・作例・レシピ・キャラクター）などから渡された内容（nonce が変わるたびに読み込む） */
  incoming: { preset: FirePreset; nonce: number } | null;
  /** 設定画面のネガティブのプリセット */
  negativePresets: NegativePreset[];
  /** この画面が表示されているか（表示されるたびにモデルの一覧を読み直す） */
  active: boolean;
  /** ComfyUI を起動する（つながっていないときに使う） */
  onStartComfy: () => void;
  /** ComfyUI を起動しているところか */
  comfyStarting: boolean;
  /** ComfyUI は動いていないが、必要になったら Kiln が起動する（設定の「必要なときに自動で起動する」） */
  comfyOnDemand?: boolean;
  /** この画面を使い始めたときに呼ぶ（必要なときに起動する設定なら、ComfyUI を起動する） */
  onNeedComfy?: () => void;
  /** 窯出しの画面を開く */
  onOpenKilnOut: () => void;
  /** 設定の「後処理」のアップスケールの倍率とモデル（空なら ComfyUI の一覧の先頭） */
  upscaleFactor: number;
  upscaleModel: string;
  /** ローカル LLM のモデルを設定してある（なければ、依頼文から本文を作れない） */
  llmReady: boolean;
  /** 設定の「接続」（ローカル LLM を選ぶところ）を開く */
  onOpenLlmSettings: () => void;
  /** ろくろの既定の段（焼き上がりをろくろに掛けるとき） */
  rokuroTier?: Tier;
  /** 上のタブ（txt2img・img2img）。img2img では、もとの画像の欄を「焼き方」の先頭に出し、画像がないと焼かない */
  genMode?: "txt2img" | "img2img";
  /** もとの画像が入ったら img2img のタブにする */
  onMode?: (m: "txt2img" | "img2img") => void;
}

/** 夜なべの候補に関わる相性の注意か（夜なべのカードに出す。ほかは LoRA の欄に出す） */
const isNightCompat = (x: CheckWarning) => x.message.includes("夜なべの候補");

/** 棄却されやすい LoRA・相性の悪い組み合わせの注意（これまでに焼いた画像から。くわしくは分析の「傾向」） */
function CompatWarnings({ list }: { list: CheckWarning[] }) {
  if (list.length === 0) return null;
  return (
    <div role="status" aria-label="LoRA の相性" className="checks compat-warn">
      {list.map((x) => (
        <p key={x.message} className="warn-text">
          相性の注意: {x.message}
        </p>
      ))}
      <p className="muted">これまでに焼いた画像の判定から数えています。くわしくはサイドバーの「分析」の「傾向」で見られます。</p>
    </div>
  );
}

export function FireScreen({
  baseUrl,
  connected,
  defaultTarget,
  attemptsFactor,
  incoming,
  negativePresets,
  active,
  onStartComfy,
  comfyStarting,
  comfyOnDemand = false,
  onNeedComfy,
  onOpenKilnOut,
  upscaleFactor,
  upscaleModel,
  llmReady,
  onOpenLlmSettings,
  rokuroTier = "standard",
  genMode = "txt2img",
  onMode,
}: Props) {
  // 焼き終えたら、焼き上がりをろくろの予約に入れる（R8）
  // 前回の設定（再起動しても前回のまま始める。窯出しなどから読み込んだときは、そちらで上書きする）
  const [last] = useState(loadLastFire);
  const [afterRokuro, setAfterRokuro] = useState(last.afterRokuro ?? false);
  const [afterTier, setAfterTier] = useState<Tier>(last.afterTier ?? rokuroTier);
  const [afterMotion, setAfterMotion] = useState(last.afterMotion ?? "");
  const [presetNames, setPresetNames] = useState<string[]>(last.presetNames ?? []);
  const [characters, setCharacters] = useState<Character[]>([]);
  // Civitai から取り込んだネガティブ（押して外せる）
  const [importedNegative, setImportedNegative] = useState<string | null>(last.importedNegative ?? null);
  const [useImportedNegative, setUseImportedNegative] = useState(last.useImportedNegative ?? true);
  // 自分で書いたネガティブ（2026-11-20）。null ならルール（ベースモデルの既定・プリセット・取り込んだもの）で作ったものを使い、
  // 文字にしたらそのまま使う（本文・ベースモデル・プリセットを変えても変えない。「ルールに戻す」で null に）
  const [ownNegative, setOwnNegative] = useState<string | null>(last.ownNegative ?? null);
  const extraNegative = [
    ...negativePresets.filter((p) => presetNames.includes(p.name)).map((p) => p.tags),
    ...(importedNegative && useImportedNegative ? [importedNegative] : []),
  ].flatMap((tags) => tags.split(/[,\n]/).map((t) => t.trim()).filter(Boolean));
  const extraKey = extraNegative.join(",");
  const [request, setRequest] = useState(last.request ?? "");
  const [drafting, setDrafting] = useState(false);
  const [draftNote, setDraftNote] = useState<string | null>(null);
  // 最後に LLM が考えた本文（手で直していなければ、依頼文を変えたあとの「火を入れる」で考え直す）
  const [draftedBody, setDraftedBody] = useState(last.draftedBody ?? "");
  // 依頼文がはっきり求めている絵の種類（LLM の答え。選んでいるモデルが向いているかの知らせに使う）
  const [draftStyle, setDraftStyle] = useState<DraftStyle | null>(null);
  // LLM のすすめで構図を変えたら、その構図（メモに出す）
  const [draftOrient, setDraftOrient] = useState<Orientation | null>(null);
  // 構図を手で選んだら、LLM のすすめで変えない
  const [orientationPicked, setOrientationPicked] = useState(last.orientationPicked ?? false);
  // 言葉で直したときの本文の増減（本文がそのままの間だけ出す）
  const [lastFix, setLastFix] = useState<{ instruction: string; after: string; added: string[]; removed: string[] } | null>(null);
  const [fixing, setFixing] = useState(false);
  const [fixError, setFixError] = useState<string | null>(null);
  // この画面で始めた焼成の番号（焼き上がったあとの「直してもう一度焼く」は、この焼成のときだけ出す）
  const [myRunId, setMyRunId] = useState<number | null>(null);
  // 本文まわり（LLM・レシピの保存）の失敗は、押したボタンのそばに出す
  const [bodyError, setBodyError] = useState<string | null>(null);
  const [placeholders, setPlaceholders] = useState<Placeholders>({ variables: [], wildcards: [], missing: [] });
  const [variables, setVariables] = useState<Record<string, string>>(last.variables ?? {});
  // 「レシピに保存」の名前（null なら閉じている）
  const [saveName, setSaveName] = useState<string | null>(null);
  const [keyTags, setKeyTags] = useState(last.keyTags ?? "");
  const [fixedSeed, setFixedSeed] = useState<number | null>(null);
  const [sizeOverride, setSizeOverride] = useState<[number, number] | null>(last.sizeOverride ?? null);
  // 解像度の欄で手で決めた大きさ（sizeOverride と同じものなら、手で決めた大きさを使っている）
  const [manualSize, setManualSize] = useState<[number, number] | null>(last.handSize && last.sizeOverride ? last.sizeOverride : null);
  const handSize = sizeOverride !== null && sizeOverride === manualSize;
  const setHandSize = (v: [number, number]) => {
    setManualSize(v);
    setSizeOverride(v);
  };
  // img2img のもとの画像（null なら txt2img）。大きさは、焼く大きさを縦横比に合わせるため
  // 前回の画像は img2img のタブのときだけ出す（txt2img のタブなら、しまっておき、img2img にしたら出す）
  const [initImage, setInitImage] = useState<{ path: string; width: number; height: number; denoise: number } | null>(
    genMode === "img2img" ? (last.initImage ?? null) : null,
  );
  const [initError, setInitError] = useState<string | null>(null);
  // 焼成中の知らせ（タグ判定なしで焼く、など）
  const [runNotice, setRunNotice] = useState<string | null>(null);
  const [loras, setLoras] = useState<LoraSpec[]>(last.loras ?? []);
  // 焼いている途中の LoRA の入れ替え（使うか・候補・何枚ごと など）
  // 夜なべ（1 枚ごとに LoRA・強さ・言葉の組み合わせを変える）。設定はこの PC の WebView に覚える
  const [exploreUi, setExploreUiState] = useState<ExploreUi>(() => {
    try {
      return loadExploreUi(localStorage.getItem("kiln.explore"));
    } catch {
      /* 読めなければ既定 */
      return loadExploreUi(null);
    }
  });
  // 夜なべの言葉の組は、ワイルドカードにも足す。前に足した組も、焼成の画面を開いたときにまとめて登録する
  // （夜なべのタブを開いていれば、夜なべのカードのほうで登録する）
  useEffect(() => {
    if (mode === "night") return;
    void addGroupsToWildcards(exploreUi.words)
      .then(({ changed }) => changed > 0 && toast(`夜なべの言葉の組 ${changed} 組を見本の「組」に保存しました`, "good"))
      .catch(() => {});
    // 開いたときに 1 回だけ
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, []);
  const setExploreUi = (v: ExploreUi) => {
    setExploreUiState(v);
    try {
      localStorage.setItem("kiln.explore", JSON.stringify(v));
    } catch {
      /* 覚えられなくても使える */
    }
  };
  const [availableLoras, setAvailableLoras] = useState<string[]>([]);
  const [loraToAdd, setLoraToAdd] = useState("");
  // Clip skip（1 はモデルのまま）と高解像度化
  const [clipSkip, setClipSkip] = useState(last.clipSkip ?? 1);
  const [hires, setHires] = useState<HiresSpec | null>(last.hires ?? null);
  // Civitai の画像から読み込んだ高解像度化に書かれていたアップスケーラー（アップスケールモデルの一覧が届いたら当てはめ直す）
  const [hiresSource, setHiresSource] = useState<string | null>(last.hiresSource ?? null);
  const [upscaleModels, setUpscaleModels] = useState<string[]>([]);
  // 焼き上がったら、そのつどアップスケールする（窯出しの「アップスケール」と同じ）。いまアップスケールしているところか
  const [upscaleAfter, setUpscaleAfter] = useState(last.upscaleAfter ?? false);
  const [upscalingNow, setUpscalingNow] = useState(false);
  // 焼く大きさを img2img のもとの画像の大きさにしたか（窯出しでアップスケールした画像を仕上げ直すとき。"shrunk" は大きすぎて縮めた）
  const [initFull, setInitFull] = useState<null | "same" | "shrunk">(last.initFull ?? null);
  /**
   * LoRA の名前を ComfyUI の一覧の書き方に合わせる。同じ名前がなければ、ファイル名が同じもの（1 つだけのとき）。
   * 一覧にない（ダウンロード中・OFF など）なら null。
   */
  const resolveLora = useCallback(
    (raw: string): string | null => {
      const exact = availableLoras.find((a) => nameKey(a) === nameKey(raw));
      if (exact) return exact;
      const same = availableLoras.filter((a) => fileKey(a) === fileKey(raw));
      return same.length === 1 ? same[0] : null;
    },
    [availableLoras],
  );
  // ComfyUI にまだない LoRA（一覧を読めていなければ分からないので空）
  const missingLoras = availableLoras.length > 0 ? loras.filter((l) => !resolveLora(l.name)) : [];
  const [triggerWords, setTriggerWords] = useState<Record<string, string[]>>({});
  // LoRA ごとの「セットで入れる語」（設定に覚える。トリガー語と一緒に本文に入れる）
  const [loraWords, setLoraWordsMap] = useState<Record<string, string>>({});
  useEffect(() => {
    api
      .getLoraWords()
      .then(setLoraWordsMap)
      .catch(() => {});
  }, []);
  /** LoRA を使うと本文に入れる語（トリガー語と、セットで入れる語） */
  const loraHeads = (name: string, words?: string[]): string[] => {
    const main = mainTrigger((words ?? triggerWords[nameKey(name)] ?? []).filter(Boolean));
    const out = main ? [main] : [];
    for (const t of splitTags(loraWords[nameKey(name)] ?? "")) if (!out.some((x) => x.toLowerCase() === t.toLowerCase())) out.push(t);
    return out;
  };
  /** セットで入れる語を決める。その LoRA を使っていれば、本文の語も入れ替える（ほかの LoRA が使う語は残す） */
  function saveLoraWords(name: string, text: string) {
    const before = splitTags(loraWords[nameKey(name)] ?? "");
    api
      .setLoraWords(name, text)
      .then((map) => {
        setLoraWordsMap(map);
        if (!loras.some((l) => nameKey(l.name) === nameKey(name))) return;
        const after = splitTags(map[nameKey(name)] ?? "");
        const keep = new Set(after.map((t) => t.toLowerCase()));
        for (const l of loras) if (nameKey(l.name) !== nameKey(name)) for (const t of splitTags(map[nameKey(l.name)] ?? "")) keep.add(t.toLowerCase());
        const drop = before.filter((t) => !keep.has(t.toLowerCase()));
        setBody((b) => addTags(removeTags(b, drop), after));
      })
      .catch((e) => toast(String(e), "bad"));
  }
  // 付随情報から分かるベースモデル（LoRA 名・チェックポイント名 → ベースモデル）
  const [loraBase, setLoraBase] = useState<Record<string, string>>({});
  const [ckptBase, setCkptBase] = useState<Record<string, string>>({});
  // LoRA の Civitai のモデル名（LoRA 名 → 名前）。選ぶ一覧で名前の下に出し、絞り込みにも使う（作品名で、その作品の LoRA が見つかる）
  const [loraTitle, setLoraTitle] = useState<Record<string, string>>({});
  // LoRA のジャンル（絵柄・キャラなど）。自動で決めたもの（付随情報の Civitai のカテゴリーと名前から。LoRA 名 → ジャンル）と、手で決めたもの（設定）
  const [loraGenreAuto, setLoraGenreAuto] = useState<Record<string, string>>({});
  const [loraGenreManual, setLoraGenreManual] = useState<Record<string, string>>({});
  useEffect(() => {
    api
      .getLoraGenres()
      .then(setLoraGenreManual)
      .catch(() => {});
  }, []);
  const fillingTags = useRef(false);
  /** LoRA のジャンル（手で決めたもの → 自動で決めたもの。分からなければ null） */
  const genreOf = (name: string): string | null => loraGenreManual[nameKey(name)] ?? loraGenreAuto[nameKey(name)] ?? null;
  // 焼き方の LoRA の欄は、ジャンルごとに分けて並べる（同じジャンルの中は足した順。焼くときの順はそのまま）
  const loraView = loras.map((l, i) => ({ l, i, g: genreOf(l.name) })).sort((a, b) => compareGenres(a.g, b.g) || a.i - b.i);
  function setLoraGenre(name: string, genre: string) {
    api
      .setLoraGenre(name, genre)
      .then(setLoraGenreManual)
      .catch((e) => toast(String(e), "bad"));
  }
  /** ジャンルを変えるメニュー（焼き方の LoRA の右クリック・LoRA を選ぶ一覧の右クリック） */
  const genreMenu = (name: string): MenuItem[] => {
    const manual = loraGenreManual[nameKey(name)] ?? null;
    const auto = loraGenreAuto[nameKey(name)] ?? null;
    const now = manual ?? auto;
    const custom = [...new Set(Object.values(loraGenreManual))].filter((g) => !(LORA_GENRES as readonly string[]).includes(g)).sort(compareGenres);
    return [
      { label: `「${shortModelName(name)}」のジャンル（いま: ${genreLabel(now)}${!manual && now ? "・自動で決めたもの" : ""}）`, onSelect: () => {}, disabled: true },
      "separator",
      // 自分で作ったジャンルも、決まったジャンルの間の並ぶ所に（「絵柄（水彩）」は絵柄のすぐ後）
      ...[...LORA_GENRES, ...custom].sort(compareGenres).map((g) => ({ label: g === now ? `✓ ${g}` : g, onSelect: () => setLoraGenre(name, g), disabled: g === manual })),
      "separator",
      { label: "新しいジャンルを作る…", onSelect: () => void newGenre(name) },
      { label: auto ? `自動に戻す（${auto}）` : "自動に戻す（ジャンルなし）", onSelect: () => setLoraGenre(name, ""), disabled: !manual },
    ];
  };
  async function newGenre(name: string) {
    const g = await askText({
      title: "新しいジャンル",
      message: `「${shortModelName(name)}」に付けるジャンルの名前です。決まったジャンル（絵柄・キャラなど）の名前で始めると、そのすぐ後に並びます。`,
      ok: "決める",
      input: { label: "ジャンルの名前（40 文字まで）", placeholder: "例: キャラ（作品名）" },
    });
    if (g) setLoraGenre(name, g);
  }
  // モデル・LoRA の Civitai の作例（ファイル名 → 画像の URL）。選ぶ一覧に並べる
  const [modelPreviews, setModelPreviews] = useState<Record<string, string[]>>({});
  const fillingPreviews = useRef(false);
  const previewsFor = (name: string) => modelPreviews[fileKey(name)] ?? [];
  const [warnings, setWarnings] = useState<CheckWarning[]>([]);
  // これまでに焼いた画像から見た、棄却されやすい LoRA・相性の悪い組み合わせ（夜なべの候補も含む。compat.rs）
  const [compatWarnings, setCompatWarnings] = useState<CheckWarning[]>([]);
  // 直近の焼成で棄却された理由（改善案の手がかり）
  const [issues, setIssues] = useState<string[]>([]);
  const [workflows, setWorkflows] = useState<WorkflowInfo[]>([]);
  const [workflowId, setWorkflowId] = useState<number | null>(last.workflowId ?? null);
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
  const [autoError, setAutoError] = useState<string | null>(null);
  async function autoSet() {
    setAutoError(null);
    try {
      const r = await api.autoSettings({ baseModel, orientation, checkpoint: checkpoint.trim(), checkpointBase: ckptBase[nameKey(checkpoint)] ?? null });
      setBaseModel(r.baseModel);
      setSteps(r.steps);
      setCfg(r.cfg);
      setSampler(r.sampler);
      setScheduler(r.scheduler);
      setSizeOverride(null);
      setAutoReasons(r.reasons);
      setAligned(null);
    } catch (e) {
      setAutoError(String(e));
    }
  }
  // モデルを選んで設定をそろえたときの知らせと、そろえる前の値（「元に戻す」で戻す）
  const [aligned, setAligned] = useState<{
    model: string;
    text: string;
    prev: { baseModel: BaseModel; steps: number; cfg: number; sampler: string; scheduler: string; sizeOverride: [number, number] | null };
  } | null>(null);
  const alignSeq = useRef(0);
  /**
   * モデルに合わせて、ベースモデル・ステップ数・CFG・サンプラー・スケジューラーをそろえる（「自動で設定」と同じ決め方）。
   * quiet なら知らせない（画面を開いて最初のモデルが決まったとき。そろえる前の値は既定値で、戻す意味がないため）
   */
  async function alignTo(ck: string, quiet = false) {
    const seq = ++alignSeq.current;
    const prev = { baseModel, steps, cfg, sampler, scheduler, sizeOverride };
    try {
      const r = await api.autoSettings({ baseModel, orientation, checkpoint: ck.trim(), checkpointBase: ckptBase[nameKey(ck)] ?? null });
      if (seq !== alignSeq.current) return; // 続けて別のモデルを選んだ
      const changes = [
        r.baseModel !== prev.baseModel ? `ベースモデルを ${BASE_MODELS.find((b) => b.value === r.baseModel)?.label ?? r.baseModel} に` : "",
        r.steps !== prev.steps ? `ステップ数を ${r.steps} に` : "",
        r.cfg !== prev.cfg ? `CFG を ${r.cfg} に` : "",
        r.sampler !== prev.sampler ? `サンプラーを ${r.sampler} に` : "",
        r.scheduler !== prev.scheduler ? `スケジューラーを ${r.scheduler} に` : "",
      ].filter(Boolean);
      setBaseModel(r.baseModel);
      setSteps(r.steps);
      setCfg(r.cfg);
      setSampler(r.sampler);
      setScheduler(r.scheduler);
      // ベースモデルが変われば、合う大きさも変わる（アップスケールした画像の大きさで焼くときは、そのまま）
      if (r.baseModel !== prev.baseModel && initFull === null) setSizeOverride(null);
      setAutoReasons(r.reasons);
      setAligned(!quiet && changes.length > 0 ? { model: ck, text: `「${shortModelName(ck)}」に合わせて、${changes.join("、")}しました。`, prev } : null);
    } catch {
      // そろえられなくてもモデルは選べる（「詳しい設定」の「自動で設定」で、もう一度試せる）
    }
  }
  /** モデルを選ぶ（設定もそのモデルに合わせる） */
  function pickCheckpoint(ck: string) {
    setCheckpoint(ck);
    if (ck) void alignTo(ck);
    else setAligned(null);
  }
  function undoAlign() {
    if (!aligned) return;
    const p = aligned.prev;
    setBaseModel(p.baseModel);
    setSteps(p.steps);
    setCfg(p.cfg);
    setSampler(p.sampler);
    setScheduler(p.scheduler);
    setSizeOverride(p.sizeOverride);
    setAligned(null);
    toast("ベースモデル・ステップ数・CFG・サンプラーを、モデルを選ぶ前に戻しました（モデルはそのままです）", "good");
  }
  /**
   * ベースモデル・ステップ数・CFG・サンプラー・スケジューラーを手で変えた: そろえた知らせを消し、
   * はじめの自動のそろえ（モデルの一覧が届いたとき）もしない（ComfyUI につながる前に手で変えた値を上書きしないため）
   */
  function handTuned() {
    setAligned(null);
    firstAlign.current = true;
  }
  const workflow = workflows.find((w) => w.id === workflowId) ?? null;
  // 本文は空から始める（見本が入っていると、依頼文を書いても見本のまま焼いてしまう）
  const [body, setBody] = useState(last.body ?? "");
  // 最後に本文を考えてもらったときの依頼文。今の依頼文と違えば、依頼文はまだ本文に反映されていない
  const [draftedFrom, setDraftedFrom] = useState(last.draftedFrom ?? "");
  const [baseModel, setBaseModel] = useState<BaseModel>(last.baseModel ?? "illustrious");
  const [orientation, setOrientation] = useState<Orientation>(last.orientation ?? "portrait");
  const [checkpoints, setCheckpoints] = useState<string[]>([]);
  const [checkpoint, setCheckpoint] = useState(last.checkpoint ?? "");
  // 別に読み込むもの（拡散モデルだけのモデル: Anima など）。選んだモデルに要るか・ComfyUI の一覧・勧めるもの・選んだもの
  const [partsInfo, setPartsInfo] = useState<ModelPartsInfo | null>(null);
  const [partsPick, setPartsPick] = useState<PartsPick>({ te: "", type: "", vae: "" });
  const [partsTick, setPartsTick] = useState(0);
  // 「Hugging Face から入れる」で始めたダウンロードの進み具合（キーは hf:<リポジトリ>/<場所>）
  const [partDl, setPartDl] = useState<Record<string, DownloadUpdate>>({});
  const partsNeeded = !!partsInfo?.inspected && (partsInfo.needsTextEncoder || partsInfo.needsVae);
  const partsMissing = partsNeeded && ((partsInfo!.needsTextEncoder && !partsPick.te) || (partsInfo!.needsVae && !partsPick.vae));
  const partsDownloading = Object.values(partDl).some((d) => d.state === "waiting" || d.state === "downloading");
  const [steps, setSteps] = useState(last.steps ?? 28);
  const [cfg, setCfg] = useState(last.cfg ?? 5.5);
  const [sampler, setSampler] = useState(last.sampler ?? "euler_ancestral");
  const [scheduler, setScheduler] = useState(last.scheduler ?? "normal");
  const [samplers, setSamplers] = useState<string[]>(FALLBACK_SAMPLERS);
  const [schedulers, setSchedulers] = useState<string[]>(FALLBACK_SCHEDULERS);
  const [target, setTarget] = useState(4);
  const [maxAttempts, setMaxAttempts] = useState(20);
  const [gate, setGate] = useState<GatePreset>(last.gate ?? "standard");
  const [composed, setComposed] = useState<Composed | null>(null);
  const [size, setSize] = useState<[number, number]>([832, 1216]);
  // 焼く大きさ: 読み込んだ画像の設定 → img2img のもとの画像の縦横比 → ベースモデルと構図から自動
  const [fireW, fireH] = sizeOverride ?? (initImage ? fitToImage(initImage.width, initImage.height, size) : size);
  const [running, setRunning] = useState(false);
  const [update, setUpdate] = useState<RunUpdate | null>(null);
  // 今の 1 枚の進み具合（ComfyUI のステップから。ComfyUI につながらなければ来ない）
  const [stepInfo, setStepInfo] = useState<StepProgress | null>(null);
  // 導火線の器（id は焼いた画像。焼き上がったあとアップスケールしたら、その画像に差し替える）
  const [pots, setPots] = useState<{ id: number | null; state: PotState; image: string | null }[]>([]);
  const [error, setError] = useState<string | null>(null);
  // 試し焼きが窯を使っている間は、本番を始められない（同じ ComfyUI を使うため）
  const activity = useKilnActivity();
  // 窯出しで押したアップスケール（焼成の合間に 1 枚ずつ。窯の中のこととして出す）
  const upq = useUpscaleQueue();
  const upActive = upscaleActive(upq);
  const xyBusy = activity?.kind === "xy";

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

  // 窯出し（焼いた画像・作例・レシピ・キャラクター）などから渡された内容を読み込む
  useEffect(() => {
    if (!incoming) return;
    setMode("fire");
    applyPreset(incoming.preset);
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [incoming]);

  function applyPreset(p: FirePreset) {
    // 読み込んだ設定を使う（はじめにモデルへ合わせる設定のそろえは、もうしない）
    firstAlign.current = true;
    setAligned(null);
    if (p.character) {
      applyCharacter(p.character);
      return;
    }
    if (p.addLora) {
      // 素材画面から LoRA を1つ足す（ほかの設定はそのまま）
      addLora(p.addLora.name, p.addLora.triggerWords);
      toast(`LoRA「${shortModelName(p.addLora.name)}」を足しました`, "good");
      return;
    }
    if (p.body !== undefined) {
      setBody(p.body);
      forgetDraft();
    }
    if (p.negative !== undefined) {
      setImportedNegative(p.negative.trim() || null);
      setUseImportedNegative(true);
      // 取り込んだネガティブを効かせるため、自分で書いたネガティブはやめてルールに戻す
      setOwnNegative(null);
    }
    // 素材画面・Civitai から来る名前は / 区切り。ComfyUI の一覧の書き方（Windows では \ 区切り）に合わせる。
    // 一覧にないもの（ダウンロード中など）もそのまま入れ、一覧が変わったら当てはめ直す
    let pendingLoras = 0;
    if (p.loras) {
      const seen = new Set<string>();
      const next: LoraSpec[] = [];
      for (const l of p.loras) {
        const hit = resolveLora(l.name);
        const name = hit ?? l.name;
        if (seen.has(nameKey(name))) continue;
        seen.add(nameKey(name));
        if (!hit && availableLoras.length > 0) pendingLoras++;
        next.push({ ...l, name });
      }
      setLoras(next);
    }
    if (p.clipSkip !== undefined) setClipSkip(p.clipSkip && p.clipSkip > 1 ? Math.min(12, p.clipSkip) : 1);
    if (p.hires !== undefined) {
      setHires(p.hires ? hiresSpecFrom(p.hires, upscaleModels).spec : null);
      setHiresSource(p.hires ? p.hires.upscaler : null);
    }
    if (p.initImage !== undefined) {
      const init = p.initImage;
      if (init) {
        void loadInitImage(init.path, init.denoise).then((info) => {
          // アップスケールした画像は、その大きさのまま仕上げ直す（大きすぎるときは縦横比のまま縮める）
          if (!info || !init.fullSize) return;
          const [fw, fh, shrunk] = fullSizeOf(info.width, info.height);
          setSizeOverride([fw, fh]);
          setInitFull(shrunk ? "shrunk" : "same");
        });
      } else {
        setInitImage(null);
        setInitError(null);
      }
    }
    if (p.upscale !== undefined) setUpscaleAfter(p.upscale);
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
    setInitFull(null);
    setFixedSeed(p.seed ?? null);
    if (p.seed != null) {
      // 同じ設定で再生成するときは1枚だけ焼く
      setTarget(1);
      setMaxAttempts(1);
    }
    setDraftNote(null);
    if (p.recipeId != null) api.useRecipe(p.recipeId).catch(() => {});

    // 何を読み込んだかを知らせる
    const onlyCheckpoint = p.checkpoint && p.body === undefined && !p.loras && p.steps == null;
    if (onlyCheckpoint) {
      toast(`モデルを「${shortModelName(p.checkpoint as string)}」にしました`, "good");
    } else {
      const what = p.label ?? "設定";
      const extra = [
        p.seed != null ? "同じシードで1枚焼きます" : "",
        p.negative?.trim() ? "取り込んだネガティブは「本文の道具」で外せます" : "",
        p.hires ? "高解像度化（Hires）も設定しました" : "",
        p.initImage
          ? p.initImage.fullSize
            ? "アップスケールした画像を、その大きさのまま img2img で仕上げ直します（強さは「焼き方」で選べます）"
            : "img2img のもとの画像も入れました（強さは「焼き方」で選べます）"
          : "",
        p.upscale ? `焼き上がったらアップスケール（×${upscaleFactor}）もします` : "",
        pendingLoras > 0 ? `ComfyUI にまだない LoRA ${pendingLoras} 件も入れました（そろうまで焼けません）` : "",
      ].filter(Boolean);
      toast(`${what}を読み込みました${extra.length ? `。${extra.join("。")}` : ""}`, pendingLoras > 0 ? "warn" : "good");
    }
  }

  /** img2img のもとの画像にする（大きさを調べ、画面で見られるようにする）。強さがなければ今の値のまま。読めた大きさを返す */
  async function loadInitImage(path: string, denoise?: number | null): Promise<{ width: number; height: number } | null> {
    setInitError(null);
    try {
      const info = await api.initImageInfo(path);
      setInitImage((cur) => ({
        path: info.path,
        width: info.width,
        height: info.height,
        denoise: clamp(denoise ?? cur?.denoise ?? INIT_DENOISE, INIT_DENOISE_MIN, 1),
      }));
      return info;
    } catch (e) {
      setInitError(`img2img のもとの画像を使えません: ${String(e)}`);
      return null;
    }
  }

  /** もとの画像の大きさで焼いていたら（アップスケールした画像の仕上げ直し）、その大きさをやめる（もとの画像を変える・外すとき） */
  function dropInitFull() {
    if (initFull === null) return;
    setSizeOverride(null);
    setInitFull(null);
  }

  /** img2img のもとの画像を選ぶ（エクスプローラー） */
  async function pickInitImage() {
    try {
      const picked = await openDialog({
        multiple: false,
        directory: false,
        defaultPath: initImage?.path,
        filters: [{ name: "画像（PNG・JPEG・WebP）", extensions: ["png", "jpg", "jpeg", "webp"] }],
      });
      if (typeof picked === "string") {
        dropInitFull();
        await loadInitImage(picked);
      }
    } catch (e) {
      setInitError(`画像を選べませんでした: ${String(e)}`);
    }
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
    toast(`キャラクター「${c.name}」を本文に足しました`, "good");
  }

  /** LoRA を足し、トリガー語が本文になければ足す。 */
  function addLora(raw: string, words?: string[]) {
    if (!raw) return;
    // ComfyUI の一覧の書き方（Windows では \ 区切り）に合わせる
    const name = availableLoras.find((a) => nameKey(a) === nameKey(raw)) ?? raw;
    setLoras((cur) => (cur.some((l) => nameKey(l.name) === nameKey(name)) ? cur : [...cur, { name, strength: 0.8 }]));
    // 本文に入れるのはトリガー語（1 つ目の最初のタグ）と、セットで入れる語。見た目・服装などの残りは、LoRA の行の下で選んで足す
    const heads = loraHeads(name, words);
    if (heads.length) setBody((b) => addTags(b, heads));
  }

  /**
   * 「LoRA の組から ▾」: 見本の「組」や夜なべで保存した LoRA の組を選び、その中の LoRA を 1 つずつか、まとめて焼き方に足す。
   * 組は開くたびに読み直す（見本の「組」で作ったものを、この画面を開いたままでもすぐ使えるように）
   */
  async function loraGroupMenu(ev: React.MouseEvent<HTMLButtonElement>) {
    const el = ev.currentTarget;
    const r = el.getBoundingClientRect();
    let groups: { name: string; loras: string[] }[] = [];
    try {
      groups = await api.getLoraGroups();
    } catch (e) {
      toast(`LoRA の組を読めませんでした: ${String(e)}`, "bad");
      return;
    }
    // ComfyUI にあるものの書き方に合わせる（一覧を読めていなければ、そのまま）
    const resolve = (n: string) => (availableLoras.length > 0 ? (availableLoras.find((a) => nameKey(a) === nameKey(n)) ?? null) : n);
    const has = (n: string) => loras.some((l) => nameKey(l.name) === nameKey(n));
    const open = (items: MenuItem[]) => openMenuAt(r.left, r.bottom + 4, items, el);
    // 今のモデルと系統が違う LoRA（Anima のモデルに Illustrious の LoRA など）は足さない。系統が分からないものは足せる（2026-11-19）
    const modelBase = ckptBase[nameKey(checkpoint)] ?? partsInfo?.family ?? null;
    const otherFamily = (n: string) => loraFit(modelBase, loraBase[nameKey(n)]) === "bad";
    const inside = (g: { name: string; loras: string[] }): MenuItem[] => {
      const rows = g.loras.map((n) => ({ raw: n, name: resolve(n) }));
      const addable = rows.filter((x) => x.name && !has(x.name) && !otherFamily(x.name)).map((x) => x.name!);
      const skipped = rows.filter((x) => x.name && !has(x.name) && otherFamily(x.name)).length;
      return [
        { label: `「${g.name}」の LoRA（押すと 1 つ足す）`, onSelect: () => {}, disabled: true },
        ...rows.map((x) => ({
          label: `${x.name && has(x.name) ? "✓ " : ""}${shortModelName(x.raw)}${!x.name ? "（ComfyUI にない）" : otherFamily(x.name) ? `（${loraBase[nameKey(x.name)]} 用。今のモデルと系統が違う）` : ""}`,
          onSelect: () => x.name && addLora(x.name),
          disabled: !x.name || has(x.name) || otherFamily(x.name),
        })),
        "separator" as const,
        {
          label: addable.length > 0 ? `今のモデルに合う残りの ${addable.length} 個をまとめて足す${skipped > 0 ? `（系統が違う ${skipped} 個は足さない）` : ""}` : skipped > 0 ? "今のモデルに合うものはありません" : "足せるものはありません",
          disabled: addable.length === 0,
          onSelect: () => {
            for (const n of addable) addLora(n);
            toast(`「${g.name}」から ${addable.length} 個を足しました`, "good");
          },
        },
      ];
    };
    open(
      groups.length === 0
        ? [{ label: "LoRA の組はまだありません（窯出しの見本の「組」で作れます）", onSelect: () => {}, disabled: true }]
        : groups.map((g) => ({ label: `${g.name}（${g.loras.length} 個）▸`, onSelect: () => open(inside(g)) })),
    );
  }

  /** LoRA を外す。足したときに本文に入れたトリガー語も除く（残る LoRA と同じ語なら残す） */
  function removeLora(i: number) {
    const gone = loras[i];
    if (!gone) return;
    const rest = loras.filter((_, j) => j !== i);
    setLoras(rest);
    // 残る LoRA が同じ語を使うなら残す
    const keep = new Set(rest.flatMap((l) => loraHeads(l.name)).map((t) => t.toLowerCase()));
    const drop = loraHeads(gone.name).filter((t) => !keep.has(t.toLowerCase()));
    if (drop.length) setBody((b) => removeTags(b, drop));
  }

  // 本文に含まれる {変数} と __ワイルドカード__ を調べる
  useEffect(() => {
    api.findPlaceholders(body).then(setPlaceholders).catch(() => {});
  }, [body]);

  /**
   * 依頼文から本文を考えてもらう。構図も、手で選んでいなければ（読み込んだ大きさ・img2img で決まっていなければ）LLM のすすめにする。
   * 考えた本文・絵の種類と、構図を変えたならその大きさを返す（すぐに焼くとき、画面の値がまだ古いため）。失敗したら null
   */
  async function draft(): Promise<{ body: string; style: DraftStyle | null; size: [number, number] | null } | null> {
    const req = request.trim();
    if (!req) return null;
    setDrafting(true);
    setBodyError(null);
    try {
      const d = await api.llmDraft(req, baseModel);
      setBody(d.body);
      setDraftedFrom(req);
      setDraftedBody(d.body);
      setDraftNote(d.note);
      setDraftStyle(d.style ?? null);
      setLastFix(null);
      let size: [number, number] | null = null;
      if (d.orientation && d.orientation !== orientation && !orientationPicked && !sizeOverride && !initImage) {
        setOrientation(d.orientation);
        setDraftOrient(d.orientation);
        size = await api.recommendedSize(baseModel, d.orientation).catch(() => null);
      } else {
        setDraftOrient(null);
      }
      return { body: d.body, style: d.style ?? null, size };
    } catch (e) {
      setBodyError(String(e));
      return null;
    } finally {
      setDrafting(false);
    }
  }

  /** 本文をほかのもの（レシピ・読み込んだ設定）にしたら、LLM が考えたときの覚えを消す */
  function forgetDraft() {
    setDraftedBody("");
    setDraftStyle(null);
    setDraftOrient(null);
    setLastFix(null);
  }

  async function saveRecipe() {
    if (!saveName?.trim()) return;
    setBodyError(null);
    try {
      await api.saveRecipe(null, { name: saveName.trim(), body, baseModel, tags: [], note: request.trim(), rating: 0 });
      toast(`窯出しの「レシピ」に「${saveName.trim()}」を保存しました`, "good");
      setSaveName(null);
    } catch (e) {
      setBodyError(String(e));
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
      api.upscaleModels(baseUrl).then(setUpscaleModels).catch(() => {}),
      api
        .localModels()
        .then((list) => {
          const map: Record<string, string[]> = {};
          const lb: Record<string, string> = {};
          const cb: Record<string, string> = {};
          const lt: Record<string, string> = {};
          const pv: Record<string, string[]> = {};
          // 作例がまだ付随情報にないもの（前の版で書いた付随情報）は、あとで Civitai から取って書き足す
          const needPreviews: string[] = [];
          // LoRA のジャンル（付随情報と名前から自動で決めたもの）と、Civitai のカテゴリー（タグ）をまだ取っていない LoRA
          const lg: Record<string, string> = {};
          const needTags: string[] = [];
          for (const m of list) {
            if (m.kind === "LORA" && m.genre) lg[nameKey(m.name)] = m.genre;
            if (m.kind === "LORA") map[nameKey(m.name)] = loraTriggerWords(m);
            if (!m.sidecar) continue;
            if (m.kind === "LORA" && !m.archived && m.sidecar.modelId > 0 && m.sidecar.tags == null) needTags.push(m.path);
            const urls = previewsOf(m.sidecar);
            if (urls.length > 0) pv[fileKey(m.name)] = urls;
            else if (m.sidecar.versionId > 0 && (m.kind === "LORA" || m.kind === "Checkpoint")) needPreviews.push(m.path);
            if (m.kind === "LORA") {
              if (m.sidecar.baseModel) lb[nameKey(m.name)] = m.sidecar.baseModel;
              if (m.sidecar.modelName) lt[nameKey(m.name)] = m.sidecar.modelName;
            } else if (m.sidecar.baseModel) {
              cb[nameKey(m.name)] = m.sidecar.baseModel;
            }
          }
          setTriggerWords(map);
          setLoraBase(lb);
          setLoraTitle(lt);
          setCkptBase(cb);
          setModelPreviews(pv);
          setLoraGenreAuto(lg);
          let previewsDone: Promise<void> = Promise.resolve();
          if (needPreviews.length > 0 && !fillingPreviews.current) {
            fillingPreviews.current = true;
            const byPath = new Map(list.map((m) => [m.path, fileKey(m.name)]));
            previewsDone = (async () => {
              for (let i = 0; i < needPreviews.length; i += 6) {
                try {
                  const got = await api.materialsFillPreviews(needPreviews.slice(i, i + 6));
                  const add: Record<string, string[]> = {};
                  for (const [p, urls] of Object.entries(got)) {
                    const k = byPath.get(p);
                    if (k && urls.length > 0) add[k] = urls;
                  }
                  if (Object.keys(add).length > 0) setModelPreviews((cur) => ({ ...cur, ...add }));
                } catch {
                  return;
                }
              }
            })();
          }
          // LoRA のジャンルを決めるため、Civitai のカテゴリー（タグ）がまだ付随情報にない LoRA は、作例のあとに少しずつ取って書き足す
          if (needTags.length > 0 && !fillingTags.current) {
            fillingTags.current = true;
            const keyOf = new Map(list.map((m) => [m.path, nameKey(m.name)]));
            void previewsDone.then(async () => {
              for (let i = 0; i < needTags.length; i += 6) {
                try {
                  const got = await api.materialsFillTags(needTags.slice(i, i + 6));
                  const add: Record<string, string> = {};
                  for (const [p, g] of Object.entries(got)) {
                    const k = keyOf.get(p);
                    if (k && g) add[k] = g;
                  }
                  if (Object.keys(add).length > 0) setLoraGenreAuto((cur) => ({ ...cur, ...add }));
                } catch {
                  return;
                }
              }
            });
          }
        })
        .catch(() => {}),
    ]);
    setReloadingModels(false);
    setPartsTick((t) => t + 1);
    setModelsLoaded((n) => n + 1);
  }, [connected, baseUrl]);

  // つないだとき、この画面を開いたときに読み直す（ほかの画面でモデルを入れたあとでも出るように）
  useEffect(() => {
    if (active) refreshModels();
  }, [active, refreshModels]);

  // はじめてモデルの一覧が届いたら、決まったモデル（一覧の先頭など）に合わせて設定をそろえる（知らせない）。
  // その前に窯出しなどから設定を読み込んでいたら、そちらを使う
  const [modelsLoaded, setModelsLoaded] = useState(0);
  // 前回のモデルと設定を戻したら、はじめの自動のそろえはしない（前回の手で変えた値を上書きしないため）
  const firstAlign = useRef(!!last.checkpoint);
  useEffect(() => {
    if (modelsLoaded === 0 || firstAlign.current) return;
    firstAlign.current = true;
    if (!running && checkpoint) void alignTo(checkpoint, true);
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [modelsLoaded]);

  // 選んだモデルが、テキストエンコーダー・VAE を別に読み込む必要があるか（拡散モデルだけの Anima など）を調べる
  useEffect(() => {
    const ck = checkpoint.trim();
    if (!connected || !ck) {
      setPartsInfo(null);
      return;
    }
    let alive = true;
    api
      .modelParts(baseUrl, ck)
      .then((info) => {
        if (!alive) return;
        setPartsInfo(info);
        // 前にこのモデルで選んだもの（一覧にあれば）を先に、なければ勧めるもの
        const saved = loadPartsPick(ck);
        const keep = (list: string[], v: string | undefined) => (v && list.includes(v) ? v : null);
        setPartsPick({
          te: info.needsTextEncoder ? (keep(info.textEncoders, saved?.te) ?? info.suggestTextEncoder ?? "") : "",
          type: info.family ? info.clipType : (keep(info.clipTypes, saved?.type) ?? info.clipType),
          vae: info.needsVae ? (keep(info.vaes, saved?.vae) ?? info.suggestVae ?? "") : "",
        });
      })
      .catch(() => {
        if (alive) setPartsInfo(null);
      });
    return () => {
      alive = false;
    };
  }, [connected, baseUrl, checkpoint, partsTick]);

  // 「Hugging Face から入れる」のダウンロードの進み具合。終わったら一覧を読み直して当てはめる
  useEffect(
    () =>
      onEvent<DownloadUpdate>("download-update", (u) => {
        setPartDl((cur) => (u.key in cur ? { ...cur, [u.key]: u } : cur));
        if (u.state === "done" && u.key.startsWith("hf:")) setPartsTick((t) => t + 1);
      }),
    [],
  );

  /** 別に読み込むものを選ぶ（モデルごとに覚える） */
  function pickPart(next: Partial<PartsPick>) {
    const merged = { ...partsPick, ...next };
    setPartsPick(merged);
    if (checkpoint.trim()) savePartsPick(checkpoint.trim(), merged);
  }

  /** 勧めるテキストエンコーダー・VAE を Hugging Face から入れる（models\text_encoders・models\vae に置く） */
  async function downloadParts(files: PartFile[]) {
    for (const f of files) {
      const key = `hf:${f.repo}/${f.path}`;
      setPartDl((cur) => ({ ...cur, [key]: { key, name: f.file, state: "waiting", received: 0, total: f.size, dest: "", message: null } }));
      try {
        await api.hfDownload({ repo: f.repo, path: f.path, kind: f.kind, baseModel: "", sha256: f.sha256, license: f.license });
      } catch (e) {
        const message = String(e);
        setPartDl((cur) => ({ ...cur, [key]: { ...cur[key], state: "error", message } }));
        // もう置いてあるなら、ComfyUI に読み直してもらって当てはめる
        if (message.includes("すでに")) setPartsTick((t) => t + 1);
      }
    }
  }

  // ComfyUI の一覧が変わったら（ダウンロードが終わった・ON にしたなど）、まだ一覧になかった LoRA を当てはめ直す
  useEffect(() => {
    if (availableLoras.length === 0) return;
    setLoras((cur) => {
      let changed = false;
      const next = cur.map((l) => {
        const hit = resolveLora(l.name);
        if (!hit || hit === l.name) return l;
        changed = true;
        return { ...l, name: hit };
      });
      return changed ? next : cur;
    });
  }, [availableLoras, resolveLora]);

  // Civitai の画像から読み込んだ高解像度化のアップスケーラーを、アップスケールモデルの一覧に当てはめ直す
  useEffect(() => {
    if (!hiresSource) return;
    const { upscaler } = pickUpscaler(hiresSource, upscaleModels);
    setHires((cur) => (cur && cur.upscaler !== upscaler ? { ...cur, upscaler } : cur));
  }, [hiresSource, upscaleModels]);

  // 設定が変わるたびに、焼成前のチェックをやり直す
  useEffect(() => {
    const [width, height] = [fireW, fireH];
    const timer = setTimeout(() => {
      api
        .preflight({
          baseModel,
          checkpointBase: ckptBase[nameKey(checkpoint)] ?? partsInfo?.family ?? null,
          positive: composed?.positive ?? body,
          width,
          height,
          steps,
          cfg,
          // 足りないと知らせるのはトリガー語だけ（見た目・服装などのタグの組は選んで足すもの）
          loras: loras.map((l) => {
            const main = mainTrigger(triggerWords[nameKey(l.name)] ?? []);
            return { name: l.name, baseModel: loraBase[nameKey(l.name)] ?? null, triggerWords: main ? [main] : [] };
          }),
        })
        .then(setWarnings)
        .catch(() => setWarnings([]));
    }, 300);
    return () => clearTimeout(timer);
  }, [baseModel, checkpoint, ckptBase, composed, body, fireW, fireH, steps, cfg, loras, loraBase, triggerWords, partsInfo]);

  // 焼き方（下の帯のタブ）: 本番（品質ゲートを通して枚数をそろえる）か、夜なべ（組み合わせを変えながら決めた時刻か枚数まで焼く）か
  const [mode, setMode] = useState<"fire" | "night">("fire");
  // モデル・LoRA・夜なべの候補が変わったら（焼き終えて棄却の数が変わったときも）、相性を見直す
  const exploreOn = mode === "night";
  const exploreCandidates = exploreOn ? exploreUi.loraGroups.flatMap((g) => g.loras) : [];
  const compatKey = [checkpoint, ...loras.map((l) => l.name), "|", ...exploreCandidates].join("\n");
  useEffect(() => {
    if (running) return;
    const [ckpt, rest] = [checkpoint, compatKey.split("\n").slice(1)];
    const bar = rest.indexOf("|");
    const timer = setTimeout(() => {
      api
        .loraCompat(ckpt || null, rest.slice(0, bar), rest.slice(bar + 1))
        .then(setCompatWarnings)
        .catch(() => setCompatWarnings([]));
    }, 300);
    return () => clearTimeout(timer);
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [compatKey, running]);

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

  useEffect(() => onEvent<StepProgress>("run-progress", setStepInfo), []);

  // 焼き上がったらアップスケールする: 済んだら器の画像をアップスケールしたものに替える
  useEffect(
    () =>
      onEvent<RunUpscale>("run-upscale", (u) => {
        setUpscalingNow(u.state === "start");
        if (u.state === "done" && u.path) {
          const image = fileUrl(u.path);
          setPots((p) => p.map((x) => (x.id === u.id ? { ...x, image } : x)));
        } else if (u.state === "error") {
          toast(`焼き上がった画像をアップスケールできませんでした: ${u.message ?? "原因不明"}`, "warn");
        }
      }),
    [],
  );

  // 実行ループからの通知を受け取る
  useEffect(() => {
    api.isRunning().then(setRunning).catch(() => {});
    return onEvent<RunUpdate>("run-update", (u) => {
      if (u.phase === "notice") {
        setRunNotice(u.message);
        return;
      }
      // キューから別の焼成が始まったら、窯の中の表示をやり直す
      setUpdate((prev) => {
        if (prev && prev.runId !== u.runId) {
          setPots([]);
          setIssues([]);
          setRunNotice(null);
        }
        return u;
      });
      if (u.last) {
        setPots((p) => [...p, { id: u.last!.id, state: u.last!.verdict, image: u.last!.path ? fileUrl(u.last!.path) : null }]);
        if (u.last.verdict !== "fired") {
          const reasons = u.last.reasons;
          setIssues((cur) => [...cur, ...reasons.filter((r) => !cur.includes(r))].slice(-8));
        }
      } else if (u.phase === "firing" && u.message) {
        setPots((p) => [...p, { id: null, state: "cracked", image: null }]); // 生成自体の失敗
      }
      const finished = !["firing", "paused"].includes(u.phase);
      setRunning(!finished);
      if (finished) setUpscalingNow(false);
      if (u.phase === "error") setError(u.message);
      // 終わったことは、ほかの画面を開いていても分かるように知らせる
      if (u.phase === "done") toast(`焼き上がりがそろいました（${u.fired} 枚）`, "good");
      else if (u.phase === "gave_up") toast(`試行の上限に達しました（焼き上がり ${u.fired} / ${u.target} 枚）`, "warn");
      else if (u.phase === "error") toast(`焼成が止まりました: ${u.message ?? "原因不明"}`, "bad");
    });
  }, []);

  /**
   * 今の画面の設定を、焼成に渡す形にする（シードは呼び出し側で決める）。
   * over: 本文を考えた・直したすぐあとに焼くときの、組み立てたプロンプトと大きさ（画面の値はまだ古い）
   */
  function currentParams(seed: number, over: ParamsOver = {}): GenParams | null {
    const c = over.composed ?? composed;
    if (!c) return null;
    const [width, height] = over.size ?? [fireW, fireH];
    return {
      positive: c.positive,
      // 自分で書いたネガティブがあれば、それをそのまま使う
      negative: ownNegative ?? c.negative,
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
      clip_skip: clipSkip > 1 ? clipSkip : null,
      hires,
      init_image: initImage ? { path: initImage.path, denoise: initImage.denoise } : null,
      parts:
        partsNeeded && partsInfo
          ? {
              text_encoder: partsInfo.needsTextEncoder ? partsPick.te || null : null,
              clip_type: partsPick.type || partsInfo.clipType,
              vae: partsInfo.needsVae ? partsPick.vae || null : null,
            }
          : null,
    };
  }

  const [exploreRated, setExploreRated] = useState(0);
  useEffect(() => {
    if (!exploreOn) return;
    api
      .exploreRuns()
      .then((runs) => setExploreRated(runs.reduce((a, r) => a + r.rated, 0)))
      .catch(() => setExploreRated(0));
  }, [exploreOn]);
  /** 今の画面の設定から焼成の依頼を作る。 */
  function buildRequest(over: ParamsOver = {}): RunRequest | null {
    const params = currentParams(0, over);
    if (!params) return null;
    // 夜なべの LoRA の「トリガー語」には、セットで入れる語もカンマ区切りで入れる（explore.rs の apply が先頭に足す）
    const explore = exploreOn ? toExplore(exploreUi, (n) => loraHeads(n).join(", ") || null) : null;
    if (explore) {
      const all = [...explore.loraGroups.flatMap((g) => g.loras), ...explore.loras];
      const cand = new Set(exploreLoraNames(explore).map(nameKey));
      const triggers = all.flatMap((l) => splitTags(l.trigger ?? ""));
      params.loras = (params.loras ?? []).filter((l) => !cand.has(nameKey(l.name)));
      if (triggers.length) params.positive = removeTags(params.positive, triggers);
    }
    return {
      baseUrl,
      params,
      // 夜なべは、決めた枚数か時刻まで焼く（焼き上がりの数ではそろえない）
      target: explore ? explore.cap : target,
      maxAttempts: explore ? explore.cap : maxAttempts,
      explore,
      gate,
      keyTags: keyTags.split(",").map((t) => t.trim()).filter(Boolean),
      thermal: null,
      variables,
      fixedSeed,
      workflowId,
      upscale: upscaleAfter,
      rokuro: afterRokuro ? { tier: afterTier, count: 1, motion: afterMotion.trim(), fast: false } : null,
    };
  }

  const [queueKey, setQueueKey] = useState(0);
  const [queued, setQueued] = useState<string | null>(null);
  const [queueError, setQueueError] = useState<string | null>(null);

  async function enqueue() {
    const req = buildRequest();
    if (!req) return;
    setQueueError(null);
    setQueued(null);
    try {
      await api.enqueueRun(req, body.trim().slice(0, 60), null);
      const msg = "予約に入れました。窯が空きしだい焼きます";
      setQueued(msg);
      toast(msg, "good");
      setQueueKey((k) => k + 1);
    } catch (e) {
      setQueueError(String(e));
      toast(`予約に入れられませんでした: ${String(e)}`, "bad");
    }
  }

  // 依頼文が本文に反映されていない（本文を考えたあとで依頼文を変えた、または本文をまだ考えていない）
  const notDrafted = request.trim() !== "" && request.trim() !== draftedFrom;
  // 「火を入れる」で、先に依頼文から本文を考える: 本文が空のとき、または本文が前の依頼文から LLM が考えたまま（手で直していない）のとき
  const autoDraft = llmReady && request.trim() !== "" && (!body.trim() || (notDrafted && body === draftedBody));
  // 依頼文はあるが、LLM がないので本文を作れない
  const needLlm = !llmReady && !body.trim() && request.trim() !== "";
  const fireHint = !connected
    ? comfyStarting
      ? "ComfyUI の起動を待っています…（数十秒）"
      : "ComfyUI に接続すると焼けます"
    : drafting
      ? "依頼文から本文を考えています…"
      : fixing
        ? "注文に合わせて本文を直しています…"
        : !body.trim() && !autoDraft
          ? needLlm
            ? null
            : "「何を焼きますか？」に書くと焼けます"
          : partsMissing
            ? "別に読み込むもの（テキストエンコーダー・VAE）を選ぶと焼けます"
            : xyBusy
              ? "試し焼きが終わると焼けます"
              : autoDraft
                ? body.trim()
                  ? "依頼文が変わったので、本文を考え直してから焼きます"
                  : "本文は、依頼文からローカル LLM が考えます"
                : null;
  const canFire = connected && !running && !drafting && !fixing && !xyBusy && !partsMissing && (autoDraft || (!!body.trim() && !!composed));

  // 選んでいるモデルの向き（イラスト・実写。名前と付随情報から分かるときだけ）と、依頼が求める絵の種類が食い違うか
  const styleOfModel = (c: string) => styleOf(c, ckptBase[nameKey(c)]);
  const ckStyle = checkpoint ? styleOfModel(checkpoint) : null;
  const wantStyle = notDrafted ? null : draftStyle;
  const mismatch = wantStyle && ckStyle && wantStyle !== ckStyle ? wantStyle : null;
  /** 依頼の絵の種類に向いた手持ちのモデル（今のモデルのほか。名前から分かるものだけ） */
  const modelsFor = (want: DraftStyle) => checkpoints.filter((c) => nameKey(c) !== nameKey(checkpoint) && styleOfModel(c) === want);
  const altModel = mismatch ? (modelsFor(mismatch)[0] ?? null) : null;

  /** 「火を入れる」: 本文がなければ（前の依頼文から考えた本文のままなら）、先に依頼文から本文を考えてから焼く */
  async function start() {
    if (!canFire || (genMode === "img2img" && !initImage)) return;
    // 棄却されやすい LoRA・相性の悪い組み合わせがあれば、焼く前に確かめる（夜なべは寝ている間に焼くので、とくに）
    if (compatWarnings.length > 0) {
      const ok = await ask({
        title: exploreOn ? "相性の悪い LoRA が入っています。このまま夜なべしますか？" : "相性の悪い LoRA が入っています。このまま焼きますか？",
        message: compatWarnings.map((x) => `・${x.message}`).join("\n"),
        ok: exploreOn ? "このまま夜なべする" : "このまま焼く",
      });
      if (!ok) return;
    }
    if (!autoDraft) {
      const req = buildRequest();
      if (req) await fire(req);
      return;
    }
    const d = await draft();
    if (!d) {
      toast("本文を考えられなかったので、焼くのをやめました（理由は本文の欄の上に出ています）", "bad");
      return;
    }
    // 依頼が求める絵の種類に、選んでいるモデルが向いていなければ、焼く前に止める（向いたモデルが手元にあるときだけ。
    // もう一度「火を入れる」を押せば、本文はもうあるので、そのまま焼く）
    if (d.style && ckStyle && d.style !== ckStyle && modelsFor(d.style).length > 0) {
      toast(
        `${STYLE_LABEL[d.style]}の依頼ですが、選んでいるモデルは${STYLE_LABEL[ckStyle]}向けです。「焼き方」の知らせからモデルを替えるか、このまま焼くなら、もう一度「火を入れる」を押してください`,
        "warn",
      );
      document.getElementById("style-warn")?.scrollIntoView({ block: "center", behavior: "smooth" });
      return;
    }
    const c = await api.composePrompt(d.body, baseModel, extraNegative).catch(() => null);
    const req = c ? buildRequest({ composed: c, size: d.size }) : null;
    if (!req) {
      toast("本文はできましたが、プロンプトを組み立てられませんでした。もう一度「火を入れる」を押してください", "bad");
      return;
    }
    await fire(req);
  }

  /** 焼成を始める（窯の中の表示をやり直す） */
  async function fire(req: RunRequest): Promise<boolean> {
    if (missingLoras.length > 0) {
      // 焼き始めても ComfyUI に断られるので、ここで止める（ダウンロードが終われば一覧に当てはまる）
      const names = missingLoras.map((l) => shortModelName(l.name)).join("」「");
      toast(`LoRA「${names}」が ComfyUI にありません。ダウンロード中なら終わるのを待ち、要らなければ LoRA の欄で外してください`, "bad");
      return false;
    }
    setError(null);
    setRunNotice(null);
    setPots([]);
    setIssues([]);
    setUpdate(null);
    setUpscalingNow(false);
    setFixError(null);
    try {
      setMyRunId(await api.startRun(req));
      setRunning(true);
      return true;
    } catch (e) {
      setError(String(e));
      toast(`焼き始められませんでした: ${String(e)}`, "bad");
      return false;
    }
  }

  /** 焼き上がりを見て、言葉で直してもう一度焼く: 本文を LLM に直してもらい（直近で除いた理由も渡す）、同じ設定で焼く */
  async function fixAndRefire(instruction: string): Promise<boolean> {
    if (running || fixing || drafting || !body.trim()) return false;
    setFixing(true);
    setFixError(null);
    try {
      const out = await api.llmRevise({ mode: "improve", body, instruction, issues, count: 1 }, baseModel);
      const next = out[0];
      if (!next) throw new Error("LLM が直した案を返しませんでした");
      const diff = tagDiff(body, next.body);
      setBody(next.body);
      setDraftedBody(next.body);
      setDraftNote(next.note);
      setLastFix({ instruction, after: next.body, ...diff });
      const c = await api.composePrompt(next.body, baseModel, extraNegative);
      const req = buildRequest({ composed: c });
      if (!req) throw new Error("焼成の依頼を作れませんでした");
      const started = await fire(req);
      if (started) {
        const what = [diff.added.length ? `足した語: ${diff.added.join(", ")}` : "", diff.removed.length ? `消した語: ${diff.removed.join(", ")}` : ""].filter(Boolean).join("・");
        toast(`「${instruction}」に合わせて本文を直し、焼き始めました${what ? `（${what}）` : ""}`, "good");
      }
      return started;
    } catch (e) {
      setFixError(`直せませんでした: ${String(e)}`);
      return false;
    } finally {
      setFixing(false);
    }
  }

  // Ctrl+Enter: 依頼文の欄では「本文を考える」、言葉で直す欄ではその欄の操作、それ以外では今のタブの「焼く」
  const onCtrlEnter = useRef<() => void>(() => {});
  onCtrlEnter.current = () => {
    const el = document.activeElement as HTMLElement | null;
    const fixForm = el?.closest("form.words-fix") as HTMLFormElement | null;
    if (fixForm) {
      fixForm.requestSubmit();
    } else if (el?.id === "request") {
      if (!running && !drafting) void draft();
    } else {
      void start();
    }
  };
  useEffect(() => {
    if (!active) return;
    const onKey = (e: KeyboardEvent) => {
      if (!e.ctrlKey || e.key !== "Enter" || e.isComposing || e.repeat) return;
      if (document.querySelector("dialog[open]")) return;
      e.preventDefault();
      onCtrlEnter.current();
    };
    window.addEventListener("keydown", onKey);
    return () => window.removeEventListener("keydown", onKey);
  }, [active]);

  const [refPickOpen, setRefPickOpen] = useState(false);
  const [pickerOpen, setPickerOpen] = useState(false);
  /** レシピの本文とベースモデルを読み込む。依頼文は残すが、本文はレシピのものを焼く */
  function pickRecipe(r: Recipe) {
    setBody(r.body);
    setBaseModel(r.baseModel);
    setSizeOverride(null);
    setDraftNote(null);
    setDraftedFrom(request.trim());
    forgetDraft();
    toast(`レシピ「${r.name}」を読み込みました`, "good");
    api.useRecipe(r.id).catch(() => {});
  }
  const [kilnOpen, setKilnOpen] = useState(true);
  const showKiln = !!update || running || upActive || !!error || !!fixError;
  const fired = update?.fired ?? 0;
  const rejected = (update?.cracked ?? 0) + (update?.bisque ?? 0);
  const finished = update !== null && !["firing", "paused", "notice"].includes(update.phase);
  // この画面で始めた焼成が終わったら（止まったときを除く）、言葉で直してもう一度焼ける
  const canFixAfter = !running && update !== null && update.runId === myRunId && ["done", "gave_up", "cancelled"].includes(update.phase) && !!body.trim();
  // 今の 1 枚の進み具合（前の 1 枚・別の焼成の知らせは使わない）
  const current =
    running && update?.phase === "firing" && stepInfo && stepInfo.id === update.runId && stepInfo.attempt === fired + rejected ? stepInfo : null;
  const curFrac = current?.fraction ?? 0;
  const curText = current
    ? `この 1 枚 ${Math.floor(curFrac * 100)}%${current.step != null && current.steps ? `（ステップ ${current.step} / ${current.steps}）` : ""}`
    : null;
  // 全体の進み具合: 焼き上がった枚数に、今の 1 枚の進み具合を足す（棄却されたら、その分は戻る）
  const overallPct = update ? Math.floor(Math.min(1, (fired + curFrac) / Math.max(1, update.target)) * 100) : 0;
  // 焼き上がった画像（導火線の上の器を押すと見える。焼き上がった順）
  const firedImages = pots.filter((x) => x.state === "fired").map((x) => x.image);
  // 窯の中の器の欄（2 段より多いと欄の中でスクロール）。器が増えたら、下端を見ていれば新しい器まで送る
  const potsRef = useRef<HTMLDivElement>(null);
  const potsAtEnd = useRef(true);
  useEffect(() => {
    const el = potsRef.current;
    if (el && potsAtEnd.current) el.scrollTop = el.scrollHeight;
  }, [pots.length]);

  const [w, h] = [fireW, fireH];
  // 焼き上がったらアップスケールするときの大きさ（高解像度化のあとの大きさに倍率を掛ける。export::finish_upscale と同じ丸め）
  const upscaledSize = (hires ? hiresSize(w, h, hires.scale) : [w, h]).map((v) => Math.max(1, Math.round(v * upscaleFactor)));
  const detailSummary = [
    `${steps} ステップ`,
    `CFG ${cfg}`,
    sampler,
    clipSkip > 1 ? `Clip skip ${clipSkip}` : "",
    fixedSeed !== null ? "シード固定" : "",
    workflow ? workflow.name : "",
  ]
    .filter(Boolean)
    .join("・");
  const moreSummary = [`上限 ${maxAttempts} 回`, keyTags.trim() ? "タグ判定あり" : "", queued ? "予約あり" : ""].filter(Boolean).join("・");

  // タブとのそろえ: txt2img にしたら画像をしまい、img2img に戻したら出す。画像が入ったら img2img のタブにする
  const stashedInit = useRef<typeof initImage>(genMode === "img2img" ? null : (last.initImage ?? null));

  // 前回の img2img の画像が、もう読めなければ（消した・ドライブを外した）外す
  useEffect(() => {
    const path = last.initImage?.path;
    if (!path) return;
    api.initImageInfo(path).catch(() => {
      if (stashedInit.current?.path === path) stashedInit.current = null;
      setInitImage((cur) => (cur?.path === path ? null : cur));
      // もとの画像の大きさで焼くつもりだったなら、その大きさもやめる
      if (last.initFull) {
        setInitFull(null);
        setSizeOverride(null);
      }
    });
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, []);

  // 設定が変わったら覚える（再起動しても前回のまま始める）。打っている間は書かず、止まってから書く
  const lastFire: LastFire = {
    request,
    body,
    draftedFrom,
    draftedBody,
    baseModel,
    orientation,
    orientationPicked,
    checkpoint,
    steps,
    cfg,
    sampler,
    scheduler,
    loras,
    clipSkip,
    hires,
    hiresSource,
    gate,
    keyTags,
    variables,
    presetNames,
    importedNegative,
    useImportedNegative,
    ownNegative,
    sizeOverride,
    handSize,
    initFull,
    initImage: initImage ?? stashedInit.current,
    upscaleAfter,
    workflowId,
    afterRokuro,
    afterTier,
    afterMotion,
  };
  const lastFireJson = JSON.stringify(lastFire);
  const lastFireRef = useRef(lastFire);
  lastFireRef.current = lastFire;
  useEffect(() => {
    const t = window.setTimeout(() => saveLastFire(lastFireRef.current), 400);
    return () => window.clearTimeout(t);
  }, [lastFireJson]);
  // 400 ミリ秒のうちに閉じても、最後の値を覚える
  useEffect(() => {
    const flush = () => saveLastFire(lastFireRef.current);
    window.addEventListener("pagehide", flush);
    window.addEventListener("beforeunload", flush);
    return () => {
      window.removeEventListener("pagehide", flush);
      window.removeEventListener("beforeunload", flush);
    };
  }, []);
  const prevMode = useRef(genMode);
  useEffect(() => {
    if (prevMode.current === genMode) return;
    prevMode.current = genMode;
    if (genMode === "txt2img" && initImage) {
      stashedInit.current = initImage;
      setInitImage(null);
    } else if (genMode === "img2img" && !initImage && stashedInit.current) {
      setInitImage(stashedInit.current);
      stashedInit.current = null;
    }
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [genMode]);
  useEffect(() => {
    if (initImage && genMode === "txt2img") onMode?.("img2img");
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [initImage]);
  const needInit = genMode === "img2img" && !initImage;

  // img2img のもとの画像の欄（img2img のタブでだけ、「焼き方」の先頭に出す）
  const initField = (
      <div className="field">
        <span className="field-label" id="init-label">
          もとの画像（img2img）
        </span>
        {initImage ? (
          <div className="init-image" role="group" aria-labelledby="init-label">
            <img className="init-thumb" src={fileUrl(initImage.path)} alt="img2img のもとの画像" />
            <div className="init-body">
              <span className="init-name" title={initImage.path}>
                {initImage.path.split(/[\\/]/).pop()}
              </span>
              <span className="muted">
                {initImage.width} × {initImage.height}。
                {initImage.width === w && initImage.height === h
                  ? "この大きさのまま、この画像から焼きます"
                  : Math.abs((initImage.width * h) / (initImage.height * w) - 1) < 0.01
                    ? `${w} × ${h} に拡大・縮小して、この画像から焼きます`
                    : `${w} × ${h} にそろえて（縦横比が違うので真ん中で切って）、この画像から焼きます`}
              </span>
              <label htmlFor="init-denoise" className="init-strength">
                強さ <strong>{initImage.denoise.toFixed(2)}</strong>
                <span className="muted">小さいほどもとの画像に近く、大きいほど作り直します</span>
              </label>
              <input
                id="init-denoise"
                className="init-range"
                type="range"
                min={INIT_DENOISE_MIN}
                max={1}
                step={0.05}
                value={initImage.denoise}
                onChange={(e) => setInitImage({ ...initImage, denoise: clamp(Number(e.target.value), INIT_DENOISE_MIN, 1) })}
              />
              <div className="row-actions">
                <button type="button" className="btn small" onClick={() => void pickInitImage()} disabled={!inTauri()}>
                  画像を変える
                </button>
                <button
                  type="button"
                  className="btn small"
                  onClick={() => {
                    setInitImage(null);
                    setInitError(null);
                    dropInitFull();
                  }}
                >
                  外す
                </button>
              </div>
            </div>
          </div>
        ) : (
          <div className="row-actions">
            <button type="button" className="btn" onClick={() => void pickInitImage()} disabled={!inTauri()} title={inTauri() ? "PNG・JPEG・WebP の画像を選びます" : "アプリの中でだけ使えます"}>
              画像を選んで img2img にする…
            </button>
            <span className="muted">窯出しの画像・作例の右クリックの「この画像で img2img」からも入れられます。</span>
          </div>
        )}
        {initError && (
          <p className="error" role="alert">
            {initError}
          </p>
        )}
      </div>
  );

  return (
    <>
      {/* 使い始めたら（押す・入力欄に入る）、ComfyUI を起動する（必要なときに起動する設定のとき）。本文を書いている間に起動が進む */}
      <div className="stack wide fire-page" onPointerDownCapture={onNeedComfy} onFocusCapture={onNeedComfy}>
        <div className="fire-top">
          {/* 1. 何を焼くか（依頼文 → 本文）。そのほかの設定はこの下にくっつける */}
          <div className="fire-col">
          <section className="card">
            <h2 className="step-title">
              <span className="step">1</span>何を焼きますか？
            </h2>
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
              disabled={drafting}
            />
            <div className="row-actions">
              <button type="button" className="btn soft" onClick={() => void draft()} disabled={running || drafting || fixing || !request.trim()} title={running ? "焼いている間は LLM を使えません（VRAM を空けるため）" : "依頼文の欄で Ctrl+Enter でも考えます"}>
                {drafting ? "本文を考えています…" : "本文を考える（ローカルLLM）"}
              </button>
              <button type="button" className="btn" onClick={() => setPickerOpen(true)} title="窯出しの「レシピ」に保存したプロンプトを選んで、本文に入れます">
                レシピから選ぶ
              </button>
              <button type="button" className="btn" onClick={() => setRefPickOpen(true)} title="保存した作例（Civitai の画像）を一覧で見て、押すと同じ設定を入れます">
                作例から選ぶ
              </button>
              {draftNote && <span className="muted">LLM のメモ: {draftNote}</span>}
              {draftOrient && (
                <span className="muted">
                  構図は{ORIENTATIONS.find((o) => o.value === draftOrient)?.label}にしました（LLM のおすすめ。「焼き方」の「構図」で変えられます）
                </span>
              )}
            </div>
            {!llmReady && (
              <p className="llm-need">
                依頼文から本文を作るには、ローカル LLM（Ollama・LM Studio）が要ります。本文に英語のタグを直接書けば、LLM がなくても焼けます。
                <button type="button" className="btn small" onClick={onOpenLlmSettings}>
                  設定の「接続」を開く
                </button>
              </p>
            )}
            {bodyError && (
              <p className="error" role="alert">
                {bodyError}
              </p>
            )}

            <div className="field body-field">
              <label htmlFor="body" className="field-strong">
                本文（このとおりに焼きます）
              </label>
              <textarea
                id="body"
                className="textarea"
                rows={3}
                placeholder="空のままでも、「火を入れる」で依頼文から LLM が考えます。英語のタグを直接書いてもかまいません（例: 1girl, holding umbrella, train station, night, rain）"
                value={body}
                onChange={(e) => setBody(e.target.value)}
                disabled={drafting}
              />
            </div>
            {lastFix && lastFix.after === body && (lastFix.added.length > 0 || lastFix.removed.length > 0) && (
              <p className="fix-diff" role="status">
                <span>「{lastFix.instruction}」で直しました:</span>
                {lastFix.added.map((t) => (
                  <span key={`+${t}`} className="chip fix-add">
                    ＋{t}
                  </span>
                ))}
                {lastFix.removed.map((t) => (
                  <span key={`-${t}`} className="chip fix-del">
                    －{t}
                  </span>
                ))}
              </p>
            )}
            {notDrafted &&
              (!body.trim() ? (
                llmReady && (
                  <p role="status" className="muted" style={{ margin: 0 }}>
                    「火を入れる」を押すと、依頼文から LLM が本文を考えて、そのまま焼きます。先に本文を見たいときは「本文を考える」を押してください。
                  </p>
                )
              ) : autoDraft ? (
                <p role="status" className="muted" style={{ margin: 0 }}>
                  依頼文が変わりました。「火を入れる」を押すと、本文を考え直してから焼きます。
                </p>
              ) : (
                <p role="status" className="warn-text">
                  依頼文はまだ本文に反映されていません。焼くのはこの本文です。
                  {llmReady && (
                    <button type="button" className="btn small" onClick={() => void draft()} disabled={running || drafting}>
                      依頼文から本文を考え直す
                    </button>
                  )}
                </p>
              ))}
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
                    />
                  </div>
                ))}
              </div>
            )}
            {placeholders.wildcards.length > 0 && (
              <p className="muted" style={{ margin: 0 }}>
                1枚ごとに選び直す: {placeholders.wildcards.map((x) => `__${x}__`).join("、")}
                {placeholders.missing.length > 0 && <span className="warn-text">（候補が未登録: {placeholders.missing.join("、")}。窯出しの「レシピ」の右の欄で登録してください）</span>}
              </p>
            )}

            {/* 本文を手直しする道具（よく使うので、開いた状態で出す。閉じても次に開くときは開いている） */}
            <Fold
              id="fire.tools"
              variant="sub"
              title="本文の道具"
              defaultOpen
              remember={false}
              summary={[
                ownNegative != null
                  ? "ネガティブは自分で書いたもの"
                  : presetNames.length + (importedNegative && useImportedNegative ? 1 : 0) > 0
                    ? `ネガティブ +${presetNames.length + (importedNegative && useImportedNegative ? 1 : 0)}`
                    : "",
                "キャラクター・改善案・レシピに保存",
              ]
                .filter(Boolean)
                .join("・")}
            >
              <div className="row-actions">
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
                >
                  <option value="">{characters.length ? "選んで本文に足す…" : "窯出しの「キャラクター」で作れます"}</option>
                  {characters.map((c) => (
                    <option key={c.id} value={c.id}>
                      {c.name}
                    </option>
                  ))}
                </select>
              </div>
              {(negativePresets.length > 0 || importedNegative) && (
                <div className="row-actions" role="group" aria-label="ネガティブに足すもの">
                  <span className="muted">ネガティブに足す:</span>
                  {negativePresets.map((p) => {
                    const on = presetNames.includes(p.name);
                    return (
                      <button
                        key={p.name}
                        type="button"
                        className={`chip toggle-chip${on ? " on" : ""}`}
                        aria-pressed={on}
                        title={ownNegative != null ? OWN_NEGATIVE_LOCK : p.tags}
                        disabled={ownNegative != null}
                        onClick={() => setPresetNames((cur) => (on ? cur.filter((n) => n !== p.name) : [...cur, p.name]))}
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
                        className={`chip toggle-chip${useImportedNegative ? " on" : ""}`}
                        aria-pressed={useImportedNegative}
                        title={ownNegative != null ? OWN_NEGATIVE_LOCK : importedNegative}
                        disabled={ownNegative != null}
                        onClick={() => setUseImportedNegative((on) => !on)}
                      >
                        {useImportedNegative ? "✓ " : ""}
                        取り込んだネガティブ
                      </button>
                      <button
                        type="button"
                        className="chip toggle-chip"
                        aria-label="取り込んだネガティブを消す"
                        title="取り込んだネガティブを消す"
                        onClick={() => setImportedNegative(null)}
                      >
                        ×
                      </button>
                    </>
                  )}
                </div>
              )}
              {/* ネガティブを自分で書き換える（2026-11-20）。ふだんはルールで作ったものを出し、書き換えたらそのまま使う */}
              <div className="field own-negative">
                <div className="own-negative-head">
                  <label htmlFor="own-negative">ネガティブ</label>
                  <span className={`own-negative-state${ownNegative != null ? " own" : ""}`}>
                    {ownNegative != null
                      ? ownNegative.trim()
                        ? "自分で書いたものを、そのまま使います"
                        : "空なので、ネガティブなしで焼きます"
                      : "ルールで作ったもの（書き換えると、そのまま使います）"}
                  </span>
                  {ownNegative != null && (
                    <button type="button" className="btn small" onClick={() => setOwnNegative(null)} title="書いたものを捨てて、ベースモデルのルール・プリセット・取り込んだもので作ったネガティブに戻します">
                      ルールに戻す
                    </button>
                  )}
                </div>
                <textarea
                  id="own-negative"
                  className={`textarea own-negative-text${ownNegative != null ? " own" : ""}`}
                  rows={3}
                  spellCheck={false}
                  value={ownNegative ?? composed?.negative ?? ""}
                  placeholder={composed && !composed.negative ? "このモデルではネガティブを使いません（書けば、そのまま使います）" : "例: lowres, bad hands, worst quality"}
                  onChange={(e) => setOwnNegative(e.target.value)}
                />
                <p className="muted own-negative-note">
                  {ownNegative != null
                    ? "本文・ベースモデル・上のプリセットを変えても、書いたものは変わりません。Civitai などから設定を読み込むと、ルールに戻ります。"
                    : "ベースモデルの既定に、上で選んだプリセット・取り込んだネガティブを足し、本文と矛盾するものを外したものです。"}
                </p>
              </div>
              <div className="row-actions">
                {saveName === null ? (
                  <button type="button" className="btn" onClick={() => setSaveName("")} disabled={!body.trim()} title="今の本文とベースモデルを、窯出しの「レシピ」に保存します">
                    レシピに保存
                  </button>
                ) : (
                  <form
                    className="row-actions"
                    style={{ flex: 1 }}
                    onSubmit={(e) => {
                      e.preventDefault();
                      void saveRecipe();
                    }}
                  >
                    <label htmlFor="save-name" className="visually-hidden">
                      レシピの名前
                    </label>
                    <input id="save-name" className="input" style={{ flex: "1 1 180px" }} placeholder="レシピの名前" value={saveName} onChange={(e) => setSaveName(e.target.value)} autoFocus />
                    <button type="submit" className="btn primary" disabled={!saveName.trim()}>
                      保存
                    </button>
                    <button type="button" className="btn" onClick={() => setSaveName(null)}>
                      やめる
                    </button>
                  </form>
                )}
              </div>
              <RevisePanel body={body} baseModel={baseModel} issues={issues} disabled={running} onUse={setBody} />
            </Fold>
          </section>

            {/* そのほかの設定（ふだんは閉じておく） */}
          <Fold id="fire.more" title="そのほかの設定" summary={moreSummary} remember={false}>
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
                  <div className="row-actions">
                    <span className="muted">ネガティブ</span>
                    {ownNegative != null ? (
                      <span className="chip">自分で書いたもの（「本文の道具」で書き換え・ルールに戻す）</span>
                    ) : (
                      composed.removed_from_negative.length > 0 && <span className="chip">本文と矛盾するため除外: {composed.removed_from_negative.join(", ")}</span>
                    )}
                  </div>
                  <p className="code" style={{ color: "var(--sub)" }}>
                    {ownNegative != null ? ownNegative.trim() || "（空なので、ネガティブなしで焼きます）" : composed.negative || "（このモデルではネガティブを使いません）"}
                  </p>
                </>
              ) : (
                <p className="muted" style={{ margin: 0 }}>
                  Kilnアプリの中で開くと、ここに補完結果が表示されます。
                </p>
              )}
            </section>
            <section className="sub" aria-labelledby="more-judge">
              <h3 id="more-judge">判定</h3>
              <div className="field">
                <label htmlFor="max">試行の上限（ここまで焼いてもそろわなければ止める）</label>
                <input id="max" className="input" type="number" min={target} value={maxAttempts} onChange={(e) => setMaxAttempts(Number(e.target.value))} />
              </div>
              <div className="field">
                <label htmlFor="keytags">外れたら素焼きにするタグ（カンマ区切り）</label>
                <input id="keytags" className="input" placeholder="例: umbrella, silver hair" value={keyTags} onChange={(e) => setKeyTags(e.target.value)} />
              </div>
              <span className="muted">真っ黒・単色はひび割れ、指示したタグが出ていなければ素焼きにします（タグ判定には ComfyUI の WD14 Tagger ノードが必要）。</span>
            </section>
            <section className="sub" aria-labelledby="more-queue">
              <h3 id="more-queue">予約（キュー）</h3>
              {running && (
                <div className="bar-field bar-gate">
                  <span id="gate-label-next" title="破綻や指示どおりでない画像を除く厳しさ">
                    予約の品質ゲート
                  </span>
                  <div role="group" aria-labelledby="gate-label-next" className="segmented">
                    {GATES.map((g) => (
                      <button key={g.value} type="button" aria-pressed={gate === g.value} onClick={() => setGate(g.value)}>
                        {g.label}
                      </button>
                    ))}
                  </div>
                </div>
              )}
              {running && <span className="muted">焼いている間も、上の項目を変えて予約に入れられます（今の焼成は焼き始めたときの設定のまま続きます）。下の帯の「今の設定を予約に入れる」でも入れられます。</span>}
              <div className="row-actions">
                <button type="button" className="btn" onClick={enqueue} disabled={!composed || !body.trim()}>
                  予約に入れる
                </button>
                <span className="muted">窯が空きしだい順に焼きます。焼き終えた予約は一覧から消えます（焼いた画像は窯出しに残ります）。</span>
              </div>
              {queued && <span className="muted">{queued}</span>}
              {queueError && (
                <p className="error" role="alert">
                  {queueError}
                </p>
              )}
              <QueuePanel refreshKey={queueKey} />
            </section>
          </Fold>
          </div>

          {/* 2. 焼き方（モデル・LoRA・細かい設定） */}
          <section className="card">
            <h2 className="step-title">
              <span className="step">2</span>焼き方
            </h2>
            {genMode === "img2img" && initField}
            <div className="field">
              <div className="label-row">
                <label htmlFor="ckpt">モデル</label>
                <button
                  type="button"
                  className="btn small"
                  onClick={refreshModels}
                  disabled={!connected || reloadingModels}
                  title="ComfyUI の models フォルダを読み直します（新しく入れたモデル・LoRA を出す）"
                >
                  {reloadingModels ? "読み直しています…" : "↻ 読み直す"}
                </button>
              </div>
              {!connected ? (
                <div className="conn-hint" role="status">
                  <span>
                    {comfyStarting
                      ? "ComfyUI を起動しています。受け付けを始めると、モデルの一覧が出ます。"
                      : comfyOnDemand
                        ? "ComfyUI は待機中です（Kiln を開いただけでは起動しません）。この画面を使い始めると起動し、モデルの一覧が出ます。"
                        : "ComfyUI につながっていないので、モデルを選べません。起動すると一覧が出ます。"}
                  </span>
                  <button type="button" className="btn primary" onClick={onStartComfy} disabled={comfyStarting}>
                    {comfyStarting ? "起動しています…（数十秒）" : comfyOnDemand ? "今すぐ起動する" : "ComfyUI を起動する"}
                  </button>
                </div>
              ) : checkpoints.length > 0 ? (
                <>
                  <ModelPicker
                    id="ckpt"
                    value={checkpoint}
                    placeholder="選んでください"
                    ariaLabel="モデル"
                    onPick={pickCheckpoint}
                    options={[
                      ...(checkpoint && !checkpoints.includes(checkpoint) ? [{ value: checkpoint, label: `${checkpoint}（ComfyUI に見つかりません）`, previews: previewsFor(checkpoint) }] : []),
                      ...checkpoints.map((c) => ({ value: c, previews: previewsFor(c), note: ckptBase[nameKey(c)] ?? null })),
                    ]}
                  />
                  {checkpoint && previewsFor(checkpoint).length > 0 && (
                    <div className="ckpt-thumbs">
                      <ModelThumbs urls={previewsFor(checkpoint)} name={shortModelName(checkpoint)} />
                    </div>
                  )}
                </>
              ) : (
                <input id="ckpt" className="input" value={checkpoint} placeholder="例: anime-xl-v3.safetensors" onChange={(e) => setCheckpoint(e.target.value)} />
              )}
              {aligned && aligned.model === checkpoint && (
                <p className="aligned-note" role="status">
                  {aligned.text}
                  <button type="button" className="btn small" onClick={undoAlign}>
                    元に戻す
                  </button>
                </p>
              )}
              {mismatch && ckStyle && (
                <div id="style-warn" className="style-warn" role="status">
                  <span>
                    依頼は{STYLE_LABEL[mismatch]}ですが、このモデルは{STYLE_LABEL[ckStyle]}向けのようです（名前と付随情報から見ています）。
                    {!altModel && `${STYLE_LABEL[mismatch]}向けのモデルは、サイトの画面（Civitai など）から入れられます。`}
                  </span>
                  {altModel && (
                    <button type="button" className="btn small" onClick={() => pickCheckpoint(altModel)}>
                      {STYLE_LABEL[mismatch]}向けの「{shortModelName(altModel)}」にする
                    </button>
                  )}
                </div>
              )}
            </div>
            {/* 拡散モデルだけのモデル（Anima など）: テキストエンコーダー・VAE を別のファイルから読む */}
            {partsNeeded && partsInfo && (
              <div className="field">
                <span className="field-label" id="parts-label">
                  別に読み込むもの{partsInfo.family ? `（${partsInfo.family}）` : ""}
                </span>
                <div className="parts-box" role="group" aria-labelledby="parts-label">
                  <p className="parts-note">
                    このモデルは拡散モデルだけのファイル（UNET 型）で、
                    {[partsInfo.needsTextEncoder && "テキストエンコーダー（CLIP）", partsInfo.needsVae && "VAE"].filter(Boolean).join("と")}
                    が入っていません。下のファイルを一緒に読み込んで焼きます。
                  </p>
                  {partsInfo.comfyError && <p className="parts-warn">ComfyUI に一覧を聞けませんでした: {partsInfo.comfyError}</p>}
                  {partsInfo.needsTextEncoder && (
                    <div className="parts-row">
                      <label htmlFor="parts-te">テキストエンコーダー</label>
                      <select id="parts-te" className="select" value={partsPick.te} onChange={(e) => pickPart({ te: e.target.value })}>
                        <option value="">{partsInfo.textEncoders.length > 0 ? "選んでください" : "手持ちにありません"}</option>
                        {partsInfo.textEncoders.map((n) => (
                          <option key={n} value={n}>
                            {n}
                            {n === partsInfo.suggestTextEncoder ? "（おすすめ）" : ""}
                          </option>
                        ))}
                      </select>
                    </div>
                  )}
                  {partsInfo.needsTextEncoder && !partsInfo.family && partsInfo.clipTypes.length > 0 && (
                    <div className="parts-row">
                      <label htmlFor="parts-type">テキストエンコーダーの種類</label>
                      <select id="parts-type" className="select" value={partsPick.type || partsInfo.clipType} onChange={(e) => pickPart({ type: e.target.value })}>
                        {partsInfo.clipTypes.map((t) => (
                          <option key={t} value={t}>
                            {t}
                          </option>
                        ))}
                      </select>
                    </div>
                  )}
                  {partsInfo.needsVae && (
                    <div className="parts-row">
                      <label htmlFor="parts-vae">VAE</label>
                      <select id="parts-vae" className="select" value={partsPick.vae} onChange={(e) => pickPart({ vae: e.target.value })}>
                        <option value="">{partsInfo.vaes.length > 0 ? "選んでください" : "手持ちにありません"}</option>
                        {partsInfo.vaes.map((n) => (
                          <option key={n} value={n}>
                            {n}
                            {n === partsInfo.suggestVae ? "（おすすめ）" : ""}
                          </option>
                        ))}
                      </select>
                    </div>
                  )}
                  {partsInfo.downloads.length > 0 && (
                    <div className="parts-dl">
                      <span>
                        {partsInfo.family} の公式のファイルが手持ちにありません:{" "}
                        {partsInfo.downloads.map((d) => `${d.file}（${formatBytes(d.size)}）`).join("・")}
                      </span>
                      <button type="button" className="btn small primary" onClick={() => void downloadParts(partsInfo.downloads)} disabled={partsDownloading}>
                        {partsDownloading ? "入れています…" : `Hugging Face から入れる（${formatBytes(partsInfo.downloads.reduce((n, d) => n + d.size, 0))}）`}
                      </button>
                      {partsInfo.downloads.map((d) => {
                        const u = partDl[`hf:${d.repo}/${d.path}`];
                        if (!u) return null;
                        const pct = u.total ? Math.floor((100 * u.received) / u.total) : 0;
                        const text =
                          u.state === "waiting"
                            ? "待っています"
                            : u.state === "downloading"
                              ? `ダウンロード中 ${pct}%`
                              : u.state === "done"
                                ? "入れました"
                                : u.state === "cancelled"
                                  ? "中止しました"
                                  : `入れられませんでした: ${u.message ?? ""}`;
                        return (
                          <span key={d.path} className={`parts-dl-state${u.state === "error" ? " bad" : ""}`} role="status">
                            {d.file}: {text}
                          </span>
                        );
                      })}
                    </div>
                  )}
                  {!partsInfo.family && (
                    <p className="parts-note">Kiln が組み合わせを知っているのは Anima だけです。ほかのモデルは、そのモデルの説明にあるテキストエンコーダー・種類・VAE を選んでください。</p>
                  )}
                </div>
              </div>
            )}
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
                    handTuned();
                  }}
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
                    setOrientationPicked(true);
                    setDraftOrient(null);
                  }}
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
              <div role="status" aria-label="焼成前のチェック" className="checks">
                {warnings.map((x) => (
                  <p key={x.message} className={x.level === "warn" ? "warn-text" : "muted"}>
                    {x.level === "warn" ? "注意: " : "参考: "}
                    {x.message}
                  </p>
                ))}
              </div>
            )}

            {/* LoRA: 足した順に並べ、強さはその場で変える */}
            <div className="field">
              <span className="field-label" id="lora-label">
                LoRA
              </span>
              {loras.length > 0 && (
                <ul className="lora-list" aria-labelledby="lora-label">
                  {loraView.map(({ l, i, g }, k) => (
                    <Fragment key={l.name}>
                    {(k === 0 || loraView[k - 1].g !== g) && (
                      <li className="lora-genre-head" role="presentation" title="ジャンルは、LoRA の右クリックの「ジャンル」で変えられます">
                        {genreLabel(g)}
                      </li>
                    )}
                    <li
                      className="lora-item"
                      onContextMenu={(e) => {
                        if (onTextField(e)) return;
                        const main = mainTrigger(triggerWords[nameKey(l.name)] ?? []);
                        const setStrength = (v: number) => setLoras((cur) => cur.map((x, j) => (j === i ? { ...x, strength: v } : x)));
                        // 上へ・下へは、同じジャンルの中で入れ替える（ジャンルごとに分けて並べているため）
                        const prev = k > 0 && loraView[k - 1].g === g ? loraView[k - 1].i : -1;
                        const after = k < loraView.length - 1 && loraView[k + 1].g === g ? loraView[k + 1].i : -1;
                        const swap = (j: number) =>
                          setLoras((cur) => {
                            const next = [...cur];
                            [next[i], next[j]] = [next[j], next[i]];
                            return next;
                          });
                        // ジャンルのメニューは同じ所に出す（キーボードで開いたときは行の左上あたり）
                        const r = e.currentTarget.getBoundingClientRect();
                        const at = { x: e.clientX || r.left + 12, y: e.clientY || r.top + 20 };
                        openMenu(e, [
                          ...[1, 0.8, 0.6, 0.4].map((v) => ({ label: `強さを ${v.toFixed(1)} にする`, onSelect: () => setStrength(v), disabled: l.strength === v })),
                          "separator",
                          { label: main ? `トリガー語（${main}）を本文に足す` : "トリガー語がありません", onSelect: () => main && setBody(addTags(body, [main])), disabled: !main || bodyHasTag(body, main) },
                          { label: "トリガー語を本文から除く", onSelect: () => main && setBody(removeTags(body, [main])), disabled: !main || !bodyHasTag(body, main) },
                          "separator",
                          { label: `ジャンル: ${genreLabel(g)}（変える…）`, onSelect: () => openMenuAt(at.x, at.y, genreMenu(l.name), null) },
                          { label: "上へ", onSelect: () => swap(prev), disabled: prev < 0 },
                          { label: "下へ", onSelect: () => swap(after), disabled: after < 0 },
                          { label: "ファイル名をコピー", onSelect: () => void navigator.clipboard.writeText(l.name).then(() => toast("ファイル名をコピーしました", "good")) },
                          "separator",
                          { label: "外す（トリガー語も除く）", onSelect: () => removeLora(i), danger: true },
                        ]);
                      }}
                    >
                    <div className="lora-row">
                      {previewsFor(l.name)[0] && <img className="lora-thumb" src={civitaiThumb(previewsFor(l.name)[0], 160)} alt="" loading="lazy" onError={(e) => (e.currentTarget.style.display = "none")} />}
                      <span className="lora-name" title={l.name}>
                        {shortModelName(l.name)}
                      </span>
                      {missingLoras.includes(l) && (
                        <span className="warn-text lora-missing" title="ダウンロード中・OFF のものは、ComfyUI に入ると自動で当てはまります">
                          ComfyUI にありません
                        </span>
                      )}
                      <label htmlFor={`lora-w-${i}`} className="visually-hidden">
                        {l.name} の強さ
                      </label>
                      <input
                        id={`lora-w-${i}`}
                        className="input lora-strength"
                        type="number"
                        step={0.05}
                        min={-2}
                        max={2}
                        value={l.strength}
                        onChange={(e) => setLoras((cur) => cur.map((x, j) => (j === i ? { ...x, strength: Number(e.target.value) } : x)))}
                      />
                      <button type="button" className="icon-btn small" aria-label={`${l.name} を外す`} title="外す（トリガー語も除く）" onClick={() => removeLora(i)}>
                        <svg width="14" height="14" viewBox="0 0 24 24" fill="none" stroke="currentColor" strokeWidth="2.4" strokeLinecap="round" aria-hidden="true">
                          <path d="M6 6l12 12M18 6 6 18" />
                        </svg>
                      </button>
                    </div>
                    <LoraTags words={triggerWords[nameKey(l.name)] ?? []} body={body} onBody={setBody} />
                    <LoraWordsInput name={l.name} value={loraWords[nameKey(l.name)] ?? ""} onSave={(t) => saveLoraWords(l.name, t)} />
                    </li>
                    </Fragment>
                  ))}
                </ul>
              )}
              {loraView.some((v) => !v.g) && (
                <p className="muted lora-genre-note">ジャンル（絵柄・キャラなど）が分からないものは、右クリックの「ジャンル」で決められます（LoRA を選ぶ一覧の右クリックでも）。</p>
              )}
              {availableLoras.length > 0 ? (
                <ModelPicker
                  id="lora-add"
                  value=""
                  ariaLabel="足す LoRA"
                  placeholder={loras.length > 0 ? "LoRA をさらに足す…" : "LoRA を足す…（付随情報のトリガー語は本文に足します）"}
                  onPick={(n) => n && addLora(n)}
                  onPickMany={(ns) => {
                    for (const n of ns) addLora(n);
                    toast(`LoRA を ${ns.length} 個足しました`, "good");
                  }}
                  keepOpen
                  onRowMenu={(n, e) => openMenu(e, genreMenu(n))}
                  options={availableLoras
                    .filter((n) => !loras.some((l) => l.name === n))
                    // モデルの系統（付随情報か、ファイルの中身から分かったもの。ベースモデルの欄からは決めない）に合うものを上に、合わないものは隠す
                    .map((n) => ({
                      value: n,
                      previews: previewsFor(n),
                      note: loraBase[nameKey(n)] ?? null,
                      keywords: loraTitle[nameKey(n)] ?? null,
                      fit: loraFit(ckptBase[nameKey(checkpoint)] ?? partsInfo?.family ?? null, loraBase[nameKey(n)]),
                      genre: genreOf(n),
                    }))}
                />
              ) : (
                <form
                  className="row-actions"
                  onSubmit={(e) => {
                    e.preventDefault();
                    addLora(loraToAdd.trim());
                    setLoraToAdd("");
                  }}
                >
                  <input id="lora-add" className="input" style={{ flex: 1, minWidth: 0 }} aria-label="足す LoRA" placeholder="LoRA のファイル名" value={loraToAdd} onChange={(e) => setLoraToAdd(e.target.value)} />
                  <button type="submit" className="btn" disabled={!loraToAdd.trim()}>
                    足す
                  </button>
                </form>
              )}
              <div className="row-actions">
                <button type="button" className="btn small" aria-haspopup="menu" onClick={(e) => void loraGroupMenu(e)} title="見本の「組」や夜なべで保存した LoRA の組から、LoRA を選んで足します">
                  LoRA の組から ▾
                </button>
              </div>
              <CompatWarnings list={compatWarnings.filter((x) => !isNightCompat(x))} />
            </div>


            <div className="field-group size-group" role="group" aria-label="大きさと、焼いたあとにすること">
                <SizeFields w={w} h={h} hand={handSize} onSet={setHandSize} onAuto={() => setSizeOverride(null)} />
                {(handSize || sizeOverride || initImage || hires || upscaleAfter) && (
                <p className="muted" style={{ margin: 0 }}>
                  {handSize
                    ? `解像度 ${w} × ${h}（手で決めた大きさ。「自動に戻す」でベースモデルと構図から決めます）`
                    : sizeOverride
                    ? `解像度 ${w} × ${h}（${initFull === "shrunk" ? "アップスケールした画像の縦横比。大きすぎるので縮めました" : "元の画像と同じ"}）`
                    : initImage
                      ? `解像度 ${w} × ${h}（img2img のもとの画像の縦横比）`
                      : `解像度 ${w} × ${h}（ベースモデルと構図から自動）`}
                  {hires && `。高解像度化で ${hiresSize(w, h, hires.scale).join(" × ")} に仕上げます`}
                  {upscaleAfter && `。焼き上がったら ${upscaledSize.join(" × ")} にアップスケールします`}
                </p>
                )}
                <label className="check-line" title="1 回目のあと拡大して、もう一度焼く（細部がきれいになるが、時間は 2 倍ほど）">
                  <input
                    type="checkbox"
                    checked={hires !== null}
                    onChange={(e) => {
                      setHiresSource(null);
                      setHires(e.target.checked ? { scale: 1.5, steps: 0, denoise: 0.4, cfg: null, upscaler: upscaleModels[0] ?? HIRES_LANCZOS } : null);
                    }}
                  />
                  高解像度化（Hires）
                </label>
                {hires && (
                  <>
                    <div className="grid-2">
                      <div className="field">
                        <label htmlFor="hires-scale">倍率</label>
                        <input id="hires-scale" className="input" type="number" min={1} max={4} step={0.05} value={hires.scale} onChange={(e) => setHires({ ...hires, scale: clamp(Number(e.target.value), 1, 4) })} />
                      </div>
                      <div className="field">
                        <label htmlFor="hires-denoise">2 回目の強さ（denoise）</label>
                        <input id="hires-denoise" className="input" type="number" min={0} max={1} step={0.05} value={hires.denoise} onChange={(e) => setHires({ ...hires, denoise: clamp(Number(e.target.value), 0, 1) })} />
                      </div>
                      <div className="field">
                        <label htmlFor="hires-steps">2 回目のステップ数（0 は 1 回目と同じ）</label>
                        <input id="hires-steps" className="input" type="number" min={0} max={150} value={hires.steps} onChange={(e) => setHires({ ...hires, steps: Math.round(clamp(Number(e.target.value), 0, 150)) })} />
                      </div>
                      <div className="field">
                        <label htmlFor="hires-cfg">2 回目の CFG（空欄は 1 回目と同じ）</label>
                        <input
                          id="hires-cfg"
                          className="input"
                          type="number"
                          min={1}
                          max={20}
                          step={0.5}
                          value={hires.cfg ?? ""}
                          onChange={(e) => setHires({ ...hires, cfg: e.target.value === "" ? null : clamp(Number(e.target.value), 1, 20) })}
                        />
                      </div>
                      <div className="field" style={{ gridColumn: "1 / -1" }}>
                        <label htmlFor="hires-upscaler">拡大のしかた</label>
                        <select
                          id="hires-upscaler"
                          className="select"
                          value={hires.upscaler}
                          onChange={(e) => {
                            setHiresSource(null);
                            setHires({ ...hires, upscaler: e.target.value });
                          }}
                        >
                          <option value={HIRES_LATENT}>潜在空間（Latent）</option>
                          <option value={HIRES_LANCZOS}>Lanczos（モデルを使わない）</option>
                          {([HIRES_LATENT, HIRES_LANCZOS].includes(hires.upscaler) || upscaleModels.includes(hires.upscaler) ? upscaleModels : [hires.upscaler, ...upscaleModels]).map((m) => (
                            <option key={m} value={m}>
                              {m}
                            </option>
                          ))}
                        </select>
                      </div>
                    </div>
                    {hiresSource && !pickUpscaler(hiresSource, upscaleModels).matched && (
                      <p className="muted" style={{ margin: 0 }}>
                        元の画像の「{hiresSource}」は ComfyUI のアップスケールモデルにないため、Lanczos で拡大します（同じモデルを models\upscale_models に置くと、それを使います）。
                      </p>
                    )}
                    {hires.upscaler === HIRES_LATENT && hires.denoise < 0.5 && <p className="warn-text">潜在空間の拡大は、強さが 0.5 より小さいとぼやけやすくなります。</p>}
                  </>
                )}
                <label className="check-line" title="窯出しの「アップスケール」と同じで、焼き直さずに大きくする。ひび割れ・素焼きはしない">
                  <input type="checkbox" checked={upscaleAfter} onChange={(e) => setUpscaleAfter(e.target.checked)} />
                  焼き上がったらアップスケール（×{upscaleFactor}）
                </label>
                {upscaleAfter && (
                  <p className="muted" style={{ margin: 0 }}>
                    焼き直さずに大きくします（ひび割れ・素焼きはしない）。アップスケールモデルは {upscaleModel ? `「${shortModelName(upscaleModel)}」` : "ComfyUI の一覧の先頭"}。倍率とモデルは、設定の「ワークフローと後処理」で変えられます。
                  </p>
                )}
                {upscaleAfter && connected && upscaleModels.length === 0 && (
                  <p className="warn-text">ComfyUI の models\upscale_models にアップスケールモデルがないため、アップスケールできません。設定の「ワークフローと後処理」の案内から入れられます。</p>
                )}
                <label className="check-line" title="ろくろの予約に入り、焼成のあとで順に挽きます">
                  <input type="checkbox" checked={afterRokuro} onChange={(e) => setAfterRokuro(e.target.checked)} />
                  焼き上がりをろくろに掛ける（動画にする）
                </label>
                {afterRokuro && (
                  <div className="grid-2">
                    <div className="field">
                      <label htmlFor="after-tier">ろくろの段</label>
                      <select id="after-tier" className="select" value={afterTier} onChange={(e) => setAfterTier(e.target.value as Tier)}>
                        {TIERS.map((t) => (
                          <option key={t.value} value={t.value}>
                            {t.label}（{t.note}）
                          </option>
                        ))}
                      </select>
                    </div>
                    <div className="field">
                      <label htmlFor="after-motion">動き（英語。空なら画像ごとに Vision LLM の案）</label>
                      <input id="after-motion" className="input" value={afterMotion} onChange={(e) => setAfterMotion(e.target.value)} placeholder="例: The camera slowly pushes in." />
                    </div>
                  </div>
                )}
            </div>

            {/* ふだんは触らないので、開いたことを覚えずに毎回閉じておく */}
            <Fold id="fire.detail" variant="sub" title="詳しい設定" summary={detailSummary} remember={false}>
              <div>
                <button type="button" className="btn" onClick={autoSet}>
                  {checkpoint ? `${shortModelName(checkpoint)} に合わせて自動で設定` : "自動で設定"}
                </button>
              </div>
              {autoError && (
                <p className="error" role="alert">
                  {autoError}
                </p>
              )}
              {autoReasons.length > 0 && (
                <ul className="muted" style={{ margin: 0, paddingLeft: 20 }}>
                  {autoReasons.map((r) => (
                    <li key={r}>{r}</li>
                  ))}
                </ul>
              )}
              <div className="grid-2">
                <div className="field">
                  <label htmlFor="steps">ステップ数</label>
                  <input id="steps" className="input" type="number" min={1} max={150} value={steps} onChange={(e) => {
                      setSteps(Number(e.target.value));
                      handTuned();
                    }} />
                </div>
                <div className="field">
                  <label htmlFor="cfg">CFG</label>
                  <input id="cfg" className="input" type="number" min={1} max={20} step={0.5} value={cfg} onChange={(e) => {
                      setCfg(Number(e.target.value));
                      handTuned();
                    }} />
                </div>
                <div className="field">
                  <label htmlFor="sampler">サンプラー</label>
                  <select id="sampler" className="select" value={sampler} onChange={(e) => {
                      setSampler(e.target.value);
                      handTuned();
                    }}>
                    {(samplers.includes(sampler) ? samplers : [sampler, ...samplers]).map((s) => (
                      <option key={s} value={s}>
                        {s}
                      </option>
                    ))}
                  </select>
                </div>
                <div className="field">
                  <label htmlFor="scheduler">スケジューラー</label>
                  <select id="scheduler" className="select" value={scheduler} onChange={(e) => {
                      setScheduler(e.target.value);
                      handTuned();
                    }}>
                    {(schedulers.includes(scheduler) ? schedulers : [scheduler, ...schedulers]).map((s) => (
                      <option key={s} value={s}>
                        {s}
                      </option>
                    ))}
                  </select>
                </div>
                <div className="field">
                  <label htmlFor="clip-skip">Clip skip（1 はモデルのまま）</label>
                  <input
                    id="clip-skip"
                    className="input"
                    type="number"
                    min={1}
                    max={12}
                    value={clipSkip}
                    title="SDXL 系（Illustrious・Pony など）は、2 でもモデルのままと同じです"
                    onChange={(e) => setClipSkip(Math.round(clamp(Number(e.target.value), 1, 12)))}
                  />
                </div>
              </div>
              {fixedSeed !== null && (
                <div className="row-actions">
                  <span className="chip accent">シード固定 {fixedSeed}</span>
                  <button type="button" className="btn small" onClick={() => setFixedSeed(null)}>
                    固定をやめる
                  </button>
                  {target > 1 && (
                    <span className="muted">
                      2 枚目からは 1 ずつ足したシード（{fixedSeed + 1}、{fixedSeed + 2}…）で焼きます
                    </span>
                  )}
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
            </Fold>
          </section>
        </div>

        {/* 夜なべ: 1・2 のどちらにも入れず、2 列の下に幅いっぱいのカードで出す（下の帯のタブで「夜なべ」のとき） */}
        {mode === "night" && (
          <section className="card night-card" aria-labelledby="night-title">
            <h2 id="night-title" className="step-title">
            <span className="step night-step" aria-hidden="true">☾</span>夜なべ
          </h2>
            <p className="night-lead">
              寝ている間に、LoRA・強さ・言葉の組み合わせを 1 枚ごとに変えて焼きます。本文・モデル・焼き方の LoRA・大きさはそのまま使い、ここで決めたものを 1 枚ごとに足します。朝は窯出しの「夜なべ」で★を付けてください。
            </p>
            <CompatWarnings list={compatWarnings.filter(isNightCompat)} />
            <ExplorePanel
              value={exploreUi}
              onChange={setExploreUi}
              learnedFrom={exploreRated}
              loraWords={(n) => loraWords[nameKey(n)] ?? ""}
              onLoraWords={saveLoraWords}
              onLoraMenu={(n, e) => openMenu(e, genreMenu(n))}
              options={availableLoras.map((n) => ({
                  value: n,
                  previews: previewsFor(n),
                  note: loraBase[nameKey(n)] ?? null,
                  keywords: loraTitle[nameKey(n)] ?? null,
                  fit: loraFit(ckptBase[nameKey(checkpoint)] ?? partsInfo?.family ?? null, loraBase[nameKey(n)]),
                  genre: genreOf(n),
                }))}
            />
          </section>
        )}

      </div>

      {/* 下の帯: 枚数・品質ゲート・火を入れる（焼いている間は進み具合と「火を止める」）。画面の下に貼り付く */}
      <div className={`fire-bar${running ? " running" : ""}`} role="region" aria-label={mode === "night" ? "夜なべを始める" : "火を入れる"}>
        {/* ブラウザのタブのように、帯の上につなげる */}
        <div role="tablist" aria-label="焼き方" className="chrome-tabs bar-tabs">
          <button type="button" role="tab" aria-selected={mode === "fire"} onClick={() => setMode("fire")}>
            本番で焼く
          </button>
          <button type="button" role="tab" aria-selected={mode === "night"} onClick={() => setMode("night")} title="寝ている間に、LoRA・強さ・言葉の組み合わせを変えながら焼く">
            夜なべ
          </button>
        </div>
        {showKiln && (
          <section className="kiln-sheet" aria-label="窯の中">
            <div className="kiln-head">
              <button type="button" className="icon-btn small kiln-fold" aria-expanded={kilnOpen} aria-label={kilnOpen ? "窯の中をたたむ" : "窯の中を開く"} title={kilnOpen ? "たたむ" : "開く"} onClick={() => setKilnOpen((v) => !v)}>
                {kilnOpen ? "▾" : "▸"}
              </button>
              <h2>{update ? PHASE_TEXT[update.phase] : running ? "火を入れています…" : upActive ? (upq.current != null ? "アップスケールしています" : "アップスケールを待っています") : "窯の中"}</h2>
              {/* 焼いている間の進み具合は、下の帯の行に出す（ここは焼き終えたあと） */}
              {update && !running && (
                <span className="kiln-count">
                  {fired} <span className="muted">/ {update.target} 枚</span>
                  <span className="kiln-pct">{overallPct}%</span>
                </span>
              )}
            </div>
            {kilnOpen && (
            <>
            {update || running ? (
              <>
                {!running && <Fuse
                  value={update ? fired + curFrac : null}
                  max={update?.target ?? target}
                  label="焼成の進み具合（導火線）"
                  text={update ? `${fired} / ${update.target} 枚（${overallPct}%）` : undefined}
                  marks
                  firing={running && update?.phase === "firing"}
                  images={firedImages}
                />}
                {curText && <p className="kiln-step">{curText}</p>}
                {upscalingNow && <p className="kiln-step">焼き上がった 1 枚をアップスケールしています（×{upscaleFactor}）…</p>}
                {upActive && <p className="kiln-step">{upscaleText(upq)}</p>}
                <div
                  ref={potsRef}
                  className="pots"
                  role="group"
                  aria-label={`焼いた器（${pots.length} 個）`}
                  tabIndex={pots.length > 0 ? 0 : undefined}
                  onScroll={(ev) => {
                    const el = ev.currentTarget;
                    potsAtEnd.current = el.scrollHeight - el.scrollTop - el.clientHeight < 8;
                  }}
                >
                  {pots.map((x, i) => (
                    <Pot key={i} state={x.state} image={x.image} size={40} />
                  ))}
                  {running && update?.phase !== "paused" && <Pot state="firing" size={40} />}
                </div>
                <p className="muted" style={{ margin: 0 }}>
                  {update
                    ? `試行 ${fired + rejected} / 上限 ${update.maxAttempts}・棄却 ${rejected}（${VERDICT_LABEL.cracked} ${update.cracked}、${VERDICT_LABEL.bisque} ${update.bisque}）`
                    : "ComfyUI にモデルを読み込んでいます。"}
                  {pots.some((x) => x.image) && "　器を押すか、カーソルを合わせると、焼き上がった画像が見えます。"}
                </p>
                {update?.phase === "paused" && update.message && <p className="warn-text">{update.message}</p>}
                {runNotice && <p className="warn-text">{runNotice}</p>}
                {(fired > 0 || finished) && (
                  <div className="row-actions">
                    <button type="button" className="btn soft" onClick={onOpenKilnOut}>
                      窯出しで見る
                    </button>
                  </div>
                )}
                {canFixAfter && (
                  <WordsFix
                    id="fire-fix"
                    title="思っていたのと違ったら、どう直すかを書いてください（LLM が本文を直して、同じ設定でもう一度焼きます）"
                    action="直してもう一度焼く"
                    busy={fixing ? "本文を直しています…" : null}
                    blocked={!llmReady ? "設定の「接続」でローカル LLM を選ぶと使えます。" : !connected ? "ComfyUI につながると使えます。" : null}
                    blockedAction={!llmReady ? { label: "設定を開く", onClick: onOpenLlmSettings } : undefined}
                    onSubmit={fixAndRefire}
                  />
                )}
                {fixError && (
                  <p className="error" role="alert">
                    {fixError}
                  </p>
                )}
              </>
            ) : upActive ? (
              <UpscaleQueueView status={upq} factor={upscaleFactor} onOpenKilnOut={onOpenKilnOut} />
            ) : null}
            {error && (
              <p className="error" role="alert">
                {error}
              </p>
            )}
            </>
            )}
          </section>
        )}
        <div className="fire-bar-inner">
          <QueueNote refreshKey={queueKey} />
          {running ? (
            <>
              <div className="bar-progress">
                <div className="bar-progress-text">
                  <strong>{update ? PHASE_TEXT[update.phase] : "火を入れています…"}</strong>
                  {update && (
                    <span className="bar-count">
                      {fired} / {update.target} 枚・{overallPct}%
                    </span>
                  )}
                  {update && (
                    <span className="muted">
                      {curText ? `${curText}・` : ""}試行 {fired + rejected} / {update.maxAttempts}・棄却 {rejected}
                    </span>
                  )}
                </div>
                <Fuse
                  compact
                  value={update ? fired + curFrac : null}
                  max={update?.target ?? target}
                  label="焼成の進み具合（下の帯）"
                  text={update ? `${fired} / ${update.target} 枚（${overallPct}%）` : undefined}
                  marks
                  firing={update?.phase === "firing"}
                  images={firedImages}
                />
              </div>
              <div className="bar-field">
                <label htmlFor="target-next">予約の枚数</label>
                <input
                  id="target-next"
                  className="input bar-number"
                  type="number"
                  min={1}
                  max={500}
                  value={target}
                  onChange={(e) => {
                    const n = Math.max(1, Math.min(500, Math.floor(Number(e.target.value)) || 1));
                    setTarget(n);
                    setMaxAttempts(n * attemptsFactor);
                  }}
                />
              </div>
              <button
                type="button"
                className="btn"
                onClick={() => void enqueue()}
                disabled={!composed || !body.trim()}
                title={!body.trim() ? "本文を書くと予約に入れられます（焼いている間は LLM で本文を考えられません）" : "画面の今の設定と、左の枚数で予約に入れます。今の焼成のあとに焼きます"}
              >
                今の設定を予約に入れる
              </button>
              <button
                type="button"
                className="btn big stop-btn"
                onClick={() => {
                  void api.cancelRun(baseUrl);
                  // 止めるのは今の焼成だけ。待っている予約は続けて焼くので、そう知らせる
                  api
                    .listQueue()
                    .then((q) => {
                      const n = q.items.filter((i) => i.status === "pending").length;
                      if (n > 0 && !q.paused) toast(`火を止めました。待っている予約 ${n} 件は続けて焼きます（止めるときは「予約を見る」で一時停止）`, "info");
                    })
                    .catch(() => {});
                }}
              >
                火を止める
              </button>
            </>
          ) : (
            <>
              {/* 夜なべは、枚数ではなく夜なべの設定の時刻と上限まで焼く */}
              <div className="bar-field" style={exploreOn ? { display: "none" } : undefined}>
                <label htmlFor="target">枚数</label>
                <input
                  id="target"
                  className="input bar-number"
                  type="number"
                  min={1}
                  max={500}
                  value={target}
                  onChange={(e) => {
                    const n = Math.max(1, Math.min(500, Math.floor(Number(e.target.value)) || 1));
                    setTarget(n);
                    setMaxAttempts(n * attemptsFactor);
                  }}
                />
              </div>
              <div className="bar-field bar-gate">
                <span id="gate-label" title="破綻や指示どおりでない画像を除く厳しさ">
                  品質ゲート
                </span>
                <div role="group" aria-labelledby="gate-label" className="segmented">
                  {GATES.map((g) => (
                    <button key={g.value} type="button" aria-pressed={gate === g.value} onClick={() => setGate(g.value)}>
                      {g.label}
                    </button>
                  ))}
                </div>
              </div>
              <div className="bar-main">
                {upActive && (
                  <span className="bar-upscale" role="status" title="火を入れると、残りのアップスケールは焼成のあとにします">
                    <span className="live-dot" aria-hidden="true" />
                    {upscaleText(upq)}
                  </span>
                )}
                {fireHint && <span className="bar-hint">{fireHint}</span>}
                {needLlm && connected && (
                  <span className="bar-hint wrap">
                    依頼文から焼くには、ローカル LLM の設定が要ります
                    <button type="button" className="btn small" onClick={onOpenLlmSettings}>
                      設定を開く
                    </button>
                  </span>
                )}
                {needInit && <span className="bar-hint">img2img は、もとの画像を選ぶと焼けます</span>}
                <button type="button" className="btn primary big flame-btn" onClick={() => void start()} disabled={!canFire || needInit}>
                  {drafting
                    ? "本文を考えています…"
                    : fixing
                      ? "本文を直しています…"
                      : exploreOn
                        ? `夜なべを始める（${exploreUi.useUntil ? `${exploreUi.untilTime} まで・` : ""}多くても ${exploreUi.cap} 枚）`
                        : `火を入れる（${target} 枚焼く）`}
                  <span className="kbd" aria-hidden="true">
                    Ctrl+Enter
                  </span>
                </button>
              </div>
            </>
          )}
        </div>
      </div>
      <RecipePicker open={pickerOpen} onClose={() => setPickerOpen(false)} onPick={pickRecipe} />
      <RefPicker open={refPickOpen} onClose={() => setRefPickOpen(false)} onUse={applyPreset} onReopen={() => setRefPickOpen(true)} />
    </>
  );
}

/**
 * LoRA の行の下に、トリガー語と、選んで足すタグの組（見た目・服装など）を並べる。
 * 押すと本文に足し、もう一度押すと本文から除く。トリガー語も同じ（外したいとき）。
 */
function LoraTags({ words, body, onBody }: { words: string[]; body: string; onBody: (fn: (b: string) => string) => void }) {
  const main = mainTrigger(words);
  const sets = triggerSets(words);
  if (!main && sets.length === 0) return null;
  const chip = (key: string, tags: string[], text: string, title: string) => {
    const on = tags.every((t) => bodyHasTag(body, t));
    return (
      <button
        key={key}
        type="button"
        className={`chip chip-btn lora-tag${on ? " on" : ""}`}
        aria-pressed={on}
        title={`${on ? "本文から除く" : "本文に足す"}: ${title}`}
        onClick={() => onBody((b) => (on ? removeTags(b, tags) : addTags(b, tags)))}
      >
        {on ? "✓ " : "+ "}
        {text}
      </button>
    );
  };
  return (
    <div className="lora-tags" role="group" aria-label="トリガー語とタグ">
      {main && chip("main", [main], main, `トリガー語「${main}」`)}
      {sets.map((tags, i) => {
        const head = tags.slice(0, 3).join(", ");
        return chip(String(i), tags, `${head}${tags.length > 3 ? ` ほか ${tags.length - 3}` : ""}`, tags.join(", "));
      })}
    </div>
  );
}

/** よく使う大きさ（SDXL 系は 1 メガピクセル前後、SD1.5 は 512 前後） */
const SIZE_PRESETS: { w: number; h: number; note: string }[] = [
  { w: 1024, h: 1024, note: "正方形（SDXL 系）" },
  { w: 832, h: 1216, note: "縦長（SDXL 系）" },
  { w: 896, h: 1152, note: "やや縦長（SDXL 系）" },
  { w: 768, h: 1344, note: "細い縦長（SDXL 系）" },
  { w: 1216, h: 832, note: "横長（SDXL 系）" },
  { w: 1152, h: 896, note: "やや横長（SDXL 系）" },
  { w: 1344, h: 768, note: "細い横長（SDXL 系）" },
  { w: 512, h: 512, note: "正方形（SD1.5）" },
  { w: 512, h: 768, note: "縦長（SD1.5）" },
  { w: 768, h: 512, note: "横長（SD1.5）" },
];

/** 大きさは 8 の倍数（潜在空間の大きさに合わせる）で、256〜4096 */
const fitSide = (n: number) => Math.min(4096, Math.max(256, Math.round(n / 8) * 8));

/**
 * 解像度（幅・高さ）を手で決める欄。よく使う大きさから選ぶか、数を書く（欄を離れるか Enter で決める）。
 * 「⇄」で縦横を入れ替え、「自動に戻す」でベースモデルと構図（img2img ならもとの画像）から決める大きさに戻す。
 */
function SizeFields({ w, h, hand, onSet, onAuto }: { w: number; h: number; hand: boolean; onSet: (v: [number, number]) => void; onAuto: () => void }) {
  const [dw, setDw] = useState(String(w));
  const [dh, setDh] = useState(String(h));
  useEffect(() => setDw(String(w)), [w]);
  useEffect(() => setDh(String(h)), [h]);
  const commit = () => {
    const nw = fitSide(Number(dw) || w);
    const nh = fitSide(Number(dh) || h);
    setDw(String(nw));
    setDh(String(nh));
    if (nw !== w || nh !== h) onSet([nw, nh]);
  };
  const key = (e: React.KeyboardEvent<HTMLInputElement>) => {
    if (e.key === "Enter") {
      e.preventDefault();
      commit();
    }
  };
  const preset = SIZE_PRESETS.find((p) => p.w === w && p.h === h);
  return (
    <div className="size-fields">
      <div className="field">
        <label htmlFor="size-preset">解像度</label>
        <select
          id="size-preset"
          className="select"
          value={preset ? `${preset.w}x${preset.h}` : ""}
          onChange={(e) => {
            const p = SIZE_PRESETS.find((x) => `${x.w}x${x.h}` === e.target.value);
            if (p) onSet([p.w, p.h]);
          }}
        >
          {!preset && <option value="">{w} × {h}（よく使う大きさから選ぶ…）</option>}
          {SIZE_PRESETS.map((p) => (
            <option key={`${p.w}x${p.h}`} value={`${p.w}x${p.h}`}>
              {p.w} × {p.h}　{p.note}
            </option>
          ))}
        </select>
      </div>
      <div className="size-row">
        <div className="field">
          <label htmlFor="size-w">幅</label>
          <input id="size-w" className="input" type="number" min={256} max={4096} step={8} value={dw} onChange={(e) => setDw(e.target.value)} onBlur={commit} onKeyDown={key} />
        </div>
        <button type="button" className="icon-btn size-swap" aria-label="縦と横を入れ替える" title="縦と横を入れ替える" onClick={() => onSet([h, w])}>
          ⇄
        </button>
        <div className="field">
          <label htmlFor="size-h">高さ</label>
          <input id="size-h" className="input" type="number" min={256} max={4096} step={8} value={dh} onChange={(e) => setDh(e.target.value)} onBlur={commit} onKeyDown={key} />
        </div>
        {hand && (
          <button type="button" className="btn small size-auto" onClick={onAuto} title="ベースモデルと構図（img2img ならもとの画像）から決める大きさに戻します">
            自動に戻す
          </button>
        )}
      </div>
      <span className="muted">8 の倍数にそろえます。大きくするほど時間と GPU のメモリが要り、モデルが覚えた大きさ（SDXL 系は 1024 前後）から離れると崩れやすくなります。</span>
    </div>
  );
}
