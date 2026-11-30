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
28062ee2bdf7fd4a03c9ff188529b6fb1f55b0940f3287d1b5a0ca6cc3efeea6  assets.win.json
d89c83b8cbe6f6a55e8e1a9936e5fc1ab79b1c954451ea58505f12b8207a546b  MediaShelf-2.22.0-full.nupkg
413bf076fcca8dd2653bfdb9d7dede8fc640f190b2f4fe537300a2cae5ee01f4  MediaShelf-win-Setup.exe
bfa2279c64c9ec5282cbe19d26d394fdd472af7faf93e78881f907620df7616b  RELEASES
0a3c517856cea77b8aa60c4f8f627448713dbd1335427650ab4b2c54c631b6cb  releases.win.json
```
