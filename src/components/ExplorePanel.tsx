// 夜なべの設定（焼成の画面で、下の帯の「夜なべ」を選んだときに出るカード）。寝ている間に、LoRA・強さ・言葉の組み合わせを 1 枚ごとに変えて焼く。
// 朝に窯出しの「夜なべ」で★を付けると、良い組み合わせが分かり、次の夜なべで良いものを多めに試せる。
// 実際に選ぶのは kiln-core の explore.rs（焼成のループ runner.rs から 1 枚ごとに呼ぶ）。
import { useEffect, useRef, useState, type MouseEvent } from "react";
import { ModelPicker, type PickerOption } from "./ModelPicker";
import { compareGenres } from "../lib/genre";
import { ask, openMenu, openMenuAt, toast, type MenuItem } from "./Overlay";
import { onTextField } from "./appMenu";
import { LoraWordsInput } from "./LoraWords";
import { api, type Explore, type SavedLoraGroup, type Wildcard } from "../lib/api";
import { loraKey, loraOwners, sameGroupName as sameName, takenText } from "../lib/loraGroups";

/** 組の呼び名（A 組・B 組…） */
export const groupLabel = (i: number) => `${String.fromCharCode(65 + (i % 26))}${i >= 26 ? Math.floor(i / 26) + 1 : ""} 組`;

/** 夜なべの LoRA の組。名前は「絵柄」「キャラ」「ポーズ」など（空なら A 組・B 組…と呼ぶ） */
export interface ExploreLoraGroupUi {
  name: string;
  /** LoRA の名前（ComfyUI の models/loras からの場所） */
  loras: string[];
}

/** 組の名前（付けていなければ A 組・B 組…） */
export const groupName = (g: ExploreLoraGroupUi, i: number) => g.name.trim() || groupLabel(i);

export interface ExploreUi {
  /** LoRA の組。1 枚ごとに、組ごとに 1 つ選ぶ */
  loraGroups: ExploreLoraGroupUi[];
  /** 強さの候補（カンマ区切り） */
  strengths: string;
  /** 言葉の組（候補はカンマか改行で区切る） */
  words: { name: string; text: string }[];
  learn: boolean;
  /** 「朝 HH:MM になったら止める」 */
  useUntil: boolean;
  untilTime: string;
  cap: number;
}

export const DEFAULT_EXPLORE: ExploreUi = {
  loraGroups: [{ name: "", loras: [] }],
  strengths: "0.6, 0.8, 1.0",
  words: [{ name: "表情", text: "smile, serious, surprised" }],
  learn: true,
  useUntil: true,
  untilTime: "07:00",
  cap: 300,
};

const strings = (v: unknown): string[] => (Array.isArray(v) ? v.filter((x): x is string => typeof x === "string") : []);

/**
 * 覚えていた設定を読む。2026-11-19 より前の「候補の一覧」は A 組に、名前のない組の並び（名前の配列の配列）は
 * 名前のない組にする
 */
export function loadExploreUi(raw: string | null): ExploreUi {
  if (!raw) return DEFAULT_EXPLORE;
  const v = JSON.parse(raw) as Partial<Omit<ExploreUi, "loraGroups">> & { loraGroups?: unknown[]; loras?: string[]; loraMin?: number; loraMax?: number };
  const { loras, loraMin: _min, loraMax: _max, loraGroups, ...rest } = v;
  const raws: unknown[] = Array.isArray(loraGroups) && loraGroups.length > 0 ? loraGroups : Array.isArray(loras) ? [loras] : [[]];
  const groups = raws.map((g): ExploreLoraGroupUi => {
    if (Array.isArray(g)) return { name: "", loras: strings(g) };
    const o = (g ?? {}) as Partial<ExploreLoraGroupUi>;
    return { name: typeof o.name === "string" ? o.name : "", loras: strings(o.loras) };
  });
  return { ...DEFAULT_EXPLORE, ...rest, loraGroups: groups };
}

/**
 * 名前を付けた組を、保存した LoRA の組に足す（同じ名前があれば、ない LoRA だけを足す。消すことはしない）。
 * ほかの保存した組に入っている LoRA は足さない（1 つの LoRA は 1 つの組に。2026-11-20）。足さなかったものは skipped に [LoRA, 入っている組] で返す。
 * 変えたグループの数と、足したあとの一覧を返す
 */
export function mergeLoraGroups(saved: SavedLoraGroup[], groups: ExploreLoraGroupUi[]): { changed: number; list: SavedLoraGroup[]; skipped: [string, string][] } {
  let list = saved.map((g) => ({ name: g.name, loras: [...g.loras] }));
  let changed = 0;
  const skipped: [string, string][] = [];
  for (const g of groups) {
    const name = g.name.trim();
    if (!name || g.loras.length === 0) continue;
    const i = list.findIndex((x) => sameName(x.name, name));
    const owners = loraOwners(list, name);
    const have = new Set(i >= 0 ? list[i].loras.map(loraKey) : []);
    const add: string[] = [];
    for (const l of g.loras) {
      const k = loraKey(l);
      if (have.has(k)) continue;
      const by = owners.get(k);
      if (by) {
        skipped.push([l, by]);
        continue;
      }
      add.push(l);
      have.add(k);
    }
    if (add.length === 0) continue;
    list = i < 0 ? [...list, { name, loras: add }] : list.map((x, j) => (j === i ? { ...x, loras: [...x.loras, ...add] } : x));
    changed++;
  }
  return { changed, list, skipped };
}

/**
 * 保存した LoRA の組 name を、loras で置き換える（なければ足す）。ほかの保存した組に入っている LoRA は入れない
 * （前からこの組にも入っていたものは残す。1 つの LoRA は 1 つの組に。2026-11-20）。
 * 置き換えたあとの一覧と、入れたもの・入れなかったもの（[LoRA, 入っている組]）を返す。入れるものがなければ list は null
 */
export function overwriteLoraGroup(saved: SavedLoraGroup[], name: string, loras: string[]): { list: SavedLoraGroup[] | null; kept: string[]; skipped: [string, string][] } {
  const owners = loraOwners(saved, name);
  const before = new Set((saved.find((x) => sameName(x.name, name))?.loras ?? []).map(loraKey));
  const kept: string[] = [];
  const skipped: [string, string][] = [];
  for (const l of loras) {
    const by = owners.get(loraKey(l));
    if (by && !before.has(loraKey(l))) skipped.push([l, by]);
    else kept.push(l);
  }
  if (kept.length === 0) return { list: null, kept, skipped };
  const item = { name, loras: kept };
  const list = saved.some((x) => sameName(x.name, name)) ? saved.map((x) => (sameName(x.name, name) ? item : x)) : [...saved, item];
  return { list, kept, skipped };
}

/** 保存した組に足さなかった LoRA の知らせ（ほかの組に入っているもの） */
const skippedNote = (skipped: [string, string][]) =>
  `ほかの組に入っている ${skipped.length} 個（${takenText(skipped, 2)}）は、保存した組には足しませんでした（1 つの LoRA は 1 つの組に。この夜なべではそのまま使います）`;

/** 候補になっている LoRA の名前（すべての組） */
export const exploreLoraNames = (e: Explore): string[] => [...e.loraGroups.flatMap((g) => g.loras), ...e.loras].map((l) => l.name);

/** よく使う言葉の組（Danbooru のタグの書き方）。足したあとに直せる */
export const WORD_PRESETS: { name: string; text: string }[] = [
  { name: "表情", text: "smile, serious, surprised, blush, closed eyes, open mouth, smug, crying" },
  { name: "ポーズ", text: "standing, sitting, lying, kneeling, arms up, hand on hip, looking back, leaning forward" },
  { name: "構図", text: "upper body, cowboy shot, full body, close-up, from above, from below, from side, dutch angle" },
  { name: "視線", text: "looking at viewer, looking away, looking up, looking down, eyes closed" },
  { name: "場所", text: "classroom, bedroom, street, cafe, beach, forest, rooftop, train station" },
  { name: "時間と光", text: "daytime, sunset, night, golden hour, backlighting, rim light, soft lighting, neon lights" },
  { name: "天気", text: "sunny, cloudy, rain, snow, fog, cherry blossoms" },
  { name: "服装", text: "school uniform, casual clothes, dress, hoodie, swimsuit, kimono, suit, sportswear" },
  { name: "髪型", text: "long hair, short hair, ponytail, twintails, braid, bob cut, messy hair" },
  { name: "画風", text: "anime coloring, watercolor, flat color, thick outlines, painterly, cel shading" },
];

export const parseStrengths = (s: string): number[] =>
  [...new Set(s.split(/[,、\s]+/).map((x) => Number(x)).filter((x) => Number.isFinite(x) && x >= -2 && x <= 2).map((x) => Math.round(x * 100) / 100))];

export const parseOptions = (s: string): string[] => [...new Set(s.split(/[\n,、]+/).map((x) => x.trim()).filter(Boolean))];

/** 「HH:MM」の次に来る時刻（UNIX 秒）。過ぎていれば翌日 */
export function nextTime(hhmm: string, now = new Date()): number | null {
  const m = /^(\d{1,2}):(\d{2})$/.exec(hhmm.trim());
  if (!m) return null;
  const t = new Date(now);
  t.setHours(Number(m[1]), Number(m[2]), 0, 0);
  if (t.getTime() <= now.getTime()) t.setDate(t.getDate() + 1);
  return Math.floor(t.getTime() / 1000);
}

/** 言葉の組の名前を、ワイルドカードの名前にする（空白・カンマは使えないので _ に） */
export const wildcardName = (s: string): string =>
  s
    .trim()
    .replace(/[\s,、]+/g, "_")
    .replace(/^_+|_+$/g, "");

/**
 * 言葉の組をワイルドカードに足す（同じ名前があれば、ない候補だけを足す。消すことはしない）。
 * 足した組の数と、足したあとのワイルドカードの一覧を返す。
 */
export async function addGroupsToWildcards(groups: { name: string; text: string }[], known?: Wildcard[]): Promise<{ changed: number; list: Wildcard[] }> {
  let list = known ?? (await api.listWildcards());
  let changed = 0;
  for (const g of groups) {
    const name = wildcardName(g.name);
    const opts = parseOptions(g.text);
    if (!name || opts.length === 0) continue;
    const have = list.find((w) => w.name === name)?.items ?? [];
    const add = opts.filter((o) => !have.some((h) => h.trim().toLowerCase() === o.toLowerCase()));
    if (add.length === 0) continue;
    try {
      await api.saveWildcard(name, [...have, ...add]);
      changed++;
    } catch (e) {
      toast(`言葉の組「${g.name}」を見本の「組」に保存できませんでした: ${String(e)}`, "bad");
    }
  }
  if (changed > 0) list = await api.listWildcards().catch(() => list);
  return { changed, list };
}

/** 画面の値から依頼の形に（トリガー語は名前から引く） */
export function toExplore(v: ExploreUi, trigger: (name: string) => string | null): Explore {
  return {
    loraGroups: v.loraGroups
      .map((g, i) => ({ name: groupName(g, i), loras: g.loras.map((name) => ({ name, trigger: trigger(name) })) }))
      .filter((g) => g.loras.length > 0),
    loras: [],
    loraMin: 0,
    loraMax: 0,
    strengths: parseStrengths(v.strengths),
    words: v.words.map((w) => ({ name: w.name.trim(), options: parseOptions(w.text) })).filter((w) => w.name && w.options.length > 0),
    learn: v.learn,
    until: v.useUntil ? nextTime(v.untilTime) : null,
    cap: Math.max(1, Math.round(v.cap)),
  };
}

/** 組み合わせの数（LoRA の組ごとの数 × 強さ × 言葉の組ごとの数） */
export function comboCount(e: Explore): number {
  const s = Math.max(1, e.strengths.length);
  const lora = e.loraGroups.reduce((a, g) => a * g.loras.length * s, 1);
  return lora * e.words.reduce((a, w) => a * w.options.length, 1);
}

/** この数を超えたら、とても多いと知らせる */
export const COMBO_WARN = 10000;

export function ExplorePanel({
  value,
  onChange,
  options,
  learnedFrom,
  loraWords,
  onLoraWords,
  onLoraMenu,
  disabled = false,
}: {
  /** LoRA の「セットで入れる語」（カンマ区切り） */
  loraWords?: (name: string) => string;
  onLoraWords?: (name: string, words: string) => void;
  /** LoRA を探す一覧の右クリック（ジャンルを変えるメニュー） */
  onLoraMenu?: (name: string, e: MouseEvent) => void;
  value: ExploreUi;
  onChange: (v: ExploreUi) => void;
  options: PickerOption[];
  /** 学べる記録（★を付けた夜なべの枚数） */
  learnedFrom: number;
  disabled?: boolean;
}) {
  const set = (p: Partial<ExploreUi>) => onChange({ ...value, ...p });
  // ワイルドカード（見本の「組」の言葉の組と同じもの）。言葉の組として読み込める
  const [wildcardList, setWildcards] = useState<Wildcard[]>([]);
  const wildcards = wildcardList;
  /**
   * 言葉の組をワイルドカードに足す（同じ名前があれば、ない候補だけを足す。消すことはしない）。足した組の数を返す。
   * 組を足したとき・組の欄から離れたとき・この画面を開いたときに呼ぶ（前に足した組も、開いたときにまとめて登録される）
   */
  const syncWildcards = async (groups: { name: string; text: string }[], known?: Wildcard[]): Promise<number> => {
    const { changed, list } = await addGroupsToWildcards(groups, known ?? wildcards);
    if (changed > 0) setWildcards(list);
    return changed;
  };
  useEffect(() => {
    let alive = true;
    api
      .listWildcards()
      .then(async (list) => {
        if (!alive) return;
        setWildcards(list);
        // 前に夜なべで足した組も、ワイルドカードにまとめて登録する
        const n = await syncWildcards(value.words, list);
        if (alive && n > 0) toast(`言葉の組 ${n} 組を見本の「組」に保存しました`, "good");
      })
      .catch(() => setWildcards([]));
    return () => {
      alive = false;
    };
    // 開いたときに 1 回だけ
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, []);
  /** 組の欄から離れたら、その組をワイルドカードに足す */
  const syncOne = (i: number) => {
    const g = value.words[i];
    if (g) void syncWildcards([g]).then((n) => n > 0 && toast(`「${wildcardName(g.name)}」を見本の「組」に保存しました（本文に __名前__ と書いても使えます）`, "good"));
  };
  /** 組を足す。同じ名前の組があれば、候補を足し合わせる */
  const addGroups = (groups: { name: string; text: string }[]) => {
    let words = value.words.filter((w) => w.name.trim() || w.text.trim());
    for (const g of groups) {
      const i = words.findIndex((w) => w.name.trim() === g.name);
      if (i >= 0) {
        const merged = [...new Set([...parseOptions(words[i].text), ...parseOptions(g.text)])].join(", ");
        words = words.map((w, j) => (j === i ? { ...w, text: merged } : w));
      } else words = [...words, g];
    }
    set({ words });
    void syncWildcards(groups);
  };
  const presetMenu = (e: MouseEvent<HTMLButtonElement>) => {
    const r = e.currentTarget.getBoundingClientRect();
    const has = new Set(value.words.map((w) => w.name.trim()));
    const items: MenuItem[] = [
      ...WORD_PRESETS.map((p) => ({ label: `${p.name}（${parseOptions(p.text).length} 語）${has.has(p.name) ? "・足し合わせる" : ""}`, onSelect: () => addGroups([p]) })),
      "separator",
      { label: "よく使う組をまとめて足す", onSelect: () => addGroups(WORD_PRESETS.filter((p) => !has.has(p.name))) },
    ];
    openMenuAt(r.left, r.bottom + 4, items, e.currentTarget);
  };
  const wildcardMenu = async (e: MouseEvent<HTMLButtonElement>) => {
    const el = e.currentTarget;
    const r = el.getBoundingClientRect();
    // 開くたびに読み直す（見本の「組」・ワイルドカードで作ったものを、すぐ使えるように）
    const wildcards = await api.listWildcards().catch(() => wildcardList);
    setWildcards(wildcards);
    const items: MenuItem[] =
      wildcards.length === 0
        ? [{ label: "言葉の組がありません（窯出しの見本の「組」で作れます）", onSelect: () => {}, disabled: true }]
        : wildcards.map((w) => ({ label: `${w.name}（${w.items.length} 語）`, onSelect: () => addGroups([{ name: w.name, text: w.items.join("\n") }]) }));
    openMenuAt(r.left, r.bottom + 4, items, el);
  };
  const setGroups = (loraGroups: ExploreLoraGroupUi[]) => set({ loraGroups: loraGroups.length ? loraGroups : [{ name: "", loras: [] }] });
  const removeAt = (gi: number, i: number) => setGroups(value.loraGroups.map((g, j) => (j === gi ? { ...g, loras: g.loras.filter((_, k) => k !== i) } : g)));
  const moveTo = (gi: number, i: number, to: number) => {
    const name = value.loraGroups[gi].loras[i];
    const next = value.loraGroups.map((g, j) => (j === gi ? { ...g, loras: g.loras.filter((_, k) => k !== i) } : g));
    if (to >= next.length) next.push({ name: "", loras: [name] });
    else next[to] = { ...next[to], loras: [...next[to].loras, name] };
    setGroups(next);
  };
  const used = new Set(value.loraGroups.flatMap((g) => g.loras));

  // ---- 保存した LoRA の組（「絵柄」「キャラ」「ポーズ」など。設定に入れ、ほかの夜なべでも読み込める） ----
  const [savedList, setSaved] = useState<SavedLoraGroup[]>([]);
  const saved = savedList;
  useEffect(() => {
    api
      .getLoraGroups()
      .then(setSaved)
      .catch(() => setSaved([]));
  }, []);
  // ほかの組に入っていて保存した組に足さなかった LoRA は、同じものを 1 度だけ知らせる（名前の欄から離れるたびに出さないように）
  const toldSkipped = useRef("");
  /**
   * 名前を付けた組を、保存したグループに足す（ない LoRA だけを足す。消すことはしない）。新しく作ったグループは知らせる。
   * ほかの保存した組に入っている LoRA は足さずに知らせる（この夜なべではそのまま使う。1 つの LoRA は 1 つの組に。2026-11-20）
   */
  const saveNamed = async (groups: ExploreLoraGroupUi[]) => {
    const named = groups.filter((g) => g.name.trim() && g.loras.length > 0);
    if (named.length === 0) return;
    try {
      const fresh = await api.getLoraGroups();
      const { changed, list, skipped } = mergeLoraGroups(fresh, named);
      const skipKey = skipped
        .map(([l, by]) => `${loraKey(l)}>${by}`)
        .sort()
        .join("|");
      const tellSkip = skipped.length > 0 && skipKey !== toldSkipped.current;
      if (tellSkip) toldSkipped.current = skipKey;
      const notes: string[] = [];
      if (changed > 0) {
        const created = named.filter((g) => !fresh.some((x) => sameName(x.name, g.name)) && list.some((x) => sameName(x.name, g.name))).map((g) => g.name.trim());
        setSaved(await api.setLoraGroups(list));
        if (created.length > 0) notes.push(`LoRA の組「${created.join("」「")}」を保存しました。ほかの夜なべでも「LoRA の組から」で読み込めます`);
      } else {
        setSaved(fresh);
      }
      if (tellSkip) notes.push(skippedNote(skipped));
      if (notes.length > 0) toast(notes.join("。"), tellSkip ? "warn" : "good");
    } catch (err) {
      toast(`LoRA の組を保存できませんでした: ${String(err)}`, "bad");
    }
  };
  /** 組に LoRA を足す（ほかの組にあるものは足さない）。名前を付けた組なら、保存したグループにも足す */
  const addTo = (gi: number, names: string[]) => {
    const fresh = [...new Set(names)].filter((x) => x && !used.has(x));
    if (fresh.length === 0) return;
    const next = value.loraGroups.map((g, j) => (j === gi ? { ...g, loras: [...g.loras, ...fresh] } : g));
    setGroups(next);
    void saveNamed([next[gi]]);
    if (fresh.length > 1) toast(`${groupName(next[gi], gi)}に ${fresh.length} 個を足しました`, "good");
  };
  /** 保存したグループを組に読み込む。同じ名前の組があれば足し合わせ、なければ空の組か新しい組に入れる */
  const loadSaved = (sg: SavedLoraGroup) => {
    // ComfyUI にあるものだけを足す（素材の画面で OFF にしたものを入れると、夜なべがその LoRA を飛ばすため）。
    // ComfyUI の一覧を読めていないときは確かめない
    const avail = new Map(options.map((o) => [loraKey(o.value), o]));
    const found = options.length > 0 ? sg.loras.map((l) => avail.get(loraKey(l))).filter((x): x is PickerOption => !!x) : [];
    // 今のモデルと系統が違う LoRA（Anima のモデルに Illustrious の LoRA など）は足さない。系統が分からないものは足す（2026-11-19）
    const present = options.length > 0 ? found.filter((o) => o.fit !== "bad").map((o) => o.value) : sg.loras;
    const otherFamily = found.filter((o) => o.fit === "bad").length;
    const missing = sg.loras.length - found.length;
    let groups = value.loraGroups;
    let i = groups.findIndex((g) => sameName(g.name, sg.name));
    if (i < 0) {
      const empty = groups.findIndex((g) => !g.name.trim() && g.loras.length === 0);
      if (empty >= 0) {
        groups = groups.map((g, j) => (j === empty ? { name: sg.name, loras: [] } : g));
        i = empty;
      } else {
        groups = [...groups, { name: sg.name, loras: [] }];
        i = groups.length - 1;
      }
    }
    const taken = new Set(groups.flatMap((g, j) => (j === i ? [] : g.loras)).map(loraKey));
    const own = new Set(groups[i].loras.map(loraKey));
    const add = present.filter((l) => !own.has(loraKey(l)) && !taken.has(loraKey(l)));
    const elsewhere = present.filter((l) => taken.has(loraKey(l))).length;
    setGroups(groups.map((g, j) => (j === i ? { ...g, loras: [...g.loras, ...add] } : g)));
    const notes = [otherFamily > 0 && `${otherFamily} 個は今のモデルと系統が違うので足しませんでした`, missing > 0 && `${missing} 個は ComfyUI にないので（素材の画面で OFF にしたなど）足しませんでした`, elsewhere > 0 && `${elsewhere} 個はほかの組にあるので足しませんでした`].filter(Boolean);
    toast(`「${sg.name}」から ${add.length} 個を足しました${notes.length > 0 ? `。${notes.join("。")}` : ""}`, notes.length > 0 ? "warn" : "good");
  };
  /** 保存したグループを、組の今の中身で置き換える（外した LoRA も保存したほうから消える。ほかの組に入っている LoRA は入れない） */
  const overwriteSaved = async (g: ExploreLoraGroupUi) => {
    const name = g.name.trim();
    if (!name) return;
    try {
      const fresh = await api.getLoraGroups();
      const { list, kept, skipped } = overwriteLoraGroup(fresh, name, g.loras);
      if (!list) {
        toast(`「${name}」の LoRA は、どれもほかの組に入っているので保存できません（${takenText(skipped, 2)}。1 つの LoRA は 1 つの組にだけ入れられます）`, "warn");
        return;
      }
      setSaved(await api.setLoraGroups(list));
      toast(`LoRA の組「${name}」を今の ${kept.length} 個で保存しました${skipped.length > 0 ? `。${skippedNote(skipped)}` : ""}`, skipped.length > 0 ? "warn" : "good");
    } catch (err) {
      toast(`LoRA の組を保存できませんでした: ${String(err)}`, "bad");
    }
  };
  const removeSaved = async (name: string) => {
    const ok = await ask({ title: `LoRA の組「${name}」を消しますか？`, message: "保存したグループだけを消します。今の夜なべの組と、LoRA のファイルはそのままです。", ok: "消す", danger: true });
    if (!ok) return;
    try {
      const fresh = await api.getLoraGroups();
      setSaved(await api.setLoraGroups(fresh.filter((x) => !sameName(x.name, name))));
      toast(`LoRA の組「${name}」を消しました`, "good");
    } catch (err) {
      toast(`LoRA の組を消せませんでした: ${String(err)}`, "bad");
    }
  };
  const savedMenu = async (ev: MouseEvent<HTMLButtonElement>) => {
    const el = ev.currentTarget;
    const r = el.getBoundingClientRect();
    // 開くたびに読み直す（見本の「組」で作ったものを、焼成の画面を開いたままでもすぐ使えるように）
    const saved = await api.getLoraGroups().catch(() => savedList);
    setSaved(saved);
    // LoRA のジャンル（絵柄・キャラなど。焼き方と同じ）ごとの LoRA。このモデルに合わないものは入れない
    const byGenre = new Map<string, string[]>();
    for (const o of options) if (o.genre && o.fit !== "bad") byGenre.set(o.genre, [...(byGenre.get(o.genre) ?? []), o.value]);
    const genres = [...byGenre.entries()].sort((a, b) => compareGenres(a[0], b[0]));
    const items: MenuItem[] = [
      ...(saved.length === 0
        ? [{ label: "保存したグループはまだありません（組に名前を付けると保存します）", onSelect: () => {}, disabled: true }]
        : saved.map((g) => ({
            label: `${g.name}（${g.loras.length} 個）${value.loraGroups.some((x) => sameName(x.name, g.name)) ? "・足し合わせる" : ""}`,
            onSelect: () => loadSaved(g),
          }))),
      ...(genres.length > 0
        ? [
            "separator" as const,
            ...genres.map(([g, list]) => ({
              label: `ジャンル「${g}」の ${list.length} 個${value.loraGroups.some((x) => sameName(x.name, g)) ? "・足し合わせる" : ""}`,
              onSelect: () => loadSaved({ name: g, loras: list }),
            })),
          ]
        : []),
      // 読み込むためのメニューなので、消すものは並べない（押し間違えないように。消すのは見本の「組」で。2026-11-19）
      ...(saved.length > 0 ? ["separator" as const, { label: "組を直す・消すのは、窯出しの見本の「組」で", onSelect: () => {}, disabled: true }] : []),
    ];
    openMenuAt(r.left, r.bottom + 4, items, el);
  };
  /** 組の操作（右クリック・「⋯」） */
  const groupMenu = (gi: number): MenuItem[] => {
    const g = value.loraGroups[gi];
    const name = g.name.trim();
    const isSaved = !!name && saved.some((x) => sameName(x.name, name));
    return [
      {
        label: name ? `LoRA の組「${name}」に今の中身を保存（上書き）` : "名前を付けると、LoRA の組に保存できます",
        onSelect: () => void overwriteSaved(g),
        disabled: !name || g.loras.length === 0,
      },
      ...(isSaved ? [{ label: `保存した「${name}」を消す…`, onSelect: () => void removeSaved(name), danger: true }] : []),
      "separator" as const,
      { label: "この組を消す", onSelect: () => setGroups(value.loraGroups.filter((_, j) => j !== gi)), danger: true, disabled: value.loraGroups.length <= 1 },
    ];
  };
  const n = used.size;
  const e = toExplore(value, () => null);
  const total = comboCount(e);
  const lorasPart = e.loraGroups.map((g) => g.loras.length * Math.max(1, e.strengths.length));
  const wordsPart = e.words.map((w) => w.options.length);
  const formula = [...lorasPart, ...wordsPart].join(" × ");
  const over = total > e.cap;
  const huge = total > COMBO_WARN;
  const until = e.until ? new Date(e.until * 1000) : null;
  return (
    <div className="rot-box explore-box" role="group" aria-label="夜なべの設定">
      <div className="explore-sec">
        <span className="field-label">LoRA の組（1 枚ごとに、組ごとに 1 つ選ぶ。絵柄 5 個・キャラ 10 個なら 5 × 10 通り）</span>
        {value.loraGroups.map((g, gi) => (
          <div key={gi} className="explore-group" role="group" aria-label={groupName(g, gi)}>
            <div
              className="explore-group-head"
              onContextMenu={(ev) => {
                if (onTextField(ev) || disabled) return;
                openMenu(ev, groupMenu(gi));
              }}
            >
              <input
                className="input explore-group-name"
                value={g.name}
                placeholder={`${groupLabel(gi)}（名前: 絵柄など）`}
                aria-label={`${groupName(g, gi)}の名前`}
                title="組の名前（絵柄・キャラ・ポーズなど）。名前を付けると、LoRA の組として保存します"
                disabled={disabled}
                onChange={(ev) => setGroups(value.loraGroups.map((x, j) => (j === gi ? { ...x, name: ev.target.value } : x)))}
                onBlur={() => void saveNamed([g])}
              />
              <span className="muted">{g.loras.length} 個</span>
              <button
                type="button"
                className="icon-btn small"
                aria-label={`${groupName(g, gi)}の操作`}
                aria-haspopup="menu"
                title="グループに保存・消す"
                disabled={disabled}
                onClick={(ev) => {
                  const r = ev.currentTarget.getBoundingClientRect();
                  openMenuAt(r.left, r.bottom + 4, groupMenu(gi), ev.currentTarget);
                }}
              >
                ⋯
              </button>
              {value.loraGroups.length > 1 && (
                <button type="button" className="icon-btn small" aria-label={`${groupName(g, gi)}を消す`} title="この組を消す" disabled={disabled} onClick={() => setGroups(value.loraGroups.filter((_, j) => j !== gi))}>
                  ×
                </button>
              )}
            </div>
            {g.loras.length > 0 && (
              <ul className="rot-list">
                {g.loras.map((name, i) => (
                  <li
                    key={name}
                    className="rot-row"
                    onContextMenu={(ev) => {
                      if (onTextField(ev) || disabled) return;
                      openMenu(ev, [
                        ...value.loraGroups
                          .map((_, k) => k)
                          .filter((k) => k !== gi)
                          .map((k) => ({ label: `${groupName(value.loraGroups[k], k)}へ移す`, onSelect: () => moveTo(gi, i, k) })),
                        { label: "新しい組へ移す", onSelect: () => moveTo(gi, i, value.loraGroups.length) },
                        "separator" as const,
                        { label: "候補から外す", onSelect: () => removeAt(gi, i), danger: true },
                      ]);
                    }}
                  >
                    <span className="rot-no" aria-hidden="true">
                      {i + 1}
                    </span>
                    <span className="rot-name" title={name}>
                      {name.split(/[\\/]/).pop()?.replace(/\.safetensors$/i, "")}
                    </span>
                    {loraWords && onLoraWords && <LoraWordsInput name={name} value={loraWords(name)} onSave={(t) => onLoraWords(name, t)} disabled={disabled} compact />}
                    <button type="button" className="icon-btn small" aria-label={`${name} を外す`} title="外す" disabled={disabled} onClick={() => removeAt(gi, i)}>
                      ×
                    </button>
                  </li>
                ))}
              </ul>
            )}
            <ModelPicker
              id={`explore-add-${gi}`}
              value=""
              ariaLabel={`${groupName(g, gi)}に LoRA を足す`}
              placeholder={g.loras.length > 0 ? `${groupName(g, gi)}にさらに足す…` : `${groupName(g, gi)}に LoRA を足す…（Civitai の名前でも探せます）`}
              disabled={disabled}
              onPick={(name) => addTo(gi, [name])}
              onPickMany={(names) => addTo(gi, names)}
              keepOpen
              options={options.filter((o) => !used.has(o.value))}
              onRowMenu={onLoraMenu}
            />
          </div>
        ))}
        <div className="row-actions explore-lora-foot">
          <button type="button" className="btn small" disabled={disabled} onClick={() => setGroups([...value.loraGroups, { name: "", loras: [] }])}>
            LoRA の組を足す
          </button>
          <button type="button" className="btn small" disabled={disabled} onClick={(e) => void savedMenu(e)} aria-haspopup="menu">
            LoRA の組から ▾
          </button>
          <label htmlFor="explore-str">強さの候補</label>
          <input id="explore-str" className="input explore-str" value={value.strengths} disabled={disabled} onChange={(ev) => set({ strengths: ev.target.value })} placeholder="0.6, 0.8, 1.0" />
        </div>
        <span className="muted rot-note">
          組に名前（絵柄・キャラ・ポーズなど）を付けると、LoRA の組として保存し、ほかの夜なべでも「LoRA の組から」で読み込めます（1 つの LoRA は 1 つの組にだけ入れるので、ほかの組に入っている LoRA は保存した組には足しません。この夜なべではそのまま使います）。LoRA のジャンル（絵柄・キャラなど）ごとにも読み込めます。LoRA を探す欄は Civitai の名前（作品名など）やジャンルでも絞り込め、見つかったものをまとめて足せます。
          {n === 0 ? " LoRA を足さなければ、言葉だけを変えて焼きます。" : ""}
        </span>
      </div>

      <div className="explore-sec">
        <span className="field-label">言葉の組（組ごとに 1 つ選んで本文に入れる）</span>
        {value.words.map((w, i) => (
          <div key={i} className="explore-word">
            <input
              className="input explore-word-name"
              aria-label={`${i + 1} つ目の組の名前`}
              value={w.name}
              disabled={disabled}
              onChange={(ev) => set({ words: value.words.map((x, j) => (j === i ? { ...x, name: ev.target.value } : x)) })}
              onBlur={() => syncOne(i)}
              placeholder="組の名前（例: 表情）"
            />
            <textarea
              className="textarea explore-word-text"
              rows={2}
              aria-label={`${w.name || `${i + 1} つ目の組`}の候補`}
              value={w.text}
              disabled={disabled}
              onChange={(ev) => set({ words: value.words.map((x, j) => (j === i ? { ...x, text: ev.target.value } : x)) })}
              onBlur={() => syncOne(i)}
              placeholder="候補をカンマか改行で（例: smile, serious, twintails + ahoge）"
            />
            <button type="button" className="icon-btn small" aria-label={`${w.name || "この組"}を消す`} title="この組を消す" disabled={disabled} onClick={() => set({ words: value.words.filter((_, j) => j !== i) })}>
              ×
            </button>
          </div>
        ))}
        <div className="row-actions">
          <button type="button" className="btn small" disabled={disabled} onClick={() => set({ words: [...value.words, { name: "", text: "" }] })}>
            空の組を足す
          </button>
          <button type="button" className="btn small" disabled={disabled} onClick={presetMenu} aria-haspopup="menu">
            よく使う組から ▾
          </button>
          <button type="button" className="btn small" disabled={disabled} onClick={(e) => void wildcardMenu(e)} aria-haspopup="menu">
            言葉の組から ▾
          </button>
          <span className="muted rot-note">本文に {"{組の名前}"} と書くとそこに、なければ本文の最後に入れます。twintails + ahoge のように + でつなぐと、その候補を選んだとき一緒に入れます。組は窯出しの見本の「組」の言葉の組（ワイルドカード）にも自動で足します（本文に __組の名前__ と書いても使えます）。</span>
        </div>
      </div>

      <div className="explore-sec">
        <span className="field-label">いつまで焼くか</span>
        <div className="explore-until">
          <label className="check-line">
            <input type="checkbox" checked={value.useUntil} disabled={disabled} onChange={(ev) => set({ useUntil: ev.target.checked })} />
            この時刻になったら止める
          </label>
          <label htmlFor="explore-time" className="visually-hidden">
            止める時刻
          </label>
          <input id="explore-time" className="input explore-time" type="time" value={value.untilTime} disabled={disabled || !value.useUntil} onChange={(ev) => set({ untilTime: ev.target.value })} />
          <label htmlFor="explore-cap">多くても</label>
          <input id="explore-cap" className="input explore-cap" type="number" min={1} max={100000} value={value.cap} disabled={disabled} onChange={(ev) => set({ cap: Math.max(1, Math.round(Number(ev.target.value) || 1)) })} />
          <span>枚</span>
        </div>
        <label className="check-line">
          <input type="checkbox" checked={value.learn} disabled={disabled} onChange={(ev) => set({ learn: ev.target.checked })} />
          前の夜なべの★から、良かったものを多めに試す（{learnedFrom > 0 ? `★を付けた ${learnedFrom} 枚から` : "まだ記録がありません。今回はまんべんなく試します"}）
        </label>
      </div>

      {(over || huge) && (n > 0 || e.words.length > 0) && (
        <p className={`explore-warn${huge ? " strong" : ""}`} role="status">
          ⚠ 組み合わせが {total.toLocaleString()} 通りあります（{formula}）。
          {over ? `多くても ${e.cap.toLocaleString()} 枚なので、すべては試せません（${Math.max(0.1, Math.round((e.cap / total) * 1000) / 10)}% ほど）。` : ""}
          {huge ? "多すぎると、1 つの組み合わせを試す回数が少なく、良し悪しが分かりにくくなります。組や候補を減らすのがおすすめです。" : "「良かったものを多めに試す」なら、★の付いたものに寄せていきます。"}
        </p>
      )}
      <span className="muted rot-note">
        組み合わせは {total.toLocaleString()} 通り{lorasPart.length + wordsPart.length > 1 ? `（${formula}）` : ""}。1 枚ごとに選び、使った組み合わせを画像に残します（ひび割れも数えて、多くても {e.cap} 枚
        {until ? `・${until.getMonth() + 1}/${until.getDate()} ${value.untilTime} まで` : ""}）。朝は窯出しの「夜なべ」で★を付けると、良かった LoRA・強さ・言葉が分かります。
        {n === 0 && e.words.length === 0 ? " 試すものがありません。LoRA か言葉の組を足してください。" : ""}
      </span>
    </div>
  );
}
