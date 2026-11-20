// Rust 側（src-tauri/src/lib.rs）のコマンドとイベントを呼ぶための薄い層。
import { convertFileSrc, invoke } from "@tauri-apps/api/core";
import { listen, type UnlistenFn } from "@tauri-apps/api/event";

export type BaseModel = "sd15" | "sdxl" | "pony" | "illustrious" | "flux";
export type Orientation = "portrait" | "landscape" | "square";
export type GatePreset = "strict" | "standard" | "lenient";
export type Verdict = "fired" | "cracked" | "bisque";
export type ImageFilter = "all" | "fired" | "rejected";

/** 窯出しの絞り込み: 判定、タグ（すべて含むもの）、焼いた日（"YYYY-MM-DD"、この PC の時刻）。 */
/** 分析の LoRA の、★ごとの画像の 1 段（2026-11-20） */
export interface LoraShotRow {
  /** 6 = 神、1〜5 = その★、0 = ★なし（焼き上がり）、-1 = 棄却（ひび割れ・素焼きで★なし） */
  star: number;
  /** その★の枚数（画像のファイルがあるもの） */
  count: number;
  /** 新しい順 */
  images: ImageRecord[];
}

/** 分析の LoRA の、★ごとの画像 */
export interface LoraShots {
  /** 神・★5〜★1・★なし・棄却の順（画像のない★は入らない） */
  rows: LoraShotRow[];
  /** その LoRA で焼いたが、画像のファイルを消したもの（並べない） */
  missing: number;
}

export interface ImageQuery {
  filter: ImageFilter;
  tags: string[];
  day: string | null;
  /** ★で絞る（選んだ★のどれかに当たるもの。0: ★なし、1〜5: ★n のみ、6: 神のみ。空ならすべて） */
  stars?: number[];
}

export interface ImageFacets {
  tags: { tag: string; count: number }[];
  days: { day: string; count: number }[];
}

/** Unix 時刻（秒）を、この PC の時刻の "YYYY-MM-DD" にする。 */
export function localDay(unixSecs: number): string {
  const d = new Date(unixSecs * 1000);
  const p = (n: number) => String(n).padStart(2, "0");
  return `${d.getFullYear()}-${p(d.getMonth() + 1)}-${p(d.getDate())}`;
}

/** "YYYY-MM-DD" を「11月7日（土）」のように。今年でなければ年も付ける。 */
export function dayLabel(day: string): string {
  const [y, m, d] = day.split("-").map(Number);
  const date = new Date(y, m - 1, d);
  const week = "日月火水木金土"[date.getDay()];
  const today = localDay(Date.now() / 1000);
  const yesterday = localDay(Date.now() / 1000 - 86400);
  const base = `${y === new Date().getFullYear() ? "" : `${y}年`}${m}月${d}日（${week}）`;
  return day === today ? `今日・${base}` : day === yesterday ? `昨日・${base}` : base;
}
export type RunPhase = "firing" | "paused" | "notice" | "done" | "gave_up" | "cancelled" | "error";

export interface SystemStats {
  comfyui_version: string | null;
  devices: { name: string; vram_total: number; vram_free: number }[];
}

export interface Composed {
  positive: string;
  negative: string;
  added_quality: string[];
  removed_from_negative: string[];
}

/** kiln-core の GenParams と同じ形（snake_case）。 */
export interface GenParams {
  positive: string;
  negative: string;
  seed: number;
  steps: number;
  cfg: number;
  sampler_name: string;
  scheduler: string;
  width: number;
  height: number;
  checkpoint: string | null;
  filename_prefix: string;
  loras?: LoraSpec[];
  /** Clip skip（A1111 の書き方）。null か 1 ならモデルのまま */
  clip_skip?: number | null;
  /** 高解像度化（1 回目のあと拡大して、もう一度焼く） */
  hires?: HiresSpec | null;
  /** img2img のもとの画像（null なら txt2img） */
  init_image?: InitImageSpec | null;
  /** モデルのファイルに入っていないテキストエンコーダー・VAE を、別のファイルから読む（拡散モデルだけの Anima など） */
  parts?: ModelParts | null;
}

/** 別に読み込むもの（ComfyUI の CLIPLoader・VAELoader で読むファイル。null は選んでいない） */
export interface ModelParts {
  text_encoder: string | null;
  /** CLIPLoader の type（Anima は stable_diffusion） */
  clip_type: string;
  vae: string | null;
}

/** Hugging Face から入れられる、一緒に読み込むファイル */
export interface PartFile {
  kind: "TextEncoder" | "VAE";
  file: string;
  repo: string;
  path: string;
  size: number;
  sha256: string;
  license: string;
}

/** 選んだモデルに別に読み込むものが要るか（焼成の画面の「別に読み込むもの」） */
export interface ModelPartsInfo {
  /** モデルのファイルの中を見られたか（この PC にない・safetensors でなければ false） */
  inspected: boolean;
  needsTextEncoder: boolean;
  needsVae: boolean;
  /** 分かったモデルの種類（"Anima"） */
  family: string | null;
  clipType: string;
  clipTypes: string[];
  textEncoders: string[];
  vaes: string[];
  suggestTextEncoder: string | null;
  suggestVae: string | null;
  downloads: PartFile[];
  comfyError: string | null;
}

/** img2img: もとの画像（この PC のパス。png・jpg・webp）と強さ（0.05〜1。小さいほどもとの画像に近い） */
export interface InitImageSpec {
  path: string;
  denoise: number;
}

/** img2img のもとの画像の大きさ */
export interface InitImageInfo {
  path: string;
  width: number;
  height: number;
}

export interface LoraSpec {
  name: string;
  strength: number;
}

/** 高解像度化の拡大のしかた（kiln-core の workflow::HIRES_LATENT・HIRES_LANCZOS）。それ以外はアップスケールモデルのファイル名 */
export const HIRES_LATENT = "latent";
export const HIRES_LANCZOS = "lanczos";

/** 高解像度化（kiln-core の workflow::HiresSpec）。 */
export interface HiresSpec {
  /** 倍率（1 回目の大きさに掛ける） */
  scale: number;
  /** 2 回目のステップ数。0 なら 1 回目と同じ */
  steps: number;
  /** 2 回目の強さ（denoise） */
  denoise: number;
  /** 2 回目の CFG。null なら 1 回目と同じ */
  cfg: number | null;
  upscaler: string;
}

export interface RunRequest {
  baseUrl: string;
  params: GenParams;
  target: number;
  maxAttempts: number | null;
  gate: GatePreset;
  keyTags: string[];
  thermal: ThermalConfig | null;
  variables: Record<string, string>;
  fixedSeed: number | null;
  /** 自作ワークフローの id（null なら標準） */
  workflowId: number | null;
  /** 焼き上がった画像を、そのつどアップスケールする（設定の「後処理」のモデル・倍率。窯出しの「アップスケール」と同じ） */
  upscale: boolean;
  /** 焼き終えたら、焼き上がりをろくろの予約に入れる */
  rokuro?: AfterFire | null;
  /** 夜なべ: 1 枚ごとに LoRA・強さ・言葉の組み合わせを変えて焼く */
  explore?: Explore | null;
}

// ---- 夜なべ（kiln-core の explore.rs） ----
export interface ExploreLora {
  name: string;
  trigger?: string | null;
}
export interface WordGroup {
  name: string;
  options: string[];
}
/** 名前を付けて保存した LoRA のグループ（夜なべの LoRA の組に読み込んで使い回す） */
export interface SavedLoraGroup {
  name: string;
  /** LoRA の名前（ComfyUI の models/loras からの場所） */
  loras: string[];
}
/** LoRA の組。1 枚ごとに、組ごとに 1 つ選ぶ */
export interface LoraGroup {
  name: string;
  loras: ExploreLora[];
}
export interface Explore {
  /** LoRA の組（空でない組があれば、loras・loraMin・loraMax は見ない） */
  loraGroups: LoraGroup[];
  /** 前の形（候補から loraMin〜loraMax 個） */
  loras: ExploreLora[];
  loraMin: number;
  loraMax: number;
  strengths: number[];
  words: WordGroup[];
  /** 前の夜なべの結果から、良いものを多めに試す */
  learn: boolean;
  /** この時刻（UNIX 秒）になったら止める */
  until: number | null;
  /** 何枚焼いたら止めるか */
  cap: number;
}
export interface ComboLora {
  name: string;
  strength: number;
  trigger?: string | null;
}
export interface Combo {
  loras: ComboLora[];
  /** 言葉の組の名前と、選んだ言葉 */
  words: [string, string][];
}
export interface ExploreRun {
  runId: number;
  prompt: string;
  status: string;
  createdAt: number;
  finishedAt: number | null;
  images: number;
  fired: number;
  cracked: number;
  rated: number;
  /** ★のない焼き上がりの枚数（チェックの「まだ★のないものだけ」と同じ）。0 なら評価済み */
  left: number;
  /** { explore: Explore, base: ExploreBase }（JSON） */
  explore: string;
}
export interface ExploreBase {
  positive: string;
  negative: string;
  checkpoint: string | null;
  loras: LoraSpec[];
  width: number;
  height: number;
  steps: number;
  cfg: number;
  sampler: string;
  scheduler: string;
}
export interface ExploreImage {
  id: number;
  runId: number;
  path: string;
  verdict: string;
  rating: number;
  positive: string;
  combo: Combo;
  createdAt: number;
  /** 自分で付けた印（★の理由。EXPLORE_MARKS） */
  marks: string[];
}
export interface FactorStat {
  kind: "lora" | "strength" | "word" | null;
  key: string;
  images: number;
  rated: number;
  good: number;
  bad: number;
  avgRating: number | null;
  cracked: number;
  /** 良い割合の見込み（0〜1。少ないうちは 0.5 に寄る） */
  score: number;
  /** 見込みの 90% の幅（数が少ないうちは広い） */
  lo: number;
  hi: number;
  /** 印（★の理由）ごとの枚数。多い順 */
  marks: [string, number][];
}
export interface ExploreStats {
  factors: FactorStat[];
  combos: { stat: FactorStat; combo: Combo }[];
}

// ---- ろくろ（画像から動画） ----

export type Tier = "trial" | "standard" | "high";

/** 焼成の後に自動でろくろに掛ける */
export interface AfterFire {
  tier: Tier;
  count: number;
  /** すべての画像に同じ動き。空なら画像ごとに Vision LLM の案の 1 つ目 */
  motion: string;
  fast: boolean;
}

export interface RokuroItem {
  /** image（窯出し）・ref（作例）・file（手持ち）・clip（続き）・text（文だけから。txt2vid） */
  sourceKind: "image" | "ref" | "file" | "clip" | "text";
  sourceId: number | null;
  sourcePath: string;
  sourcePrompt: string | null;
  parentClipId: number | null;
  motion: string;
}

export interface RokuroRequest {
  items: RokuroItem[];
  tier: Tier;
  frames: number | null;
  count: number;
  seed: number | null;
  steps: number | null;
  cfg: number | null;
  fast: boolean;
  negative: string | null;
  /** 文だけから挽く（txt2vid）ときの構図（None なら横長） */
  orientation?: Orientation | null;
}

export type RokuroPhase =
  | "preparing"
  | "suggesting"
  | "throwing"
  | "joining"
  | "paused"
  | "notice"
  | "clip"
  | "done"
  | "gave_up"
  | "cancelled"
  | "error";

export interface RokuroUpdate {
  jobId: number;
  phase: RokuroPhase;
  item: number;
  items: number;
  shaped: number;
  attempts: number;
  count: number;
  maxAttempts: number;
  estimateMs: number | null;
  clip: Clip | null;
  message: string | null;
}

export interface Clip {
  id: number;
  jobId: number | null;
  sourceKind: string;
  sourceId: number | null;
  sourcePath: string | null;
  parentClipId: number | null;
  path: string;
  thumbPath: string | null;
  lastFramePath: string | null;
  width: number;
  height: number;
  frames: number;
  fps: number;
  tier: Tier;
  model: string | null;
  motion: string;
  negative: string | null;
  seed: number | null;
  steps: number | null;
  cfg: number | null;
  fast: boolean;
  segments: number;
  /** shaped（挽き上がり）・slumped（へたり）・failed（失敗） */
  verdict: "shaped" | "slumped" | "failed";
  reasons: string[];
  /** 判定の数値（JSON） */
  metrics: string | null;
  gateVerdict: string;
  adopted: boolean;
  rating: number;
  elapsedMs: number | null;
  createdAt: number;
}

export interface ClipFilter {
  /** shaped・slumped・failed・adopted。null ならへたり・失敗以外 */
  verdict?: "shaped" | "slumped" | "failed" | "adopted" | null;
  imageId?: number | null;
  jobId?: number | null;
  limit?: number | null;
}

export interface ClipCounts {
  shaped: number;
  slumped: number;
  adopted: number;
  failed: number;
}

export interface MotionIdea {
  motion: string;
  summaryJa: string;
}

export interface RokuroPlan {
  sourceWidth: number;
  sourceHeight: number;
  size: { width: number; height: number };
  crop: { x: number; y: number; width: number; height: number };
  frames: number;
  fps: number;
  estimateMs: number | null;
}

export interface RokuroModelFile {
  repo: string;
  path: string;
  folder: string;
  name: string;
  sha256: string;
  bytes: number;
  role: string;
  state: "on" | "off" | "missing";
}

export interface RokuroSetState {
  key: "standard" | "high" | "fast";
  label: string;
  files: RokuroModelFile[];
  needBytes: number;
  missingNodes: string[];
  ready: boolean;
}

export interface RokuroSetupStatus {
  comfyReachable: boolean;
  comfyVersion: string | null;
  hasModelsRoot: boolean;
  modelsRoot: string | null;
  freeBytes: number | null;
  sets: RokuroSetState[];
  ggufInstalled: boolean;
  gguf: { name: string; repo: string; commit: string; archiveSha256: string; folder: string };
}

/** 段の既定（kiln-core の Tier::spec と同じ） */
export const TIERS: {
  value: Tier;
  label: string;
  note: string;
  frames: number[];
  defaultFrames: number;
  fps: number;
}[] = [
  { value: "trial", label: "試し", note: "小さく短く、動きの指示を試す", frames: [33, 49], defaultFrames: 49, fps: 24 },
  { value: "standard", label: "標準", note: "ふだん使う（TI2V-5B）", frames: [49, 73, 97, 121], defaultFrames: 121, fps: 24 },
  { value: "high", label: "高画質", note: "動きと絵が崩れにくい（I2V-A14B。拡張ノードが要る）", frames: [33, 49, 65, 81], defaultFrames: 81, fps: 16 },
];

export interface RokuroSettings {
  tier: Tier;
  count: number;
  min_vram_gb: number;
  negative: string;
  auto_suggest: boolean;
  gate: {
    min_luminance_std: number;
    still_max_diff: number;
    flicker_brightness_jump: number;
    flicker_ratio: number;
    flicker_min_diff: number;
    drift_max_diff: number;
  };
}

/** 焼き上がった 1 枚のアップスケールの知らせ（run-upscale） */
export interface RunUpscale {
  runId: number;
  id: number;
  state: "start" | "done" | "error";
  /** アップスケールした画像（done のとき） */
  path: string | null;
  message: string | null;
}

/** 窯出しのアップスケールの順番待ち（upscale-queue）。焼成・試し焼きの間・窯が熱い・ComfyUI に接続できないときは待つ */
export interface UpscaleStatus {
  /** いまアップスケールしている画像と、そのファイル */
  current: number | null;
  currentPath: string | null;
  /** 待っている画像（順番どおり） */
  pending: number[];
  /** このまとまりの枚数: 済んだ・失敗した（飛ばした）・やめた・全部 */
  done: number;
  failed: number;
  dropped: number;
  total: number;
  /** 次の 1 枚を待っている理由 */
  waiting: "run" | "heat" | "comfy" | null;
  /** 最後に失敗した理由 */
  error: string | null;
}

/** 窯出しのアップスケールが 1 枚済んだ知らせ（upscale-done） */
export interface UpscaleDone {
  id: number;
  image: ImageRecord;
}

/** 窯出しでまとめて焼成の予約に入れるときの焼き方（同じ設定で再生成・シードだけ変える・img2img） */
export type RerunMode = "same" | "seed" | "img2img";

export interface RerunResult {
  queued: number;
  /** 入れられなかったもの（「見出し: 理由」） */
  failed: string[];
  /** 焼成の予約を一時停止している（焼成の画面で再開するまで焼かない） */
  paused: boolean;
}

/** 言葉で直した 1 枚の本文 */
export interface WordsChange {
  /** 直す前の本文（品質タグを除いたもの） */
  before: string;
  /** LLM が直した本文 */
  after: string;
  note: string | null;
}

/** 言葉で直して焼成の予約に入れた結果 */
export interface WordsResult {
  queued: number;
  /** 入れられなかったもの（「見出し: 理由」） */
  failed: string[];
  paused: boolean;
  /** 予約に入れたものの、直す前と後の本文（入れた順） */
  changes: WordsChange[];
}

/** LLM で直している進み具合（words-progress） */
export interface WordsProgress {
  done: number;
  total: number;
}

export interface DoctorCheck {
  label: string;
  level: "ok" | "warn" | "ng" | "skip";
  detail: string;
  fix: string;
}

export interface DiskBucket {
  files: number;
  bytes: number;
}

export interface DiskUsage {
  fired: DiskBucket;
  rejected: DiskBucket;
  upscaled: DiskBucket;
  tryout: DiskBucket;
  exports: DiskBucket;
  backups: DiskBucket;
  imagesTotal: DiskBucket;
  /** ろくろの動画（挽き上がり・採用）と、へたり（★も採用もないもの） */
  videos: DiskBucket;
  slumpedVideos: DiskBucket;
  videosDir: string;
  imagesDir: string;
}

export interface QueueItem {
  id: number;
  label: string;
  target: number;
  status: string;
  scheduledAt: number | null;
  runId: number | null;
  message: string | null;
  createdAt: number;
  /** fire（焼成）・rokuro（ろくろ。runId はろくろの仕事の id） */
  kind: "fire" | "rokuro";
}

export interface WorkflowInfo {
  id: number;
  name: string;
  createdAt: number;
  /** 差し込めない設定の知らせ */
  notes: string[];
  /** 焼けない理由（壊れている場合） */
  error: string | null;
}

export type Theme = "dark" | "light" | "system";
export type LlmProvider = "ollama" | "open_ai_compatible";

export interface LlmConfig {
  provider: LlmProvider;
  base_url: string;
  model: string;
  unload_after: boolean;
}

export interface TaggerSettings {
  enabled: boolean;
  model: string;
  threshold: number;
  character_threshold: number;
}

export interface GateConfig {
  min_match_rate: number;
  tag_confidence: number;
  max_broken_score: number;
  min_luminance_std: number;
}

/** kiln-core の Settings と同じ形（snake_case）。 */
export interface Settings {
  comfy_url: string;
  theme: Theme;
  llm: LlmConfig;
  thermal: ThermalConfig | null;
  gate: GateConfig;
  tagger: TaggerSettings;
  default_target: number;
  attempts_factor: number;
  comfy_dir: string;
  models_by_base: boolean;
  /** モデルの退避先（HDD など）。OFF にしたモデルを置く。空なら OFF にできない */
  model_archive_dir: string;
  civitai_base: string;
  allow_pickle: boolean;
  defect_tags: string[];
  use_crack_model: boolean;
  export: ExportOptions;
  export_dir: string;
  upscale_model: string;
  upscale_factor: number;
  /** LoRA ごとの「セットで入れる語」（焼成の画面の set_lora_words で変える） */
  lora_words?: Record<string, string>;
  /** 保存した LoRA のグループ（夜なべの欄の set_lora_groups で変える） */
  lora_groups?: SavedLoraGroup[];
  /** LoRA のジャンルを手で決めたもの（焼成の画面の set_lora_genre で変える） */
  lora_genres?: Record<string, string>;
  /** 言葉の組（ワイルドカード）の並び（見本の「組」で並べ替える） */
  wildcard_order?: string[];
  launch: LaunchConfig;
  vision_model: string;
  backup_dir: string;
  work_dir: string;
  blind_work_minutes: number;
  blind_rest_minutes: number;
  /** 焼き始めるのに要る GPU のメモリ（GB）。0 なら確かめない */
  min_vram_gb: number;
  negative_presets: NegativePreset[];
  /** Kiln で保存・ダウンロードしたとき、Civitai のアカウントでもすること */
  civitai_sync: CivitaiSync;
  /** ろくろ（画像から動画） */
  rokuro: RokuroSettings;
}

/** Civitai のコレクション（入れる先として覚えておく分） */
export interface CollectionRef {
  id: number;
  /** 知らせに出す名前（選んだときの名前） */
  name: string;
}

/** Kiln で保存・ダウンロードしたとき、Civitai のアカウントでもすること（API キーに書き込みの権限が要る） */
export interface CivitaiSync {
  /** 作例に保存した画像を入れるコレクション。null なら入れない */
  image_collection: CollectionRef | null;
  /** 作例に保存した画像に 👍 を付ける（付いていればそのまま） */
  like_images: boolean;
  /** ダウンロードしたモデルを入れるコレクション。null なら入れない */
  model_collection: CollectionRef | null;
}

export interface NegativePreset {
  name: string;
  tags: string;
}

export interface Character {
  id: number;
  name: string;
  baseModel: BaseModel;
  tags: string;
  loras: LoraSpec[];
  checkpoint: string | null;
  note: string;
  updatedAt: number;
}

export type CharacterInput = Omit<Character, "id" | "updatedAt">;

export interface BackupManifest {
  app: string;
  schemaVersion: number;
  createdAt: number;
  imagesDir: string;
  includesImages: boolean;
  /** ろくろの動画も含めたか（前の版のバックアップにはない） */
  includesVideos?: boolean;
  videoFiles?: number;
  imageCount: number;
  imageFiles: number;
  bytes: number;
}

export interface BackupEntry {
  dir: string;
  manifest: BackupManifest;
}

export interface RestoreResult {
  safetyBackup: string;
  imagesCopied: number;
  pathsRebased: number;
}

export interface LaunchConfig {
  command: string;
  args: string;
  workdir: string;
  /** 必要なときに ComfyUI を自動で起動する（前の版の「Kiln の起動時に起動する」と同じ値） */
  auto_start: boolean;
  stop_on_exit: boolean;
}

/**
 * ComfyUI のようす（comfy_demand）。ready: 接続できる・starting: Kiln が起動して待っている・
 * on_demand: 動いていないが、必要になったら起動する・off: 自動では起動しない
 */
export type ComfyDemand = "ready" | "starting" | "on_demand" | "off";

/** Kiln から起動した ComfyUI の状態。 */
export type ProcStatus = (
  | { state: "stopped" | "starting" | "running" | "stopping" }
  | { state: "crashed"; code: number | null; reason: string | null }
) & { pid: number | null; command: string | null; log: string[] };

export type ExportFormat = "png" | "jpeg" | "webp";

/** kiln-core の ExportOptions と同じ形（snake_case）。 */
export interface ExportOptions {
  format: ExportFormat;
  jpeg_quality: number;
  /** 長辺の画素数（0 ならそのまま） */
  long_edge: number;
  keep_metadata: boolean;
  prefer_upscaled: boolean;
}

export interface ExportResult {
  dir: string;
  written: string[];
  failed: string[];
}

export type AxisKindName =
  | "seed"
  | "steps"
  | "cfg"
  | "sampler"
  | "scheduler"
  | "checkpoint"
  | "prompt_sr"
  | "lora_strength"
  | "width"
  | "height";

/** kiln-core の xy::Axis（kind と index は同じ階層に並ぶ）。 */
export interface Axis {
  kind: AxisKindName;
  /** lora_strength のときだけ使う（0 から） */
  index?: number;
  values: string[];
}

export interface XyPlan {
  base: GenParams;
  x: Axis;
  y: Axis | null;
}

export interface XyCellRecord {
  xi: number;
  yi: number;
  path: string | null;
  error: string | null;
}

export interface XyRecord {
  id: number;
  plan: XyPlan;
  status: "running" | "done" | "cancelled" | "error";
  createdAt: number;
  cells: XyCellRecord[];
}

export interface XyUpdate {
  xyId: number;
  phase: "firing" | "paused" | "done" | "cancelled" | "error";
  done: number;
  total: number;
  cell: XyCellRecord | null;
  message: string | null;
  /** もとの画像から焼いている（img2img） */
  img2img: boolean;
}

/** 試し焼き画面に渡す、焼成画面の今の設定。 */
export interface XyBase {
  params: GenParams;
  variables: Record<string, string>;
  workflowId: number | null;
}

export interface TrendGroup {
  key: string;
  count: number;
  fired: number;
  high: number;
  avgRating: number | null;
}

export interface NumStat {
  allMedian: number | null;
  highMedian: number | null;
  highMin: number | null;
  highMax: number | null;
}

export interface Trends {
  threshold: number;
  /** 選んだモデル（null ならすべてのモデル）。下の数はすべてそのモデルの画像だけ */
  model: string | null;
  /** モデルを選ぶ欄に出す、すべてのモデルの数 */
  models: TrendGroup[];
  total: number;
  /** 残した（焼き上がり）枚数 */
  kept: number;
  rated: number;
  high: number;
  /** 数えなかった、まだ見ていない夜なべの★のない焼き上がり */
  unseen: number;
  checkpoints: TrendGroup[];
  samplers: TrendGroup[];
  sizes: TrendGroup[];
  loras: TrendGroup[];
  /** ステップ数・CFG の区切りごと（少ない順） */
  stepGroups: TrendGroup[];
  cfgGroups: TrendGroup[];
  steps: NumStat;
  cfg: NumStat;
  likedTags: { tag: string; high: number; all: number; lift: number }[];
  suggestion: {
    checkpoint: string | null;
    sampler: string | null;
    scheduler: string | null;
    steps: number | null;
    cfg: number | null;
    size: [number, number] | null;
  } | null;
  /** LoRA ごとの棄却率と、相性の悪い組み合わせ（compat.rs） */
  compat: LoraCompat;
  /** 要素ごとの効き目・LoRA の強さ・移り変わり（insight.rs） */
  insight: Insight;
}

export type FeatureKind = "model" | "lora" | "strength" | "sampler" | "steps" | "cfg" | "size" | "tag";

/** 1 つの要素の効き目（いっしょに使ったほかの要素から切り分けた見積もり） */
export interface Effect {
  kind: FeatureKind;
  key: string;
  label: string;
  count: number;
  /** この要素を含む画像の実際の割合 */
  rawRate: number;
  /** 全体の割合から何ポイント動かすか（-1〜1）と 90% の幅 */
  delta: number;
  lo: number;
  hi: number;
  /** 幅が 0 をまたがない */
  sure: boolean;
}

export interface EffectModel {
  rows: number;
  baseRate: number;
  features: number;
  effects: Effect[];
}

export interface StrengthCell {
  strength: number;
  count: number;
  kept: number;
  keepRate: number;
  rated: number;
  high: number;
}

/** LoRA ごとの、強さごとの残る率（夜なべの記録から） */
export interface StrengthRow {
  key: string;
  name: string;
  cells: StrengthCell[];
  best: number;
  /** いちばん良い強さと悪い強さの差がはっきりしている */
  clear: boolean;
}

/** 日ごと（key は日の番号、start はその日の 0 時）・夜なべの回ごと（key は回の id、start は最初の 1 枚） */
export interface Period {
  key: number;
  start: number;
  count: number;
  kept: number;
  rated: number;
  high: number;
  nights: number;
}

export interface Insight {
  /** 残りやすさ（すべての画像） */
  keep: EffectModel;
  /** ★の高さ（★を付けた画像が少ないうちは null） */
  like: EffectModel | null;
  strengths: StrengthRow[];
  days: Period[];
  nights: Period[];
}

/** LLM が書いた分析の要点（facts は渡した集計の文） */
export interface TrendSummary {
  points: string[];
  next: string[];
  facts: string;
}

/** LoRA ごとの棄却率（ひび割れ・素焼きになった割合） */
export interface LoraReject {
  key: string;
  name: string;
  count: number;
  rejected: number;
  rate: number;
  /** 棄却されやすい（枚数が足り、全体より明らかに高い） */
  bad: boolean;
}

/** いっしょに使うと棄却されやすい組み合わせ。kind が model のときは a がモデル */
export interface BadPair {
  kind: "lora" | "model";
  aKey: string;
  a: string;
  bKey: string;
  b: string;
  count: number;
  rejected: number;
  rate: number;
  aAlone: number | null;
  bAlone: number | null;
  expected: number;
}

export interface LoraCompat {
  total: number;
  rejected: number;
  baseRate: number;
  loras: LoraReject[];
  badPairs: BadPair[];
}

export interface Recipe {
  id: number;
  name: string;
  body: string;
  baseModel: BaseModel;
  tags: string[];
  note: string;
  rating: number;
  uses: number;
  updatedAt: number;
}

export interface RecipeInput {
  name: string;
  body: string;
  baseModel: BaseModel;
  tags: string[];
  note: string;
  rating: number;
}

export interface Wildcard {
  name: string;
  items: string[];
}

/** 絵の種類（依頼がはっきり求めているもの）。モデルが向いているかを見るのに使う */
export type DraftStyle = "illustration" | "photo";

export interface Draft {
  body: string;
  note: string | null;
  /** 場面に合う構図（依頼から本文を作るときだけ。分からなければ null） */
  orientation?: Orientation | null;
  /** 依頼がはっきり求めている絵の種類（どちらでもよければ null） */
  style?: DraftStyle | null;
}

export interface Recommendation {
  baseModel: BaseModel;
  width: number;
  height: number;
  steps: number;
  cfg: number;
  sampler: string;
  scheduler: string;
  reasons: string[];
}

export type ReviseMode = "improve" | "variations";

export interface ReviseRequest {
  mode: ReviseMode;
  body: string;
  instruction: string;
  issues: string[];
  count: number;
}

export interface Placeholders {
  variables: string[];
  wildcards: string[];
  missing: string[];
}

export interface RunUpdate {
  runId: number;
  phase: RunPhase;
  fired: number;
  cracked: number;
  bisque: number;
  target: number;
  maxAttempts: number;
  last: { id: number; path: string; verdict: Verdict; reasons: string[] } | null;
  message: string | null;
  /** もとの画像から焼いている（img2img） */
  img2img: boolean;
}

/** 今の 1 枚の進み具合（ComfyUI のステップから。焼成は run-progress、試し焼きは xy-progress） */
export interface StepProgress {
  /** 焼成（runId）・試し焼き（xyId） */
  id: number;
  /** 何枚目の試行か（焼成は焼き上がり・ひび割れ・素焼きの合計、試し焼きは焼き終えたマスの数。0 から） */
  attempt: number;
  /** 0〜1 */
  fraction: number;
  step: number | null;
  steps: number | null;
}

export interface GpuReading {
  name: string;
  tempC: number;
  utilization: number;
  vramUsed: number;
  vramTotal: number;
  powerW: number | null;
  slowdownC: number | null;
}

export interface ThermalConfig {
  warn_c: number;
  pause_c: number;
  resume_c: number;
  cooldown_secs: number;
  emergency_c: number;
}

export interface HeatUpdate {
  reading: GpuReading;
  state: { state: "normal" | "warning" | "paused" | "emergency" };
  config: ThermalConfig;
}

export interface ImageRecord {
  id: number;
  runId: number | null;
  path: string;
  verdict: Verdict;
  reasons: string[];
  seed: number | null;
  positive: string;
  negative: string;
  checkpoint: string | null;
  width: number;
  height: number;
  rating: number;
  createdAt: number;
  tags: string[];
  upscaled: string | null;
  steps: number | null;
  cfg: number | null;
  sampler: string | null;
  scheduler: string | null;
  loras: string[];
  review: Review | null;
  /** img2img で焼いたときの、もとの画像と強さ（txt2img なら null） */
  initImage: string | null;
  initDenoise: number | null;
  /** 自分で付けた印（★の理由） */
  marks: string[];
}

export interface Review {
  score: number;
  follows: boolean;
  issues: string[];
  note: string;
}

export interface Counts {
  fired: number;
  cracked: number;
  bisque: number;
}

/** Tauri の中で動いているか（ブラウザでの画面確認時は false）。 */
export const inTauri = (): boolean => "__TAURI_INTERNALS__" in window;

function call<T>(cmd: string, args: Record<string, unknown> = {}): Promise<T> {
  if (!inTauri()) {
    return Promise.reject(new Error("この操作はKilnアプリの中でのみ使えます（ブラウザ表示では無効）"));
  }
  return invoke<T>(cmd, args);
}

export const api = {
  // ろくろ
  rokuroStart: (req: RokuroRequest, label: string | null = null) => call<number>("rokuro_start", { req, label }),
  rokuroEnqueue: (req: RokuroRequest, label: string | null = null, scheduledAt: number | null = null) =>
    call<number>("rokuro_enqueue", { req, label, scheduledAt }),
  rokuroCurrent: () => call<number | null>("rokuro_current"),
  rokuroSuggest: (path: string, prompt: string | null) => call<MotionIdea[]>("rokuro_suggest", { path, prompt }),
  rokuroTranslate: (text: string) => call<MotionIdea>("rokuro_translate", { text }),
  rokuroPlan: (path: string, tier: Tier, frames: number | null, fast: boolean) =>
    call<RokuroPlan>("rokuro_plan", { path, tier, frames, fast }),
  rokuroSetupStatus: () => call<RokuroSetupStatus>("rokuro_setup_status"),
  rokuroSetupInstall: (set: "standard" | "high" | "fast") => call<string[]>("rokuro_setup_install", { set }),
  rokuroInstallGguf: () => call<string>("rokuro_install_gguf"),
  listClips: (filter: ClipFilter) => call<Clip[]>("list_clips", { filter }),
  clipCounts: () => call<ClipCounts>("clip_counts"),
  clipCountsByImage: (ids: number[]) => call<[number, number][]>("clip_counts_by_image", { ids }),
  getClip: (id: number) => call<Clip | null>("get_clip", { id }),
  setClipVerdict: (id: number, verdict: "shaped" | "slumped") => call<void>("set_clip_verdict", { id, verdict }),
  setClipAdopted: (id: number, adopted: boolean) => call<void>("set_clip_adopted", { id, adopted }),
  setClipRating: (id: number, rating: number) => call<void>("set_clip_rating", { id, rating }),
  deleteClips: (ids: number[]) => call<number>("delete_clips", { ids }),
  /** 返すのは [本数, バイト] */
  cleanSlumpedClips: (apply: boolean) => call<[number, number]>("clean_slumped_clips", { apply }),
  /** 返すのは [すぐ挽いたか, 仕事またはキューの id] */
  rokuroContinue: (id: number, motion: string | null, now: boolean) =>
    call<[boolean, number]>("rokuro_continue", { id, motion, now }),
  rokuroRethrow: (id: number, now: boolean) => call<[boolean, number]>("rokuro_rethrow", { id, now }),
  comfyStatus: (baseUrl: string) => call<SystemStats>("comfy_status", { baseUrl }),
  listCheckpoints: (baseUrl: string) => call<string[]>("list_checkpoints", { baseUrl }),
  composePrompt: (body: string, baseModel: BaseModel, extraNegative: string[] = []) =>
    call<Composed>("compose_prompt", { body, baseModel, extraNegative }),
  listCharacters: () => call<Character[]>("list_characters"),
  saveCharacter: (id: number | null, character: CharacterInput) => call<number>("save_character", { id, character }),
  deleteCharacter: (id: number) => call<boolean>("delete_character", { id }),
  prependTags: (body: string, tags: string) => call<string>("prepend_tags", { body, tags }),
  recommendedSize: (baseModel: BaseModel, orientation: Orientation) =>
    call<[number, number]>("recommended_size", { baseModel, orientation }),
  startRun: (req: RunRequest) => call<number>("start_run", { req }),
  cancelRun: (baseUrl: string) => call<void>("cancel_run", { baseUrl }),
  isRunning: () => call<boolean>("is_running"),
  queryImages: (query: ImageQuery, limit = 200, offset = 0) => call<ImageRecord[]>("query_images", { query, limit, offset }),
  /** 分析の LoRA の、★ごとの画像（新しい順）。model があればそのモデルのものだけ（分析の絞り込み）、star があればその★だけを offset 枚目から（もっと見る） */
  loraShots: (lora: string, model: string | null, star: number | null, offset: number, limit: number) =>
    call<LoraShots>("lora_shots", { lora, model, star, offset, limit }),
  imageFacets: (query: ImageQuery) => call<ImageFacets>("image_facets", { query }),
  imageCounts: () => call<Counts>("image_counts"),
  /** 窯出しに並べるもの（焼いた画像と作例）。すべて＝焼き上がりと作例 */
  outItems: (query: OutQuery, limit = 200) => call<OutItem[]>("out_items", { query, limit }),
  /** 窯出しの絞り込みの候補（作例も入れて数える） */
  outFacets: (query: OutQuery) => call<ImageFacets>("out_facets", { query }),
  /** 保存した作例の数 */
  refsCount: () => call<number>("refs_count"),
  /** 焼いた画像と同じ設定の作例（近い順） */
  refsLikeImage: (imageId: number) => call<SameRef[]>("refs_like_image", { imageId }),
  /** img2img のもとの画像の大きさ（画面で見られるようにもする） */
  initImageInfo: (path: string) => call<InitImageInfo>("init_image_info", { path }),
  modelParts: (baseUrl: string, checkpoint: string) => call<ModelPartsInfo>("model_parts", { baseUrl, checkpoint }),
  setImageVerdict: (id: number, verdict: Verdict) => call<boolean>("set_image_verdict", { id, verdict }),
  setImageRating: (id: number, rating: number) => call<boolean>("set_image_rating", { id, rating }),
  /** 画像に自分で付ける印（★の理由）。空にすると消す */
  setImageMarks: (id: number, marks: string[]) => call<boolean>("set_image_marks", { id, marks }),
  gpuStatus: () => call<GpuReading | null>("gpu_status"),
  /** 起動したときのお知らせ（設定を直したなど）。一度だけ返る */
  takeNotices: () => call<string[]>("take_notices"),
  getSettings: () => call<Settings>("get_settings"),
  /** LoRA ごとの「セットで入れる語」（キーは LoRA の名前を小文字・/ 区切りにしたもの） */
  getLoraWords: () => call<Record<string, string>>("get_lora_words"),
  setLoraWords: (name: string, words: string) => call<Record<string, string>>("set_lora_words", { name, words }),
  /** 保存した LoRA のグループ（「絵柄」「キャラ」「ポーズ」など） */
  getLoraGroups: () => call<SavedLoraGroup[]>("get_lora_groups"),
  /** 保存した LoRA のグループを置き換える（名前の空いたもの・重なりは除かれる）。置き換えたあとの一覧を返す */
  setLoraGroups: (groups: SavedLoraGroup[]) => call<SavedLoraGroup[]>("set_lora_groups", { groups }),
  /** LoRA のジャンルを手で決めたもの（キーは LoRA の名前を小文字・/ 区切りにしたもの → ジャンル） */
  getLoraGenres: () => call<Record<string, string>>("get_lora_genres"),
  /** LoRA のジャンルを手で決める（空なら自動に戻す）。決めたあとの一覧を返す */
  setLoraGenre: (name: string, genre: string) => call<Record<string, string>>("set_lora_genre", { name, genre }),
  saveSettings: (settings: Settings) => call<void>("save_settings", { settings }),
  listRecipes: (query = "") => call<Recipe[]>("list_recipes", { query }),
  saveRecipe: (id: number | null, recipe: RecipeInput) => call<number>("save_recipe", { id, recipe }),
  deleteRecipe: (id: number) => call<boolean>("delete_recipe", { id }),
  useRecipe: (id: number) => call<void>("use_recipe", { id }),
  findPlaceholders: (text: string) => call<Placeholders>("find_placeholders", { text }),
  listWildcards: () => call<Wildcard[]>("list_wildcards"),
  saveWildcard: (name: string, items: string[]) => call<void>("save_wildcard", { name, items }),
  /** 言葉の組の並びを保存する（見本の「組」で並べ替えたとき）。並べたあとの一覧を返す */
  setWildcardOrder: (names: string[]) => call<Wildcard[]>("set_wildcard_order", { names }),
  llmDraft: (request: string, baseModel: BaseModel) => call<Draft>("llm_draft", { request, baseModel }),
  llmRevise: (req: ReviseRequest, baseModel: BaseModel) => call<Draft[]>("llm_revise", { req, baseModel }),
  visionReview: (id: number) => call<ImageRecord>("vision_review", { id }),
  llmModels: (config: LlmConfig) => call<string[]>("llm_models", { config }),
  imageSummary: (id: number) => call<Summary>("image_summary", { id }),
  taggerModels: (baseUrl: string) => call<string[]>("tagger_models", { baseUrl }),
  /** archive: ComfyUI ではなく退避先（OFF）に置く */
  civitaiDownload: (model: CivitaiModel, versionId: number, archive = false, skipCivitaiSync = false) =>
    call<string>("civitai_download", { req: { model, versionId, archive, skipCivitaiSync } }),
  civitaiCancel: (key: string) => call<void>("civitai_cancel", { key }),
  civitaiImport: (url: string) => call<ImportResult>("civitai_import", { url }),
  civitaiImportVersion: (versionId: number) => call<ImportResult>("civitai_import_version", { versionId }),
  civitaiPostImages: (postId: number) => call<ImageGen[]>("civitai_post_images", { postId }),
  civitaiSavedOverview: () => call<SavedOverview>("civitai_saved_overview"),
  civitaiSavedModels: (ids: number[]) => call<SavedModel[]>("civitai_saved_models", { ids }),
  /** 自分のコレクションと、いまの API キーでできること（Kiln で保存・ダウンロードしたものを入れる先を選ぶ） */
  civitaiSyncTargets: () => call<SyncTargets>("civitai_sync_targets"),
  /** 非公開のコレクションを作る */
  civitaiCreateCollection: (name: string, kind: "Image" | "Model") => call<CivitaiCollection>("civitai_create_collection", { name, kind }),
  civitaiExamples: (versionId: number, nsfw: boolean) => call<ImageGen[]>("civitai_examples", { versionId, nsfw }),
  civitaiSetToken: (token: string) => call<void>("civitai_set_token", { token }),
  civitaiClearToken: () => call<void>("civitai_clear_token"),
  civitaiHasToken: () => call<boolean>("civitai_has_token"),
  hfRepo: (id: string) => call<HfRepo>("hf_repo", { id }),
  hfDownload: (req: HfDownloadRequest) => call<string>("hf_download", { req }),
  hfSetToken: (token: string) => call<void>("hf_set_token", { token }),
  hfClearToken: () => call<void>("hf_clear_token"),
  hfHasToken: () => call<boolean>("hf_has_token"),
  localModels: () => call<LocalModel[]>("local_models"),
  /** 作例の画像がまだないモデルの付随情報に、Civitai から取って書き足す（書き足したもの: ファイル → 作例の画像） */
  materialsFillPreviews: (paths: string[]) => call<Record<string, string[]>>("materials_fill_previews", { paths }),
  /** LoRA の付随情報に Civitai のタグ（カテゴリー）を書き足す。書き足したもの（ファイル → 決まったジャンル。分からなければ空）を返す */
  materialsFillTags: (paths: string[]) => call<Record<string, string>>("materials_fill_tags", { paths }),
  archivedModels: () => call<LocalModel[]>("archived_models"),
  /** 素材を使った回数（焼いた画像とろくろの動画から。キーは usageKey） */
  materialUsage: () => call<MaterialUse[]>("material_usage"),
  exploreRuns: () => call<ExploreRun[]>("explore_runs"),
  exploreImages: (runId: number | null) => call<ExploreImage[]>("explore_images", { runId }),
  exploreStats: (runId: number | null) => call<ExploreStats>("explore_stats", { runId }),
  /** ★を付けると分かることが多い順の画像の id（★のない焼き上がりだけ） */
  exploreRatingOrder: (runId: number | null) => call<number[]>("explore_rating_order", { runId }),
  exploreApply: (body: string, combo: Combo) => call<string>("explore_apply", { body, combo }),
  /** ON（ComfyUI の models へ）・OFF（退避先へ）。裏で動かし、model-move で知らせる */
  modelSetActive: (path: string, active: boolean) => call<void>("model_set_active", { path, active }),
  /** 退避先にしてよい場所かを確かめる（なければ作る）。戻り値は使う場所 */
  modelArchiveCheck: (path: string) => call<string>("model_archive_check", { path }),
  /** ComfyUI の models と退避先の両方から消す（ごみ箱へ） */
  modelDelete: (path: string) => call<ModelDeleted>("model_delete", { path }),
  siteShow: (site: string, url: string | null, bounds: SiteBounds) => call<void>("site_show", { site, url, bounds }),
  siteBounds: (site: string, bounds: SiteBounds) => call<void>("site_bounds", { site, bounds }),
  siteHide: () => call<void>("site_hide"),
  siteGo: (site: string, action: "back" | "forward" | "reload") => call<void>("site_go", { site, action }),
  siteNavigate: (site: string, url: string) => call<void>("site_navigate", { site, url }),
  sitePoll: (site: string) => call<SitePage | null>("site_poll", { site }),
  sitePush: (site: string, state: Record<string, SiteButtonState>) => call<void>("site_push", { site, state }),
  /** サイトのページの入力欄に、クリップボードの文字を貼り付ける */
  sitePaste: (site: string) => call<void>("site_paste", { site }),
  refsSave: (req: RefSaveRequest) => call<string>("refs_save", { req }),
  refsCancel: (key: string) => call<void>("refs_cancel", { key }),
  /** クリップボードの文字（右クリックの「貼り付け」） */
  clipboardText: () => call<string>("clipboard_text"),
  refsList: (query: RefQuery) => call<RefView[]>("refs_list", { query }),
  refsSavedIds: (ids: string[]) => call<string[]>("refs_saved_ids", { ids }),
  refsDelete: (id: number) => call<void>("refs_delete", { id }),
  /** 作例をまとめて消す。戻り値は消した数 */
  refsDeleteMany: (ids: number[]) => call<number>("refs_delete_many", { ids }),
  /** 作例をお気に入りにする・外す（Kiln の中だけ）。戻り値は変えた数 */
  refsSetFavorite: (ids: number[], favorite: boolean) => call<number>("refs_set_favorite", { ids, favorite }),
  refsResolve: (id: number) => call<ImportResult>("refs_resolve", { id }),
  /** 作例の画像を置いているフォルダ（画像フォルダの refs\civitai）を、エクスプローラーで開く */
  refsOpenFolder: () => call<void>("refs_open_folder"),
  /** 作例の投稿（題名・説明・タグ）と投稿者（名前・アイコン）。覚えているものだけ */
  refsDetails: (id: number) => call<RefDetails>("refs_details", { id }),
  /** 作例の投稿者ごとの数（多い順） */
  refsAuthors: () => call<RefAuthor[]>("refs_authors"),
  /** 前に保存した作例の、投稿と投稿者の情報を Civitai から取り直す */
  refsFetchInfo: (id: number) => call<RefDetails>("refs_fetch_info", { id }),
  refreshModelDirs: () => call<void>("refresh_model_dirs"),
  identifyModel: (path: string) => call<Sidecar | null>("identify_model", { path }),
  listLoras: (baseUrl: string) => call<string[]>("list_loras", { baseUrl }),
  exportTrainingData: () => call<string>("export_training_data"),
  trainCrackModel: () => call<TrainSummary>("train_crack_model"),
  crackModelStatus: () => call<CrackStatus | null>("crack_model_status"),
  preflight: (input: PreflightInput) => call<CheckWarning[]>("preflight", { input }),
  samplerOptions: (baseUrl: string) => call<[string[], string[]]>("sampler_options", { baseUrl }),
  upscaleModels: (baseUrl: string) => call<string[]>("upscale_models", { baseUrl }),
  /** 窯出しのアップスケールの順番待ちに足す（1 枚ずつ、焼成の合間にする） */
  enqueueUpscale: (ids: number[]) => call<UpscaleStatus>("enqueue_upscale", { ids }),
  upscaleStatus: () => call<UpscaleStatus>("upscale_status"),
  /** 待っている分をやめる（いまの 1 枚は最後まで） */
  cancelUpscale: () => call<UpscaleStatus>("cancel_upscale"),
  /** 選んだ焼いた画像を、まとめて焼成の予約に入れる（1 枚ごとに 1 件。見出しは予約の一覧に出す） */
  enqueueFromImages: (items: { id: number; label: string }[], mode: RerunMode) => call<RerunResult>("enqueue_from_images", { items, mode }),
  /** 選んだ焼いた画像のプロンプトを言葉の注文に合わせて LLM に直してもらい、全部直してから焼成の予約に入れる（keepSeed なら同じシード） */
  rerunWithWords: (items: { id: number; label: string }[], instruction: string, keepSeed: boolean) =>
    call<WordsResult>("rerun_with_words", { items, instruction, keepSeed }),
  exportImages: (ids: number[], options: ExportOptions | null = null) => call<ExportResult>("export_images", { ids, options }),
  exportDir: () => call<string>("export_dir"),
  autoSettings: (input: { baseModel: BaseModel; orientation: Orientation; checkpoint: string; checkpointBase: string | null }) =>
    call<Recommendation>("auto_settings", { input }),
  /** model を決めればそのモデルの画像だけで数える。日ごとはこの PC の時間帯で区切る */
  trends: (threshold: number, model: string | null = null) => call<Trends>("trends", { threshold, model, tzOffset: -new Date().getTimezoneOffset() }),
  /** 分析の要点と次に試すことを LLM に書いてもらう（焼成中は断られる） */
  trendSummary: (threshold: number, model: string | null = null) => call<TrendSummary>("trend_summary", { threshold, model, tzOffset: -new Date().getTimezoneOffset() }),
  /** 選んだモデル・LoRA（と夜なべの候補）に、棄却されやすい LoRA・相性の悪い組み合わせがあれば知らせる */
  loraCompat: (checkpoint: string | null, loras: string[], candidates: string[]) => call<CheckWarning[]>("lora_compat", { checkpoint, loras, candidates }),
  startXy: (baseUrl: string, plan: XyPlan, variables: Record<string, string>, workflowId: number | null) =>
    call<number>("start_xy", { req: { baseUrl, plan, variables, workflowId } }),
  comfyStart: () => call<string>("comfy_start"),
  /** ComfyUI のようす。start なら、必要なときに起動する設定で動いていなければ起動を始める（待たない） */
  comfyDemand: (start: boolean) => call<ComfyDemand>("comfy_demand", { start }),
  comfyStop: () => call<void>("comfy_stop"),
  comfyProcess: () => call<ProcStatus>("comfy_process"),
  comfyLaunchPlan: () => call<string>("comfy_launch_plan"),
  backupLocation: () => call<string>("backup_location"),
  backupList: () => call<BackupEntry[]>("backup_list"),
  backupCreate: (includeImages: boolean, includeVideos = false) => call<BackupEntry>("backup_create", { includeImages, includeVideos, stamp: stampNow() }),
  backupRestore: (dir: string) => call<RestoreResult>("backup_restore", { dir, stamp: stampNow() }),
  enqueueRun: (req: RunRequest, label: string, scheduledAt: number | null) => call<number>("enqueue_run", { req, label, scheduledAt }),
  listQueue: () => call<{ paused: boolean; items: QueueItem[] }>("list_queue"),
  cancelQueued: (id: number) => call<boolean>("cancel_queued", { id }),
  moveQueued: (id: number, up: boolean) => call<boolean>("move_queued", { id, up }),
  clearFinishedQueue: () => call<number>("clear_finished_queue"),
  setQueuePaused: (paused: boolean) => call<void>("set_queue_paused", { paused }),
  workDirInfo: () => call<[string, string]>("work_dir_info"),
  setWorkDir: (path: string, moveImages: boolean) =>
    call<{ workDir: string; moved: number; left: number; pathsRebased: number }>("set_work_dir", { path, moveImages }),
  runDoctor: () => call<DoctorCheck[]>("run_doctor"),
  diskUsage: () => call<DiskUsage>("disk_usage"),
  cleanRejected: (days: number, apply: boolean) =>
    call<{ images: number; files: number; bytes: number; failed: string[] }>("clean_rejected", { days, apply }),
  importWorkflow: (name: string, json: string) => call<WorkflowInfo>("import_workflow", { name, json }),
  listWorkflows: () => call<WorkflowInfo[]>("list_workflows"),
  deleteWorkflow: (id: number) => call<boolean>("delete_workflow", { id }),
  xyValues: (axis: { kind: AxisKindName; index?: number }, text: string) => call<string[]>("xy_values", { axis, text }),
  xyCellParams: (plan: XyPlan, xi: number, yi: number) => call<GenParams>("xy_cell_params", { plan, xi, yi }),
  listXy: () => call<XyRecord[]>("list_xy"),
  deleteXy: (id: number) => call<boolean>("delete_xy", { id }),
};

export const DEFAULT_SETTINGS: Settings = {
  comfy_url: "http://127.0.0.1:8188",
  theme: "dark",
  llm: { provider: "ollama", base_url: "http://127.0.0.1:11434", model: "", unload_after: true },
  thermal: null,
  gate: { min_match_rate: 0.6, tag_confidence: 0.35, max_broken_score: 0.4, min_luminance_std: 4 },
  tagger: { enabled: true, model: "", threshold: 0.35, character_threshold: 0.85 },
  default_target: 4,
  attempts_factor: 5,
  comfy_dir: "",
  models_by_base: true,
  model_archive_dir: "",
  civitai_base: "https://civitai.red",
  allow_pickle: false,
  defect_tags: [],
  use_crack_model: true,
  export: { format: "png", jpeg_quality: 92, long_edge: 0, keep_metadata: false, prefer_upscaled: true },
  export_dir: "",
  upscale_model: "",
  upscale_factor: 2,
  launch: { command: "", args: "", workdir: "", auto_start: true, stop_on_exit: true },
  vision_model: "",
  backup_dir: "",
  work_dir: "",
  blind_work_minutes: 20,
  blind_rest_minutes: 3,
  min_vram_gb: 6,
  civitai_sync: { image_collection: null, like_images: false, model_collection: null },
  rokuro: {
    tier: "standard",
    count: 1,
    min_vram_gb: 9,
    negative: "",
    auto_suggest: true,
    gate: {
      min_luminance_std: 4,
      still_max_diff: 0.006,
      flicker_brightness_jump: 0.18,
      flicker_ratio: 5,
      flicker_min_diff: 0.12,
      drift_max_diff: 0.2,
    },
  },
  // kiln-core の default_negative_presets と同じ
  negative_presets: [
    { name: "文字・透かしを避ける", tags: "text, watermark, signature, logo, username, artist name" },
    { name: "手と体の破綻を強めに避ける", tags: "bad hands, extra fingers, missing fingers, fused fingers, bad anatomy, extra limbs, deformed" },
    { name: "写実寄りを避ける", tags: "photorealistic, realistic, photo, 3d" },
    { name: "イラスト寄りを避ける", tags: "anime, cartoon, illustration, drawing, painting" },
  ],
};

/** フォルダ名に使う、今の日時（例: 20261107-143000）。 */
function stampNow(d = new Date()): string {
  const p = (n: number) => String(n).padStart(2, "0");
  return `${d.getFullYear()}${p(d.getMonth() + 1)}${p(d.getDate())}-${p(d.getHours())}${p(d.getMinutes())}${p(d.getSeconds())}`;
}

/** ComfyUI に問い合わせられないときのサンプラー・スケジューラーの候補。 */
export const FALLBACK_SAMPLERS = ["euler", "euler_ancestral", "dpmpp_2m", "dpmpp_2m_sde", "dpmpp_sde", "dpmpp_3m_sde", "uni_pc", "ddim"];
export const FALLBACK_SCHEDULERS = ["normal", "karras", "exponential", "sgm_uniform", "simple", "beta"];

export const BASE_MODELS: { value: BaseModel; label: string }[] = [
  { value: "illustrious", label: "Illustrious系" },
  { value: "pony", label: "Pony系" },
  { value: "sdxl", label: "SDXL" },
  { value: "flux", label: "Flux系" },
  { value: "sd15", label: "SD 1.5" },
];

/** 素材の種類（Civitai と Hugging Face の検索で選ぶもの）。 */
export const MODEL_KINDS: { value: string; label: string }[] = [
  { value: "Checkpoint", label: "Checkpoint" },
  { value: "LORA", label: "LoRA" },
  { value: "TextualInversion", label: "Embedding" },
  { value: "VAE", label: "VAE" },
  { value: "TextEncoder", label: "テキストエンコーダー" },
  { value: "Upscaler", label: "Upscaler" },
  { value: "Controlnet", label: "ControlNet" },
  { value: "DiffusionModel", label: "拡散モデル（動画など）" },
];

/** 素材を探すときのベースモデル（Civitai の呼び方。空はすべて）。 */
export const MODEL_BASES = ["", "Illustrious", "Pony", "SDXL 1.0", "Flux.1 D", "SD 1.5"];

/** モデル・LoRA の名前を短くする（フォルダと拡張子を外す）。 */
export const shortModelName = (name: string): string => name.replace(/\.(safetensors|ckpt|pt|pth|bin)$/i, "").split(/[\\/]/).pop() || name;

/** 画面のテーマを反映する（system のときは OS の設定に合わせる）。 */
export function applyTheme(theme: Theme) {
  const dark = theme === "dark" || (theme === "system" && window.matchMedia("(prefers-color-scheme: dark)").matches);
  document.documentElement.dataset.theme = dark ? "dark" : "light";
}

/** Rust 側からの通知を受け取る。ブラウザ表示では何もしない。 */
export type EventName =
  | "run-update"
  | "run-upscale"
  | "upscale-queue"
  | "upscale-done"
  | "words-progress"
  | "run-progress"
  | "xy-progress"
  | "heat-update"
  | "download-update"
  | "xy-update"
  | "comfy-process"
  | "queue-update"
  | "refs-save"
  | "model-move"
  | "site-download"
  | "civitai-saved-scan"
  | "civitai-sync"
  | "rokuro-update"
  | "rokuro-progress";

export function onEvent<T>(name: EventName, handler: (payload: T) => void): () => void {
  if (!inTauri()) return () => {};
  let unlisten: UnlistenFn | null = null;
  let cancelled = false;
  listen<T>(name, (e) => handler(e.payload)).then((u) => {
    if (cancelled) u();
    else unlisten = u;
  });
  return () => {
    cancelled = true;
    unlisten?.();
  };
}

/** 保存した画像のファイルパスを、画面で表示できる URL にする。 */
export const fileUrl = (path: string): string => (inTauri() ? convertFileSrc(path) : "");

/** 一覧に出す縮小版（長い辺 512 px の JPEG。Kiln が作って置いておく）。読めなければ元の画像（fileUrl）を出すこと */
export const thumbUrl = (path: string): string => (inTauri() ? convertFileSrc(path, "kthumb") : "");

/** 温度しきい値の既定値（kiln-core の ThermalConfig::from_slowdown と同じ計算）。 */
export function thermalDefaults(slowdownC: number | null): ThermalConfig {
  if (slowdownC === null) return { warn_c: 83, pause_c: 87, resume_c: 75, cooldown_secs: 180, emergency_c: 92 };
  const pause = slowdownC - 5;
  return { warn_c: pause - 4, pause_c: pause, resume_c: pause - 12, cooldown_secs: 180, emergency_c: slowdownC };
}

export const VERDICT_LABEL: Record<Verdict, string> = {
  fired: "焼き上がり",
  cracked: "ひび割れ",
  bisque: "素焼き",
};

/** 焼成画面に読み込む内容（窯出しの焼いた画像・作例・レシピ・キャラクターなどから渡す）。指定のない項目は今の値のまま。 */
export interface FirePreset {
  /** 指定がなければ本文は変えない */
  body?: string;
  baseModel?: BaseModel;
  checkpoint?: string | null;
  /** 指定するとこのシードで焼く（同じ設定で再生成） */
  seed?: number | null;
  size?: [number, number];
  steps?: number | null;
  cfg?: number | null;
  sampler?: string | null;
  scheduler?: string | null;
  recipeId?: number;
  /** 指定すると LoRA をこの内容に置き換える（再生成用）。ComfyUI にまだないもの（ダウンロード中など）も入れてよい */
  loras?: LoraSpec[];
  /** Clip skip（null ならモデルのまま）。指定がなければ変えない */
  clipSkip?: number | null;
  /** 高解像度化（Civitai の画像に書かれていたもの。null なら使わない）。指定がなければ変えない */
  hires?: HiresGen | null;
  /** キャラクターシートを使う（見た目のタグを本文の先頭に、LoRA を足す） */
  character?: Character;
  /** ネガティブに足す（Civitai から取り込んだもの）。空文字で取り消す */
  negative?: string;
  /** LoRA を1つ足す（素材画面から）。トリガー語は本文に足す */
  addLora?: { name: string; triggerWords: string[] };
  /** 読み込んだことを知らせるときの呼び名（例: 「レシピ「雨の駅」」） */
  label?: string;
  /**
   * img2img のもとの画像（強さがなければ今の値か 0.6）。null で外す（txt2img に戻す）。指定がなければ変えない。
   * fullSize なら、もとの画像の大きさのまま焼く（アップスケールした画像を仕上げ直す。大きすぎるときは縮める）
   */
  initImage?: { path: string; denoise?: number | null; fullSize?: boolean } | null;
  /** 焼き上がったらアップスケールする（窯出しでアップスケールした画像の「同じ設定で再生成」）。指定がなければ変えない */
  upscale?: boolean;
}

/** 画像に埋め込まれた生成設定（kiln-core の metadata::Summary）。 */
export interface Summary {
  positive: string | null;
  negative: string | null;
  seed: number | null;
  steps: number | null;
  cfg: number | null;
  sampler: string | null;
  checkpoint: string | null;
  width: number | null;
  height: number | null;
  loras: LoraSpec[];
}

// ---- 素材（Civitai・手持ち） ----

export interface CivitaiFile {
  id: number;
  name: string;
  sizeKb: number;
  format: string;
  sha256: string | null;
  downloadUrl: string;
  primary: boolean;
}

export interface CivitaiVersion {
  id: number;
  name: string;
  baseModel: string;
  trainedWords: string[];
  files: CivitaiFile[];
  previewUrl: string | null;
  /** 作例の画像を 4 枚まで（前の版で覚えたものにはない） */
  previews?: string[];
}

export interface CivitaiModel {
  id: number;
  name: string;
  kind: string;
  nsfw: boolean;
  creator: string | null;
  downloads: number;
  commercialOk: boolean | null;
  versions: CivitaiVersion[];
  /** タグ（カテゴリーを含む。LoRA のジャンルを決めるのに使う） */
  tags?: string[];
}

/** Civitai の画像の生成に使ったもの。 */
export interface ResolvedResource {
  kind: string;
  name: string;
  weight: number;
  model: CivitaiModel | null;
  versionId: number | null;
  /** 手持ちにあれば ComfyUI で指定するときの名前 */
  local: string | null;
  /** 退避先（OFF）にあれば、そのファイルの場所 */
  archived: string | null;
  note: string | null;
}

/** Civitai の画像の生成情報（kiln-core の civitai_page::ImageGen）。 */
export interface ImageGen {
  imageId: number;
  /** 入っていた投稿 */
  postId: number | null;
  /** "image" / "video" */
  media: string;
  url: string;
  /** 画像の大きさ（Hires で拡大したあと） */
  width: number;
  height: number;
  /** 1 回目に焼いた大きさ（Hires で拡大する前）。分からなければ 0 */
  genWidth?: number;
  genHeight?: number;
  hires?: HiresGen | null;
  /** 書かれていた VAE */
  vae?: string | null;
  /** Kiln では反映しないもの（ADetailer など） */
  extras?: string[];
  nsfwLevel: string;
  username: string | null;
  baseModel: string;
  prompt: string;
  negative: string;
  seed: number | null;
  steps: number | null;
  cfg: number | null;
  samplerRaw: string | null;
  sampler: string | null;
  scheduler: string | null;
  clipSkip: number | null;
  resources: unknown[];
}

/** 画像に書かれていた高解像度化（kiln-core の civitai_page::HiresGen）。 */
export interface HiresGen {
  scale: number;
  /** 0 なら 1 回目と同じ */
  steps: number;
  denoise: number;
  /** 拡大の方法（Latent・R-ESRGAN 4x+ など。書かれていたまま） */
  upscaler: string;
  cfg: number | null;
}

export type ImportResult =
  | {
      kind: "model";
      url: string;
      model: CivitaiModel;
      versionId: number;
      /** 版の id → 手持ちの名前 */
      installed: Record<string, string>;
      /** 版の id → 退避先（OFF）にあるファイルの場所 */
      archived: Record<string, string>;
    }
  | { kind: "image"; url: string; image: ImageGen; resources: ResolvedResource[]; baseModel: BaseModel | null; prompt: string; negative: string }
  | { kind: "post"; url: string; postId: number; images: ImageGen[] };

/** Civitai の画像の URL を、一覧用の小さな大きさにする。 */
export function civitaiThumb(url: string, width = 450): string {
  // 元の大きさ（original=true）・ほかの幅（width=832 など）を、頼んだ幅にする
  return url.replace(/\/(original=true|width=\d+)\//, `/width=${width}/`);
}

/** モデル・LoRA の参考の作例（4 枚まで。前の版で覚えたものは 1 枚） */
export function previewsOf(v: { previewUrl: string | null; previews?: string[] } | null | undefined): string[] {
  if (!v) return [];
  if (v.previews && v.previews.length > 0) return v.previews.slice(0, 4);
  return v.previewUrl ? [v.previewUrl] : [];
}

export interface DownloadUpdate {
  key: string;
  name: string;
  state: "waiting" | "downloading" | "done" | "error" | "cancelled";
  received: number;
  total: number | null;
  dest: string;
  message: string | null;
  /** Civitai のモデル（Hugging Face のときはない） */
  modelId?: number;
  versionId?: number;
}

export interface Sidecar {
  modelId: number;
  versionId: number;
  modelName: string;
  versionName: string;
  kind: string;
  baseModel: string;
  trainedWords: string[];
  sha256: string;
  license: string;
  url: string;
  previewUrl: string | null;
  /** 作例の画像を 4 枚まで（前の版で書いた付随情報にはない。素材の画面を開くと書き足す） */
  previews?: string[];
  /** Civitai のタグ（カテゴリーを含む）。まだ取っていなければない（焼成の画面を開くと書き足す） */
  tags?: string[] | null;
}

// ---- 素材（Hugging Face） ----

export interface HfModel {
  id: string;
  downloads: number;
  likes: number;
  gated: boolean;
  license: string | null;
  baseModel: string;
  tags: string[];
}

export interface HfFile {
  path: string;
  size: number;
  sha256: string | null;
}

export interface HfRepo {
  model: HfModel;
  files: HfFile[];
}

export interface HfDownloadRequest {
  repo: string;
  path: string;
  kind: string;
  baseModel: string;
  sha256: string | null;
  license: string | null;
}

/** "持ち主/名前" や huggingface.co の URL から、リポジトリ名と（あれば）ファイルの場所を取り出す。kiln-core と同じ読み方。 */
export function parseHfRef(input: string): { repo: string; file: string | null } | null {
  let s = input.trim().replace(/\/+$/, "");
  s = s.replace(/^(https?:\/\/)?huggingface\.co\//, "").split(/[?#]/)[0];
  const parts = s.split("/");
  if (parts.length < 2) return null;
  const ok = (x: string) => /^[A-Za-z0-9._-]+$/.test(x) && x !== "." && x !== "..";
  const [owner, name, kind, , ...rest] = parts;
  if (!ok(owner) || !ok(name)) return null;
  if (parts.length === 2) return { repo: `${owner}/${name}`, file: null };
  const file = (kind === "blob" || kind === "resolve") && rest.length > 0 ? rest.join("/") : null;
  return { repo: `${owner}/${name}`, file };
}

export interface LocalModel {
  kind: string;
  name: string;
  path: string;
  size: number;
  sidecar: Sidecar | null;
  /** 退避先（OFF）にあるもの。ComfyUI からは見えない */
  archived: boolean;
  /** LoRA のジャンル（付随情報と名前から自動で決めたもの。手で決めたものは getLoraGenres） */
  genre?: string | null;
  /** 付随情報にトリガー語がない LoRA の、ファイルの学習の情報から推定したトリガー語 */
  fileTriggers?: string[];
}

/** LoRA のトリガー語（Civitai の登録がなければ、ファイルから推定したもの） */
export function loraTriggerWords(m: LocalModel): string[] {
  const w = (m.sidecar?.trainedWords ?? []).filter((x) => x.trim());
  return w.length > 0 ? w : (m.fileTriggers ?? []);
}

/** モデルの移動（ON・OFF）の進み具合 */
export interface MoveUpdate {
  /** models・退避先からの場所（区切りは /） */
  key: string;
  name: string;
  /** true: 退避先へ（OFF）、false: ComfyUI へ（ON） */
  toArchive: boolean;
  state: "waiting" | "moving" | "done" | "error";
  copied: number;
  total: number;
  message: string | null;
}

export interface ModelDeleted {
  /** 消したファイルの数（SSD と HDD の両方にあれば 2） */
  copies: number;
  bytes: number;
}

/** 手持ちのモデルの models・退避先からの場所（MoveUpdate.key と同じ形） */
export function modelKey(m: LocalModel): string {
  const folder = { Checkpoint: "checkpoints", LORA: "loras", TextualInversion: "embeddings", VAE: "vae", TextEncoder: "text_encoders", Controlnet: "controlnet", Upscaler: "upscale_models" }[m.kind] ?? m.kind;
  return `${folder}/${m.name}`;
}

// ---- 作例（サイトの画面で保存した画像） ----

export interface RefImage {
  id: number;
  source: string;
  sourceId: string;
  postId: string | null;
  pageUrl: string;
  file: string;
  thumb: string | null;
  width: number;
  height: number;
  nsfwLevel: string;
  author: string | null;
  baseModel: string;
  prompt: string;
  negative: string;
  generation: ImageGen | null;
  savedAt: number;
  /** お気に入りにした日時（秒。お気に入りでなければ null） */
  favoriteAt: number | null;
}

export interface RefView extends RefImage {
  filePath: string;
  thumbPath: string | null;
}

/** 窯出しのタブ: 焼き上がり・ひび割れ（素焼きも）・作例・すべて（焼き上がりと作例） */
export type OutFilter = "fired" | "rejected" | "refs" | "all";

export interface OutQuery {
  filter: OutFilter;
  tags: string[];
  /** "YYYY-MM-DD"（焼いた日・保存した日） */
  day: string | null;
  /** ★で絞る（チェックボックスでいくつでも。選んだ★のどれかに当たるもの。0: ★なし、1〜5: ★n のみ、6: 神のみ。空ならすべて）。絞るときは作例を並べない */
  stars?: number[];
}

/** 窯出しに並べる 1 件 */
export type OutItem = ({ kind: "image" } & ImageRecord) | ({ kind: "ref" } & RefView);

/** 焼いた画像と同じ設定の作例 */
export interface SameRef extends RefView {
  /** プロンプトのタグの重なり（0〜1） */
  promptMatch: number;
  /** 同じだった設定（「モデル」「LoRA」「シード」など） */
  same: string[];
}

export interface RefQuery {
  text: string;
  postId?: string | null;
  /** この投稿者（作例に書かれた名前）の作例だけ */
  author?: string | null;
  sort?: "new" | "old";
  /** お気に入りだけ */
  favorite?: boolean;
}

/** 作例の投稿（Civitai の投稿の題名・説明・タグ・投稿者）。保存したときに取る */
export interface RefPost {
  source: string;
  postId: string;
  title: string;
  /** 説明（HTML を文字にしたもの） */
  detail: string;
  tags: string[];
  /** 公開した日時（ISO 8601） */
  publishedAt: string | null;
  /** 投稿先のモデルの版（モデルの作例として投稿されたとき） */
  modelVersionId: string | null;
  authorId: string | null;
  author: string | null;
  fetchedAt: number;
}

/** 作例の投稿者（Civitai のアカウント） */
export interface RefAccount {
  source: string;
  userId: string;
  username: string;
  avatar: string | null;
  avatarKey: string | null;
  fetchedAt: number;
  /** アイコンの画像のファイル（なければ null） */
  avatarPath: string | null;
  /** Civitai のプロフィールのページ */
  profileUrl: string;
}

export interface RefDetails {
  post: RefPost | null;
  account: RefAccount | null;
  /** 作例にある、同じ投稿の画像の数 */
  postCount: number;
  /** 作例にある、同じ投稿者の画像の数 */
  authorCount: number;
}

/** 作例の投稿者ごとの数 */
export interface RefAuthor {
  author: string;
  count: number;
  lastSavedAt: number;
  userId: string | null;
  avatar: string | null;
  avatarPath: string | null;
}

export interface RefSaveRequest {
  postIds?: number[];
  imageIds?: number[];
  /** imageIds の画像それぞれの投稿を、まるごと保存する */
  wholePost?: boolean;
  label?: string;
  /** Civitai のアカウントには反映しない（Civitai の「保存したもの」から取り込むとき） */
  skipCivitaiSync?: boolean;
}

/** Kiln で保存・ダウンロードしたものを、Civitai のアカウントにも反映した結果（civitai-sync） */
export interface CivitaiSyncUpdate {
  label: string;
  kind: "images" | "model";
  /** running は 👍 を付けている途中（多いときだけ知らせる） */
  state: "running" | "done";
  total: number;
  /** 入れたコレクションの名前（入れなかった・入れられなかったら null） */
  collection: string | null;
  likeTotal: number;
  liked: number;
  alreadyLiked: number;
  likeFailed: number;
  errors: string[];
}

/** 作例の保存の進み具合 */
export interface SaveUpdate {
  key: string;
  label: string;
  state: "running" | "done" | "error" | "cancelled";
  total: number;
  done: number;
  saved: number;
  skipped: number;
  failed: number;
  savedIds: number[];
  imageIds: number[];
  message: string | null;
}

// ---- Civitai のアカウントで保存したもの ----

export interface CivitaiAccount {
  id: number;
  username: string;
}

/** Civitai のコレクション */
export interface CivitaiCollection {
  id: number;
  name: string;
  /** "Model" / "Image" / "Post" / "Article"（決まっていなければ空） */
  kind: string;
  /** "Bookmark"（サイトのモデルの「保存」の入れ物）など。ふつうは空 */
  mode: string;
  /** "Private" / "Public" / "Unlisted" */
  read: string;
  userId: number;
}

/** 設定で、Civitai に反映する先を選ぶための情報 */
export interface SyncTargets {
  /** 自分のコレクション */
  collections: CivitaiCollection[];
  /** いまの API キーで、コレクションに入れられるか（分からなければ null） */
  canCollect: boolean | null;
  /** いまの API キーで、👍 を付けられるか（分からなければ null） */
  canLike: boolean | null;
}

export interface SavedCollection extends CivitaiCollection {
  own: boolean;
  models: number[];
  posts: number[];
  images: number[];
  articles: number;
  error: string | null;
}

export interface SavedOverview {
  account: CivitaiAccount;
  collections: SavedCollection[];
}

export interface SavedModel {
  model: CivitaiModel;
  versionId: number;
  sizeKb: number;
  local: "on" | "off" | null;
  otherVersionLocal: boolean;
  placeable: boolean;
  unsafeFormat: boolean;
}

// ---- サイトの画面 ----

export interface SiteBounds {
  x: number;
  y: number;
  width: number;
  height: number;
}

/** 素材を使った回数 */
export interface MaterialUse {
  key: string;
  /** 焼いた枚数（焼き上がり・ひび割れ・素焼き） */
  images: number;
  /** そのうち焼き上がり */
  fired: number;
  /** ろくろの動画の本数 */
  clips: number;
  /** 最後に使った時刻（UNIX 秒） */
  lastUsed: number;
}

/** 素材の名前から、使った回数のキーを作る（kiln-core の usage_key と同じ） */
export function usageKey(name: string): string {
  const file = (name.split(/[\\/]/).pop() ?? name).trim();
  const i = file.lastIndexOf(".");
  return (i > 0 ? file.slice(0, i) : file).toLowerCase();
}

/** ページに重ねたボタンが押されたこと */
export type SiteAction =
  | { t: "model"; id: number; v: number | null }
  /** whole: 投稿ごと保存する（なければ 1 枚だけ） */
  | { t: "image"; id: number; whole?: boolean }
  | { t: "version"; id: number }
  | { t: "hf"; repo: string; path: string }
  // ページの右クリックのメニューから
  | { t: "go"; action: "back" | "forward" | "reload" }
  | { t: "external"; url: string }
  | { t: "prompt"; text: string }
  | { t: "search"; text: string }
  /** ページの入力欄の右クリックの「貼り付け」 */
  | { t: "paste" };

export interface SitePage {
  url: string;
  title: string;
  actions: SiteAction[];
  /** ボタンを重ねているもの（m:モデル・i:画像・f:Hugging Face のファイル） */
  keys: string[];
  error?: string;
}

export interface SiteButtonState {
  s: "local" | "off" | "saved" | "busy" | "queued" | "fail";
  p?: number;
}

/** サイトのダウンロードを Kiln が引き取ったもの */
export type SiteDownload = { kind: "civitaiVersion"; versionId: number } | { kind: "hfFile"; repo: string; path: string };

/** 本体ファイル（primary を優先し、なければ safetensors、なければ先頭）。kiln-core と同じ選び方。 */
export function mainFile(v: CivitaiVersion): CivitaiFile | undefined {
  return v.files.find((f) => f.primary) ?? v.files.find((f) => f.name.toLowerCase().endsWith(".safetensors")) ?? v.files[0];
}

export const formatBytes = (n: number): string =>
  n >= 1024 ** 3 ? `${(n / 1024 ** 3).toFixed(1)} GB` : n >= 1024 ** 2 ? `${(n / 1024 ** 2).toFixed(0)} MB` : `${Math.max(1, Math.round(n / 1024))} KB`;

// ---- 品質 ----

export interface TrainSummary {
  samples: number;
  fired: number;
  cracked: number;
  vocab: number;
  holdoutAccuracy: number;
  holdoutSize: number;
  topRiskyTags: string[];
}

export interface CrackStatus {
  trainedOn: number;
  holdoutAccuracy: number;
  holdoutSize: number;
  availableFired: number;
  availableCracked: number;
  minPerClass: number;
}

export interface PreflightInput {
  baseModel: BaseModel;
  checkpointBase: string | null;
  positive: string;
  width: number;
  height: number;
  steps: number;
  cfg: number;
  loras: { name: string; baseModel: string | null; triggerWords: string[] }[];
}

export interface CheckWarning {
  level: "info" | "warn";
  message: string;
}
