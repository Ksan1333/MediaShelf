// モデルがイラスト向けか実写向けかを、ファイル名と付随情報のベースモデルから見当を付ける（焼成の画面の「依頼に合うモデルか」の知らせ）。
// 名前から分からないモデル（多くの SDXL・Flux）は「分からない」とし、知らせない。
import type { DraftStyle } from "./api";

/** モデルの向き（依頼の絵の種類と同じ言い方） */
export type ModelStyle = DraftStyle;

/** 絵の種類の呼び方（知らせの文に使う） */
export const STYLE_LABEL: Record<ModelStyle, string> = { illustration: "イラスト", photo: "実写" };

/**
 * モデルの向き。名前に実写らしい語（real・photo など）があれば実写、アニメ調の語か、
 * 付随情報のベースモデルが Illustrious・NoobAI・Pony ならイラスト。どちらでもなければ null。
 */
export function styleOf(name: string, civitaiBase?: string | null): ModelStyle | null {
  const file = (name.split(/[\\/]/).pop() ?? "").toLowerCase();
  if (/real|photo|juggernaut/.test(file)) return "photo";
  if (/anime|illus|toon|manga|cartoon|pony|noob|animagine/.test(file)) return "illustration";
  if (/pony|illustrious|noobai/i.test(civitaiBase ?? "")) return "illustration";
  return null;
}
