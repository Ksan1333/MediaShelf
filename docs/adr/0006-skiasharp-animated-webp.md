# ADR 0006: 動く WebP の読み込みに SkiaSharp を使う

- 状態: 採用（v0.32.0）
- 日付: 2026-10-30
- 関連: 仕様 v0.3 §5.5、アプリ仕様 v0.32.0 6.8

## 背景

- ユーザーの指摘（2026-10-30）: 「webp が再生されない」。v0.31.0 は GIF だけをコマに分けて動かしていて、WebP は最初のコマしか出していなかった。
- Windows の WebP の読み込み（WIC）でも、試作した動く WebP は 2 コマとして読めた。ただし間隔（ANMF の Duration）・コマの位置・重ね方・消し方を WIC から取る方法が文書にない。このため、それらを自分で組み立てる必要がある。また WIC で読めるのは WebP 画像拡張機能が入っている PC だけ。
- SkiaSharp の `SKCodec` は、WebP の仕様どおりに重ねたコマ（`FrameInfo` の `RequiredFrame` と `Duration`）を返す。

## 確認した公式情報（2026-10-30 時点）

| ライブラリ | 版 | ライセンス | 出典 |
| --- | --- | --- | --- |
| SkiaSharp | 4.153.1（2026-09-30 公開） | MIT | https://www.nuget.org/packages/SkiaSharp 、nuspec の `<license type="expression">MIT</license>` |
| └ SkiaSharp.NativeAssets.Win32（依存。libSkiaSharp.dll） | 4.153.1 | MIT。中の Skia（BSD-3-Clause）・libwebp（BSD-3-Clause）ほかはパッケージの THIRD-PARTY-NOTICES.txt に従う | 同上 |

- 4.154.0 は 2026-10-28 公開で日が浅いので使わない。

## 決定

- 動く WebP（VP8X の「動く」の印があるもの）だけを SkiaSharp で読む（`Services/WebpAnimation.cs`。v0.33.0 から、前のコマの上に次のコマを再生しながら描く）。動かない WebP は、これまでどおり WPF（WIC）で読む。
- 上限は GIF と同じ（v0.33.0 から 10,000 コマ・長辺 8,192px まで。v0.32.0 は 600 コマ・コマ × 画面の大きさ 96 MB まで）。超えたもの・読めないもの・部品が読み込めないときは、最初のコマを出す。
- 配布物の THIRD-PARTY-NOTICES.txt に SkiaSharp の MIT と、パッケージの THIRD-PARTY-NOTICES.txt の全文を入れる。

## 結果

- 配布物に win-x64 の libSkiaSharp.dll（約 12.9 MB）が増える。ローカル用の単一ファイルの exe では、中に含めて起動時に展開する。
- 走査やサムネイルの作成では使わない（ビューアで開いたときだけ）。
