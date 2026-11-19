// LoRA のジャンル（絵柄・キャラ・服装・ポーズなど）。焼成の画面の「焼き方」の LoRA の欄と、LoRA を選ぶ一覧で、ジャンルごとに分けて出す。
// 自動で決める部分は kiln-core の genre.rs（Civitai のカテゴリー → 名前・トリガー語）。手で決めたものは設定の lora_genres。

/** 決まったジャンル（この順に並べる。kiln-core の genre.rs の GENRES と同じ） */
export const LORA_GENRES = ["絵柄", "キャラ", "服装", "ポーズ", "表情", "構図", "背景", "もの", "効果", "画質・調整", "シチュエーション", "その他"] as const;

/** ジャンルが分からないものの見出し */
export const NO_GENRE = "ジャンルなし";

const RANK = new Map<string, number>(LORA_GENRES.map((g, i) => [g, i]));

/**
 * 並べる順。決まったジャンル → 自分で作ったジャンル → ジャンルなし。
 * 自分で作ったジャンルが決まったジャンルの名前で始まるとき（「キャラ（作品名）」など）は、そのすぐ後に置く
 */
function rank(g: string | null | undefined): number {
  if (!g) return 1000;
  const r = RANK.get(g);
  if (r !== undefined) return r;
  const base = LORA_GENRES.findIndex((x) => g.startsWith(x));
  return base >= 0 ? base + 0.5 : 100;
}

/** ジャンルを並べる比べ方（同じ順位なら名前の順） */
export function compareGenres(a: string | null | undefined, b: string | null | undefined): number {
  return rank(a) - rank(b) || (a ?? "").localeCompare(b ?? "", "ja");
}

/** 見出しに出す名前 */
export const genreLabel = (g: string | null | undefined) => g || NO_GENRE;
