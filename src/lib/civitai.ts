// Civitai の生成情報を Kiln で使う形にする（サイトの画面の右の欄と、レシピ帳の作例で使う）。
import { BASE_MODELS, type BaseModel, type FirePreset, type ImageGen, type ImportResult } from "./api";

export type ImageImport = Extract<ImportResult, { kind: "image" }>;

export const baseLabel = (b: BaseModel | null) => BASE_MODELS.find((x) => x.value === b)?.label ?? "不明";

/** 生成情報の表（大きさ・シード・ステップ・CFG・サンプラー） */
export function settingRows(image: ImageGen): [string, string][] {
  const rows: [string, string][] = [
    ["大きさ", image.width && image.height ? `${image.width} × ${image.height}` : "—"],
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
  if (image.clipSkip) rows.push(["Clip skip", `${image.clipSkip}（Kiln のワークフローでは反映しません）`]);
  return rows;
}

/** 画像の取り込みの結果から、焼成の画面に渡す設定を作る（手持ちにないモデル・LoRA は入れない） */
export function presetFromImage(r: ImageImport, o: { base: BaseModel; keepSeed: boolean; useNegative: boolean; label?: string }): FirePreset {
  const { image } = r;
  const checkpoint = r.resources.find((x) => x.kind === "Checkpoint");
  return {
    label: o.label ?? "Civitai から取り込んだ設定",
    body: r.prompt,
    baseModel: o.base,
    checkpoint: checkpoint?.local ?? null,
    seed: o.keepSeed ? image.seed : null,
    size: image.width && image.height ? [image.width, image.height] : undefined,
    steps: image.steps,
    cfg: image.cfg,
    sampler: image.sampler,
    scheduler: image.scheduler,
    loras: r.resources.filter((x) => x.kind === "LORA" && x.local).map((x) => ({ name: x.local as string, strength: x.weight })),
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
