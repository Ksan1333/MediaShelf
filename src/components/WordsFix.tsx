// 言葉で直す欄: 「どう直すか」を日本語で書くと、ローカル LLM が本文（英語のプロンプト）を直して焼き直す。
// 焼成の画面（焼き上がったあと）と窯出しの右の欄（1 枚・まとめて）で使う。
import { useState } from "react";

/** 書き方の例（押すと欄に足す） */
const EXAMPLES = ["もっと笑顔に", "背景を夜に", "もっと近くから", "全身が入るように", "明るい色に"];

interface Props {
  /** 入力欄の id（見出しと結ぶ） */
  id: string;
  title: string;
  /** 押すボタンの文 */
  action: string;
  /** 直しているところなら、その間のボタンの文 */
  busy: string | null;
  /** 押せない理由（あれば押せなくして、下に出す） */
  blocked: string | null;
  /** 押せない理由を解く操作（設定を開くなど） */
  blockedAction?: { label: string; onClick: () => void };
  /** 「構図を残す（同じシード）」を出すなら、その値と変え方 */
  keepSeed?: { value: boolean; onChange: (v: boolean) => void };
  /** 直す。true を返したら欄を空にする */
  onSubmit: (instruction: string) => Promise<boolean>;
  /** 小さく出す（窯出しの右の欄。例は 3 つにし、「構図を残す」の説明はポインターを当てたときに出す） */
  compact?: boolean;
}

export function WordsFix({ id, title, action, busy, blocked, blockedAction, keepSeed, onSubmit, compact = false }: Props) {
  const [text, setText] = useState("");
  const can = !busy && !blocked && !!text.trim();
  async function submit() {
    if (!can) return;
    if (await onSubmit(text.trim())) setText("");
  }
  return (
    <form
      className={`words-fix${compact ? " compact" : ""}`}
      onSubmit={(e) => {
        e.preventDefault();
        void submit();
      }}
    >
      <label htmlFor={id} className={compact ? "visually-hidden" : "words-fix-title"}>
        {title}
      </label>
      <div className="words-fix-row">
        <input id={id} className="input" value={text} placeholder={compact ? `${title}（例: もっと笑顔に・背景を夜の街に）` : "例: もっと笑顔に・背景を夜の街に"} onChange={(e) => setText(e.target.value)} disabled={!!busy} />
        <button type="submit" className={`btn primary${compact ? " small" : ""}`} disabled={!can}>
          {busy ?? action}
        </button>
      </div>
      <div className="words-fix-examples" role="group" aria-label="書き方の例（押すと欄に足します）">
        {compact && keepSeed && (
          <label className="check-line" title="同じシードで焼きます。外すと、シードを変えて別の構図で焼きます">
            <input type="checkbox" checked={keepSeed.value} onChange={(e) => keepSeed.onChange(e.target.checked)} disabled={!!busy} />
            構図を残す
          </label>
        )}
        {(compact ? EXAMPLES.slice(0, 3) : EXAMPLES).map((x) => (
          <button key={x} type="button" className="chip toggle-chip" onClick={() => setText((t) => (t.trim() ? `${t.trim()}、${x}` : x))} disabled={!!busy}>
            {x}
          </button>
        ))}
      </div>
      {!compact && keepSeed && (
        <label className="check-line">
          <input type="checkbox" checked={keepSeed.value} onChange={(e) => keepSeed.onChange(e.target.checked)} disabled={!!busy} />
          構図を残す（同じシードで焼く。外すと、シードを変えて別の構図で焼きます）
        </label>
      )}
      {blocked && (
        <p className="words-fix-note">
          {blocked}
          {blockedAction && (
            <button type="button" className="btn small" onClick={blockedAction.onClick}>
              {blockedAction.label}
            </button>
          )}
        </p>
      )}
    </form>
  );
}
