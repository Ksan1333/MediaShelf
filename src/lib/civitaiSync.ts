// Kiln で保存・ダウンロードしたものを Civitai のアカウントにも反映した結果（civitai-sync）を、お知らせの文にする。
import type { ToastKind } from "../components/Overlay";
import type { CivitaiSyncUpdate } from "./api";

export function syncMessage(u: CivitaiSyncUpdate): { text: string; kind: ToastKind } {
  if (u.state === "running") {
    return { text: `Civitai で ${u.likeTotal} 枚に 👍 を付けています（回数の制限があるため 1 枚 2 秒ずつ。終わったら知らせます）`, kind: "info" };
  }
  const done: string[] = [];
  if (u.kind === "model") {
    if (u.collection) done.push(`「${u.label}」をコレクション「${u.collection}」に入れました`);
  } else {
    const many = u.total > 1;
    if (u.collection) done.push(`コレクション「${u.collection}」に${many ? ` ${u.total} 枚` : ""}入れました`);
    if (u.liked > 0) done.push(many ? `${u.liked} 枚に 👍 を付けました` : "👍 を付けました");
    if (u.alreadyLiked > 0) done.push(many ? `${u.alreadyLiked} 枚は 👍 が付いていたのでそのまま` : "👍 は付いていたのでそのまま");
  }
  const head = done.length ? `Civitai: ${done.join("。")}` : "";
  if (u.errors.length === 0) return { text: head, kind: "good" };
  const more = u.errors.length > 1 ? `（ほか ${u.errors.length - 1} 件）` : "";
  // 理由（キーの作り直しなど）を読めるよう、失敗が混じれば長く残す
  return {
    text: head ? `${head}。うまくいかなかったこと: ${u.errors[0]}${more}` : `Civitai には反映できませんでした: ${u.errors[0]}${more}`,
    kind: "bad",
  };
}
