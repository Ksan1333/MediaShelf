// 場所の入力欄。手で入れるか、フォルダのアイコンでエクスプローラーを開いて選ぶ。場所の欄はすべてこれを使う。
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

/** エクスプローラー（開いたフォルダ）のアイコン */
function FolderIcon() {
  return (
    <svg width="22" height="22" viewBox="0 0 24 24" fill="none" stroke="currentColor" strokeWidth="1.8" strokeLinecap="round" strokeLinejoin="round" aria-hidden="true">
      <path d="M3 7.5V6a2 2 0 0 1 2-2h4l2 2.5h8a2 2 0 0 1 2 2V9" />
      <path d="M3.6 19h15.2a1.5 1.5 0 0 0 1.45-1.1l1.7-6.3A1.3 1.3 0 0 0 20.7 10H6.4a1.5 1.5 0 0 0-1.45 1.1L3 19V7.5" />
    </svg>
  );
}

export function PathField({ id, label, value, onChange, placeholder, kind = "folder", filters, disabled }: Props) {
  async function browse() {
    const picked = await open({ directory: kind === "folder", multiple: false, filters, defaultPath: value || undefined });
    if (typeof picked === "string") onChange(picked);
  }
  const action = kind === "folder" ? "フォルダを選ぶ" : "ファイルを選ぶ";
  return (
    <div className="field">
      <label htmlFor={id}>{label}</label>
      <div className="path-row">
        <input id={id} className="input" style={{ flex: 1, minWidth: 0 }} placeholder={placeholder} value={value} onChange={(e) => onChange(e.target.value)} disabled={disabled} />
        <button
          type="button"
          className="icon-btn"
          onClick={browse}
          disabled={disabled || !inTauri()}
          aria-label={`${label}: ${action}`}
          title={inTauri() ? `${action}（エクスプローラー）` : "アプリの中でだけ使えます"}
        >
          <FolderIcon />
        </button>
      </div>
    </div>
  );
}
