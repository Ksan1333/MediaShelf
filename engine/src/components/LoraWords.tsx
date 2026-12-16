// LoRA の「セットで入れる語」の入力欄（焼成の画面の LoRA の行と、夜なべの LoRA の組の行で使う）。
// その LoRA を使うと、トリガー語と一緒に本文に入れる語（例: ahoge）。LoRA ごとに設定へ覚える（set_lora_words）。
import { useEffect, useState } from "react";

export function LoraWordsInput({
  name,
  value,
  onSave,
  disabled = false,
  compact = false,
}: {
  /** LoRA のファイル名（見出しに使う） */
  name: string;
  /** 今のセットで入れる語（カンマ区切り） */
  value: string;
  onSave: (words: string) => void;
  disabled?: boolean;
  /** 夜なべの行の中など、見出しを出さない形 */
  compact?: boolean;
}) {
  const [text, setText] = useState(value);
  useEffect(() => setText(value), [value]);
  const short = name.split(/[\\/]/).pop()?.replace(/\.safetensors$/i, "") ?? name;
  const commit = () => {
    if (text.trim() !== value.trim()) onSave(text);
  };
  return (
    <label className={`lora-words${compact ? " compact" : ""}`} title="この LoRA を使うと、トリガー語と一緒に本文に入れる語（カンマ区切り）。LoRA ごとに覚えます">
      {!compact && <span className="lora-words-label">セットで入れる語</span>}
      <input
        className="input lora-words-input"
        value={text}
        disabled={disabled}
        placeholder={compact ? "＋セットで入れる語" : "例: ahoge, red ribbon（この LoRA を使うと必ず入れる）"}
        aria-label={`${short} とセットで入れる語`}
        onChange={(e) => setText(e.target.value)}
        onBlur={commit}
        onKeyDown={(e) => {
          if (e.key === "Enter") e.currentTarget.blur();
          if (e.key === "Escape") {
            setText(value);
            e.currentTarget.blur();
          }
        }}
      />
    </label>
  );
}
