// Rust 側（src-tauri/src/lib.rs）のコマンドとイベントを呼ぶための薄い層。
import { convertFileSrc, invoke } from "@tauri-apps/api/core";
import { listen, type UnlistenFn } from "@tauri-apps/api/event";

export type BaseModel = "sd15" | "sdxl" | "pony" | "illustrious" | "flux";
export type Orientation = "portrait" | "landscape" | "square";
export type GatePreset = "strict" | "standard" | "lenient";
export type Verdict = "fired" | "cracked" | "bisque";
export type ImageFilter = "all" | "fired" | "rejected";
export type RunPhase = "firing" | "paused" | "done" | "gave_up" | "cancelled" | "error";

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
};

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
