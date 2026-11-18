// モデルと LoRA の系統（アーキテクチャ）。kiln-core の check.rs の classify と同じ見分け方。
// 焼成の画面の LoRA の一覧で、モデルに合うものを上に、合わないものを隠すのに使う。

export type Family = "sd15" | "sdxl" | "flux" | "anima";

/** Civitai のベースモデル名（"Illustrious"・"Pony"・"Anima" など）を [系統, 細かい種類] にする。分からなければ null */
export function classifyBase(name: string | null | undefined): [Family, string] | null {
  if (!name) return null;
  const n = name.toLowerCase();
  // 「Anima」は 1 語で見る（「Animagine」などは SDXL 系）
  if (n.split(/[^a-z0-9]+/).includes("anima")) return ["anima", "anima"];
  if (n.includes("illustrious") || n.includes("noobai")) return ["sdxl", "illustrious"];
  if (n.includes("pony")) return ["sdxl", "pony"];
  if (n.includes("sdxl")) return ["sdxl", "sdxl"];
  if (n.includes("flux")) return ["flux", "flux"];
  if (n.includes("sd 1.5") || n.includes("sd1.5") || n === "sd15") return ["sd15", "sd15"];
  return null;
}

/**
 * LoRA がモデルに合うか。
 * good: 同じ種類 / weak: 同じ系統の別の種類（効きが弱いことがある）/ unknown: LoRA のベースモデルが分からない /
 * bad: 系統が違う（読み込まれず効かない）。モデルの系統が分からなければ null（何も分けない）
 */
export type LoraFit = "good" | "weak" | "unknown" | "bad";

export function loraFit(modelBase: string | null | undefined, loraBase: string | null | undefined): LoraFit | null {
  const m = classifyBase(modelBase);
  if (!m) return null;
  const l = classifyBase(loraBase);
  if (!l) return "unknown";
  if (l[0] !== m[0]) return "bad";
  return l[1] === m[1] ? "good" : "weak";
}
