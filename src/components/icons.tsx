// サイドバーなどの線のアイコン（Kiln 用に描いたもの）。色は文字の色（currentColor）に合わせる。
import type { ReactElement } from "react";

export type IconName = "fire" | "book" | "images" | "box" | "thermo" | "sliders" | "chevron" | "folder" | "globe" | "back" | "forward" | "reload" | "external" | "panel";

const PATHS: Record<IconName, ReactElement> = {
  // 炎
  fire: <path d="M12 2.8c.7 3.5 5.6 5.6 5.6 10.6a5.6 5.6 0 0 1-11.2 0c0-2.6 1.4-4.3 2.8-5.3.1 1.7.9 2.9 2.2 3.4-.5-3.4.2-6.1.6-8.7z" />,
  // 綴じた帳面としおり
  book: (
    <>
      <path d="M5 5.2A2.2 2.2 0 0 1 7.2 3H19v14.5H7.2A2.2 2.2 0 0 0 5 19.7z" />
      <path d="M5 19.7A2.2 2.2 0 0 0 7.2 21.9H19" />
      <path d="M9.5 3v6.5l2-1.4 2 1.4V3" />
    </>
  ),
  // 額に入った絵
  images: (
    <>
      <rect x="3.2" y="4.2" width="17.6" height="15.6" rx="2.6" />
      <circle cx="8.8" cy="9.6" r="1.7" />
      <path d="M3.6 17.2l5.1-4.6 3.6 3.1 3-2.6 5.1 4.4" />
    </>
  ),
  // 素材の箱
  box: (
    <>
      <path d="M12 2.9l8.2 4.6v9L12 21.1l-8.2-4.6v-9z" />
      <path d="M3.8 7.5 12 12.1l8.2-4.6" />
      <path d="M12 12.1v9" />
    </>
  ),
  // 温度計
  thermo: (
    <>
      <path d="M9.6 13.6V5.4a2.4 2.4 0 0 1 4.8 0v8.2a4.3 4.3 0 1 1-4.8 0z" />
      <path d="M12 9v7.4" />
    </>
  ),
  // つまみ
  sliders: (
    <>
      <path d="M4 7.5h9M17.8 7.5H20M4 16.5h2.2M11 16.5h9" />
      <circle cx="15.4" cy="7.5" r="2.4" />
      <circle cx="8.6" cy="16.5" r="2.4" />
    </>
  ),
  chevron: <path d="m6 9 6 6 6-6" />,
  folder: <path d="M3.5 6.5A1.5 1.5 0 0 1 5 5h4.2l2 2.2H19a1.5 1.5 0 0 1 1.5 1.5v8.8A1.5 1.5 0 0 1 19 19H5a1.5 1.5 0 0 1-1.5-1.5z" />,
  // 地球（サイト）
  globe: (
    <>
      <circle cx="12" cy="12" r="8.6" />
      <path d="M3.6 12h16.8" />
      <path d="M12 3.4c2.3 2.4 3.5 5.3 3.5 8.6s-1.2 6.2-3.5 8.6c-2.3-2.4-3.5-5.3-3.5-8.6S9.7 5.8 12 3.4z" />
    </>
  ),
  back: <path d="M15 5.5 8.5 12l6.5 6.5" />,
  forward: <path d="M9 5.5 15.5 12 9 18.5" />,
  reload: (
    <>
      <path d="M19.4 12.6a7.5 7.5 0 1 1-2.1-5.9" />
      <path d="M19.6 4.4v4.4h-4.4" />
    </>
  ),
  // 別のアプリ（既定のブラウザ）で開く
  external: (
    <>
      <path d="M14 4h6v6M20 4l-8.5 8.5" />
      <path d="M18 14v4.5a1.5 1.5 0 0 1-1.5 1.5h-11A1.5 1.5 0 0 1 4 18.5v-11A1.5 1.5 0 0 1 5.5 6H10" />
    </>
  ),
  // 右の欄
  panel: (
    <>
      <rect x="3.5" y="4.5" width="17" height="15" rx="2.2" />
      <path d="M14.5 4.5v15" />
    </>
  ),
};

export function Icon({ name, size = 20, className }: { name: IconName; size?: number; className?: string }) {
  return (
    <svg
      className={className}
      width={size}
      height={size}
      viewBox="0 0 24 24"
      fill="none"
      stroke="currentColor"
      strokeWidth="1.8"
      strokeLinecap="round"
      strokeLinejoin="round"
      aria-hidden="true"
    >
      {PATHS[name]}
    </svg>
  );
}
