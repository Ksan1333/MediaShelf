# libmpv（動画・音声の再生）

ADR 0001 の運用記録。版を上げるときは、この表・`tools/get-libmpv.ps1` の値・`src/MediaShelf.App/THIRD-PARTY-NOTICES.txt` をまとめて直し、再生系のテスト（`PlaybackTests`）を通してから進める。

| 項目 | 値 |
| --- | --- |
| 採用日 | 2026-10-29（MediaShelf v0.10.0） |
| mpv の版 | `v0.41.0-1346-gdc4b285c9` |
| mpv のコミット | dc4b285c93043d99492c3664a24f4ae08cdfdf0d（https://github.com/mpv-player/mpv/tree/dc4b285c93043d99492c3664a24f4ae08cdfdf0d） |
| ビルド日時 | 2026-10-28 20:14:10 UTC |
| ビルド | https://github.com/mpv-player/mpv/actions/runs/40753318951 （`mingw64-full (win64, lgpl)` 成功） |
| 元の URL | https://github.com/mpv-player/mpv/releases/download/git-release/libmpv-v0.41.0-dev-gdc4b285c9-40753318951-x86_64-w64-mingw32-lgpl.zip （添付は毎日差し替わる） |
| 保管先 | https://github.com/Ksan1333/MediaShelf/releases/tag/deps/libmpv-gdc4b285c9 （プレリリース） |
| zip の SHA-256 | 6e1fd3fa52be457058a8088a531c434e4354f5a203201f81567010d894a9e13d |
| libmpv-2.dll の SHA-256 | 21c6366f4ba77da78411115e85a1815bcb00a2352fbe06a7020690dd47c182cf（128,666,624 バイト） |
| 同梱の FFmpeg | `git-2026-10-28-28fda48`（コミット 28fda48e0bf6d9b47d450250f769a58998f0491f）、Lavc 63.25.101 / Lavf 63.17.100 |
| FFmpeg の設定 | `--enable-version3`。`--enable-gpl`・`--enable-nonfree` なし。x264 / x265 / xvid / fdk-aac は無効 |
| ライセンス | LGPLv3（mpv を `-Dgpl=false` で LGPL 版 FFmpeg とリンク） |
| client API | 2.6 |

## 取得

```
.\tools\get-libmpv.ps1
```

`gh` でこのリポジトリにログインしている必要がある（非公開のため）。zip と DLL の SHA-256 を照合し、`lib/libmpv/`（コミットしない）に `libmpv-2.dll`・`LICENSE.LGPL`・`include/` を置く。

## 確認したこと（2026-10-29）

- DLL を読み込めること（アプリ制御で止まらない）。
- 書き出し機能で mp3 / flac / webm（VP8+Opus）/ mkv（MPEG-4+AAC）を作れること。
- ウィンドウなし（`vo=null`）での再生・正確なシーク・コマの書き出し。
  - 一時停止中にシークした直後のコマは、書き出しに反映されない。コマ送りか少し再生すれば反映される。
- 日本語のパス、`start=` での途中からの再生、外部字幕（`.ja.ass`）の自動読み込み、壊れたファイルの判定（エラー -17）。
