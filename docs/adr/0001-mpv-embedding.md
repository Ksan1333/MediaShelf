# ADR 0001: 動画・音声の再生に libmpv を使い、HwndHost で埋め込む

- 状態: 提案（P0）。入手元（下記「要確認」）はユーザー判断待ち
- 日付: 2026-10-28
- 関連: 仕様 v0.3 §5.4, §5.6, §6

## 背景

動画・アニメ・保存動画・音声を WPF アプリ内で再生する。技術は「WPF + libmpv」で決定済み（§1）。
決めるのは (1) WPF への映像の埋め込み方式、(2) .NET からの呼び出し方、(3) libmpv バイナリの入手元とライセンス。

## 確認した公式情報（2026-10-28 時点）

| 項目 | 内容 | 出典 |
| --- | --- | --- |
| mpv 最新安定版 | v0.41.0（2025-12-21） | https://github.com/mpv-player/mpv/releases |
| 安定版の配布物 | `mpv-v0.41.0-x86_64-*.zip` のみ。**libmpv（DLL・ヘッダー）は含まれない** | 同上 |
| 公式の Windows 用 libmpv | `git-release`（master の自動開発ビルド、2026-10-27 ビルド `v0.41.0-1320-gad5877eda`）に `libmpv-…-x86_64-w64-mingw32-gpl.zip` / `…-lgpl.zip`。中身は `libmpv-2.dll`＋import library＋headers。**「untested development builds」「not official releases」と明記** | https://github.com/mpv-player/mpv/releases/tag/git-release |
| ライセンス | mpv 全体は GPLv2 以降。GPL 専用部分を除いてビルドすると LGPLv2.1 以降。`-Dgpl=false` はその除外の便宜スイッチ。公式 LGPL ビルドは「LGPLv3、`-Dgpl=false` で LGPL 版 FFmpeg とリンク」 | https://github.com/mpv-player/mpv/blob/master/Copyright 、git-release 本文 |
| 第三者ビルド | shinchiro/mpv-winbuild-cmake（最新 20261021、`mpv-dev-x86_64-*.7z`）。GPL/LGPL の別は本ADRでは未確認のため不採用 | https://github.com/shinchiro/mpv-winbuild-cmake/releases |

## 決定

1. **埋め込み**: 初期は `HwndHost` で子 HWND を作り、mpv の `wid` オプションにその HWND を渡す（mpv 自身が D3D11/GPU で描画）。
   - WPF の要素は映像の上に重ならない（airspace 問題）。再生操作バーは映像領域の外に置くか、映像の上に重ねる場合は所有者付きの透明ウィンドウを別に出す。
   - 重ね表示の制約が UI 指定と合わなくなった時点で、`mpv_render_context`（OpenGL）＋ D3D 共有テクスチャ方式への移行を別ADRで検討する。
2. **呼び出し**: 第三者の .NET ラッパーは使わず、`MediaShelf.Playback` に `client.h` の必要最小限（`mpv_create` / `mpv_initialize` / `mpv_command` / `mpv_set_property` / `mpv_observe_property` / `mpv_wait_event` / `mpv_terminate_destroy`）の P/Invoke を自前で書く。
   - 理由: 利用 API が少なく、既存ラッパー（例: NuGet `Mpv.NET` 1.1.1）の保守状況とライセンスを確認するより小さく済む。イベントループは専用スレッドで回し、UI スレッドを塞がない。
   - `Playback` は `IPlayer` などのインターフェースを公開し、テストではモックを使う。HwndHost コントロールは `App` 側に置く。
3. **ライセンス**: **LGPL ビルドの libmpv のみ**使う（GPL ビルドは使わない）。`libmpv-2.dll` を動的リンクで同梱し、利用者が差し替え可能な配置にする。配布物に LGPL 全文・mpv/FFmpeg の著作権表示・使用したソースのコミット/入手先を含める。

## 要確認（ユーザー判断）

LGPL の libmpv について、公式が出しているのは**開発ビルドのみ**で、安定版 v0.41.0 には libmpv が付かない。次のどちらにするか:

- **A（提案）**: 公式 `git-release` の LGPL ビルドを特定のコミットで固定し、zip の SHA-256 をリポジトリに記録して使う。更新は手動で検証してから行う。
- **B**: v0.41.0 タグを自分たちで `-Dgpl=false`（LGPL 版 FFmpeg）でビルドする。安定版に揃うが、ビルド環境（MSYS2/MinGW 等）の整備が必要。

P0 では DLL を取得・同梱していない。P2 着手前に決める。

## 結果

- 映像の上に WPF コントロールを直接重ねられない。
- libmpv の取得は P2 で `tools/` のスクリプト化（ダウンロード → SHA-256 照合 → `lib/` へ展開）を予定。DLL はリポジトリにコミットしない。
- 映像・音声の実出力は画面なしでは確認できないため、P2 では mpv の `screenshot-to-file` によるフレーム書き出し（§7.3 で許可）と、イベント・位置保存の非GUIテストで確認する。
