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
- `tests/MediaShelf.Remote.Tests`：MediaRelay の Rust のテスト（api/tests.rs ほか）を写したもの 57 本。Linux で全部通る
  （ffmpeg があるときはサムネイル・低画質版も）。Windows では未確認。
- まだのもの（PC の Claude Code で作る。下の「PC で残る作業」）：`MediaShelf.Server`（窓なし・トレイの exe）、library.db を読む `IShelf`、
  Windows に頼る操作（`IRemoteHost`）、WIC で画像を縮める `IImageResizer`、MediaShelf 本体の設定の「スマホから見る」、Velopack への同梱。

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
  残っているものより新しいときだけ書く（端末の時計がずれていても、新しいほうが残る）。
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

## PC で残る作業（段階 1 の残り）

1. `src/MediaShelf.Server`（net10.0-windows、窓なし）：`MediaShelf.Server.exe --hidden`、二重起動の防止、トレイ（開く・一時停止・終了）、
   データの場所（MediaShelf のデータの場所の `remote\`）とキャッシュ（`%LOCALAPPDATA%\MediaShelf-cache\remote\`）、起動ごとの持ち主の鍵を
   `remote\owner.key`（そのユーザーだけが読める）に書く、`HKCU\...\Run`、mDNS（`_mediashelf._tcp.local.`）、Workstation GC と待機中のメモリの測定。
2. `IRemoteHost` の Windows の実装（Tailscale の IP と CLI・Wake-on-LAN の MAC アドレス・フォルダーを選ぶ窓・エクスプローラー・自動起動）。MediaRelay の `os.rs`・`wake.rs`・`tailscale.rs` を写す。
3. `IImageResizer` の WIC の実装（JPEG・PNG・GIF・BMP・TIFF・WebP を ffmpeg なしで縮める。EXIF の向きを直す）。
4. `IShelf` の実装：MediaShelf.Data で library.db（WAL）を読み、MediaShelf.Reading でページを読む（書庫を 5 分で閉じる・同時に 4 つまで）。
   library.db の v40（シリーズの手直しの表・続きからの更新日時）、巻ごとの書庫の巻 ID（`作品 ID:n`）、外の端末に見せるメディアと年齢区分（9.3）、
   変更の知らせ（名前付きパイプ）、作業用の写し（DataMirror）を閉じる約束。
5. MediaShelf 本体の設定に「スマホから見る」（端末・公開フォルダー・転送履歴・Tailscale・サーバーの起動と停止）。管理 API（`/api/admin/*`）を持ち主の鍵で呼ぶ。
6. Velopack に同梱し、更新の前後でサーバーを止めて起こす。MediaRelay からの移行（10 章）。
7. Windows で `dotnet run -c Release --project tests/MediaShelf.Remote.Tests` を回す（作成日時・ジャンクションのテストは Windows でだけ効く）。
