// 画像を大きく見るモーダル。左に画像（前後へ移れる）と下に一覧、右に情報と操作（children）。
// ← → で前後、1〜5 で★（0 で外す）、Esc か外側のクリックで閉じる。
import { useEffect, useRef, type ReactNode } from "react";
import { fileUrl, type ImageRecord } from "../lib/api";

interface Props {
  images: ImageRecord[];
  current: ImageRecord;
  /** 表示する画像の場所（アップスケール後を出すときなど、current.path と違うことがある） */
  src: string;
  onSelect: (img: ImageRecord) => void;
  onClose: () => void;
  /** 数字のキーで★を付ける（0 は外す） */
  onRate?: (rating: number) => void;
  children: ReactNode;
}

const typing = (el: EventTarget | null) => el instanceof HTMLElement && (el.isContentEditable || ["INPUT", "TEXTAREA", "SELECT"].includes(el.tagName));

export function ImageViewer({ images, current, src, onSelect, onClose, onRate, children }: Props) {
  const dialog = useRef<HTMLDialogElement>(null);
  const currentThumb = useRef<HTMLButtonElement>(null);
  const index = images.findIndex((i) => i.id === current.id);
  const prev = index > 0 ? images[index - 1] : null;
  const next = index >= 0 ? (images[index + 1] ?? null) : (images[0] ?? null);

  useEffect(() => {
    const d = dialog.current;
    if (d && !d.open) d.showModal();
    return () => d?.close();
  }, []);

  // 一覧の中の今の画像が見えるようにする
  useEffect(() => {
    currentThumb.current?.scrollIntoView({ block: "nearest", inline: "center" });
  }, [current.id]);

  return (
    <dialog
      ref={dialog}
      className="viewer"
      aria-label="画像の詳細"
      onCancel={(e) => {
        e.preventDefault();
        onClose();
      }}
      onClick={(e) => {
        // 外側（背景）をクリックしたら閉じる
        if (e.target === e.currentTarget) onClose();
      }}
      onKeyDown={(e) => {
        if (typing(e.target)) return;
        if (e.key === "ArrowLeft" && prev) {
          e.preventDefault();
          onSelect(prev);
        } else if (e.key === "ArrowRight" && next) {
          e.preventDefault();
          onSelect(next);
        } else if (onRate && /^[0-5]$/.test(e.key) && !e.ctrlKey && !e.altKey && !e.metaKey) {
          e.preventDefault();
          onRate(Number(e.key));
        }
      }}
    >
      <div className="viewer-main">
        <div className="viewer-stage">
          <img key={src} src={fileUrl(src)} alt="選んだ画像" />
          <button type="button" className="viewer-nav prev" onClick={() => prev && onSelect(prev)} disabled={!prev} aria-label="前の画像（←）">
            <svg width="22" height="22" viewBox="0 0 24 24" fill="none" stroke="currentColor" strokeWidth="2.2" strokeLinecap="round" strokeLinejoin="round" aria-hidden="true">
              <path d="m15 6-6 6 6 6" />
            </svg>
          </button>
          <button type="button" className="viewer-nav next" onClick={() => next && onSelect(next)} disabled={!next} aria-label="次の画像（→）">
            <svg width="22" height="22" viewBox="0 0 24 24" fill="none" stroke="currentColor" strokeWidth="2.2" strokeLinecap="round" strokeLinejoin="round" aria-hidden="true">
              <path d="m9 6 6 6-6 6" />
            </svg>
          </button>
          <span className="viewer-count">{index >= 0 ? `${index + 1} / ${images.length}` : `一覧の外・${images.length} 枚`}</span>
        </div>
        <div className="viewer-strip" role="list" aria-label="画像の一覧">
          {images.map((img) => (
            <button
              key={img.id}
              ref={img.id === current.id ? currentThumb : undefined}
              type="button"
              role="listitem"
              className="viewer-thumb"
              aria-current={img.id === current.id ? "true" : undefined}
              aria-label={`画像 ${img.id} を表示`}
              onClick={() => onSelect(img)}
            >
              <img src={fileUrl(img.path)} alt="" loading="lazy" />
            </button>
          ))}
        </div>
      </div>
      <aside className="viewer-side">
        <button type="button" className="viewer-close" onClick={onClose} aria-label="閉じる（Esc）" autoFocus>
          <svg width="20" height="20" viewBox="0 0 24 24" fill="none" stroke="currentColor" strokeWidth="2" strokeLinecap="round" aria-hidden="true">
            <path d="M6 6l12 12M18 6 6 18" />
          </svg>
        </button>
        {children}
        <p className="viewer-keys">
          <span>
            <kbd>←</kbd> <kbd>→</kbd> 前後へ
          </span>
          {onRate && (
            <span>
              <kbd>1</kbd>〜<kbd>5</kbd> ★を付ける（<kbd>0</kbd> で外す）
            </span>
          )}
          <span>
            <kbd>Esc</kbd> 閉じる
          </span>
        </p>
      </aside>
    </dialog>
  );
}
