// 作例の画像・動画を出す部品。動画は、一覧では 1 コマの静止画（なければ動画の最初のコマ）に「動画」の印を付けて出す。
import { fileUrl, type RefView } from "../lib/api";
import { isVideoRef } from "../lib/refs";

/** 一覧の小さい絵（作例のカード・ビュワーの一覧・窯出しのタイル）。compact なら印は ▶ だけ */
export function RefThumb({ r, compact = false, className }: { r: RefView; compact?: boolean; className?: string }) {
  const video = isVideoRef(r);
  return (
    <span className={`ref-media${className ? ` ${className}` : ""}`}>
      {video && !r.thumbPath ? (
        <video src={fileUrl(r.filePath)} muted playsInline preload="metadata" aria-hidden="true" tabIndex={-1} />
      ) : (
        <img src={fileUrl(r.thumbPath ?? r.filePath)} alt="" loading="lazy" draggable={false} />
      )}
      {video && (
        <span className={`ref-video-mark${compact ? " compact" : ""}`} aria-label="動画" title="動画">
          ▶{compact ? "" : " 動画"}
        </span>
      )}
    </span>
  );
}
