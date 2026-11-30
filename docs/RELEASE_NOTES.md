## 変更内容

スマホ（MediaShelf Pocket 3.14.0）の「本」で PC を選んだとき、PC のライブラリのどのフォルダーを読むかを選べるように、スマホから見るの棚にフォルダーの一覧と絞り込みを足した（2026-11-30 ユーザー「本や動画もスマホと PC を選べるようにして、PC を選んだらどのフォルダを読み込むか選ぶようにして」）。詳しい中身は CHANGELOG.md の [2.21.0] と docs/design/mediashelf-remote.md にある。

### Added

- スマホから見るの棚に、ライブラリのフォルダーの一覧（`GET /api/shelf/folders?parent=`）を足した
  - いちばん上はライブラリの場所（表示名）を出す
  - その下は、漫画のあるフォルダーと冊数を出す
- 棚をフォルダーで絞る `folder`（`/api/shelf?folder=`）を足した。そのフォルダーと下のフォルダーの作品を返す（シリーズは、巻が 1 つでも入っていれば出す）

## 確認内容
- `dotnet test MediaShelf.slnx -c Release`（版を上げた commit）
  - MediaShelf.Collecting.Tests：430 件すべて合格
  - MediaShelf.Tests：1,349 件中 合格 1,338・スキップ 10・失敗 1
  - 失敗した CollectBrowserStartTests の 1 件は、テストのあとの一時フォルダーの片付けが、WebView2 が使っているファイルとぶつかったもの。そのクラスだけで動かし直すと 3 件すべて合格し、この版の変更とは関係しない
- `tests/MediaShelf.Remote.Tests`（サーバーの中身）：66 本すべて合格。架空のライブラリで、フォルダーの一覧・たどった道・絞り込みを確かめる `ShelfFolderTests` を足した
- DB スキーマは v39 のまま（v2.20.0 と同じ）
- 確認の詳細は docs/devlog の 2026-11-30 v2.21.0 を参照

## 既知の問題
- コード署名をしていないため、初回の実行で SmartScreen などの警告が出ることがあります
- 本物のライブラリと実機の Pocket では、まだ試していません
- v2.20.0 の未確認のこと（トレイの操作、動いているサーバーでのページの操作、本物のスマホでつなぐ・読む・転送する）は、そのままです
- Pocket 3.14.0 の本の「PC」は、この版の PC が要ります（v2.20.0 の PC では、新しい版にするよう案内が出ます）

## 成果物（SHA-256）
```
fdfe162963ba95a443d07b9de76b7359c629b4a37d8db34ab8a7fbb16b12106b  assets.win.json
72b1f13375146f2ac562a3583f80a846f982639a9d4033af4bfaea697e3e6566  MediaShelf-2.21.0-full.nupkg
5630f79024a8c90371491ad5a08727e9bea4f3d9978b4ce3d5f29f2c40186b34  MediaShelf-win-Setup.exe
c9e29c0561892c471c6e3c6924cc8947bdacc2604c7a11ef5751e8f6c7833d95  RELEASES
eab687a4b2710855f3c61cde4d928660644a3ede85add1280648b8e070b58f0a  releases.win.json
```
