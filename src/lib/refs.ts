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

// ---- 使われたモデルを調べた結果（作例のタブ・ビュワーで同じものを使う） ----
const resolvedCache = new Map<number, ImageImport>();

/** 調べてある結果（なければ null）。ダウンロード・ON/OFF が終わったら忘れる（手持ちかが変わる） */
export const cachedResolve = (id: number): ImageImport | null => resolvedCache.get(id) ?? null;

/** 作例に使われたモデルを調べる（Civitai の情報と、手持ち・OFF・なし） */
export async function resolveRef(id: number): Promise<ImageImport> {
  const got = await api.refsResolve(id);
  if (got.kind !== "image") throw new Error("生成情報を読めませんでした");
  resolvedCache.set(id, got);
  return got;
}

/** 調べた結果をすべて忘れる（モデルのダウンロード・ON/OFF が終わったとき） */
export function forgetResolved() {
  resolvedCache.clear();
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
  /** 作例の画像を img2img のもとの画像にする（シードは、指定がなければ毎回新しくする） */
  img2img?: boolean;
}

/**
 * 作例から、焼成の画面に渡す設定を作る。使われたモデルをまだ調べていなければ調べてから（手持ちを当てはめ、
 * LoRA をすべて入れる）。調べられなければ（つながらないなど）プロンプトと設定だけにする。
 */
export async function presetFromRef(r: RefView, o: RefApplyOptions = {}): Promise<{ preset: FirePreset; resolved: ImageImport | null }> {
  const g = r.generation;
  let res = o.resolved ?? cachedResolve(r.id);
  if (!res && g) {
    try {
      res = await resolveRef(r.id);
    } catch {
      // 調べられなければ、プロンプトと設定だけ
    }
  }
  const base = o.base ?? res?.baseModel ?? guessBase(r.baseModel);
  const keepSeed = o.keepSeed ?? !o.img2img;
  const useNegative = o.useNegative ?? true;
  // img2img: 作例の画像から焼く（動画は使えない）
  const init = (p: FirePreset): FirePreset =>
    o.img2img && !isVideoRef(r) ? { ...p, initImage: { path: r.filePath }, label: `${p.label ?? "作例"}（img2img）` } : p;
  if (res) return { preset: init(presetFromImage(res, { base, keepSeed, useNegative, label: "作例の設定" })), resolved: res };
  const w = g?.genWidth || r.width;
  const h = g?.genHeight || r.height;
  return {
    preset: init({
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
    }),
    resolved: null,
  };
}

/** 保存した日時（秒）を表示の形にする */
export const fmtSaved = (secs: number) =>
  new Date(secs * 1000).toLocaleString("ja-JP", { year: "numeric", month: "2-digit", day: "2-digit", hour: "2-digit", minute: "2-digit" });

/** 動画の作例か（Civitai の種類が video、または動画の拡張子） */
export function isVideoRef(r: { file: string; generation: { media: string } | null }): boolean {
  return r.generation?.media === "video" || /\.(mp4|webm|mov)$/i.test(r.file);
}

/** Civitai の動画の 1 コマを JPEG にした静止画の URL（一覧に出す）。Kiln の civitai_still_url と同じ作り方 */
export function civitaiStill(url: string, width = 450): string {
  const clean = url.split(/[?#]/)[0];
  const i = clean.lastIndexOf("/");
  if (i < 0) return url;
  let head = clean.slice(0, i);
  const name = clean.slice(i + 1);
  const j = head.lastIndexOf("/");
  if (j >= 0 && head.slice(j + 1).includes("=")) head = head.slice(0, j);
  const dot = name.lastIndexOf(".");
  return `${head}/anim=false,transcode=true,width=${width}/${dot > 0 ? name.slice(0, dot) : name}.jpeg`;
}
