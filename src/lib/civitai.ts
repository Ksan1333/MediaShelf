// Civitai の生成情報を Kiln で使う形にする（サイトの画面の右の欄と、レシピ帳の作例で使う）。
import { BASE_MODELS, HIRES_LANCZOS, HIRES_LATENT, type BaseModel, type FirePreset, type HiresGen, type HiresSpec, type ImageGen, type ImportResult, type ResolvedResource } from "./api";

export type ImageImport = Extract<ImportResult, { kind: "image" }>;

export const baseLabel = (b: BaseModel | null) => BASE_MODELS.find((x) => x.value === b)?.label ?? "不明";

/**
 * Civitai でモデルを名前で探すページ（ComfyUI で焼いた画像など、名前しか書かれていないモデル用）。
 * フォルダ・拡張子を外し、区切りの _ は空白にして探す。
 */
export function modelSearchUrl(base: string, name: string): string {
  const q = (name.split(/[\\/]/).pop() ?? name)
    .replace(/\.(safetensors|ckpt|pt|pth|bin|gguf)$/i, "")
    .replace(/_+/g, " ")
    .trim();
  return `${base.replace(/\/+$/, "")}/search/models?query=${encodeURIComponent(q)}`;
}

/** 生成情報の表（大きさ・シード・ステップ・CFG・サンプラー・Clip skip・Hires など） */
export function settingRows(image: ImageGen): [string, string][] {
  const gw = image.genWidth || image.width;
  const gh = image.genHeight || image.height;
  const hires = image.hires;
  const rows: [string, string][] = [
    [
      "大きさ",
      gw && gh ? (hires && (gw !== image.width || gh !== image.height) ? `${gw} × ${gh} → ${image.width} × ${image.height}（Hires）` : `${gw} × ${gh}`) : "—",
    ],
    ["シード", image.seed != null ? String(image.seed) : "—"],
    ["ステップ", image.steps != null ? String(image.steps) : "—"],
    ["CFG", image.cfg != null ? String(image.cfg) : "—"],
    [
      "サンプラー",
      image.samplerRaw
        ? image.sampler
          ? `${image.samplerRaw}（ComfyUI では ${image.sampler}${image.scheduler ? `・${image.scheduler}` : ""}）`
          : `${image.samplerRaw}（読み替えられないため、焼成の画面の設定のまま）`
        : "—",
    ],
  ];
  if (image.clipSkip) rows.push(["Clip skip", String(image.clipSkip)]);
  if (hires) rows.push(["Hires", hiresText(hires)]);
  if (image.vae) rows.push(["VAE", `${image.vae}（Kiln ではモデルに入っている VAE を使います）`]);
  if (image.extras?.length) rows.push(["反映しないもの", image.extras.join("、")]);
  // サンプラーの名前が ComfyUI の書き方でなければ、A1111 などで焼いた画像
  if (image.samplerRaw && !/^[a-z0-9_]+$/.test(image.samplerRaw)) {
    rows.push(["注意", "A1111 などで焼いた画像です。乱数の作り方が違うため、同じ設定・同じシードでも同じ絵にはなりません"]);
  }
  return rows;
}

/** 高解像度化の設定を 1 行で書く */
export function hiresText(h: HiresGen): string {
  return [`${h.scale} 倍`, h.steps ? `${h.steps} ステップ` : "ステップは 1 回目と同じ", `強さ ${h.denoise}`, h.cfg != null ? `CFG ${h.cfg}` : "", h.upscaler].filter(Boolean).join("・");
}

const fileOf = (path: string) => path.split(/[\\/]/).pop() ?? path;

/**
 * 手持ちにない LoRA を焼成の画面に入れるときの名前（ダウンロード・ON にしたあとに置かれるファイル名）。
 * 焼成の画面では、ComfyUI の一覧のファイル名が同じものに当てはめる。分からなければ null。
 */
function pendingLoraName(x: ResolvedResource): string | null {
  if (x.archived) return fileOf(x.archived);
  const v = x.model?.versions.find((v) => v.id === x.versionId);
  const f = v ? (v.files.find((f) => f.primary) ?? v.files[0]) : undefined;
  if (f) return f.name;
  // 画像に名前だけ書かれていたもの（A1111 の <lora:名前:強さ>）
  const name = x.name.trim();
  if (!name || x.versionId != null) return null;
  return /\.(safetensors|ckpt|pt)$/i.test(name) ? name : `${name}.safetensors`;
}

/** 画像の取り込みの結果から、焼成の画面に渡す設定を作る。LoRA は手持ちにないもの（OFF・未ダウンロード）も入れる */
export function presetFromImage(r: ImageImport, o: { base: BaseModel; keepSeed: boolean; useNegative: boolean; label?: string }): FirePreset {
  const { image } = r;
  const checkpoint = r.resources.find((x) => x.kind === "Checkpoint");
  const loras: { name: string; strength: number }[] = [];
  for (const x of r.resources.filter((x) => x.kind === "LORA")) {
    const name = x.local ?? pendingLoraName(x);
    if (!name) continue;
    // 同じファイルが 2 度書かれていても 1 つだけ（重ねると強さが倍になる）
    if (loras.some((l) => fileOf(l.name).toLowerCase() === fileOf(name).toLowerCase())) continue;
    loras.push({ name, strength: x.weight });
  }
  const w = image.genWidth || image.width;
  const h = image.genHeight || image.height;
  return {
    label: o.label ?? "Civitai から取り込んだ設定",
    body: r.prompt,
    baseModel: o.base,
    checkpoint: checkpoint?.local ?? null,
    seed: o.keepSeed ? image.seed : null,
    size: w && h ? [w, h] : undefined,
    steps: image.steps,
    cfg: image.cfg,
    sampler: image.sampler,
    scheduler: image.scheduler,
    loras,
    clipSkip: image.clipSkip ?? null,
    hires: image.hires ?? null,
    negative: o.useNegative ? r.negative : "",
  };
}

/** 反映しても足りないもの（手持ちにない・退避中のモデルと LoRA） */
export function missingOf(r: ImageImport) {
  const need = r.resources.filter((x) => x.kind === "Checkpoint" || x.kind === "LORA");
  return {
    off: need.filter((x) => !x.local && x.archived),
    absent: need.filter((x) => !x.local && !x.archived),
  };
}

// A1111 のアップスケーラーの名前と、ComfyUI のアップスケールモデルのファイル名の言い換え（比べる形にしたもの）
const UPSCALER_ALIASES: Record<string, string[]> = {
  resrgan4x: ["realesrganx4plus"],
  resrgan4xanime6b: ["realesrganx4plusanime6b"],
  resrgan2x: ["realesrganx2plus"],
  esrgan4x: ["esrgan4x", "4xesrgan"],
  esrgan: ["esrgan4x", "4xesrgan"],
  swinir4x: ["swinir4x", "4xswinir"],
};

const squash = (s: string) =>
  fileOf(s)
    .replace(/\.(pth|pt|safetensors|ckpt|bin)$/i, "")
    .toLowerCase()
    .replace(/[^a-z0-9]/g, "");

/**
 * 画像に書かれていたアップスケーラーを、Kiln の高解像度化の拡大のしかたにする。
 * Latent 系は潜在空間で、手持ちのアップスケールモデルに同じものがあればそれで、なければ Lanczos で拡大する。
 * 戻り値の matched は、書かれていたものと同じやり方にできたか。
 */
export function pickUpscaler(raw: string, models: string[]): { upscaler: string; matched: boolean } {
  const name = raw.trim().toLowerCase();
  if (!name || name.startsWith("latent")) return { upscaler: HIRES_LATENT, matched: true };
  if (["none", "lanczos", "nearest"].includes(name)) return { upscaler: HIRES_LANCZOS, matched: true };
  const want = squash(raw);
  const keys = [want, ...(UPSCALER_ALIASES[want] ?? [])];
  const hit = models.find((m) => keys.includes(squash(m)));
  return hit ? { upscaler: hit, matched: true } : { upscaler: HIRES_LANCZOS, matched: false };
}

/** 画像に書かれていた高解像度化を、焼成に渡す形にする */
export function hiresSpecFrom(h: HiresGen, models: string[]): { spec: HiresSpec; matched: boolean } {
  const { upscaler, matched } = pickUpscaler(h.upscaler, models);
  return {
    spec: { scale: Math.min(4, Math.max(1, h.scale)), steps: h.steps, denoise: Math.min(1, Math.max(0, h.denoise)), cfg: h.cfg, upscaler },
    matched,
  };
}
