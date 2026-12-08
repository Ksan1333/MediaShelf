## 変更内容

アプリのアイコンを、KsanHub のアプリでそろえる新しい決まり（左上＝ジャンルの色の三角、右下＝技術の色の丸、残りはアプリ固有。scoop-bucket の `docs/icons.md`）に描き直した見た目だけの変更です。動き・データは 3.1.1 と同じです。詳しい中身は CHANGELOG.md の [3.1.2] にあります。

### Changed

- アプリのアイコン（exe・インストーラー・タスクバー）とサイドバーの左上のロゴ：暗い紫（#3B1F33）の地に白い線の棚、左上にジャンル「メディア」のピンク（#FF5CC8）の三角、右下に技術「Desktop」の青（#5B8DEF）の丸。前の決まりの共通の黄色（#FAC775）はやめました
- MediaShelf Go（スマホから見る画面）のホーム画面・タブのアイコン：同じ地に白い線の開いた本、右下に技術「Web」の橙（#FF9900）の丸。画面のファイルを覚え直すように Service Worker の覚えの名前を `msgo-shell-v8` にしました。iPhone のホーム画面のアイコンは、ホーム画面から消して足し直すと変わります

## 確認内容
- `dotnet test MediaShelf.slnx -c Release`（版を上げた内容で、この PC で。GitHub Actions は使っていません）
  - MediaShelf.Collecting.Tests：439 件すべて合格
  - MediaShelf.Tests：1,398 件中 合格 1,388・スキップ 10・失敗 0（1 回目は KsanHub のビルドと同時に回して、データの写し（DataMirrorTests）3 件と動画のコマ（VideoFrames）1 件が落ちた。アイコンと関係のない所で、単独でも全体でも回し直して通った）
- サイドバーのロゴを `tools/render-snapshot.ps1 -Demo -Scale 2.0` で描いて見た（窓は出していない。docs/devlog/img/2026-12-08-v312-sidebar-logo.png）
- `MediaShelf.ico` の 16・32・48・256px と、MediaShelf Go の icon-192・icon-512・apple-touch-icon を画像にして見た（docs/devlog/img/2026-12-08-v312-ico.png・2026-12-08-v312-go-icons.png）。32px 以上は棚・三角・丸がはっきり見える
- DB スキーマは v41 のまま

## 既知の問題
- コード署名をしていないため、初回の実行で SmartScreen などの警告が出ることがあります
- 16px のアイコンでは、三角と丸は見えますが、棚の線はつぶれて白っぽいかたまりになります
- 実機のタスクバー・スタートメニュー・スマホのホーム画面での見え方は確かめていません（Windows がアイコンを覚えているので、変わるまで少しかかることがあります）

## 成果物（SHA-256）
```
9053ec69669acd766e75701ef3500ea77eb9f64d906b6b7312b784b52e0c80a5  assets.win.json
588ad4783428e76422f57aa6af0dc6bbe5612a4d5531018fe26dbf3be1f160bc  MediaShelf-3.1.2-full.nupkg
d22694bf2f793100732556075b7540ce7ac0e8d4bf30a549f72c93a5893688d2  MediaShelf-win-Setup.exe
8d92e42b7f5902236104c1773c5881c989cfad7de032139029c5b1bb1bfd2ff8  RELEASES
ef7358d4c3b1bcd261851c6c4f42a055efa55cecb005fa442368251f7423bba6  releases.win.json
```
