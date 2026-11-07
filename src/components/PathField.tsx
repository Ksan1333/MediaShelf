// 場所の入力欄。手で入れるか、「参照…」でフォルダやファイルを選ぶ。設定画面の場所の欄はすべてこれを使う。
import { open } from "@tauri-apps/plugin-dialog";
import { inTauri } from "../lib/api";

interface Props {
  id: string;
  label: string;
  value: string;
  onChange: (v: string) => void;
  placeholder?: string;
  /** フォルダを選ぶか、ファイルを選ぶか */
  kind?: "folder" | "file";
  /** ファイルを選ぶときの種類（例: { name: "実行するもの", extensions: ["exe", "bat"] }） */
  filters?: { name: string; extensions: string[] }[];
  disabled?: boolean;
}

export function PathField({ id, label, value, onChange, placeholder, kind = "folder", filters, disabled }: Props) {
  async function browse() {
    const picked = await open({ directory: kind === "folder", multiple: false, filters, defaultPath: value || undefined });
    if (typeof picked === "string") onChange(picked);
  }
  return (
    <div className="field">
      <label htmlFor={id}>{label}</label>
      <div style={{ display: "flex", gap: 8 }}>
        <input id={id} className="input" style={{ flex: 1, minWidth: 0 }} placeholder={placeholder} value={value} onChange={(e) => onChange(e.target.value)} disabled={disabled} />
        <button type="button" className="btn" onClick={browse} disabled={disabled || !inTauri()}>
          参照…
        </button>
      </div>
    </div>
  );
}
