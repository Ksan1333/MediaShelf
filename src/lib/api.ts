// Rust 側（src-tauri/src/lib.rs）のコマンドとイベントを呼ぶための薄い層。
import { convertFileSrc, invoke } from "@tauri-apps/api/core";
import { listen, type UnlistenFn } from "@tauri-apps/api/event";

export type BaseModel = "sd15" | "sdxl" | "pony" | "illustrious" | "flux";
export type Orientation = "portrait" | "landscape" | "square";
export type GatePreset = "strict" | "standard" | "lenient";
export type Verdict = "fired" | "cracked" | "bisque";
export type ImageFilter = "all" | "fired" | "rejected";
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

export interface Draft {
  body: string;
  note: string | null;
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
  comfyStatus: (baseUrl: string) => call<SystemStats>("comfy_status", { baseUrl }),
  listCheckpoints: (baseUrl: string) => call<string[]>("list_checkpoints", { baseUrl }),
  composePrompt: (body: string, baseModel: BaseModel) => call<Composed>("compose_prompt", { body, baseModel }),
  recommendedSize: (baseModel: BaseModel, orientation: Orientation) =>
    call<[number, number]>("recommended_size", { baseModel, orientation }),
  startRun: (req: RunRequest) => call<number>("start_run", { req }),
  cancelRun: (baseUrl: string) => call<void>("cancel_run", { baseUrl }),
  isRunning: () => call<boolean>("is_running"),
  listImages: (filter: ImageFilter, limit = 200, offset = 0) =>
    call<ImageRecord[]>("list_images", { filter, limit, offset }),
  imageCounts: () => call<Counts>("image_counts"),
  setImageVerdict: (id: number, verdict: Verdict) => call<boolean>("set_image_verdict", { id, verdict }),
  setImageRating: (id: number, rating: number) => call<boolean>("set_image_rating", { id, rating }),
  gpuStatus: () => call<GpuReading | null>("gpu_status"),
  getSettings: () => call<Settings>("get_settings"),
  saveSettings: (settings: Settings) => call<void>("save_settings", { settings }),
  listRecipes: (query = "") => call<Recipe[]>("list_recipes", { query }),
  saveRecipe: (id: number | null, recipe: RecipeInput) => call<number>("save_recipe", { id, recipe }),
  deleteRecipe: (id: number) => call<boolean>("delete_recipe", { id }),
  useRecipe: (id: number) => call<void>("use_recipe", { id }),
  findPlaceholders: (text: string) => call<Placeholders>("find_placeholders", { text }),
  listWildcards: () => call<Wildcard[]>("list_wildcards"),
  saveWildcard: (name: string, items: string[]) => call<void>("save_wildcard", { name, items }),
  llmDraft: (request: string, baseModel: BaseModel) => call<Draft>("llm_draft", { request, baseModel }),
  llmModels: (config: LlmConfig) => call<string[]>("llm_models", { config }),
  imageSummary: (id: number) => call<Summary>("image_summary", { id }),
  taggerModels: (baseUrl: string) => call<string[]>("tagger_models", { baseUrl }),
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
};

export const BASE_MODELS: { value: BaseModel; label: string }[] = [
  { value: "illustrious", label: "Illustrious系" },
  { value: "pony", label: "Pony系" },
  { value: "sdxl", label: "SDXL" },
  { value: "flux", label: "Flux系" },
  { value: "sd15", label: "SD 1.5" },
];

/** 画面のテーマを反映する（system のときは OS の設定に合わせる）。 */
export function applyTheme(theme: Theme) {
  const dark = theme === "dark" || (theme === "system" && window.matchMedia("(prefers-color-scheme: dark)").matches);
  document.documentElement.dataset.theme = dark ? "dark" : "light";
}

/** Rust 側からの通知を受け取る。ブラウザ表示では何もしない。 */
export function onEvent<T>(name: "run-update" | "heat-update", handler: (payload: T) => void): () => void {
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

/** 焼成画面に読み込む内容（レシピ帳や窯出しから渡す）。指定のない項目は今の値のまま。 */
export interface FirePreset {
  body: string;
  baseModel?: BaseModel;
  checkpoint?: string | null;
  /** 指定するとこのシードで焼く（同じ設定で再生成） */
  seed?: number | null;
  size?: [number, number];
  steps?: number | null;
  cfg?: number | null;
  recipeId?: number;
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
}
