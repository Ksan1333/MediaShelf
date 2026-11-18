// 焼いている途中で LoRA を入れ替える設定（焼成の画面の「焼き方」の LoRA の下）。
// 候補の LoRA・何枚ごと・一度に使う数・選び方（順番・ランダム）・重複してよいかを決める。
// 実際の入れ替えは焼成のループ（src-tauri の runner.rs と kiln-core の lora_rotate.rs）が行う。
import { ModelPicker, type PickerOption } from "./ModelPicker";
import type { LoraRotationUi } from "../lib/api";
import { openMenu } from "./Overlay";
import { onTextField } from "./appMenu";

export const DEFAULT_ROTATION: LoraRotationUi = { pool: [], every: 10, count: 1, order: "sequential", repeat: false };

export function LoraRotationPanel({
  value,
  onChange,
  options,
  fixedNames,
  target,
  disabled = false,
}: {
  value: LoraRotationUi;
  onChange: (v: LoraRotationUi) => void;
  /** 候補に足せる LoRA（モデルに合うかの印つき） */
  options: PickerOption[];
  /** いつも使う LoRA（上の欄）。候補と同じものは焼くときに 1 回だけ使う */
  fixedNames: string[];
  /** 焼く枚数（目安の文に使う） */
  target: number;
  disabled?: boolean;
}) {
  const set = (p: Partial<LoraRotationUi>) => onChange({ ...value, ...p });
  const n = value.pool.length;
  const count = Math.min(Math.max(1, value.count), Math.max(1, n));
  const stages = value.every > 0 ? Math.ceil(target / value.every) : 0;
  const both = value.pool.filter((p) => fixedNames.includes(p.name));
  return (
    <div className="rot-box" role="group" aria-label="LoRA の入れ替え">
      {n > 0 && (
        <ul className="rot-list">
          {value.pool.map((p, i) => (
            <li
              key={p.name}
              className="rot-row"
              onContextMenu={(e) => {
                if (onTextField(e) || disabled) return;
                const move = (d: number) => {
                  const pool = [...value.pool];
                  [pool[i], pool[i + d]] = [pool[i + d], pool[i]];
                  set({ pool });
                };
                openMenu(e, [
                  ...[1, 0.8, 0.6, 0.4].map((v) => ({ label: `強さを ${v.toFixed(1)} にする`, onSelect: () => set({ pool: value.pool.map((x, j) => (j === i ? { ...x, strength: v } : x)) }), disabled: p.strength === v })),
                  "separator",
                  { label: "上へ", onSelect: () => move(-1), disabled: i === 0 },
                  { label: "下へ", onSelect: () => move(1), disabled: i === n - 1 },
                  "separator",
                  { label: "候補から外す", onSelect: () => set({ pool: value.pool.filter((_, j) => j !== i) }), danger: true },
                ]);
              }}
            >
              <span className="rot-no" aria-hidden="true">
                {i + 1}
              </span>
              <span className="rot-name" title={p.name}>
                {p.name.split(/[\\/]/).pop()?.replace(/\.safetensors$/i, "")}
              </span>
              <input
                className="input lora-strength"
                type="number"
                step={0.05}
                min={-2}
                max={2}
                aria-label={`${p.name} の強さ`}
                value={p.strength}
                disabled={disabled}
                onChange={(e) => set({ pool: value.pool.map((x, j) => (j === i ? { ...x, strength: Number(e.target.value) } : x)) })}
              />
              <button
                type="button"
                className="icon-btn small"
                aria-label={`${p.name} を上へ`}
                title="上へ（順番に使うときの順）"
                disabled={disabled || i === 0}
                onClick={() => {
                  const pool = [...value.pool];
                  [pool[i - 1], pool[i]] = [pool[i], pool[i - 1]];
                  set({ pool });
                }}
              >
                ↑
              </button>
              <button type="button" className="icon-btn small" aria-label={`${p.name} を外す`} title="外す" disabled={disabled} onClick={() => set({ pool: value.pool.filter((_, j) => j !== i) })}>
                ×
              </button>
            </li>
          ))}
        </ul>
      )}
      <ModelPicker
        id="rot-add"
        value=""
        ariaLabel="入れ替える LoRA を足す"
        placeholder={n > 0 ? "入れ替える LoRA をさらに足す…" : "入れ替える LoRA を足す…"}
        disabled={disabled}
        onPick={(name) => name && !value.pool.some((p) => p.name === name) && set({ pool: [...value.pool, { name, strength: 0.8 }] })}
        options={options.filter((o) => !value.pool.some((p) => p.name === o.value))}
      />
      <div className="rot-grid">
        <div className="field">
          <label htmlFor="rot-every">何枚ごとに入れ替えるか</label>
          <input
            id="rot-every"
            className="input"
            type="number"
            min={1}
            max={10000}
            value={value.every}
            disabled={disabled}
            onChange={(e) => set({ every: Math.max(1, Math.round(Number(e.target.value) || 1)) })}
          />
        </div>
        <div className="field">
          <label htmlFor="rot-count">一度に使う数</label>
          <input
            id="rot-count"
            className="input"
            type="number"
            min={1}
            max={Math.max(1, n)}
            value={value.count}
            disabled={disabled}
            onChange={(e) => set({ count: Math.max(1, Math.round(Number(e.target.value) || 1)) })}
          />
        </div>
        <div className="field">
          <label htmlFor="rot-order">選び方</label>
          <select id="rot-order" className="select" value={value.order} disabled={disabled} onChange={(e) => set({ order: e.target.value as LoraRotationUi["order"] })}>
            <option value="sequential">順番に（上から）</option>
            <option value="random">ランダム</option>
          </select>
        </div>
      </div>
      {value.order === "random" && (
        <label className="check-line">
          <input type="checkbox" checked={value.repeat} disabled={disabled} onChange={(e) => set({ repeat: e.target.checked })} />
          重複してよい（全部使い切る前に、同じ LoRA をまた選ぶことがある）
        </label>
      )}
      <span className="muted rot-note">
        {n === 0
          ? "候補の LoRA を 2 つ以上足すと、焼いている途中で入れ替えます。上の欄の LoRA はずっと使います。"
          : `焼いた枚数（ひび割れ・素焼きも数えます）${value.every} 枚ごとに、候補 ${n} 個から ${count} 個を${
              value.order === "sequential" ? "上から順に" : value.repeat ? "ランダムに（重複あり）" : "ランダムに（全部使い切るまで重複なし）"
            }選びます。${stages <= 1 ? `焼く枚数（${target} 枚）が ${value.every} 枚より少ないので、焼き上がりがそろわず焼き直しが続かない限り、最初の組のまま焼き終わります。` : `${target} 枚焼くなら、少なくとも ${stages} 組を使います（ひび割れが多いと、もっと増えます）。`}トリガー語は、その LoRA を使っている間だけ本文の先頭に足します。`}
        {both.length > 0 && ` 上の欄にもある LoRA（${both.map((b) => b.name.split(/[\\/]/).pop()).join("、")}）は、上の欄の強さでずっと使います。`}
      </span>
    </div>
  );
}
