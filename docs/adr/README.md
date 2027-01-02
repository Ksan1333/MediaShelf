# ADR（設計判断の記録）

ライブラリは採用前に版数・ライセンスを公式情報で確認し、ここに残す。番号は連番、決定を変えるときは新しい ADR を書いて旧 ADR の状態を「置換」にする。

| # | 題名 | 状態 |
| --- | --- | --- |
| [0001](0001-mpv-embedding.md) | 動画・音声の再生に libmpv を使い、HwndHost で埋め込む | 採用（入手元 A: 公式開発ビルドを固定） |
| [0002](0002-pdfium-wrapper.md) | PDF の描画に PDFiumCore（PDFium）を使う | 提案 |
| [0003](0003-installer.md) | インストーラーに Velopack を使う | 採用 |
| [0004](0004-sqlite-and-mvvm.md) | カタログ DB に Microsoft.Data.Sqlite、UI に CommunityToolkit.Mvvm を使う | 採用 |
| [0005](0005-flash-ruffle.md) | Flash（SWF）のゲームは同梱の Ruffle で起動する | 採用（nightly-2026-10-15 を固定） |
| [0006](0006-skiasharp-animated-webp.md) | 動く WebP の読み込みに SkiaSharp を使う | 採用（4.153.1） |
| [0007](0007-onnxruntime-wd-tagger.md) | AI の画像タグに WD タガー v3 を ONNX Runtime で動かす | 採用（1.31.0・モデルの版を固定） |
| [0008](0008-similar-images-mediapipe-embedder-onnx.md) | 似ている画像に MediaShelf Pocket と同じ画像のベクトル（MediaPipe の mobilenet_v3_small）を ONNX にして使い、アプリに入れて配る | 採用（v2.16.0・モデルを同梱） |
| [0009](0009-sharpcompress-rar-7z.md) | RAR・7z の書庫の読み込みに SharpCompress を使う | 採用（v2.18.0・1.0.0） |
| [0010](0010-nested-archives.md) | 巻ごとの書庫をまとめた書庫は、中の書庫を一時フォルダーに取り出して 1 冊につなぐ | 採用（v2.19.0）・一部置換（ビューアの読み方は 0012） |
| [0011](0011-dlsite-save-layout.md) | DLsite の作品は、種類ごとの保存先の Dlsite フォルダーに「[サークル名] 作品名」で保存し、ライブラリではサークル名の作者にする | 採用（v2.19.0） |
| [0012](0012-nested-archive-volumes.md) | 巻ごとの書庫をまとめた書庫は 1 巻ずつ開き、ほかの巻はサイドバーの枝から開く | 採用（v2.19.0） |
| [0013](0013-collect-saved-audio-in-inbox.md) | 集めるで保存した音声作品（DLsite・ASMR Online）は、確認済みにするまで新着の整理に出す | 採用（次の版） |
| [0014](0014-inbox-moves-into-author-folders.md) | 新着の整理からメディアのフォルダーそのものへ移すときは、@tmp の作者の作品を「作者^名前」のフォルダーに、投稿のフォルダーのまま入れる | 採用（次の版） |
| [0015](0015-merge-volume-archives-into-zip.md) | 同じシリーズの巻の書庫は、走査のたびに 1 つの zip にまとめる（印を付けたフォルダーだけ）。まとめた zip の巻はサイドバーで名前を変え・消せる | 採用（v2.24.0。一部を 0016・0024 で置き換え） |
| [0016](0016-repack-single-rars-into-zip.md) | 巻をまとめるフォルダーでは、巻が 1 つの rar・巻の番号のない rar も zip に詰め替える。番号がいくつも並ぶ名前も同じシリーズにする | 採用（v3.0.0） |
| [0017](0017-save-into-media.md) | 保存先はフォルダーではなく「入れるメディア」で決め、メディアのフォルダーは MediaShelf が作る | 採用（v4.1.0） |
| [0018](0018-phone-asks-the-desk.md) | スマホからの操作はサーバーではなく本体にさせ、閉じていれば窓を出さずに起こす | 採用（v4.1.0） |
| [0019](0019-play-games-through-moonlight.md) | スマホでゲームを遊ぶ映像・音・タップは Sunshine と Moonlight に任せ、MediaShelf Go は起動だけを受け持つ | ADR 0022 で置き換え |
| [0020](0020-go-navigation-and-delivery.md) | MediaShelf Go の場所を決め直し、集める・作るは PC で行って、頼んだ端末が受け取る | 採用（v4.1.0） |
| [0021](0021-route-folders-by-name-shape.md) | 足したフォルダーは、名前の形がいちばん似ているメディアに入れる。成人向けはメディアではなく年齢区分で分ける | 採用（次の版） |
| [0022](0022-play-games-inside-go.md) | スマホでゲームを遊ぶのは Sunshine と Moonlight をやめ、MediaShelf が窓の絵を送って Go の中で遊ぶ | 採用（次の版） |
| [0023](0023-read-raw-disks-in-an-elevated-helper.md) | データの救出では、生のディスクを管理者の小さな Helper だけが読み取り専用で読み、NTFS は自前で読む | 採用（次の版） |
| [0024](0024-one-zip-per-volume-in-a-work-folder.md) | まとめた漫画は、1 つの zip ではなく、作品のフォルダーに 1 巻 1 zip で置く | 採用（次の版） |
| [0025](0025-chrome-extensions-in-the-app-browser.md) | アプリの中のブラウザーで Chrome の拡張機能を使うときは、選んだものだけを写して WebView2 に入れる | 採用（次の版） |
| [0026](0026-shelve-without-choosing-and-keep-notes-in-files.md) | 新着の整理では場所を選ばずに「しまう」。作者は MediaShelf が持ち、ファイルのメモ（NTFS の名前付きストリーム）にも書く | 採用（次の版） |
| [0027](0027-take-in-purchases-from-the-booth-library.md) | BOOTH で買った商品は、ライブラリのページに並んでいるものだけを、選んでから 1 つずつ取り込む | 採用（次の版。本物では未確認） |
| [0028](0028-one-memo-file-on-drives-without-streams.md) | NTFS でないドライブでは、ファイルのメモの控えを、直下のファイル 1 つにまとめる | 採用（次の版） |
| [0029](0029-send-book-names-to-dlsite-only-from-chosen-media.md) | 同人誌・CG 集の名前は、選んだメディアのものだけを DLsite へ送る | 採用（次の版） |
| [0030](0030-read-the-official-hall-maps-ourselves.md) | コミケの配置図は、公式の地図の PDF を自分で読んで作る | 採用（次の版） |
| [0031](0031-read-book-info-from-hitomi-index-without-sending-titles.md) | DLsite にない本の情報は、hitomi.la の題名の索引から、名前を送らずに引く | 採用（次の版。画面に入れるのはこれから） |
| [0032](0032-keep-authors-as-tags.md) | 作品の作者は、フォルダーではなくタグ「作者:名前」で覚える | 採用（次の版） |
| [0033](0033-ask-venice-for-prompts.md) | プロンプトを考えるのを、外部の AI（Venice）にも頼めるようにする | 採用（次の版） |
