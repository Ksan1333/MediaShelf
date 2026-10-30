# ADR 0007: AI の画像タグに WD タガー v3 を ONNX Runtime で動かす

- 状態: 採用（v0.51.0）
- 日付: 2026-10-30
- 関連: アプリ仕様 v0.51.0 6.13、ADR 0006（SkiaSharp）

## 背景

- ユーザーの希望（2026-10-30）は「AI による画像タグ設定もできるようにしたい」。続く決定は次のとおり。
  - Danbooru の AI を使う。WD タガーをアプリの中で動かす。
  - 付けるのは、選んでから右クリックで指示したときだけ。
  - 対象は画像・写真。
  - 「AI:」の分類で分ける。
  - モデルは初回にアプリが取ってくる。
  - 翻訳対応表を用意し、表にないタグは英語のまま。
- 画像を PC の外へ送らないことが前提。このため、外部の API ではなく、PC の中で推論する。
- Danbooru の公式 autotagger（https://github.com/danbooru/autotagger）は Python のサーバーで、アプリに組み込めない。SmilingWolf の WD タガー v3 は、Danbooru のタグで学習した ONNX のモデルを公開している。

## 確認した公式情報（2026-10-30 時点）

| もの | 版 | ライセンス | 出典 |
| --- | --- | --- | --- |
| Microsoft.ML.OnnxRuntime | 1.31.0（2026-10-09 公開） | MIT（パッケージ内の LICENSE を確認） | https://www.nuget.org/packages/Microsoft.ML.OnnxRuntime 、nuspec の `<license type="file">LICENSE</license>` |
| └ Microsoft.ML.OnnxRuntime.Managed（依存） | 1.31.0 | MIT（LICENSE.txt を確認） | 同上 |
| └ System.Numerics.Tensors（依存） | 9.0.0 | MIT | https://www.nuget.org/packages/System.Numerics.Tensors/9.0.0 |
| SmilingWolf/wd-vit-tagger-v3（モデル。配布物に含めない） | 版 `7f6b584d0bd3f55c4531f14ba3d4761b2bccdc0f` | Apache-2.0 | https://huggingface.co/SmilingWolf/wd-vit-tagger-v3 （API の `cardData.license`） |

- 1.31.1 は 2026-10-28 公開で日が浅いので使わない。
- モデルカードには次の記載がある。
  - ONNX は onnxruntime 1.17.0 以上が必要。
  - 画像が 600 枚未満のタグは除かれている。
  - 学習データは 2024-02-28 まで。
- 固定した版のファイルは、取ってきて大きさと SHA-256 を確かめた。
  - `model.onnx`: 378,536,310 バイト、`35f23693620b668f4d53fd3c62bf65e40af739bc52c7eb0fbc49258b58d065b6`
  - `selected_tags.csv`: 308,468 バイト、`298633d94d0031d2081c0893f29c82eab7f0df00b08483ba8f29d1e979441217`
  - タグは 10,861 個。内訳は、一般 8,106・キャラクター 2,751・年齢区分 4。
- EVA02-Large 版（`SmilingWolf/wd-eva02-large-tagger-v3`、約 1.26 GB）は精度が高いが、取得と推論が重いので選ばない。

## 決定

- ONNX Runtime（CPU）で WD ViT タガー v3 を動かす（`AiTagging/WdTagger.cs`）。
  - 前処理は WD タガーの例と同じ。
    - 白で正方形に埋める（透明も白）。
    - 448×448 に縮める（SkiaSharp の Mitchell）。
    - BGR の 0〜255 の float、形は 1×448×448×3。
  - 本物のモデルで架空の画像を読んで確かめた。
    - 黒い円の画像は monochrome・no_humans・white_background と読んだ。
    - 赤い画像は red_theme・red_background と読んだ。
    - この 2 つで、色の順と余白が合っていることを確かめた。
  - しきい値は一般 0.35・キャラクター 0.85（WD タガーの例と同じ）。年齢区分のタグは使わない（年齢区分は自動で付けない。P21 の決定と同じ考え）。
- モデルは、設定の「モデルを入れる」を押したときだけ取ってくる（`AiTagging/AiTagModel.cs`）。
  - 取り元は Hugging Face の固定した版の resolve URL。
  - 置き場所は、データ領域の `models\wd-vit-tagger-v3`。
  - 取るのはモデルの 2 ファイルだけ。画像はどこにも送らない。
  - 大きさか SHA-256 が合わなければ、途中のファイル（.part）を消して失敗にする。
- タグの名前は「AI:」+ 日本語の訳（`AiTagging/AiTagNames.cs`）。
  - 訳はアプリに入れた表（`ai-tags.ja.txt`、よく出る 400 個ほど）に、設定で書いた行を重ねる。
  - 表にないタグは英語のまま付ける（_ は空白。顔文字は除く）。
- 付け方は、自動のタグと同じ覚え（`auto_tags`）を使う。手で外したタグは、もう一度指示しても付け直さない。
- 「AI のタグを外す」（右クリック）・「AI のタグをすべて外す」（設定）で外したものは、覚えも消す。もう一度指示すれば付け直す。
- 配布物の THIRD-PARTY-NOTICES.txt に次の 2 つを入れる。
  - ONNX Runtime の MIT とパッケージの ThirdPartyNotices.txt の全文。
  - System.Numerics.Tensors の MIT と THIRD-PARTY-NOTICES.TXT の全文。

## 結果

- 配布物が大きくなる。
  - 増えるファイルは onnxruntime.dll（約 17.3 MB）、onnxruntime_providers_shared.dll、Microsoft.ML.OnnxRuntime.dll、System.Numerics.Tensors.dll。
  - ローカル用の単一ファイルの exe では、これらを中に含めて起動時に展開する。
- モデル（約 379 MB）はデータ領域に置く。インストーラーには含めない。
- 走査では動かさない。ユーザーが右クリックで指示したときだけ、裏で 1 枚ずつ読む。
- 推論の速さ・メモリはユーザーの PC では未確認。
