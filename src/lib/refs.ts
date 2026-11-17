// 作例（保存した Civitai の画像）を焼成の画面に渡す形にする（レシピ帳の作例と、作例のビュワーで使う）。
import { api, type BaseModel, type FirePreset, type RefView } from "./api";
import { presetFromImage, type ImageImport } from "./civitai";

/** Civitai のベースモデルの名前から、Kiln のベースモデルを選ぶ */
export function guessBase(name: string): BaseModel {
  const n = name.toLowerCase();
  if (n.includes("illustrious") || n.includes("noob")) return "illustrious";
  if (n.includes("pony")) return "pony";
  if (n.includes("flux")) return "flux";
  if (n.includes("1.5") || n.includes("sd 1")) return "sd15";
  return "sdxl";
}

export interface RefApplyOptions {
  /** なければ、調べた結果か作例のベースモデルから選ぶ */
  base?: BaseModel;
  /** 同じシードで焼く（既定は true） */
  keepSeed?: boolean;
  /** ネガティブも使う（既定は true） */
  useNegative?: boolean;
  /** もう調べてあれば、その結果 */
  resolved?: ImageImport | null;
}

/**
 * 作例から、焼成の画面に渡す設定を作る。使われたモデルをまだ調べていなければ調べてから（手持ちを当てはめ、
 * LoRA をすべて入れる）。調べられなければ（つながらないなど）プロンプトと設定だけにする。
 */
export async function presetFromRef(r: RefView, o: RefApplyOptions = {}): Promise<{ preset: FirePreset; resolved: ImageImport | null }> {
  const g = r.generation;
  let res = o.resolved ?? null;
  if (!res && g) {
    try {
      const got = await api.refsResolve(r.id);
      if (got.kind === "image") res = got;
    } catch {
      // 調べられなければ、プロンプトと設定だけ
    }
  }
  const base = o.base ?? res?.baseModel ?? guessBase(r.baseModel);
  const keepSeed = o.keepSeed ?? true;
  const useNegative = o.useNegative ?? true;
  if (res) return { preset: presetFromImage(res, { base, keepSeed, useNegative, label: "作例の設定" }), resolved: res };
  const w = g?.genWidth || r.width;
  const h = g?.genHeight || r.height;
  return {
    preset: {
      label: "作例のプロンプト",
      body: r.prompt,
      baseModel: base,
      seed: keepSeed ? (g?.seed ?? null) : null,
      size: w && h ? [w, h] : undefined,
      steps: g?.steps ?? null,
      cfg: g?.cfg ?? null,
      sampler: g?.sampler ?? null,
      scheduler: g?.scheduler ?? null,
      clipSkip: g?.clipSkip ?? null,
      hires: g?.hires ?? null,
      negative: useNegative ? r.negative : "",
    },
    resolved: null,
  };
}

/** 保存した日時（秒）を表示の形にする */
export const fmtSaved = (secs: number) =>
  new Date(secs * 1000).toLocaleString("ja-JP", { year: "numeric", month: "2-digit", day: "2-digit", hour: "2-digit", minute: "2-digit" });
