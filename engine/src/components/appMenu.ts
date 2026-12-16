// アプリ全体の右クリック。画面ごとのメニュー（カード・モデルの行など）が出なかった所に、場所に合わせたメニューを出す。
// - 文字を書く欄（input・textarea）: 元に戻す・やり直し・切り取り・コピー・貼り付け・削除・すべて選択・すべて消す
// - 選んだ文字: コピー・すべて選択の解除
// - リンク: 既定のブラウザで開く・アドレスをコピー
// - それ以外: メニューを出さない（WebView の「戻る」「再読み込み」などは Kiln では使わないため）
// 開発中（npm run tauri dev）だけ、Shift+右クリックでいつものメニュー（検証）を出す。
import { openUrl } from "@tauri-apps/plugin-opener";
import { openMenuAt, toast, type MenuItem } from "./Overlay";
import { api, inTauri } from "../lib/api";

const TEXT_TYPES = new Set(["", "text", "search", "number", "url", "email", "password", "tel"]);

type Field = HTMLInputElement | HTMLTextAreaElement;

function textField(el: Element | null): Field | HTMLElement | null {
  const f = el?.closest("input, textarea, [contenteditable='true'], [contenteditable='']") ?? null;
  if (f instanceof HTMLInputElement) return TEXT_TYPES.has(f.type) || !f.getAttribute("type") ? f : null;
  if (f instanceof HTMLTextAreaElement || f instanceof HTMLElement) return f as HTMLElement;
  return null;
}

/** 欄の中で選んでいる文字（number の欄は選び方を読めないので、選んでいないとみなす） */
function selectedIn(f: Field | HTMLElement): string {
  if (f instanceof HTMLInputElement || f instanceof HTMLTextAreaElement) {
    try {
      const s = f.selectionStart;
      const e = f.selectionEnd;
      if (s == null || e == null) return "";
      return f.value.slice(s, e);
    } catch {
      return "";
    }
  }
  return String(window.getSelection() ?? "");
}

const exec = (cmd: string, value?: string) => {
  try {
    return document.execCommand(cmd, false, value);
  } catch {
    return false;
  }
};

async function copyText(text: string) {
  try {
    await navigator.clipboard.writeText(text);
  } catch {
    exec("copy");
  }
}

async function paste(f: HTMLElement) {
  let text = "";
  try {
    text = inTauri() ? await api.clipboardText() : await navigator.clipboard.readText();
  } catch (e) {
    toast(`貼り付けられません: ${String(e)}`, "bad");
    return;
  }
  if (!text) return;
  f.focus();
  // insertText なら Ctrl+Z で戻せ、React の onChange も呼ばれる
  if (!exec("insertText", text) && (f instanceof HTMLInputElement || f instanceof HTMLTextAreaElement)) {
    const s = f.selectionStart ?? f.value.length;
    const e = f.selectionEnd ?? f.value.length;
    f.setRangeText(text, s, e, "end");
    f.dispatchEvent(new Event("input", { bubbles: true }));
  }
}

function selectAll(f: HTMLElement) {
  f.focus();
  if (f instanceof HTMLInputElement || f instanceof HTMLTextAreaElement) f.select();
  else {
    const r = document.createRange();
    r.selectNodeContents(f);
    const sel = window.getSelection();
    sel?.removeAllRanges();
    sel?.addRange(r);
  }
}

function fieldItems(f: HTMLElement): MenuItem[] {
  const isInput = f instanceof HTMLInputElement || f instanceof HTMLTextAreaElement;
  const readOnly = isInput ? f.readOnly || f.disabled : f.getAttribute("contenteditable") === "false";
  const secret = f instanceof HTMLInputElement && f.type === "password";
  const sel = selectedIn(f);
  const value = isInput ? f.value : (f.textContent ?? "");
  return [
    { label: "元に戻す", kb: "Ctrl+Z", onSelect: () => exec("undo"), disabled: readOnly },
    { label: "やり直し", kb: "Ctrl+Y", onSelect: () => exec("redo"), disabled: readOnly },
    "separator",
    { label: "切り取り", kb: "Ctrl+X", onSelect: () => void copyText(sel).then(() => exec("delete")), disabled: readOnly || secret || !sel },
    { label: "コピー", kb: "Ctrl+C", onSelect: () => void copyText(sel), disabled: secret || !sel },
    { label: "貼り付け", kb: "Ctrl+V", onSelect: () => void paste(f), disabled: readOnly },
    { label: "削除", kb: "Delete", onSelect: () => exec("delete"), disabled: readOnly || !sel },
    "separator",
    { label: "すべて選択", kb: "Ctrl+A", onSelect: () => selectAll(f), disabled: !value },
    {
      label: "すべて消す",
      onSelect: () => {
        selectAll(f);
        exec("delete");
      },
      disabled: readOnly || !value,
      danger: true,
    },
  ];
}

/** 右クリックが文字の欄の上か（行のメニューを出さず、欄のメニューに任せる） */
export function onTextField(e: { target: EventTarget | null }): boolean {
  return textField(e.target instanceof Element ? e.target : null) !== null;
}

/** App で 1 度だけ呼ぶ。戻り値で外す。 */
export function installAppContextMenu(): () => void {
  const onMenu = (e: MouseEvent) => {
    if (e.defaultPrevented) return;
    if (import.meta.env.DEV && e.shiftKey) return;
    const t = e.target instanceof Element ? e.target : null;
    const field = textField(t);
    if (field) {
      e.preventDefault();
      openMenuAt(e.clientX, e.clientY, fieldItems(field), field);
      return;
    }
    const items: MenuItem[] = [];
    const sel = String(window.getSelection() ?? "").trim();
    if (sel) {
      items.push({ label: "コピー", kb: "Ctrl+C", onSelect: () => void copyText(sel).then(() => toast("コピーしました", "good")) });
      items.push({ label: "選ぶのをやめる", onSelect: () => window.getSelection()?.removeAllRanges() });
    }
    const link = t?.closest("a[href]");
    const href = link?.getAttribute("href") ?? "";
    if (/^https?:\/\//.test(href)) {
      if (items.length) items.push("separator");
      items.push({ label: "リンクを既定のブラウザで開く", onSelect: () => void openUrl(href).catch((err) => toast(String(err), "bad")) });
      items.push({ label: "リンクのアドレスをコピー", onSelect: () => void copyText(href).then(() => toast("アドレスをコピーしました", "good")) });
    }
    e.preventDefault();
    if (items.length) openMenuAt(e.clientX, e.clientY, items, null);
  };
  window.addEventListener("contextmenu", onMenu);
  return () => window.removeEventListener("contextmenu", onMenu);
}
