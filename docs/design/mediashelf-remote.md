# MediaShelf.Remote（スマホから見るためのサーバーの中身）

設計書「MediaShelf × MediaRelay 統合」（Claude のドキュメント）の 3・4・5・9 章の段階 1 のうち、Windows に依存しない部分。
2026-11-30、クラウドの作業環境で作った（ユーザー「続きやってほしいできるとこまで」）。

## 今の状態（2026-11-30）

- `src/MediaShelf.Remote`（net10.0）：MediaRelay の `pc/core`（Rust）のうち、サーバー・ペアリング・公開フォルダー・受信・日時・
  サムネイル・低画質版・ZIP を C# に移し、棚の API（`/api/shelf/...`）とシリーズのまとめを足した。
  MediaShelf Go の画面（`src/MediaShelf.Server/web/`）を埋め込んで配る。
- NuGet のパッケージを使わない（.NET と ASP.NET Core の Kestrel だけ）。クラウドの作業環境は NuGet に届かないので、
  こうするとここでもビルドとテストができる。SQLite は OS か MediaShelf に入っているもの（e_sqlite3 → winsqlite3 → libsqlite3）を
  直接呼ぶ（`Data/NativeSqlite.cs`）。MediaShelf のインストール先には Microsoft.Data.Sqlite の e_sqlite3.dll があるので、それを使う。
- `tests/MediaShelf.Remote.Tests`：MediaRelay の Rust のテスト（api/tests.rs ほか）を写したもの 57 本。Linux で全部通る（2026-11-30 の続きで、NetworkHost・管理 API のクライアント・mDNS を足して 65 本）
  （ffmpeg があるときはサムネイル・低画質版も）。Windows では未確認。
- 2026-11-30（同じ日の続き。ユーザー「pcとAndroid版をやってください ビルド等は後でコードからやります」）：PC で動かす部分を
  `src/MediaShelf.App/Remote/` に書いた（下の「PC の部分」）。**クラウドの作業環境には WPF がないので、この部分はビルドもしていない**
  （Windows で `dotnet build` と動作の確認がいる）。
- 2026-11-30（夜。この PC の Windows）：ビルド（警告 0）・`dotnet test`・Remote.Tests 65 / 65 を通し、下の「Windows で確かめたこと」の誤りを直した。

## 作り

| 場所 | 中身 | 元（MediaRelay） |
| --- | --- | --- |
| `RemoteServer.cs` | 起動（Kestrel）・つないでよい相手（LAN と Tailscale だけ）・エラーの JSON・gzip・共有の状態 | `server.rs`・`api/mod.rs` |
| `RemoteSettings.cs` | `settings.json`（ポート 8766・PC の名前・ffmpeg の場所・一時停止） | `settings.rs` |
| `RemoteHost.cs` | Windows に頼る操作の口（Tailscale の IP・Wake-on-LAN・自動起動・フォルダーを選ぶ窓・エクスプローラー） | `os.rs`・`wake.rs`・`tailscale.rs` |
| `Data/` | SQLite の包みと `remote.db`（公開フォルダー・端末・日時のキャッシュ・受信の途中・転送履歴） | `db.rs` |
| `Files/` | パスの検証・ファイルの種類・撮影日時（EXIF：JPEG・HEIC・PNG・WebP・TIFF、動画：mvhd）・日時の読み書き | `paths.rs`・`media.rs`・`filetimes.rs` |
| `Security/` | ペアリング（6 桁・5 分・5 回）・トークン・つないでよい相手・家か外出先か（`TailscalePlaces`） | `pairing.rs`・`net.rs` |
| `Media/` | ffmpeg・サムネイル・動画の低画質版・ZIP（NTFS の日時欄つき。自分で書く） | `ffmpeg.rs`・`thumbs.rs`・`lite.rs`・`zipper.rs` |
| `Api/` | MediaRelay と同じ道（`ping`・`pair`・`me`・`roots`・`list`・`thumb`・`preview`・`file`・`zip`・`lite`・`folder`・`upload/*`・`admin/*`）と棚（`shelf/*`）・画面 | `api/*.rs` |
| `Files/TakenDates.cs`・`Files/TextFile.cs` | 撮影日時を、待たせる分と裏で読む分に分けて読む・文字のファイルを読む（UTF-8・UTF-16・Shift_JIS）。2026-12-16 | 新しい |
| `Shelf/IComike.cs`・`Shelf/IBookFiles.cs`・`Shelf/FileBooks.cs` | コミケモードを読み書きする口・公開フォルダーの書庫と PDF を本として読む口（下の「2026-12-16 に足した」） | 新しい |
| `Shelf/` | `IShelf`（棚を読む口）・`SeriesGrouper`（巻をシリーズにまとめる。設計書 5.1）・`ShelfService`（一覧・シリーズ・続きから・保存の目録） | 新しい |

MediaRelay から変えたところ：

- `ping` のアプリ名は `MediaShelf`。Cookie は `ms_token`・`ms_owner`。受信途中のフォルダーは `.mediashelf-uploads`（`.mediarelay-uploads` も開かせない）。
- 日時の見出しは `X-MediaRelay-Modified` などのまま（Android のアプリがこの名前で読む）。ZIP の名前は `MediaShelf-日時.zip`。
- `ping` に PC の時刻（`now`）を足した。`me` に `place`（`home`・`away`）を足した。
- 更新の確認・入れ直し（`admin/update/*`）は持たない（MediaShelf は KsanHub と Velopack で更新する）。
- 小さい JSON も gzip になる（ASP.NET Core の決まり。MediaRelay は 512 バイト未満を縮めなかった）。

### 家か外出先か（設計書 9.1）

iPhone はいつも `tailscale serve`（`https://…ts.net`）で開くので、PC にはループバックから届く。`tailscale serve` が付ける
`X-Forwarded-For`（端末の Tailscale のアドレス）で端末を特定し、`tailscale status --json` のその端末の `CurAddr` が家の LAN のアドレス
（192.168.x など）なら `home`、中継（空）や外の回線なら `away`。答えは 30 秒覚える。CLI が見つからない・端末が分からないときは `away`
（モバイル通信かもしれないとみなす）。Android が Tailscale のアドレスで直接つないだときも、同じ表で決める。
**実際の `tailscale serve` が `X-Forwarded-For` を付けるかは、まだ確かめていない**（段階 2 のはじめに PC で確かめる。付けなければ
`Tailscale-User-Login` だけを見て `away` になる。設計書の決めごとどおり、そのときは既定を「制限しない」にして手で切り替える）。

### 棚（設計書 4.2〜4.4・5 章）

- `IShelf` は library.db から事実だけを返す（作品・ページ・表紙・続きから・しおり・シリーズの手直し）。外の端末に見せない作品（9.3）はここで出さない。
- `SeriesGrouper`：名前を NFKC でそろえ、巻の印（`第N巻`・`N巻`・`vol.N`・`v01`・`(N)`・`[N]`・末尾の数字・漢数字・`上/中/下`・`前編/後編`・`完`・`最終巻`）を外した残りが同じで、
  作者が同じか同じフォルダーのものを 1 つのシリーズにする。2 冊以上のときだけ。番号がぶつかった巻は「重複」。手で直したもの（`SeriesOverride`）が先。
  シリーズの ID は「作者（なければフォルダー）＋シリーズの鍵」のハッシュなので、走査し直しても変わらない。
- 続きから：端末は「読んだ時刻（`clientTime`）」と「送った時刻（`sentAt`）」を送り、PC は `今 −（sentAt − clientTime）` を読んだ時刻にして、
  残っているものより新しいときだけ書く（端末の時計がずれていても、新しいほうが残る）。サーバーが書いたら、開いている本体に名前付きパイプの `viewed` で伝える。
- 動画・音声の続きから：`GET /api/playback?root|work&path` は `position`（ミリ秒）と `ago`（何ミリ秒前か。端末の時計を使わずに比べられる）、`PUT /api/playback` は
  `root|work`・`path`・`position`・`finished`・`clientTime`・`sentAt`。曲の番号は PC が `path` から求め、本体と同じ `work_progress` に書く。
- ページ：`w` があれば長い辺を `w` px までに縮めた JPEG（キャッシュに覚える）、なければ元のまま（HEIC など、ブラウザーが出せない形式は JPEG にする）。
- 保存の目録（`package`）：`compact` は 1,800 px・品質 80 のページの URL と、大きさの見積もり（元の大きさと 450 KB の小さいほう）。

## 確かめたこと（2026-11-30、クラウドの作業環境の Linux）

- `dotnet run -c Release --project tests/MediaShelf.Remote.Tests`：57 / 57 通過。MediaRelay の API のテスト（LAN の外を断る・ペアリング・公開フォルダーの検証・
  フォルダーを作る・一覧と撮影日時・ダウンロードと Range・ZIP の中の日時・受信の続きから・同じ中身を送らない・壊れた中身を保存しない・
  一時停止・Tailscale からのペアリングを断る・サムネイルと縮めた表示・gzip と 304・低画質版）に、HEIC・PNG・WebP の EXIF、家か外出先か、
  シリーズのまとめ、棚の API（一覧・シリーズ・ページ・続きからの時計のずれ・しおり・手直し・保存の目録）を足した。
- `--serve` で本物のサーバーを立て、MediaShelf Go の画面を headless の Chrome（iPhone の幅）で通した：棚の一覧と表紙・シリーズ・
  ビューア（ページ・タップでめくる・3 秒後に PC へ続きから）・検索・転送の公開フォルダー・写真の表示・動画の再生・ZIP の保存・
  9 MB の送信（8 MiB ずつ 2 回）・フォルダーを作る・外出先（`X-Forwarded-For` の端末が分からない）で保存済みだけになり、「今は Wi-Fi」で
  表紙を 240 px・品質 70 で読むこと。画面のエラーと 500 は 0 件。
- Windows での動き（作成日時の書き込み・winsqlite3/e_sqlite3・ジャンクション）は未確認。

## PC の部分（`src/MediaShelf.App/Remote/`。2026-11-30 に書き、同じ日に Windows でビルドした）

設計書では窓なしの別の exe（`MediaShelf.Server.exe`）だったが、**MediaShelf.exe の別の起動（`MediaShelf.exe --server [--hidden]`）にした**。
MediaShelf 本体の部品（ライブラリ・本を開く・サムネイル・作業用の写し DataMirror）をそのまま使え、Velopack の配布物も増えないため。
窓のある MediaShelf とは別のプロセスで、1 つだけ動く。
2026-11-30（ユーザー「スマホから見るはツールに組み込んで、別ウインドウで開かないように」）から、サーバーは窓を持たず、設定は MediaShelf 本体の左の一覧の
「ツール › スマホから見る」のページで行う。サーバーは今までどおり別のプロセスでトレイに常駐する（本体を閉じても見られるように。ユーザーが選んだ）。

| ファイル | 中身 |
| --- | --- |
| `ServerMode.cs` | `--server` の入口（名前付きの Mutex で 1 つだけ・起こし直す／終わるのイベント）と `ServerHost`（データの場所・サーバーの起動と再起動・トレイ・`server.json` を書く・終わるときの書き戻し） |
| `ServerControl.cs` | ほかのプロセスから操作する：動いているか・起こす・起こし直す・本体のページを開く（`--remote-page`）・終わってもらう（`--server-quit`）・Windows の起動時の起動（`HKCU\...\Run` の「MediaShelf Server」） |
| `LibraryShelf.cs` | `IShelf` の実装（下）と、`IBookFiles`（公開フォルダーの書庫・PDF を本体と同じ読み方で開く。棚にある作品のファイルなら、その作品の ID を返す） |
| `PhoneComike.cs` | `IComike` の実装：`collect.db` と `collect\comike` のファイルを読み、印とメモを PC のコミケモードと同じ所に書く（2026-12-16） |
| `WindowsRemoteHost.cs` | `IRemoteHost`：ネットワークは `NetworkHost`（MediaShelf.Remote。Linux でテスト済み）、起動時の起動・フォルダーを選ぶ窓・エクスプローラーを足す |
| `WpfImageResizer.cs` | `IImageResizer`：WPF の画像の部品（WIC）で JPEG・PNG・GIF・BMP・TIFF・WebP を縮める。EXIF の向きを直す。透明は白の上に置く |
| `TrayIcon.cs` | タスクトレイ（Shell_NotifyIcon を直接呼ぶ。WinForms は使わない）。ダブルクリックで本体の「スマホから見る」のページ、右クリックで「設定を開く（MediaShelf）・一時停止・終了」 |
| `ServerLink.cs` | サーバーと本体の受け渡し：`%LOCALAPPDATA%\MediaShelf-cache\remote\server.json` に、サーバーのプロセスの番号・ポート・持ち主の鍵（DPAPI で暗号）・止まった理由・版。サーバーが起動・起こし直し・終わるたびに書く（終わるときは消す） |
| `RemotePage.cs` | 本体の「ツール › スマホから見る」のページ（コードで組み、色とボタンは本体のテーマ）。ペアリングのコード・端末・公開フォルダー・棚・外からつなぐアドレス・設定・転送の記録。`server.json` を読み、操作は全部、持ち主の鍵で管理 API を呼ぶ（`RemoteAdminClient`）。見えている間だけ 3 秒ごとに読み直す。サーバーが止まっていれば「サーバーを起動」 |

決めたこと：

- **データの場所**：MediaShelf 本体と同じ場所（SSD の作業用の写しを使っているならそちら）の `remote\`。サーバーは場所を移さず、SSD に写し直さない
  （`DataMirror.Prepare(..., allowSeed: false)`）。終わるとき、作業用の写しを使っていて本体が動いていなければ、`.ksanhub` へ書き戻す。
  本体が動いていれば、本体が閉じるときに書き戻す。キャッシュ（サムネイル・低画質版・ページの数）は `%LOCALAPPDATA%\MediaShelf-cache\remote\`。
- **持ち主の鍵**は起動ごとに作る。~~サーバーのプロセスの中だけで持つ（ファイルに書かない）。管理の窓が同じプロセスにあるため。~~
  2026-11-30 に変えた（ユーザーが選んだ）：設定のページが本体のプロセスに移ったので、`server.json` に **Windows の DPAPI（今のユーザー）で暗号にして**書く。
  同じ Windows のユーザーでなければ読めない。ファイルを書いたプロセスがもう動いていなければ、本体はサーバーが止まっていると見る。
- **DB の版を上げない**：続きからの「読み終えた」と端末の時計に直した時刻は `remote_progress`、シリーズの手直しは `remote_series` の表に置き、
  開くたびに `CREATE TABLE IF NOT EXISTS` で作る（`works_token` と同じやり方。版を上げると 1.7GB の複製を作り、`SchemaVersion == 39` のテストも変わるため）。
  ページと時刻は今までの `work_progress` に書くので、PC の MediaShelf の続きからと同じものになる。サーバーは DB の版が合わなければ棚を出さず、
  1 分ごとに確かめて、本体が版を上げたら起こし直す。
- **出す作品**：種類が漫画で、ドライブがつながっていて、隠していないメディアのどれかに入っているもの。設定の「R18 の作品をスマホの棚に出さない」（既定は出す）。
  28 万件を全部読まないよう、漫画の ID だけを先に引いてから読む。本体が書き込み中（走査など）は印がすぐ変わるので、読み直すのは 10 秒に 1 回まで。
- **ページの数**は裏で数えて `page-counts.json` に覚える（一覧のたびに本を開くと遅い）。まだ数えていない本は一覧で 0 ページになり、開いたときに数える
  （`ShelfService.Work`）。ページごとの大きさは作品の大きさをページの数で割った見積もり。見開きにしないページは 1 ページ目（本体の既定）。
- **開いた本**は 4 冊まで開いたままにし、5 分使わなければ閉じる。表紙は本体のサムネイル（`thumbs\`）を JPEG にしたもの、なければ 1 ページ目。
- **起動**：初めて起動したときに「Windows の起動時に起動」を入れる（既定。本体の「スマホから見る」のページで外せる）。MediaShelf を開いたとき、これが入っていてサーバーが
  動いていなければ裏で起こす（更新のあと・トレイから終了したあと）。一度も「スマホから見る」を開いていなければ、登録がないので何もしない。
- **更新・入れ替え**：Velopack の更新とアンインストールの前に、サーバーに終わってもらう（`OnBeforeUpdateFastCallback`・`OnBeforeUninstallFastCallback`。
  アンインストールでは起動時の起動も外す）。`tools/publish-local.ps1` は入れ替える前に `MediaShelf.exe --server-quit` を呼ぶ（終了を頼むだけ）。
  Velopack の `--framework` に `net10.0-x64-aspnetcore` を足した（ASP.NET Core のランタイムを入れてもらう）。
- **mDNS**：`MdnsAdvertiser`（MediaShelf.Remote。NuGet を使わない小さな応答器）で `_mediashelf._tcp.local.` を名乗る。家の LAN の IPv4 だけ。
  5353 番が開けなければ名乗らない（Pocket は IP を手で入れればつながる）。
- 本体の設定の「その他」に「スマホから見る」を足した（「スマホから見る を開く」で「ツール › スマホから見る」のページへ。2026-11-30 まではサーバーの窓を出していた）。
- **トレイの「設定を開く」**は `MediaShelf.exe --remote-page` を起こす。本体が動いていれば、1 つだけ動かす仕組み（名前付きパイプ）が `<remote-page>` を渡し、
  本体は前に出てそのページを開く。動いていなければ本体が起動してそのページを開く。ページの「サーバーを再起動」は名前付きのイベント（`Local\MediaShelf.Server.Restart`）で頼む。
- ページのフォルダーを選ぶ窓は本体の窓を親にして出す。ブラウザーの管理の画面（`/admin`）から頼まれたときだけ、サーバーが親なしで出す。

Windows で確かめたこと（2026-11-30。窓は出さずに、一時のコードで）：

- `WpfImageResizer`：EXIF の向き 1・3・6・8 の JPEG・透過 PNG（透明が白になる）・4000×3000 の PNG・WebP（不透明と透過。ffmpeg の libwebp で作った見本）から JPEG を作れる。
- `LibraryShelf`：本物の library.db を読み取り専用で一時フォルダーに写した DB で、漫画 13,896 冊の一覧（1.7 秒）・ページの数・ページ・表紙・PDF のページ・
  続きからの保存（`work_progress` に入り、本体の `CatalogStore.GetProgress` で同じページが読める）・読み終えた・しおり・シリーズの手直し。
- `RemoteWindow`：見本の状態を描いて PNG にし、文字は最小 13px、地と文字のコントラストは最小 5.0、横のはみ出しなし。
- 2026-11-30（窓をやめたあと）：`RemotePageTests`（受け渡しのファイルの鍵が平文で入らない・書いたプロセスがなければ止まっていると見る・見本を描いて 13px 以上・地との差 4.5 以上）と、
  `--render-snapshot --demo --page スマホから見る`（本体のテーマで見本を描く）で確かめた。
- `--server-quit`：サーバーが動いていなければ、窓を出さずに 0 で終わる。
- 直したもの：PDF の本のページが 500 になっていた（`ReadPage` を持たないので描いて JPEG にする）・トレイの右クリックでメニューが 2 回開く
  （VERSION_4 は WM_RBUTTONUP と WM_CONTEXTMENU の両方が来る）・窓のボタンにマウスを乗せると地が水色になり白い字が読めない（ボタンの形を自前にした）・
  `publish-local.ps1` が入っている古い版の exe に `--server-quit` を渡していた（古い版はふつうに窓を出して止まる。今作った exe で頼み、サーバーが消えるのを 10 秒待つ）。

まだのもの・分かっている問題：

- 画面を操作しないと確かめられないもの（トレイのアイコンとメニュー・フォルダーを選ぶ窓・実機でのペアリング・棚・読む・転送・mDNS で見つかるか）と、Velopack のフックは、実機で確かめる。
- サーバーが `.ksanhub` 側（作業用の写しなし）で動いている間に本体を開き、本体が SSD に写し直すと、そのあとサーバーが書いた続きからは、
  本体が閉じるときの書き戻しで上書きされる（サーバーを起こし直せば作業用の写しを使う）。
- 巻ごとの書庫をまとめた書庫の巻 ID（`作品 ID:n`）はまだ（今は 1 冊として出す）。PC の MediaShelf との変更の知らせ（名前付きパイプ）もまだ。
- MediaRelay からの移行（10 章：公開フォルダー・端末の引き継ぎ）はまだ。
- Windows で `dotnet run -c Release --project tests/MediaShelf.Remote.Tests` を回した（2026-11-30、65 / 65 通過。作成日時・ジャンクションのテストも Windows で通った）。


> 2026-11-30 に足した：`GET /api/shelf/folders?parent=<id>` はライブラリのフォルダーの一覧（`parent` がなければ場所の一覧 `{id, name, count}`、あれば `path`（たどった道）・`folders`（中のフォルダーと冊数）・`here`（そのフォルダーの直下の冊数））。id は `<場所の id>/<相対パス（\ 区切り）>`。`/api/shelf` に `folder=<id>` を付けると、そのフォルダーと下のフォルダーの作品だけを返す（シリーズは巻が 1 つでも入っていれば出す）。MediaShelf Pocket の「本」の「PC」が使う。

> 2026-12-01 に足した：`GET /api/videos?f=<公開フォルダーの id>:<相対パス>`（`f` はくり返せる。50 個まで）は、選んだフォルダーとその下のフォルダーの動画を `items`（`root`・`rootName`・`dir`・`name`・`size`・`modified`・`taken`・`mime`）で返す。重なったフォルダーの動画は 1 回だけ、5,000 本を超えたら `truncated`。撮影日時は `/api/list` と同じキャッシュを使う。`/api/shelf/works` の `folder` はくり返せて、どれかのフォルダーの下の作品を返す。どちらも MediaShelf Pocket の「動画」「本」の「PC」が使う。

> 2026-12-01 に足した（2 つ目）：`/api/shelf/works` の `exact=1` は、`folder` にじかにある作品だけを返す（Pocket が開いているフォルダーの本を出し、下のフォルダーは `/api/shelf/folders` で並べる）。表紙の道（`cover`）は `…/thumb?v=<作品の版>` になり、`v` があれば `Cache-Control: private, max-age=31536000, immutable` で返す。

## 2026-12-16 に足した（ユーザー「MediaShelfGOでもコミケモードを使いたいし、PCデータを閲覧したい」）

### コミケモード（`Api/ComikeApi.cs`・`IComike`）

`me` に `comike`（PC のコミケモードにデータがあるか）を足した。データがなければ、下の道はどれも 404（`comike_unavailable`）。`event` で回を選べる（なければいちばん新しい回）。

| 道 | 中身 |
| --- | --- |
| `GET /api/comike` | お気に入りと作者別の人（日・ホール・場所・名前・作者・ジャンル・リンク・作品・お品書き・印・メモ）、日とホールの一覧、すべてのサークルの数、データの版。毎回聞かせ、変わっていなければ 304 |
| `GET /api/comike/all?v=` | すべてのサークル（約 3 万）。小さくするため行は配列で、ホール・ジャンル・原作は番号。版が付いていれば覚えさせる |
| `GET /api/comike/map/{hall}?v=` | ホールの配置図（机・ブロックの文字・建物・線） |
| `GET /api/comike/venue/{番号}?v=` | 会場の地図の絵（長い辺 1600 px。番号・版・元の投稿・日時は `GET /api/comike` の `venue`） |
| `GET /api/comike/circles/{id}` | サークル 1 つ |
| `PUT /api/comike/circles/{id}` | 印（`mark`：must・want・maybe・none）とメモ（`memo`）。送られたものだけを変える。端末が見ていたメモと買えたかの記録（`seenMemo`・`seenBuys`）も送り、その間に PC で書いた分とは行ごとに合わせる。外す（none）ときは、PC のメモと違えば外さない |
| `GET /api/comike/circles/{id}/cut?v=` | PC で保存したサークルカット（長い辺 640 px） |
| `GET /api/comike/circles/{id}/works/{key}` | 作品の絵（480 px）。PC がまだ持っていなければ、その 1 枚だけを取りに行く |

### PC のフォルダー（`Api/FolderApi.cs`・`IBookFiles`）

- `GET /api/list` の各ファイルに `open`（`audio`・`text`・`book`）、撮影日をまだ読んでいなければ `takenUnread`、全体に `datesLeft`（まだの数）を足した。前からある項目は変えていないので、MediaShelf Pocket はそのまま動く
- `GET /api/find?root&path&q`：下のフォルダーも名前で探す。1 行に 1 つの JSON（NDJSON）で、近いフォルダーから見つけたものを順に送る（500 件まで。端末がやめれば止まる）。全角・半角と大文字・小文字は区別しない
- `GET /api/text?root&path`：文字のファイル（初めの 1 MB）
- `GET /api/book?root&path`：書庫・PDF を本として開く。返す `id` は、棚にある作品ならその ID、なければ `file.…`（公開フォルダーの番号と場所を入れたもの）。どちらも `/api/shelf/works/{id}`・`pages`・`thumb` で読める。`volume=1` を付けると、1 冊にまとめた作品の中の巻なら、その作品の `id` と巻の始めの `page` を返す。

### 大きいフォルダーの速さ

持ち主の `E:\`（exFAT の外付け HDD。34,907 フォルダー）で、読むだけで測った。1 つに 25,144 個あるフォルダーは、前は 5 分たっても一覧が返らなかった。

- 原因：リンクかどうかを見るために `LinkTarget` を全部のファイルで聞いていた。聞くたびにファイルを開き、exFAT は開くたびにフォルダーの端から名前を探すので、個数の 2 乗の時間がかかる（2 万個で約 2 分）。
  リンクの印（属性の ReparsePoint）があるものだけ聞くようにした（`RemotePaths.IsLink`）
- 撮影日は、読んでいないものが 150 個までなら 3 秒、多ければ 1 秒だけ待って一覧を返し、残りは裏で読む（`TakenDates`。新しいものから。ほかのフォルダーを開いたら前の分はやめる。ファイルやサムネイルを頼まれている間はゆずる）
- 結果：25,144 個で 1.7 秒（2 回目 0.4 秒）、5,884 個（写真なし）で 0.03 秒、100〜130 枚の写真で 1.6〜2.9 秒

### キャッシュの上限

作り直せるもの（縮めた絵・縮める前のページ・動画の低画質版・撮影日時）に上限がなく、`%LOCALAPPDATA%\MediaShelf-cache\remote` が 6.7 GB になっていた（MediaRelay にあった片付けが、移したときに抜けていた）。
起動の 10 分後と 1 日ごとに、長く使っていないものから消す（`Maintenance.TrimCaches`。縮めた絵 2 GB・縮める前のページ 500 MB・低画質版 1 GB を超えたら、それぞれ 8 割まで）。

### 同じ絵を同時に頼まれたとき

同じページの絵を大きさ違いや 2 台の端末から同時に頼まれると、作りかけの同じ名前のファイルを取り合い、片方が 422・500 になっていた。作りかけの名前を 1 回ごとに変え、先に置かれていたらそちらを使う（`Thumbs.Place`）。
同じ絵を 8 つ同時に、合わせて 160 回頼むと、直す前に読めたのは 71 回だけ、直したあとは 160 回とも読めた。

## 2026-12-17 に足した（ユーザー「MediaShelfGOでもPCと同じ操作ができるようにしたい」。ADR 0018）

- `Api/DeskApi.cs`・`IDesk`：`POST /api/desk/<操作>` と `GET /api/desk/thumb`・`pic`。決まった名前の操作だけを通し、中身は見ずに本体へ渡す。答えがまだなければ 409 `desk_starting`、断られたら `desk_refused` と理由
- `App/Remote/DeskChannel.cs`：サーバーと本体をつなぐ名前付きパイプ。本体が動いていなければ `--background` で起こす
- `App/Remote/PhoneDesk.cs`：本体の受け口。ライブラリは `ShellViewModel.Phone.cs`、集めるは `CollectView.Phone.cs`（サイトの一覧は `SiteReader`）
- `GET /api/shelf/media`：メディア別のいちばん上（`id`・`name`・`kind`・`folders`）。本体を起こさずに、サーバーが library.db とメディアの設定から答える。`/api/shelf/media/{id}/thumb` は、そのメディアの新しい作品の絵。R18 を出さない設定なら、R18 の絵は使わない
- 操作に `authors`（作者別）・`create`・`create-start`・`create-stop`・`create-results`（作る。本体の `Create/PhoneCreate.cs`）を足した。ゲームは `play`・`play-state`・`play-setup`・`play-keys`・`play-stop`・`play-restart`（ADR 0022。サーバーだけが頼む `play-window` は端末からは頼めない）。絵・音・操作は `/api/play/ws`（`Api/PlayApi.cs`）。`works` の `place` は `inbox`・`media`・`author`・`all`。`create-results` の作品も、`works` と同じ仮の番号で開く（ADR 0020）
- 試し方：`PhoneDeskTests`・`PhoneCreateTests`・`PhoneCollectTests`（架空のフォルダーとページ）と `DeskTests`（API）。本物の exe を、環境変数でデータの場所を変えたつもりで試しに起動しない（利用者の環境変数が先に読まれ、本物のデータで動く）
