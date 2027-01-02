<!-- 共通ルール（消さない） -->
> **共通ルール：** 作業の前に、Ksan1333 の全プロジェクト共通のルール（非公開リポジトリ `Ksan1333/AgentRules` の `AGENTS.md`）を読み、それに従うこと。この PC では `%USERPROFILE%\Documents\Claude\AgentRules\AGENTS.md`、ない環境では `gh api repos/Ksan1333/AgentRules/contents/AGENTS.md -H "Accept: application/vnd.github.raw"` で読める。特に、GitHub Actions は使わない（ワークフローを作らない・動かさない。テストとビルドはこの PC で行う）。Release（`gh release create`）はユーザーが実行し、エージェントは実行しない。このファイルには、このプロジェクトだけの決まりを書く。

## このプロジェクトの決まり

- 2026-12-19 から**機能を足すフェーズ**。順番と共通の決まりは `docs/design/features/00-plan.md`（データの救出は `docs/design/data-recovery.md`）。`refactoring-plan.md` の 0 章「機能を足さない」は、このフェーズの間は当てない。画面を変える前に `docs/design/ui-principles.md` を読む。
- 仕様書は `docs/spec/` に章ごとに分けてある（目次は `docs/APP_SPECIFICATION.md`）。**全部は読まず、下の表の 1〜2 個だけを読む。** 振る舞いを変えたら、そのファイルの文を今の形に書き換える（「v○ から」「前は…」を足さない。経緯は CHANGELOG）。
- `docs/history/` は過去の記録。作業では読まない（経緯を調べるときに grep で引く）。

## 作業ごとに読む仕様のファイル

| 作業 | `docs/spec/` のファイル |
| --- | --- |
| プロジェクトの分け方・DB や設定の置き場所・DB の版上げ・配布 | `overview.md` |
| 走査・作品の判定・フォルダーの設定・名前の読み取り・巻をまとめる | `scanning.md` |
| サイドバー・メディアの編集・ホーム・タブ・分けた窓・右下の進み具合 | `window.md` |
| 作品の一覧（カード・リスト・並べ替え・グループ・絞り込み・選択・右クリック・詳細ペイン） | `list.md` |
| フォルダー画面・ほかのアプリから開く・切り取りと貼り付け・落として入れる | `folders.md` |
| タグ・自動のタグ・AI のタグと年齢区分 | `tags.md` |
| ビューア・動画と音声・作品の中身の画面・ゲームの起動 | `viewer.md` |
| 新着の整理・入れる先・移動・途中で止まった操作 | `inbox.md` |
| 作者別・サイト・ダウンロード | `authors-collect.md` |
| 重複・似た画像 | `duplicates.md` |
| おすすめ | `recommend.md` |
| コレクション・鍵付きのコレクション | `collections.md` |
| 見た・読んだ記録 | `stats.md` |
| はじめの準備（試し）・作品をまとまりに分ける決まり | `library-setup.md`（本番にする形は `docs/design/features/bundles.md`） |
| 書類の中身・画像の意味で探す・文字起こし | `search.md` |
| 設定・ガイド | `settings.md` |
| 空のデータで最初から使ってみて、使いにくい所を探す（まだ始めていない計画） | `docs/design/fresh-start-review.md` |
| スマホから見る（MediaShelf Go）・作る・イベント（即売会・撮影会・お役立ち情報） | `phone-create-comike.md`（Go の画面は `docs/design/mediashelf-go.md` も） |
| 名前の変更・削除・元に戻す・ライブラリから解除 | `file-operations.md` |
| 完全バックアップ・中身の照合・ファイルの見張り（壊れたファイル）・容量を減らす変換 | `backup.md` |
| データの救出（古いディスク・.img からの取り出し） | `recovery.md`（これから足すものは `docs/design/data-recovery.md`） |
| 起動の速さ・画面が止まる（crash.log） | `performance.md`（集計は `node tools/stall-report.mjs`） |
