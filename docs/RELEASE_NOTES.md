## 変更内容

アプリのアイコンを、KsanHub のアプリでそろえたデザインにした（2026-12-01 ユーザー「PC のアイコンを最新のに入れ替えて」）。「ツール › スマホから見る」のページは幅いっぱいに使い、「棚（漫画）」のカードをなくした（2026-12-01 ユーザー「スマホから見るの画面が左に寄ってるので、全体にしてほしい。棚のセクションはいらない」）。MediaShelf Pocket 3.15.0 の本・動画の「PC」で読むフォルダーを選べるように、API を足した。詳しい中身は CHANGELOG.md の [2.22.0] にある。

### Added

- 選んだフォルダーとその下のフォルダーの動画の一覧（`GET /api/videos`）。フォルダーはいくつでも選べる。重なったフォルダーの動画は 1 回だけ出し、5,000 本まで
- 棚を、いくつかのフォルダーで絞れるようにした（`/api/shelf/works` の `folder` をくり返す）

### Changed

- アプリのアイコン：オレンジの角丸に、白い線の 2 段の棚と、共通の黄色の立てかけた 1 冊（scoop-bucket の `icons/src/mediashelf.svg` と同じ絵）。exe・インストーラー・サイドバーの左上のロゴを入れ替えた
- 「ツール › スマホから見る」のページ
  - 左に寄せずに、ページの幅いっぱいに使う
  - 「棚（漫画）」のカードをなくした。「R18 の作品をスマホの棚に出さない」は「設定」のカードに移した
  - 棚が使えないときだけ、上に理由を出す

## 確認内容
- `dotnet test MediaShelf.slnx -c Release`（版を上げた commit）
  - MediaShelf.Collecting.Tests：430 件すべて合格
  - MediaShelf.Tests：1,349 件中 合格 1,339・スキップ 10・失敗 0
- `tests/MediaShelf.Remote.Tests`（サーバーの中身）：66 本すべて合格。動画の一覧（下のフォルダー・重なったフォルダー・誤った指定）と、いくつかのフォルダーでの絞り込みを確かめるテストを足した
- アイコンとスマホから見るのページを、画面を出さずに描いて確かめた。アイコンは scoop-bucket の `icons/mediashelf.png` と同じ絵になった（docs/devlog の 2026-12-01 v2.22.0）
- DB スキーマは v39 のまま（v2.21.0 と同じ）

## 既知の問題
- コード署名をしていないため、初回の実行で SmartScreen などの警告が出ることがあります
- タスクバー・スタートメニューのアイコンは、Windows が覚えている前の絵がしばらく残ることがあります
- 本物のライブラリと実機の Pocket では、まだ試していません
- Pocket 3.15.0 の本・動画の「PC」は、この版の PC が要ります

## 成果物（SHA-256）
```
3fe1232e71555ef0d9aaa0aa4645025738f0ae66158a431d29d0dea96fe9b3b5  assets.win.json
b7bce9ced8b439505ce91f0bef64987ef9fed8ec6e8a49d289021b3a1bfea762  MediaShelf-2.22.0-full.nupkg
80d46fec1b892ae6652f339614faf9efabd8da0050e0f3f202d4f306007aa172  MediaShelf-win-Setup.exe
0bb1c5f2878b2dde5ec70d168f03ed6013489a52f140691df914bb518be28ec9  RELEASES
8e22b0ae3ac49dec9fcc2bf8205440ed6e4f27d1ad6d23614e57d37a3238a2f8  releases.win.json
```
