# MediaShelf — Claude新規開発引き継ぎ

作成日: 2026-10-28 / 文書版: 0.1 / 状態: 新規開発用の仕様案（未実装）

**MediaShelf（メディアシェルフ）** は、音声作品・動画・マンガ・ゲームを、ひとつの本棚のように管理するWindowsアプリの仮称です。旧PixVaultを改名するだけではなく、「ファイル一覧」から「作品とその関連ファイルの管理」へ設計を作り直します。

名前は変更可能な提案で、名称の商標・配布名の利用可否は未調査です。アプリの実装、インストーラー、ユーザーデータはこの引き継ぎには含みません。

## Claudeへ渡す方法

1. この `MediaShelf` フォルダー全体をClaudeの新しい開発環境へコピーします。
2. `CLAUDE_START_PROMPT.md` の内容を最初の依頼として渡します。
3. Claude Codeを使う場合は、このフォルダーの `CLAUDE.md` を新しいリポジトリのルートにも配置します。
4. 新アプリは旧Galleryとは別のリポジトリ・DB・設定領域に作ります。

Claudeがローカルフォルダーを直接読めない環境では、添付できるMarkdown・JSON・参照ファイルを渡してください。自動的なClaude連携やアップロードは行っていません。

## 読む順番

| ファイル | 内容 |
| --- | --- |
| [PRODUCT_BRIEF.md](PRODUCT_BRIEF.md) | 名前、目的、ユーザー要望と仮定を短く整理 |
| [APP_SPECIFICATION_v0.1.md](APP_SPECIFICATION_v0.1.md) | 新アプリの機能仕様。旧仕様を読まなくても理解可能 |
| [DATA_MODEL_v0.1.md](DATA_MODEL_v0.1.md) | 作品・ファイル・再生位置・整理履歴のデータ契約 |
| [IMPLEMENTATION_PLAN.md](IMPLEMENTATION_PLAN.md) | 実装順序と受け入れ試験 |
| [LEGACY_HANDOFF.md](LEGACY_HANDOFF.md) | 旧実装から使える考え方と持ち込まない部分 |
| [CLAUDE.md](CLAUDE.md) | 開発時の継続指示 |
| [CLAUDE_START_PROMPT.md](CLAUDE_START_PROMPT.md) | 最初に貼り付ける依頼文 |
| [examples/catalog.sample.json](examples/catalog.sample.json) | 全媒体を含む架空のデータ例 |
| [examples/organize-plan.sample.json](examples/organize-plan.sample.json) | 実行しない整理計画の例 |
| [reference/](reference/) | 旧仕様・開発ルール・小さな参考ソース |
| [MANIFEST.json](MANIFEST.json) | 配布ファイルのサイズとSHA-256 |

## 決まっていることと未決定事項

ユーザーが求めているのは、DLsite音声フォルダー、アニメ動画、YouTube DL由来のローカル動画、ZIP/PDFマンガ、ゲームEXE等の一括閲覧と簡単な整理、新規開発のための名前と簡潔な仕様です。保存先は本フォルダーで了承済みです。

MediaShelfという名前、Windows優先、作品中心の構成、実装段階、技術候補は本資料での提案です。技術スタックは未確定。既存にC#/WPF試作がありますが、その採用をユーザー決定として扱いません。

初期範囲の「YouTube DL動画」は保存済み動画と付属メタデータの取り込みを意味します。YouTubeからの新規ダウンロード機能、DLsiteへのログインや購入履歴の取得は別途決定する拡張です。

## 今回の成果物の状態

文書、架空サンプル、参照ファイルの引き継ぎセットです。新アプリの動作確認・ビルド・配布は未実施。旧アプリの未コミット変更と既存仕様書は変更していません。旧アプリDB、実メディア、アカウント情報、依存ライブラリ、ビルドキャッシュは含めません。

このセットは実行可能なプロジェクトではありません。`MANIFEST.json` のハッシュはコピー時の破損確認用であり、電子署名ではありません。
