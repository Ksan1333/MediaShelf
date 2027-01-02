# 構成・データの場所・配布

仕様書の一部（目次は [APP_SPECIFICATION.md](../APP_SPECIFICATION.md)）。章の番号は分ける前のまま。

## 1. 構成

| 層 | プロジェクト | 内容 |
| --- | --- | --- |
| ドメイン | `MediaShelf.Core` | 種類・判定根拠・作品の値（NameFact）、ファイル分類、自然順（ページ）・エクスプローラーと同じ名前の順（ExplorerOrder・WorkOrdering）、各アダプターのインターフェース |
| 保存 | `MediaShelf.Data` | SQLite（WAL）。スキーマ v46（v46 は DLsite の年齢区分の列、v45 は作品ごとの「両方から出す」、v44 はバックアップの置き場所の列と変換の記録の表、v43 はファイルの見張りの列とおすすめの表、v42 は裏の作業の列・コレクション・見た記録。v40・v41 は v2.24.0 の巻をまとめる設定。ADR 0015。v34・v35 は 2026-11-20 段階④・⑤。v36 は AI が決めた年齢区分 `works.ai_age_rating`。v37 はライブラリの外のファイルを AI で読んだ結果 `file_ai_results`。次の版。v37 の DB は v2.12.0 では開けない）。移行前に DB を複製 |
| 集める | `MediaShelf.Collecting` | MediaPick から移した、サイトの読み取り・作者・ダウンロード・保存の DB（collect.db）。v2.0.0 |
| 作る | `MediaShelf.Creating` | 生成エンジンの起動と名前付きパイプでのやりとり（`EngineHost`・`EngineClient`）、kiln.db の読み書き（`KilnStore`）。v4.0.0 |
| 生成エンジン | `engine/`（Rust。`kiln-engine.exe`） | Kiln の中身を移したもの。ComfyUI の導入と起動、生成のキュー、モデルと参考画像のダウンロード、GPU の温度の見張り。`tools/build-engine.ps1` で `lib/engine` に作る。v4.0.0 |
| スマホ | `MediaShelf.Remote`・`MediaShelf.Server` | スマホ・ブラウザー向けの HTTP サーバー（6.33）と MediaShelf Go の画面のファイル |
| 走査 | `MediaShelf.Scanning` | フォルダー走査、ZIP の目録読み、作品判定、パターン辞書 |
| 整理 | `MediaShelf.Organizing` | 作品 1 件の名前の変更・ごみ箱への移動、ジャーナル、ZIP の展開 |
| Windows | `MediaShelf.Platform` | ボリューム GUID、既定のアプリで開く、シェルのサムネイル、ごみ箱、ゲームのプロセスの起動、物理ディスクの一覧と番号、救出の Helper の起動 |
| UI | `MediaShelf.App` | WPF（MVVM）。ダーク＋青のテーマ（v1.7.0 で MediaShelf Pocket の色に揃えた）とライトのテーマ（6.10） |
| 読書 | `MediaShelf.Reading` | ZIP / 画像ファイルのページの読み出し（上限つき）、PDF の描画（PDFiumCore 157.0.8100・V8 なしの PDFium。ADR 0002）、見開きの組み方。WPF に依存しない |
| 再生 | `MediaShelf.Playback` | libmpv（LGPL ビルド、v0.41.0-1346-gdc4b285c9。ADR 0001）の呼び出し（自前の P/Invoke）、プレイヤーのインターフェース、テスト用の短い動画・音声の書き出し。WPF に依存しない |
| 救出 | `MediaShelf.Recovery` | 読むだけの読み出し元（`IBlockSource`：複製〔.img〕・ディスク）、パーティションの表（MBR・GPT）、NTFS の生きているファイルの読み取り、ごみ箱の情報（`$I`）の読み取り、書き出し先の決まり。Windows の API を使わない。まだ画面からは使わない（ADR 0023） |
| 救出の Helper | `MediaShelf.Recovery.Helper` | 管理者で動く小さな exe。物理ディスクを読み取り専用で開き、本体（`RecoveryHelper`）と名前付きパイプで話す。本体の隣の `recovery\` に入れて配る。ファイルを書くのは本体 |
| ゲーム | `MediaShelf.Games` | 主 EXE（なければ SWF）の候補の選び方、起動の設定から起動する内容を作る（作品の外の EXE は拒む。SWF は Ruffle に渡す）、起動部品のインターフェース。プロセスは起動しない |

## 2. データの場所

「作る」の記録・設定・生成した絵と動画・ComfyUI は、`.ksanhub\MediaShelf\create`（`kiln.db` など。`CreateFolder`）に置く。前の場所（4.0.0 まで。Kiln と同じ `.ksanhub\Kiln`）にあれば、起動時にフォルダーごと名前を変えて移し、記録の中の絶対パスも直す。使用中で移せなければ前の場所のまま使い、次の起動でまた試す。データを SSD に写して動かすときも、`create` は写さない。単体の Kiln が開いている間は、生成エンジンを起動しない。スマホから見るための絵の置き場所（`%LOCALAPPDATA%\MediaShelf-cache\remote`）は、縮めた絵 2 GB・縮める前のページ 500 MB・動画の低画質版 1 GB までで、超えた分は長く使っていないものから消す。

`%USERPROFILE%\.ksanhub\MediaShelf\` に置く（自作アプリのデータをまとめる場所）。KsanHub の設定タブ「場所を変更」で移したときは、ユーザーの環境変数 `KSANHUB_HOME` の中の `MediaShelf\` を使う（`KsanHome.Of`。テストの一時フォルダーでは環境変数を見ない）。DB を移す前の複製（`library.db.v{版}.{日時}.bak`）は、KsanHub のバックアップの保存先（KsanHub の `settings.json` の `backupDir`、なければ `KsanHub\backups`）の `mediashelf\app-backups` に作り、データの場所にある前の複製も起動時に移す（保存先のドライブがないときは DB の横）。インストール先（`%LOCALAPPDATA%\MediaShelf\`、Velopack が管理し、入れ直しで中身を消す）とは分ける。
**DB の版上げの窓:** 版を上げる起動では、上げる前の複製（2.1 GB を USB の HDD の保存先へ 4 分半）の間、前は何も出ていなかった（画面のスレッドで上げていた）。版を上げるときは裏のスレッドで上げ、窓（`Views/DatabaseUpgradeWindow.cs`）に「データベースを更新しています」と、複製の進み具合（GB・%・写し始めて 3 秒からの速さで見積もった残りの時間）と保存先を出す。複製を取っている間と、ほかの MediaShelf が上げ終えるのを待っている間は、「中止」・閉じるボタンで窓の中でやめるかを確かめ、やめたら DB は変えずにアプリを閉じる（次の起動でもう一度上げる）。複製を取り終えたら最後まで上げる（中止は出さない）。上げられなかった（保存先の空きがない・ドライブが外れた・DB がこのアプリより新しいなど）ときは、理由と、DB がどうなっているか・どうすればよいかを出し、閉じるとアプリを終える。複製は一時の名前（`.copying`）で写し終えてから名前を付け、前の起動が写す途中で終わって残した `.copying` は、次に複製を取るときに消す。段階と時間は crash.log に「DB の版上げ」で残す。版を上げないとき（ふだんの起動・新しい DB）は窓を出さない。画面の書き出しは `--dialog db-upgrade`・`db-upgrade-stop`・`db-upgrade-error`。

**作業用の写し:** データの場所が C: と別のドライブ（USB の HDD など）にあるときは、`%LOCALAPPDATA%\ksanhub-ssd\MediaShelf` に写したもので動かす（HDD ではサムネイル 1 枚の読み出しに 0.3 秒ほどかかっていた）。初めての起動で丸ごと写し（進み具合の窓を出す。ブラウザーのキャッシュは写さない）、閉じたあとに裏の別のプロセスで変わったファイルだけを `.ksanhub` 側へ書き戻す（DB は SQLite のバックアップで写す。`.ksanhub` 側のファイルは消さない）。KsanHub のバックアップ・場所の移動は今までどおり `.ksanhub` 側を見る。`.ksanhub` 側の `library.db` が最後に書き戻したときと違えば（KsanHub で戻したなど）、作業用を `.old` に退けて写し直す。HDD をつないでいないときは作業用だけで動く。記録は `ksanhub-ssd\MediaShelf\mirror.log`。
**DB の読み方:** 接続ごとに `PRAGMA mmap_size`（約 2 GB）で、DB のファイルをメモリに写して読む（索引で引く読み出しが 5〜7 倍速くなった）。DB はいつも C: の作業用の場所にある。ライブラリと索引の DB は、開いたら 1 文読んで確かめ、「disk I/O error」なら 3 秒まで待って開き直す（`SqliteOpening`。止まった画面のスタックを読む一瞬の写しが、DB の `-shm` をつかんでいることがある）。
v0.5.0〜v1.11.0 は `%LOCALAPPDATA%\MediaShelfData\` に置いていた。起動したとき、新しい場所がまだなく前の場所にあれば、フォルダーごと名前を変えて移す（サムネイル・AI のモデルも含めてそのまま。同じドライブなので一瞬）。使用中などで移せなければ前の場所のまま使い、次に開いたときにまた試す。移したら状態欄に出す。KsanHub のバックアップは、移した先と前の場所の両方を見る。
v0.4.0 までは `%LOCALAPPDATA%\MediaShelf\` に置いていたため、インストーラーを実行するたびにライブラリが消えていた。
起動時に新しい場所に DB がなく以前の場所にあれば、DB（SQLite のバックアップ機能で WAL の中身も含めて）・`settings.json`・ジャーナルを複製して引き継ぐ。以前の場所のファイルは変えない。サムネイルはキャッシュなので複製せず作り直す。新しい場所にあるファイルは上書きしない。
元のメディアファイルは、ユーザーが名前の変更・削除を指示したときだけ変える（中身の外に書く「ファイルのメモ」は別。下）。

| ファイル | 内容 |
| --- | --- |
| `library.db` | ルート・作品・ファイル・自動検出値・手動の値・パターン設定・フォルダー設定・タグ・タグの別名・お気に入り・作品の更新日時・続きから（開いたページ、動画・音声は何曲目と位置、最後に開いた・起動した日時）・ゲームの起動の設定（主 EXE・引数・作業フォルダー）・ゲームを遊んだ時間（`play_time`）・自動で付けたタグの名前（`auto_tags`）・タグで整理する規則（`tag_move_rules`）・音声の作品ごとに流す版（`play_settings`）・マンガのしおり（`bookmarks`）・受信箱の確認済み・ライブラリから解除した作品・名前の履歴・AI で訳して覚えた訳（元の文字・訳・使った AI・日時）・走査記録・完全バックアップの組（`mirror_pairs`）・完全バックアップの前回の記録（`mirror_files`。2026-11-20 段階④）・完全バックアップの除外の型（`mirror_pairs.excludes`。2026-11-20 段階⑤）・重複を探したときのファイルの中身の要約（`content_hashes`）・AI が決めた年齢区分（`works.ai_age_rating`）・ライブラリの外のファイルを AI で読んだ結果（`file_ai_results`。ボリューム GUID・マウント先からのパス・大きさ・更新日時・年齢区分・タグと信頼率。6.18）（スキーマ v37。v2.0.0 でファンサイトの基本メディア。v0.63.0 でバックアップ先をバックアップ元のフォルダーごとにし、v1.2.0 で完全バックアップの組を足した） |
| `settings.json` | 裏のスレッドで書き、続けて変えたときは最後のものだけを書く。1 つ前の中身を `settings.json.previous` に残し、壊れていたらそこから始める。表示設定（カードの大きさ・グループ・並べ替え・カード/リスト・ぼかし・マンガの読み方・再生の音量）・重複を探すフォルダー（`DuplicateFolders`）・重複を探さないフォルダー（`DuplicateExcludedFolders`）・無視した重複の組（`IgnoredDuplicates`。中身とファイルのパス）・前の版で DB に残った重複のごみ箱の分を操作の記録から探したか（`RecycleJournalChecked`。6.21）・メディアのアイコンの色（`TileColors`）・ギャラリーと並べるか（`SplitWithGallery`）とその幅の割合（`SplitRatio`。6.8） |
| `thumbs\` | サムネイルのキャッシュ |
| `shaders\` | 動画の映像を描く部品の控え（消しても作り直す） |
| `archives.cache` | 書庫の目録の内訳（場所・大きさ・更新日時ごと。走査で、変わっていない書庫を開き直さない。作り直せるのでバックアップしない） |
| `work-covers\`・`work-covers.json` | 持ち主が選んだサムネイル（縮めた写し）と、どの作品のものか（`viewer.md` 6.12） |
| `index.db` | 似ている動画を探すために覚えた、動画の長さ・形式とコマのベクトル（`video_probe`・`frame_vectors`）と、種類をさらに分けるために作品を読んで分かったこと（`traits`）、どの作品にどんなメモを書いたか（`file_memos`）。壊れていたら作り直す。作り直せるのでバックアップしない |
| `works.cache` | 起動のキャッシュ（前回 DB から読んだ作品の一覧。6.27。作り直せるのでバックアップしない） |
| `collect.db` | 集めるの記録（作者・アカウント・サイトの作品・ダウンロード・保存先・日本語版の保存に回した翻訳版［`edition`］。6.25） |
| `collect\` | 集めるの作者のアイコン・サイトのアイコン・YouTube の保存記録・道具（yt-dlp・ffmpeg）・写した Chrome の拡張機能（`extensions\`）・`crash.log`（起動・終了・予期しない例外・完全バックアップの結果・画面の停止の記録。1 MB を超えたら `.old` に回す。11.6） |
| `webview\` | 集めるのサイトの画面（WebView2）のデータ・ログイン状態 |
| `models\wd-vit-tagger-v3\` | AI のタグのモデル（`model.onnx`・`selected_tags.csv`。設定の「モデルを入れる」を押したときだけ作る） |
| `journal\operations.jsonl` | ファイル操作の予定と結果 |
| `journal\pending-recycle.json` | 重複のごみ箱で移した（移す）のに、まだライブラリから外していないファイル（6.21。外し終えたら消す） |

**ファイルのメモ（ADR 0026・0028）:** 上のデータが消えても作者とタグを読み戻せるように、ファイルにも控えを書く。

- 場所は、NTFS のドライブなら、ファイルの名前付きストリーム（`ファイルの名前:MediaShelf.json`。`Platform/StreamFileMemos`）。中身・大きさ・更新日時は変えない。書けないドライブ（exFAT・FAT）では、ドライブの直下の `MediaShelf-memos.db` 1 つに、場所・大きさ・日時と一緒にまとめて書く（`Data/MemoBook`。どちらを使うかは `Services/DriveFileMemos` がドライブごとに決める）。フォルダーの作品はフォルダーと、中のはじめのファイルに（`forFolder` の付いた控え。中のファイルに、そのファイルのメモがあれば書かない）、束の作品は中のファイル全部に書く。ネットワークの先には書かない。
- 書くもの: 作者（付けた作者と調べた作者。ファイルの名前から読んだだけのものは書かない）・タグ・年齢区分・お気に入り・★と、集めるの記録にあれば保存したページと投稿者のページ（`Core/Catalog/FileMemo`。人が読める JSON）。
- 書くとき: この仕組みを初めて動かしたあと（`settings.json` の `MemosSince`）に入った作品で、名前や場所からは読み直せないもの（付けた作者・タグ・お気に入り・★・手で決めた年齢区分）があるもの。新着の整理にある間は書かず、移したらすぐ書く。前にメモを書いた作品は、変わったら書き直す。前からある作品には、設定の「今ある作品にも書く」で書く。
- 読むとき: 新しくライブラリに入った作品にメモがあれば、作者・タグ・年齢区分・お気に入り・★を戻す。今あるものは消さず、手で決めたものは変えない。設定の「メモから読み戻す」で、全部の作品から読み直せる。
- 作品が変わってから 2 分待ち、動画を見ている間などは休む。200 件より多ければ「裏の作業」に出す。
- 控えの `MediaShelf-memos.db` は、名前を変えたり移したりしたファイルを、大きさと日時から見つける（同じものが 2 つ以上あれば、どれのものか決めない）。見つけたら、今の場所で書き直す。古い場所の行も残す。このファイルは作品として数えず、完全バックアップでは写さず、バックアップ先に控えがあっても消さない。
- NTFS では、名前を変えても、NTFS のドライブの間でエクスプローラーで写しても付いていく。ただし Windows は、フォルダーを写すときにフォルダーのメモを写さない（移す・名前を変えるなら残る）ので、フォルダーにメモがなければ、中のファイルの控えから読む。MediaShelf が別のドライブへ写すとき（移す・完全バックアップ・容量を減らす変換）は、自分で付け直す。

## 8. 配布

- 再生部品 `libmpv-2.dll` は、LGPL のため exe に含めず隣に置く（利用者が差し替えられる）。
  - mpv の公式開発ビルド（git-release）の LGPL 版を、このリポジトリの依存用 Release `deps/libmpv-gdc4b285c9` に保管して固定している（ADR 0001 / `docs/third-party/libmpv.md`）。
  - `tools/get-libmpv.ps1` が SHA-256 を照合して `lib/libmpv/` に取得する。DLL はリポジトリにコミットしない。ないとビルドが止まり、取得の手順を表示する。
- Flash のゲームの起動に使う Ruffle（0.8.0-nightly.2026.10.15、MIT / Apache-2.0）は、exe の隣の `ruffle\` に `ruffle.exe` と `LICENSE.md`（Ruffle が使うライブラリのライセンスを含む）を置く（ADR 0005）。
  - 公式の nightly は古いものが消えるため、依存用 Release `deps/ruffle-nightly-2026-10-15` に保管して固定している。`tools/get-ruffle.ps1` が SHA-256 を照合して `lib/ruffle/` に取得する。ないとビルドが止まる。
- 生成エンジンは、exe の隣の `engine\` に `kiln-engine.exe` と `THIRD-PARTY-NOTICES.txt`（使っているライブラリのライセンス）を置く（約 12 MB）。`tools/build-engine.ps1` が `engine/` から作り、`tools/engine-source.mjs check` が今のソースから作ったものかを確かめる（合わなければ Release も入れ替えもしない）。ComfyUI・モデルは配布物に含めず、使う人が「準備」の画面で入れる。
- 第三者のソフトウェアの表示（PDFium・PDFiumCore・libmpv・Ruffle・SkiaSharp・ONNX Runtime・CommunityToolkit.Mvvm・Microsoft.Data.Sqlite・SQLitePCLRaw・SQLite・Velopack のライセンス本文。v1.0.0 で揃えた。libmpv は LGPL 2.1・LGPLv3・GPLv3 の本文と、対応するソース（mpv・FFmpeg のコミット）の場所）を `THIRD-PARTY-NOTICES.txt` として exe の隣に置く（インストーラー・ポータブル版・`publish-local.ps1` の出力）。
- 仕様書: 正は `docs/APP_SPECIFICATION.md`（1つだけ。版を出すたびに書き換える）。`tools/spec-html.ps1` で `docs/spec/index.html`（目次つき）にする。開発ログの一覧からもたどれる。前の版は、各版のタグの `docs/APP_SPECIFICATION_v<版>.md` にある（2026-11-16 までは版ごとに分けていた）。
- Windows の文字の読み取りを呼ぶため、App の対象は `net10.0-windows10.0.19041.0`（Windows 10 2004 以降）。`Microsoft.Windows.SDK.NET.dll`・`WinRT.Runtime.dll`（約 25 MB）を含める。Windows SDK のライセンスの REDIST の一覧にあり、アプリの一部として変えずに配れる。
- AI のタグ（ADR 0007）: ONNX Runtime 1.31.0（MIT。`onnxruntime.dll` ほか）と System.Numerics.Tensors 9.0.0（MIT）を含める。THIRD-PARTY-NOTICES.txt に両方の MIT とパッケージの第三者表示の全文を入れる。モデル（約 379 MB）は配布物に含めない。
- Velopack 1.2.161 で `MediaShelf-win-Setup.exe` と更新パッケージを作る（利用者ごとのインストール、管理者権限は不要）。
- 自動更新はしない（2026-10-30 ユーザー決定: リポジトリが非公開で、鍵を配るアプリに入れられないため。新しい版は Setup.exe を手で入れる）。
- アプリのアイコン（v0.27.0 で正式に決定、v1.4.3 で作り直し、v2.22.0 で KsanHub のアプリでそろえたデザインに、v3.1.2 で新しい決まりに）: 暗い紫（#3B1F33）の角丸に、白い線（太さ 5/100）の棚と本、左上にジャンル「メディア」のピンク（#FF5CC8）の三角、右下に技術「Desktop」の青（#5B8DEF）の丸。元の絵は scoop-bucket の `icons/src/mediashelf.svg`（決まりは同じリポジトリの `docs/icons.md`）で、図形は `src/MediaShelf.App/Assets/AppLogo.xaml`（256 の升目に写したもの）。サイドバーの左上のロゴもこのアイコン（それまでは青い見出しの上に白い棚）。`tools/make-icon.ps1` が 16〜256px の `MediaShelf.ico` を書き出し、exe・ウィンドウ・Setup.exe（`vpk pack --icon`）に付ける。OS のアイコンフォントの字形は使わない（配布物に入れられないため）。
- この PC のインストール版は `tools/publish-local.ps1` で入れ替える（Release と同じ形で作り、`%LOCALAPPDATA%\MediaShelf\current` に置く。版は上げない）。
