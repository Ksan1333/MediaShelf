// 保存した LoRA の組の決まり: 1 つの LoRA は 1 つの組にだけ入れる（2026-11-20 のユーザーの頼み）。
// 見本の「組」と夜なべのカードの両方で使う。前から 2 つ以上の組に入っているもの（この決まりの前に入れたもの）は消さずに残し、印を付けて見せる。
// 保存する命令（set_lora_groups）も、LoRA が新しくほかの組にも入るような保存は断る（kiln-core の settings::check_lora_groups）。
import { shortModelName, type SavedLoraGroup } from "./api";

/** LoRA の名前を比べる形（区切りの \ と /・大文字と小文字の違いは同じとみなす） */
export const loraKey = (s: string) => s.trim().replace(/\\/g, "/").toLowerCase();
/** 組の名前を比べる（前後の空白と、大文字と小文字の違いは同じとみなす） */
export const sameGroupName = (a: string, b: string) => a.trim().toLowerCase() === b.trim().toLowerCase();

/** LoRA（loraKey）ごとの、入っている組の名前。except の組は数えない。2 つ以上の組に入っていれば、前の組 */
export function loraOwners(groups: SavedLoraGroup[], except?: string | null): Map<string, string> {
  const owners = new Map<string, string>();
  for (const g of groups) {
    if (except && sameGroupName(g.name, except)) continue;
    for (const l of g.loras) if (!owners.has(loraKey(l))) owners.set(loraKey(l), g.name);
  }
  return owners;
}

/** LoRA（loraKey）ごとの、入っている組の数（同じ組の中の重なりは 1 つと数える） */
export function loraGroupCounts(groups: SavedLoraGroup[]): Map<string, number> {
  const count = new Map<string, number>();
  for (const g of groups) for (const k of new Set(g.loras.map(loraKey))) count.set(k, (count.get(k) ?? 0) + 1);
  return count;
}

/**
 * 組 self（新しく作るなら null）に入れる LoRA のうち、ほかの組に入っているもの（[LoRA, 入っている組の名前]）。
 * before は、その組に前から入っていたもの（この決まりの前に 2 つの組に入れたものは、そのまま残せる）
 */
export function takenElsewhere(groups: SavedLoraGroup[], self: string | null, loras: string[], before: string[] = []): [string, string][] {
  const owners = loraOwners(groups, self);
  const had = new Set(before.map(loraKey));
  return loras.flatMap((l): [string, string][] => {
    const by = owners.get(loraKey(l));
    return by && !had.has(loraKey(l)) ? [[l, by]] : [];
  });
}

/** ほかの組に入っている LoRA の言い方（「a」は「キャラ」、「b」は「ポーズ」（ほか n 個））。max 個まで名前を出す */
export function takenText(taken: [string, string][], max = 3): string {
  const shown = taken
    .slice(0, max)
    .map(([l, g]) => `「${shortModelName(l)}」は「${g}」`)
    .join("、");
  return taken.length > max ? `${shown}（ほか ${taken.length - max} 個）` : shown;
}
