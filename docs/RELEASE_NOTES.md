## 変更内容

YouTube の保存が「Sign in to confirm you're not a bot」（ボット判定）で止まって進まない問題を直した（2026-12-06 ユーザー報告「YouTube のダウンロードをするときに bot 判定される。友人のアプリで起きてる」）。詳しい中身は CHANGELOG.md の [3.1.1] にある。

### Fixed

- 設定の「YouTube のログイン（cookie）」に「MediaShelf のブラウザでログイン（おすすめ）」を足した。選ぶと出る「YouTube にログイン」で、集めるの「URL から保存」に Google のログインのページを開く。ログインすると、保存のたびにアプリ内のブラウザの YouTube の cookie（`.youtube.com` のものだけ）を yt-dlp に渡し、終わったら消す。Chrome・Edge の cookie は暗号化で読めず、Firefox もない PC ではログインの cookie を渡す方法がなかった
- ボット判定のときの説明を、cookie を渡していなければ上の設定へ、渡していればログインし直しへ案内するようにした

### 使い方（ボット判定で止まったとき）

1. 設定 → 集める →「YouTube のログイン（cookie）」で「MediaShelf のブラウザでログイン（おすすめ）」を選ぶ
2. 「YouTube にログイン」を押し、開いたページで Google にログインする
3. ダウンロードの画面で、止まっている YouTube の保存を「再開」する

## 確認内容
- `dotnet test MediaShelf.slnx -c Release`（版を上げた commit 35cc5f20 の内容）
  - MediaShelf.Collecting.Tests：439 件すべて合格
  - MediaShelf.Tests：1,398 件中 合格 1,388・スキップ 10・失敗 0（1 回目は動画のスクラブと SQLite の disk I/O の 2 件が落ちたが、今回の変更と関係のない所で、単独でも全体でも回し直して通った）
- 足したテスト：YouTube のログインの判定（youtube.com の SAPISID）、cookie を使う設定か、ボット判定の説明の出し分け、設定の欄の「YouTube にログイン」の出し入れと、押すとログインのページを開くこと
- 設定の欄を RenderTargetBitmap で描いて見た（docs/devlog/img/2026-12-06-v311-youtube-login.png）
- DB スキーマは v41 のまま

## 既知の問題
- コード署名をしていないため、初回の実行で SmartScreen などの警告が出ることがあります
- アプリ内のブラウザ（WebView2）で Google に実際にログインできるかは確かめていません（Google は埋め込みのブラウザでのログインを断ることがあります。断られたときは、Firefox から読み込むか cookies.txt を使ってください）
- ログインした cookie を渡しても、アクセスが多すぎるとボット判定は出ます（そのときは数時間おいて「再開」）。アカウントが制限されることもあるので、大量に保存するときは普段使わないアカウントがおすすめです

## 成果物（SHA-256）
```
e60569e424cba490b190b895586684d90e2dcf4438115d9913866a8d9bbce4cc  assets.win.json
63053030daaa77195efb59b3c3db96e1acc93eaac4b9e10a1605833426b45c04  MediaShelf-3.1.1-full.nupkg
6d7003ae740c7e7c70df4dcbac266c62c3425333dd23620f75a0f5f4664b4c38  MediaShelf-win-Setup.exe
bed188875f6f0a8ce6a0c4027f39cea7d78e52a39ebbe77beef9241d0d112498  RELEASES
713dcb2cdbfa87e13f8651ef91e8ee21565c2b9e2306d4be1f591a513605e6cd  releases.win.json
```
