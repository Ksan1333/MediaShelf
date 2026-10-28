# Changelog

形式は [Keep a Changelog](https://keepachangelog.com/ja/1.1.0/)、版数は [SemVer](https://semver.org/lang/ja/) に従う。

## [Unreleased]

### Added
- P0 準備: .NET 10 / WPF のソリューション雛形（Core / Data / Scanning / Playback / Reading / Games / Organizing / Platform / App / Tests）。
- 仮UIのシェル画面（ナビゲーション・空のホーム・ミニプレイヤー枠）。
- ウィンドウを表示せずに画面を PNG に書き出す `--render-snapshot`（§7.3）。
- ADR 0001（mpv 埋め込み）/ 0002（PDFium ラッパー）/ 0003（インストーラー）。
- devlog の雛形と最初の記録。
- P1-1 縦通し: フォルダー（ルート）の登録、走査、作品判定（暫定規則）、SQLite 保存、作品一覧、媒体別の絞り込み、タイトル検索、既定のアプリで開く。
- ルートをボリューム GUID で識別し、ドライブ文字が変わっても追従する。未接続のルートはオフライン表示にし、作品を消さない。
- 再走査で作品 ID を保ち、手動で直したタイトル・種類を上書きしない。消えた作品は削除せず「見つからない」にする。
- 画面書き出しの `--demo`（一時フォルダーの架空ライブラリを走査して一覧を描く）。
- ADR 0004（SQLite / MVVM）。
- ダークテーマのカード一覧（幅に合わせた列数・行単位の仮想化）と、リスト表示への切り替え。
- サムネイル表示: 画像・付属画像・ZIP の最初の画像・Windows シェルのサムネイル・EXE のアイコン。`%LOCALAPPDATA%\MediaShelf\thumbs` にキャッシュする。

### Changed
- 作品判定: 画像はフォルダーの構成に関わらず 1 枚 = 1 項目（写真）にする（CG集のまとめを廃止）。
- 作品判定: 名前が RJ 番号で始まるフォルダーは、音声を含めば階層・特典動画に関わらず 1 作品にする（EXE を含む場合を除く）。
- 作品判定: RJ で始まり中身が動画だけのフォルダーも 1 作品（動画）にする。
- DB スキーマ v2（作品にサムネイルの元を保存）。
- 開発ログを HTML に変更（`docs/devlog/index.html`）。既存の記録も変換した。
