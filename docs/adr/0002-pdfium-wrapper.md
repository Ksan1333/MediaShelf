# ADR 0002: PDF の描画に PDFiumCore（PDFium）を使う

- 状態: 採用（P2-2、2026-10-29。版とライセンスを公式で再確認）
- 日付: 2026-10-28
- 関連: 仕様 v0.3 §5.5, §6

## 背景

マンガの PDF をページ単位で画像化して表示する（表紙サムネイル・見開き・綴じ方向）。PDFium を使うことは §6 で提案済みで、.NET ラッパーを選ぶ。

## 候補（2026-10-28 時点、NuGet / GitHub で確認）

| 候補 | 版 | ライセンス | 所見 |
| --- | --- | --- | --- |
| **PDFiumCore** | 157.0.8100（最終更新 2026-10-15） | Apache-2.0 | PDFium の C API をそのまま P/Invoke で公開する薄いラッパー。ネイティブは `bblanchon.PDFium.Win32` 等（≥ 157.0.8100）に依存。netstandard2.1 / net8.0 対象で net10.0 から利用可 |
| PDFtoImage | 5.4.0（2026-08-16） | MIT | ページ→画像を簡単に出せるが **SkiaSharp 一式に依存**。WPF では WIC/BitmapSource へ変換が二重になる |
| Docnet.Core | 2.6.0（2023-09-04） | MIT | 安定版の更新が 2023 年で止まっている |
| Windows.Data.Pdf（OS 標準 WinRT） | OS 付属 | — | 依存追加なし。ただし `net10.0-windows10.0.x` の TFM が必要で、描画オプション・壊れた PDF の扱いの制御が少ない。比較用の予備案とする |

ネイティブバイナリ: bblanchon/pdfium-binaries（最新 `chromium/8125`、2026-10-26、毎週ビルド）。パッケージングは MIT、**PDFium 本体は BSD-3-Clause 形式＋Apache-2.0**（https://pdfium.googlesource.com/pdfium/+/refs/heads/main/LICENSE）。V8（JavaScript）入りの `bblanchon.PDFiumV8.*` は使わない。

出典: https://www.nuget.org/packages/PDFiumCore 、https://www.nuget.org/packages/PDFtoImage 、https://www.nuget.org/packages/Docnet.Core 、https://github.com/bblanchon/pdfium-binaries

## 決定

- `MediaShelf.Reading` で **PDFiumCore** を使う。ページを BGRA バッファに描画し、App 側で `BitmapSource` に変換する（Reading は WPF に依存しない）。
- **V8 なし**の PDFium を使う。PDF 内の JavaScript は実行しない（§3「走査中にスクリプトを実行しない」）。
- PDFium はスレッドセーフでないため、全呼び出しを専用の 1 スレッドに直列化する。UI スレッドでは描画しない。
- 配布は `win-x64` のみを含める（PDFiumCore が依存する Linux/macOS 用ネイティブは発行時の RID 指定で除外する）。
- 配布物に PDFium・PDFiumCore のライセンス表示を含める。

## 結果

- PDFium の API は低水準なので、`IPdfDocument` / `IPageRenderer` 等の小さなアダプターを `Reading` に書く。
- PDFiumCore の版は PDFium のビルド番号（157 = chromium/8100 系）に追随する。更新時は破損 PDF のテスト（§10）を通してから上げる。
- パッケージ追加は P2（PDF 実装時）に行う。P0 では参照を追加していない。

## 採用時の確認（2026-10-29、P2-2）

| 項目 | 内容 | 出典 |
| --- | --- | --- |
| PDFiumCore | **157.0.8100**（2026-10-15 公開、最新）。Apache-2.0。net8.0 向けの依存は `bblanchon.PDFium.Win32/Linux/macOS` ≥ 157.0.8100 | https://api.nuget.org/v3/registration5-gz-semver2/pdfiumcore/index.json |
| bblanchon.PDFium.Win32 | 最新は 158.0.8125（2026-10-26）だが、PDFiumCore の生成元と同じ **157.0.8100** に固定する（API の不一致を避ける）。Apache-2.0。V8 なし | https://www.nuget.org/packages/bblanchon.PDFium.Win32/157.0.8100 |
| PDFium 本体 | BSD-3-Clause 形式＋Apache-2.0。本文を `src/MediaShelf.App/THIRD-PARTY-NOTICES.txt` に入れ、exe の隣に置く | https://pdfium.googlesource.com/pdfium/+/refs/heads/main/LICENSE |

実装（`MediaShelf.Reading/PdfPageSource.cs`）:
- `FPDF_LoadCustomDocument` で、ファイルを読み取り専用で開いて必要な部分だけを PDFium に渡す（日本語のパスでも開け、大きな PDF を全部読み込まない）。
- 長辺 2,400px の BGRA に描画する（注釈も描く）。描画は裏のスレッドで、PDFium の呼び出しは 1 つのロックで順番に行う。
- パスワード付き・保護された PDF は開かず理由を出す（解除しない）。
- `release.ps1` / `publish-local.ps1` は `-r win-x64` で発行するので、ほかの OS 用のネイティブは配布物に入らない。
