## 変更内容

集めるの YouTube の画面で「yt-dlp を更新」を押すとアプリが落ちていたのを直した（2.23.0 で入った不具合。2026-12-01 ユーザー「youtube-dl を更新するとクラッシュする気がする」）。詳しい中身は CHANGELOG.md の [2.23.1] にある。

### Fixed

- 「yt-dlp を更新」で落ちていたのを直した
  - 進み具合を伝える部品を裏のスレッドで作っていたため、下の帯を画面のスレッドでない所から変えて落ちていた。画面のスレッドで作るようにした
  - 集めるの下の帯は、裏から呼ばれても画面のスレッドで変えるようにした

## 確認内容
- 裏のスレッドから下の帯を変えるテストを足した。直す前の作りでは落ち、直した後は通る
- `dotnet test MediaShelf.slnx -c Release`（版を上げた commit）
  - MediaShelf.Collecting.Tests：430 件すべて合格
  - MediaShelf.Tests：1 回目は DataMirrorTests の 3 件が落ちた（テストの最中に、入れてある MediaShelf が閉じてデータを書き戻していた）。その組（7 件）だけで動かし直すと、すべて合格した
  - MediaShelf.Tests をもう一度全部動かすと、1,350 件中 合格 1,339・スキップ 10・失敗 1。失敗は前からたまに落ちる NestedArchiveTests の 1 件で、その組（15 件）だけで動かし直すと、すべて合格した
- `tests/MediaShelf.Remote.Tests`（スマホから見るのサーバー）：66 本すべて合格
- DB スキーマは v39 のまま（v2.23.0 と同じ）

## 既知の問題
- コード署名をしていないため、初回の実行で SmartScreen などの警告が出ることがあります
- 実際にボタンを押して yt-dlp が置き換わるところは、実機では試していません

## 成果物（SHA-256）
```
3cbdcd50695bf09df3f0600ac9f55aa8e6a634e0f779b8d205f99b099718c62a  assets.win.json
64a3e420a3f025fc98b9d574a6a2d0c0c2745f60bf2ebe7cb3b7a9c80ea479da  MediaShelf-2.23.1-full.nupkg
1234083d3e9923ab982baa243565ced0f4bb441a468cb73e2e4fd3049490ee38  MediaShelf-win-Setup.exe
d4d34bfc63166ca38f9ea63f8f170204aaed414b18561b7817debc63cd6ff0de  RELEASES
4586b3517b49c56dccecce79ffb6b3c043651f5f39b1bab67220d4aff1b13a26  releases.win.json
```
