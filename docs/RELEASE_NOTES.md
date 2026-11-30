## 変更内容

YouTube の画面に「yt-dlp を更新」を置き、「保存できる画質が見つかりませんでした」と出たときの説明を、yt-dlp を更新して「再開」する案内に直した（2026-12-01 ユーザー「最新にするボタンを YouTube のサイト画面にもおける？」）。スマホから見るの棚に、MediaShelf Pocket 3.16.0 がフォルダーをたどって見るための指定と、表紙を長く覚えておくための版を足した。詳しい中身は CHANGELOG.md の [2.23.0] にある。

### Added

- 集めるの YouTube の画面の見出しの右に「yt-dlp を更新」
  - 「設定」の「自動で入手・更新」と同じく、配布元の最新を SHA-256 で照合して yt-dlp だけを置き換える
  - 前と後の版を出す。保存中で置き換えられないときは「保存が終わってから」と出す
- 棚の一覧（`/api/shelf/works`）の `exact=1`：選んだフォルダーにじかにある本だけを返す

### Changed

- 棚の表紙の道に中身の版（`?v=`）を付け、版が付いた表紙は 1 年覚えてよいと答える（前は 1 日で取り直していた）

### Fixed

- 「保存できる画質が見つかりませんでした」の説明を直した
  - 2026-12-01 に調べると、Node.js は見つかっていた。yt-dlp 2026.10.26 が YouTube の暗号を解く途中で失敗していたのが原因で、2026.11.23 では解けた
  - そこで、まず「yt-dlp を更新」で最新にしてから「再開」するよう案内する

## 確認内容
- `dotnet test MediaShelf.slnx -c Release`（版を上げた commit）
  - MediaShelf.Collecting.Tests：430 件すべて合格
  - MediaShelf.Tests：1,349 件中 合格 1,338・スキップ 10・失敗 1
    - 失敗は CollectBrowserStartTests の 1 件。後片付けで一時フォルダーの lockfile を消せなかったもの（WebView2 が閉じきる前に消そうとした）
    - その組（3 件）だけで動かし直すと、すべて合格した
- `tests/MediaShelf.Remote.Tests`（サーバーの中身）：66 本すべて合格。じかにある本だけを返すことと、表紙の道の版を確かめるテストを足した
- YouTube の画面を、画面を出さずに架空のデータで描いて確かめた（docs/devlog の 2026-12-01 v2.23.0）
- DB スキーマは v39 のまま（v2.22.0 と同じ）
- 発行元は Ksan1333（exe の「会社」とインストーラー）

## 既知の問題
- コード署名をしていないため、初回の実行で SmartScreen などの警告が出ることがあります
- 「yt-dlp を更新」を押して本当に置き換わるかは、実機では試していません
- Pocket の本で RAR が出ない件は、この版では直っていません。RAR の多いフォルダー（E:\@KSAN\2_manga）がライブラリに登録されていないためで、RAR を読む仕組み自体は棚にもあります

## 成果物（SHA-256）
```
c2c8f3b84be5c8ed72f0f0a3142c76c288e330f84b9c60a38ccba66f08d52c25  assets.win.json
5d97c502bd06e37faa5bff63036b1d8b79fa92c8c5a73add8b3b7564a9bfb980  MediaShelf-2.23.0-full.nupkg
4ccb4ec90d2170e82a5687fc811ec687e9b9c86bb4a0a63958f506695dd6b64c  MediaShelf-win-Setup.exe
5a36eebba15ecb3707d1092a424ab24272d65f2cdb25fc64588adcb36c21f79c  RELEASES
5113f8280ce82918f4918cac3374895f6af70d1a888da19f77257a8e16600dae  releases.win.json
```
