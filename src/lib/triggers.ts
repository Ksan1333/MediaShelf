// LoRA のトリガー語（Civitai の trainedWords）の扱い。
// trainedWords は 1 つの要素に「トリガー語, 見た目のタグ…」や「服装のタグ…」をまとめて書いてあることが多い
// （例: 1 つ目が「名前, short hair, glasses, …」、2 つ目が「shirt, pants, …」）。
// 全部を本文に入れるとタグが増えすぎて、服装も決まってしまうので、
// 本文に自動で入れるのは 1 つ目の最初のタグ（トリガー語）だけにし、残りは選んで足すタグの組にする。

/** カンマで区切ったタグ（空と重なりを除く） */
export function splitTags(entry: string): string[] {
  const out: string[] = [];
  for (const t of entry.split(",")) {
    const tag = t.trim();
    if (tag && !out.some((x) => x.toLowerCase() === tag.toLowerCase())) out.push(tag);
  }
  return out;
}

/** 本文に自動で入れるトリガー語（1 つ目の要素の最初のタグ）。なければ null */
export function mainTrigger(words: string[]): string | null {
  for (const w of words) {
    const tags = splitTags(w);
    if (tags.length > 0) return tags[0];
  }
  return null;
}

/** 選んで足すタグの組（1 つ目の要素はトリガー語を除いた残り）。タグのない組は除く */
export function triggerSets(words: string[]): string[][] {
  const main = mainTrigger(words)?.toLowerCase();
  const sets: string[][] = [];
  let first = true;
  for (const w of words) {
    let tags = splitTags(w);
    if (tags.length === 0) continue;
    if (first) {
      tags = tags.filter((t) => t.toLowerCase() !== main);
      first = false;
    }
    if (tags.length > 0) sets.push(tags);
  }
  return sets;
}

/** 本文のタグ（カンマ区切り）にあるか。大文字・小文字は区別しない */
export function bodyHasTag(body: string, tag: string): boolean {
  const t = tag.trim().toLowerCase();
  return splitTags(body).some((x) => x.toLowerCase() === t);
}

/** 本文に足りないタグを先頭に足す */
export function addTags(body: string, tags: string[]): string {
  const missing = tags.filter((t) => !bodyHasTag(body, t));
  if (missing.length === 0) return body;
  return body.trim() ? `${missing.join(", ")}, ${body}` : missing.join(", ");
}

/** 本文からタグを除く（ほかのタグはそのまま） */
export function removeTags(body: string, tags: string[]): string {
  const drop = new Set(tags.map((t) => t.trim().toLowerCase()));
  return body
    .split(",")
    .filter((t) => !drop.has(t.trim().toLowerCase()))
    .map((t, i) => (i === 0 ? t.trimStart() : t))
    .join(",")
    .replace(/^\s*,\s*/, "");
}
