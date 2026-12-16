// サイドバーなどの線のアイコン（Kiln 用に描いたもの）。色は文字の色（currentColor）に合わせる。
import type { ReactElement } from "react";

export type IconName =
  | "fire"
  | "book"
  | "images"
  | "box"
  | "thermo"
  | "sliders"
  | "chevron"
  | "folder"
  | "globe"
  | "back"
  | "forward"
  | "reload"
  | "external"
  | "panel"
  | "play"
  | "pause"
  | "zoomIn"
  | "zoomOut"
  | "rotate"
  | "info"
  | "trash"
  | "more"
  | "close"
  | "skipBack"
  | "skipForward"
  | "copy"
  | "expand"
  | "list"
  | "heart"
  | "heartOn"
  | "check"
  | "plug"
  | "flow"
  | "display"
  | "bulb"
  | "pen"
  | "camera"
  | "help"
  | "compare"
  | "wheel"
  | "moon"
  | "crack"
  | "user"
  | "dice"
  | "chart"
  | "layers";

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
  // ビュワー（作例）の操作
  play: <path d="M8 5.5v13l10.5-6.5z" />,
  pause: <path d="M8.5 5.5v13M15.5 5.5v13" />,
  zoomIn: (
    <>
      <circle cx="10.5" cy="10.5" r="6.2" />
      <path d="m15.2 15.2 4.8 4.8M10.5 7.8v5.4M7.8 10.5h5.4" />
    </>
  ),
  zoomOut: (
    <>
      <circle cx="10.5" cy="10.5" r="6.2" />
      <path d="m15.2 15.2 4.8 4.8M7.8 10.5h5.4" />
    </>
  ),
  rotate: (
    <>
      <path d="M5.2 12.4a6.8 6.8 0 1 0 2-5" />
      <path d="M5 4.2v4.4h4.4" />
    </>
  ),
  info: (
    <>
      <circle cx="12" cy="12" r="8.6" />
      <path d="M12 11v5.2M12 7.9v.1" />
    </>
  ),
  trash: (
    <>
      <path d="M4.5 7h15M9.5 7V4.8h5V7" />
      <path d="M6.5 7l.9 12a1.5 1.5 0 0 0 1.5 1.4h6.2a1.5 1.5 0 0 0 1.5-1.4l.9-12" />
    </>
  ),
  more: <path d="M6 12h.1M12 12h.1M18 12h.1" strokeWidth="3" />,
  close: <path d="M6.5 6.5l11 11M17.5 6.5l-11 11" />,
  skipBack: <path d="M7 5.5v13M17.5 5.5 10 12l7.5 6.5z" />,
  skipForward: <path d="M17 5.5v13M6.5 5.5 14 12l-7.5 6.5z" />,
  copy: (
    <>
      <rect x="8.5" y="8.5" width="11" height="11" rx="2" />
      <path d="M15.5 8.5V6a1.5 1.5 0 0 0-1.5-1.5H6A1.5 1.5 0 0 0 4.5 6v8A1.5 1.5 0 0 0 6 15.5h2.5" />
    </>
  ),
  // 画像だけにする（全画面）
  expand: <path d="M4.5 9V4.5H9M15 4.5h4.5V9M19.5 15v4.5H15M9 19.5H4.5V15" />,
  list: <path d="M8.5 6.5h11M8.5 12h11M8.5 17.5h11M4.5 6.5h.1M4.5 12h.1M4.5 17.5h.1" />,
  // お気に入り（外した形・付けた形）
  heart: <path d="M12 19.5s-7.5-4.6-7.5-10.1A4.1 4.1 0 0 1 8.6 5.3c1.4 0 2.6.7 3.4 1.9.8-1.2 2-1.9 3.4-1.9a4.1 4.1 0 0 1 4.1 4.1c0 5.5-7.5 10.1-7.5 10.1z" />,
  heartOn: <path d="M12 19.5s-7.5-4.6-7.5-10.1A4.1 4.1 0 0 1 8.6 5.3c1.4 0 2.6.7 3.4 1.9.8-1.2 2-1.9 3.4-1.9a4.1 4.1 0 0 1 4.1 4.1c0 5.5-7.5 10.1-7.5 10.1z" fill="currentColor" />,
  // 設定の節: 動作の確認（丸に印）・接続（差し込み）・ワークフロー（つないだ箱）・表示（画面）
  check: (
    <>
      <circle cx="12" cy="12" r="8.5" />
      <path d="m8.3 12.2 2.6 2.6 4.9-5.3" />
    </>
  ),
  plug: (
    <>
      <path d="M9 3.5v4M15 3.5v4" />
      <path d="M6.5 7.5h11v3a5.5 5.5 0 0 1-11 0z" />
      <path d="M12 16v4.5" />
    </>
  ),
  flow: (
    <>
      <rect x="3.5" y="4" width="7" height="5.5" rx="1.6" />
      <rect x="13.5" y="14.5" width="7" height="5.5" rx="1.6" />
      <path d="M10.5 6.75h3.2a2.3 2.3 0 0 1 2.3 2.3v5.45" />
      <path d="M7 9.5v5.2a2.3 2.3 0 0 0 2.3 2.3h4.2" />
    </>
  ),
  display: (
    <>
      <rect x="3.5" y="4.5" width="17" height="11.5" rx="2" />
      <path d="M9 20h6M12 16v4" />
    </>
  ),
  // 電球（ガイド: 上手に焼くコツ）
  bulb: (
    <>
      <path d="M12 3a6 6 0 0 0-3.7 10.7c.8.6 1.2 1.4 1.2 2.3v.5h5v-.5c0-.9.4-1.7 1.2-2.3A6 6 0 0 0 12 3z" />
      <path d="M9.8 19.5h4.4M10.6 22h2.8" />
    </>
  ),
  // ペン（イラスト）
  pen: (
    <>
      <path d="M4.5 19.5l.9-4.1L15.7 5.1a2.1 2.1 0 0 1 3 0l.2.2a2.1 2.1 0 0 1 0 3L8.6 18.6z" />
      <path d="M13.8 7l3.2 3.2" />
    </>
  ),
  // カメラ（実写）
  camera: (
    <>
      <path d="M3.5 8.6a2 2 0 0 1 2-2h2.3l1.5-2.2h5.4l1.5 2.2h2.3a2 2 0 0 1 2 2v8.9a2 2 0 0 1-2 2h-13a2 2 0 0 1-2-2z" />
      <circle cx="12" cy="12.8" r="3.5" />
    </>
  ),
  // 丸の中の ?（うまくいかないとき）
  help: (
    <>
      <circle cx="12" cy="12" r="8.6" />
      <path d="M9.6 9.6a2.5 2.5 0 0 1 4.9.7c0 1.7-2.5 2.1-2.5 3.7M12 16.9v.1" />
    </>
  ),
  // 真ん中で分けた枠（アップスケール前と比べる）
  // ろくろ（回る台と、上の器）
  wheel: (
    <>
      <ellipse cx="12" cy="17" rx="8.5" ry="3" />
      <path d="M8.5 14.6c-.6-2.2-.4-4.6 1-6.4h5c1.4 1.8 1.6 4.2 1 6.4M9.8 8.2c-.4-1 .1-2.2 1-2.7M14.2 8.2c.4-1-.1-2.2-1-2.7" />
    </>
  ),
  compare: (
    <>
      <rect x="3.5" y="5.5" width="17" height="13" rx="2" />
      <path d="M12 3v18M6.5 9.5l2 2.5-2 2.5M17.5 9.5l-2 2.5 2 2.5" />
    </>
  ),
  // サイドバーの窯出し・見本・分析: 夜なべ（三日月）・ひび割れ（割れた器）・キャラクター（人）・ワイルドカード（さいころ）・傾向（棒グラフ）
  moon: <path d="M19 14.5A7.5 7.5 0 0 1 9.5 5a7.5 7.5 0 1 0 9.5 9.5z" />,
  crack: (
    <>
      <path d="M5 8.5h14l-1.6 9.2a2 2 0 0 1-2 1.8H8.6a2 2 0 0 1-2-1.8z" />
      <path d="m12.5 8.5-1.6 3.2 2.2 2-1.4 3.3" />
    </>
  ),
  user: (
    <>
      <circle cx="12" cy="8.5" r="3.6" />
      <path d="M4.8 19.5c.8-3.6 3.7-5.6 7.2-5.6s6.4 2 7.2 5.6" />
    </>
  ),
  dice: (
    <>
      <rect x="4.5" y="4.5" width="15" height="15" rx="3" />
      <path d="M9 9h.1M15 9h.1M12 12h.1M9 15h.1M15 15h.1" strokeWidth="2.6" />
    </>
  ),
  chart: <path d="M4.5 19.5h15M7.5 16v-4.5M12 16V7.5M16.5 16v-6.5" />,
  // 重ねた板（LoRA・言葉の組）
  layers: (
    <>
      <path d="M12 3.5l8.5 4.5L12 12.5 3.5 8z" />
      <path d="M3.5 12l8.5 4.5 8.5-4.5" />
      <path d="M3.5 16l8.5 4.5 8.5-4.5" />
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
