// Rust 側（src-tauri/src/lib.rs）のコマンドを呼ぶための薄い層。
import { invoke } from "@tauri-apps/api/core";

export type BaseModel = "sd15" | "sdxl" | "pony" | "illustrious" | "flux";
export type Orientation = "portrait" | "landscape" | "square";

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

export interface FiredImage {
  promptId: string;
  path: string;
  dataUrl: string;
  summary: Summary | null;
}

/** Tauri の中で動いているか（ブラウザでの画面確認時は false）。 */
export const inTauri = (): boolean => "__TAURI_INTERNALS__" in window;

function call<T>(cmd: string, args: Record<string, unknown>): Promise<T> {
  if (!inTauri()) {
    return Promise.reject(new Error("この操作はKilnアプリの中でのみ使えます（ブラウザ表示では無効）"));
  }
  return invoke<T>(cmd, args);
}

export const api = {
  comfyStatus: (baseUrl: string) => call<SystemStats>("comfy_status", { baseUrl }),
  composePrompt: (body: string, baseModel: BaseModel) =>
    call<Composed>("compose_prompt", { body, baseModel }),
  recommendedSize: (baseModel: BaseModel, orientation: Orientation) =>
    call<[number, number]>("recommended_size", { baseModel, orientation }),
  fireOnce: (baseUrl: string, params: GenParams) =>
    call<FiredImage>("fire_once", { req: { baseUrl, params } }),
  interrupt: (baseUrl: string) => call<void>("comfy_interrupt", { baseUrl }),
};

/** ComfyUI が扱いやすい範囲（0〜2^53）のランダムなシード。 */
export function randomSeed(): number {
  const a = new Uint32Array(2);
  crypto.getRandomValues(a);
  return (a[0] & 0x1fffff) * 2 ** 32 + a[1];
}
