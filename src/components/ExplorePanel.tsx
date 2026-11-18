// 夜なべの設定（焼成の画面の「焼き方」の LoRA の下）。寝ている間に、LoRA・強さ・言葉の組み合わせを 1 枚ごとに変えて焼く。
// 朝に窯出しの「夜なべ」で★を付けると、良い組み合わせが分かり、次の夜なべで良いものを多めに試せる。
// 実際に選ぶのは kiln-core の explore.rs（焼成のループ runner.rs から 1 枚ごとに呼ぶ）。
import { useEffect, useState, type MouseEvent } from "react";
import { ModelPicker, type PickerOption } from "./ModelPicker";
import { openMenu, openMenuAt, type MenuItem } from "./Overlay";
import { onTextField } from "./appMenu";
import { api, type Explore, type Wildcard } from "../lib/api";

export interface ExploreUi {
  loras: string[];
  loraMin: number;
  loraMax: number;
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
  loras: [],
  loraMin: 1,
  loraMax: 1,
  strengths: "0.6, 0.8, 1.0",
  words: [{ name: "表情", text: "smile, serious, surprised" }],
  learn: true,
  useUntil: true,
  untilTime: "07:00",
  cap: 300,
};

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

/** 画面の値から依頼の形に（トリガー語は名前から引く） */
export function toExplore(v: ExploreUi, trigger: (name: string) => string | null): Explore {
  const n = v.loras.length;
  const lo = Math.max(0, Math.min(v.loraMin, n));
  return {
    loras: v.loras.map((name) => ({ name, trigger: trigger(name) })),
    loraMin: lo,
    loraMax: Math.max(lo, Math.min(v.loraMax, n)),
    strengths: parseStrengths(v.strengths),
    words: v.words.map((w) => ({ name: w.name.trim(), options: parseOptions(w.text) })).filter((w) => w.name && w.options.length > 0),
    learn: v.learn,
    until: v.useUntil ? nextTime(v.untilTime) : null,
    cap: Math.max(1, Math.round(v.cap)),
  };
}

const choose = (n: number, k: number) => {
  let r = 1;
  for (let i = 0; i < k; i++) r = (r * (n - i)) / (i + 1);
  return Math.round(r);
};

/** 組み合わせの数（LoRA の選び方 × 強さ × 言葉） */
export function comboCount(e: Explore): number {
  const s = Math.max(1, e.strengths.length);
  let lora = 0;
  for (let k = e.loraMin; k <= e.loraMax; k++) lora += choose(e.loras.length, k) * s ** k;
  return Math.max(1, lora) * e.words.reduce((a, w) => a * w.options.length, 1);
}

export function ExplorePanel({
  value,
  onChange,
  options,
  learnedFrom,
  disabled = false,
}: {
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
  useEffect(() => {
    api
      .listWildcards()
      .then(setWildcards)
      .catch(() => setWildcards([]));
  }, []);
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
  const n = value.loras.length;
  const e = toExplore(value, () => null);
  const total = comboCount(e);
  const until = e.until ? new Date(e.until * 1000) : null;
  return (
    <div className="rot-box explore-box" role="group" aria-label="夜なべの設定">
      <div className="explore-sec">
        <span className="field-label">LoRA の候補（1 枚ごとに選ぶ）</span>
        {n > 0 && (
          <ul className="rot-list">
            {value.loras.map((name, i) => (
              <li
                key={name}
                className="rot-row"
                onContextMenu={(ev) => {
                  if (onTextField(ev) || disabled) return;
                  openMenu(ev, [{ label: "候補から外す", onSelect: () => set({ loras: value.loras.filter((_, j) => j !== i) }), danger: true }]);
                }}
              >
                <span className="rot-no" aria-hidden="true">
                  {i + 1}
                </span>
                <span className="rot-name" title={name}>
                  {name.split(/[\\/]/).pop()?.replace(/\.safetensors$/i, "")}
                </span>
                <button type="button" className="icon-btn small" aria-label={`${name} を外す`} title="外す" disabled={disabled} onClick={() => set({ loras: value.loras.filter((_, j) => j !== i) })}>
                  ×
                </button>
              </li>
            ))}
          </ul>
        )}
        <ModelPicker
          id="explore-add"
          value=""
          ariaLabel="夜なべで試す LoRA を足す"
          placeholder={n > 0 ? "試す LoRA をさらに足す…" : "試す LoRA を足す…（足さなければ言葉だけを変えます）"}
          disabled={disabled}
          onPick={(name) => name && !value.loras.includes(name) && set({ loras: [...value.loras, name] })}
          options={options.filter((o) => !value.loras.includes(o.value))}
        />
        <div className="rot-grid">
          <div className="field">
            <label htmlFor="explore-min">1 枚に使う数（少なくとも）</label>
            <input id="explore-min" className="input" type="number" min={0} max={Math.max(0, n)} value={value.loraMin} disabled={disabled} onChange={(ev) => set({ loraMin: Math.max(0, Math.round(Number(ev.target.value) || 0)) })} />
          </div>
          <div className="field">
            <label htmlFor="explore-max">（多くても）</label>
            <input id="explore-max" className="input" type="number" min={0} max={Math.max(0, n)} value={value.loraMax} disabled={disabled} onChange={(ev) => set({ loraMax: Math.max(0, Math.round(Number(ev.target.value) || 0)) })} />
          </div>
          <div className="field">
            <label htmlFor="explore-str">強さの候補</label>
            <input id="explore-str" className="input" value={value.strengths} disabled={disabled} onChange={(ev) => set({ strengths: ev.target.value })} placeholder="0.6, 0.8, 1.0" />
          </div>
        </div>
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
              placeholder="組の名前（例: 表情）"
            />
            <textarea
              className="textarea explore-word-text"
              rows={2}
              aria-label={`${w.name || `${i + 1} つ目の組`}の候補`}
              value={w.text}
              disabled={disabled}
              onChange={(ev) => set({ words: value.words.map((x, j) => (j === i ? { ...x, text: ev.target.value } : x)) })}
              placeholder="候補をカンマか改行で（例: smile, serious, surprised）"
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
          <span className="muted rot-note">本文に {"{組の名前}"} と書くとそこに、なければ本文の最後に入れます。</span>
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

      <span className="muted rot-note">
        組み合わせは {total.toLocaleString()} 通り。1 枚ごとに選び、使った組み合わせを画像に残します（ひび割れも数えて、多くても {e.cap} 枚
        {until ? `・${until.getMonth() + 1}/${until.getDate()} ${value.untilTime} まで` : ""}）。朝は窯出しの「夜なべ」で★を付けると、良かった LoRA・強さ・言葉が分かります。
        {e.loraMin > n || (n === 0 && e.words.length === 0) ? " 試すものがありません。LoRA か言葉の組を足してください。" : ""}
      </span>
    </div>
  );
}
