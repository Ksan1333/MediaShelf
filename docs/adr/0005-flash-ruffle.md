# ADR 0005: Flash（SWF）のゲームは同梱の Ruffle で起動する

- 状態: 採用（v0.13.0、2026-10-29）
- 日付: 2026-10-29
- 関連: 仕様 v0.3 §5.8（ゲーム）、ADR 0001（外部の部品を依存用 Release に固定する方法）

## 背景

ユーザーから「フラッシュゲームにも対応できると〇」（2026-10-29）。Adobe Flash Player は 2020 年に配布・サポートが終わっており、同梱も入手の案内もできない。SWF を動かすには互換の実装が要る。

ユーザーの選択（2026-10-29）: 「Ruffle を同梱」（候補: Ruffle を同梱 / 設定でプレイヤーを指定 / 両方）。

## 確認した内容（2026-10-29、公式）

| 項目 | 内容 | 出典 |
| --- | --- | --- |
| 製品 | Ruffle（Rust 製の Flash Player 互換。デスクトップ版は単体の `ruffle.exe`） | https://github.com/ruffle-rs/ruffle |
| ライセンス | MIT または Apache-2.0（選択）。リポジトリと配布 zip の `LICENSE.md`。第三者ライブラリのライセンスも同じファイルに含まれる | https://github.com/ruffle-rs/ruffle/blob/master/LICENSE.md |
| 版 | 正式版はなく、毎日の nightly だけ。古い nightly は消える（2026-10-29 時点で約 20 件） | https://github.com/ruffle-rs/ruffle/releases |
| 採用した版 | `nightly-2026-10-15`（`0.8.0-nightly.2026.10.15`、タグのコミット `3a2d977098afaa308f559ba4080036bb5c2b87b9`）。採用時点で 2 週間前のもの | 同上 |
| 添付 | `ruffle-nightly-2026_10_15-windows-x86_64.zip`（21,517,111 バイト。`ruffle.exe`・`LICENSE.md`・`README.md`・`setup.msi`） | 同上 |
| SHA-256 | zip `b8f68cb639d65cda307ed450e48cffb2d73a06a18abfd3791813464bec6f5341`（GitHub の digest と一致）、`ruffle.exe` `45cc1be1d9d76d27ccd051ce5470c7d455573c0f74ee50eb5c664e5bc7d26c28` | 取得して計算 |
| 使い方 | `ruffle.exe [オプション] <SWF>` で SWF を開く | 配布 zip の README.md |

## 決定

- 上の zip を、このリポジトリの依存用 Release `deps/ruffle-nightly-2026-10-15` に保管して固定する（公式の nightly は消えるため。ADR 0001 の libmpv と同じ）。`tools/get-ruffle.ps1` が zip と exe の SHA-256 を照合して `lib/ruffle/` に置く。exe はコミットしない。
- 配布物では exe の隣の `ruffle\` に `ruffle.exe` と `LICENSE.md` を置く（単一ファイルに含めない。`setup.msi` は使わない）。`THIRD-PARTY-NOTICES.txt` に Ruffle の項を載せる。
- 起動はほかのゲームと同じ: ユーザーが「起動」を押したときだけ、シェルを通さず `ruffle.exe` に SWF のフルパスを引数の配列で渡す（作業フォルダーは SWF の場所）。走査・一覧・サムネイルでは実行しない。
- 判定: `.swf` は Flash（`FileCategory.Flash`）。SWF 1 ファイル = 1 作品（ゲーム）。SWF が直下に 1 つだけで、下にほかの SWF・EXE・動画・音声・ZIP・PDF がないフォルダーは、フォルダーで 1 作品。EXE（Flash のプロジェクター）があれば EXE を優先する。
- 「既定のアプリで開く」では SWF を開かない（実行されるため）。

## 結果

- 版を上げるときは `tools/get-ruffle.ps1` の値・依存用 Release・この ADR・THIRD-PARTY-NOTICES をまとめて直す。
- nightly のため、SWF によっては動かない・表示が崩れることがある（Ruffle の対応状況による）。
- 実際の起動（ウィンドウが開く）は自動テストでは確かめない（画面操作の禁止。偽の起動部品で、渡す内容だけを確かめる）。
- アプリ制御（Windows のポリシー）で新しい exe が止められる環境では、Ruffle が起動できないことがある。
