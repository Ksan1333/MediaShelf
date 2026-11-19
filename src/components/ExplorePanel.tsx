// 夜なべの設定（焼成の画面で、下の帯の「夜なべ」を選んだときに出るカード）。寝ている間に、LoRA・強さ・言葉の組み合わせを 1 枚ごとに変えて焼く。
// 朝に窯出しの「夜なべ」で★を付けると、良い組み合わせが分かり、次の夜なべで良いものを多めに試せる。
// 実際に選ぶのは kiln-core の explore.rs（焼成のループ runner.rs から 1 枚ごとに呼ぶ）。
import { useEffect, useState, type MouseEvent } from "react";
import { ModelPicker, type PickerOption } from "./ModelPicker";
import { openMenu, openMenuAt, toast, type MenuItem } from "./Overlay";
import { onTextField } from "./appMenu";
import { LoraWordsInput } from "./LoraWords";
import { api, type Explore, type Wildcard } from "../lib/api";

/** 組の呼び名（A 組・B 組…） */
export const groupLabel = (i: number) => `${String.fromCharCode(65 + (i % 26))}${i >= 26 ? Math.floor(i / 26) + 1 : ""} 組`;

export interface ExploreUi {
  /** LoRA の組（名前のリスト）。1 枚ごとに、組ごとに 1 つ選ぶ */
  loraGroups: string[][];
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
  loraGroups: [[]],
  strengths: "0.6, 0.8, 1.0",
  words: [{ name: "表情", text: "smile, serious, surprised" }],
  learn: true,
  useUntil: true,
  untilTime: "07:00",
  cap: 300,
};

/** 覚えていた設定を読む（2026-11-19 より前の「候補の一覧」は A 組にする） */
export function loadExploreUi(raw: string | null): ExploreUi {
  if (!raw) return DEFAULT_EXPLORE;
  const v = JSON.parse(raw) as Partial<ExploreUi> & { loras?: string[]; loraMin?: number; loraMax?: number };
  const { loras, loraMin: _min, loraMax: _max, ...rest } = v;
  const groups = Array.isArray(v.loraGroups) && v.loraGroups.length > 0 ? v.loraGroups : Array.isArray(loras) ? [loras] : [[]];
  return { ...DEFAULT_EXPLORE, ...rest, loraGroups: groups };
}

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
      toast(`言葉の組「${g.name}」をワイルドカードに足せませんでした: ${String(e)}`, "bad");
    }
  }
  if (changed > 0) list = await api.listWildcards().catch(() => list);
  return { changed, list };
}

/** 画面の値から依頼の形に（トリガー語は名前から引く） */
export function toExplore(v: ExploreUi, trigger: (name: string) => string | null): Explore {
  return {
    loraGroups: v.loraGroups
      .map((g, i) => ({ name: groupLabel(i), loras: g.map((name) => ({ name, trigger: trigger(name) })) }))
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
  disabled = false,
}: {
  /** LoRA の「セットで入れる語」（カンマ区切り） */
  loraWords?: (name: string) => string;
  onLoraWords?: (name: string, words: string) => void;
  value: ExploreUi;
  onChange: (v: ExploreUi) => void;
  options: PickerOption[];
  /** 学べる記録（★を付けた夜なべの枚数） */
  learnedFrom: number;
  disabled?: boolean;
}) {
  const set = (p: Partial<ExploreUi>) => onChange({ ...value, ...p });
  // ワイルドカード（窯出しの「ワイルドカード」で作ったもの）。言葉の組として読み込める
  const [wildcards, setWildcards] = useState<Wildcard[]>([]);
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
        if (alive && n > 0) toast(`言葉の組 ${n} 組をワイルドカードに登録しました`, "good");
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
    if (g) void syncWildcards([g]).then((n) => n > 0 && toast(`「${wildcardName(g.name)}」をワイルドカードに足しました`, "good"));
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
  const wildcardMenu = (e: MouseEvent<HTMLButtonElement>) => {
    const r = e.currentTarget.getBoundingClientRect();
    const items: MenuItem[] =
      wildcards.length === 0
        ? [{ label: "ワイルドカードがありません（窯出しの「ワイルドカード」で作れます）", onSelect: () => {}, disabled: true }]
        : wildcards.map((w) => ({ label: `${w.name}（${w.items.length} 語）`, onSelect: () => addGroups([{ name: w.name, text: w.items.join("\n") }]) }));
    openMenuAt(r.left, r.bottom + 4, items, e.currentTarget);
  };
  const setGroups = (loraGroups: string[][]) => set({ loraGroups: loraGroups.length ? loraGroups : [[]] });
  const removeAt = (gi: number, i: number) => setGroups(value.loraGroups.map((g, j) => (j === gi ? g.filter((_, k) => k !== i) : g)));
  const moveTo = (gi: number, i: number, to: number) => {
    const name = value.loraGroups[gi][i];
    const next = value.loraGroups.map((g, j) => (j === gi ? g.filter((_, k) => k !== i) : g));
    if (to >= next.length) next.push([name]);
    else next[to] = [...next[to], name];
    setGroups(next);
  };
  const used = new Set(value.loraGroups.flat());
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
        <span className="field-label">LoRA の組（1 枚ごとに、組ごとに 1 つ選ぶ。A 組 5 個・B 組 10 個なら 5 × 10 通り）</span>
        {value.loraGroups.map((g, gi) => (
          <div key={gi} className="explore-group" role="group" aria-label={groupLabel(gi)}>
            <div className="explore-group-head">
              <strong>{groupLabel(gi)}</strong>
              <span className="muted">{g.length} 個</span>
              {value.loraGroups.length > 1 && (
                <button type="button" className="icon-btn small" aria-label={`${groupLabel(gi)}を消す`} title="この組を消す" disabled={disabled} onClick={() => setGroups(value.loraGroups.filter((_, j) => j !== gi))}>
                  ×
                </button>
              )}
            </div>
            {g.length > 0 && (
              <ul className="rot-list">
                {g.map((name, i) => (
                  <li
                    key={name}
                    className="rot-row"
                    onContextMenu={(ev) => {
                      if (onTextField(ev) || disabled) return;
                      openMenu(ev, [
                        ...value.loraGroups
                          .map((_, k) => k)
                          .filter((k) => k !== gi)
                          .map((k) => ({ label: `${groupLabel(k)}へ移す`, onSelect: () => moveTo(gi, i, k) })),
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
              ariaLabel={`${groupLabel(gi)}に LoRA を足す`}
              placeholder={g.length > 0 ? `${groupLabel(gi)}にさらに足す…` : `${groupLabel(gi)}に LoRA を足す…`}
              disabled={disabled}
              onPick={(name) => name && !used.has(name) && setGroups(value.loraGroups.map((x, j) => (j === gi ? [...x, name] : x)))}
              options={options.filter((o) => !used.has(o.value))}
            />
          </div>
        ))}
        <div className="row-actions explore-lora-foot">
          <button type="button" className="btn small" disabled={disabled} onClick={() => setGroups([...value.loraGroups, []])}>
            LoRA の組を足す
          </button>
          <label htmlFor="explore-str">強さの候補</label>
          <input id="explore-str" className="input explore-str" value={value.strengths} disabled={disabled} onChange={(ev) => set({ strengths: ev.target.value })} placeholder="0.6, 0.8, 1.0" />
        </div>
        {n === 0 && <span className="muted rot-note">LoRA を足さなければ、言葉だけを変えて焼きます。</span>}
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
          <button type="button" className="btn small" disabled={disabled} onClick={wildcardMenu} aria-haspopup="menu">
            ワイルドカードから ▾
          </button>
          <span className="muted rot-note">本文に {"{組の名前}"} と書くとそこに、なければ本文の最後に入れます。twintails + ahoge のように + でつなぐと、その候補を選んだとき一緒に入れます。組は窯出しの「ワイルドカード」にも自動で足します（本文に __組の名前__ と書いても使えます）。</span>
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
