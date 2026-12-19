# 作る：新しい画像モデル（Z-Image Turbo・Qwen-Image-2.1）と、ほかのアプリからの依頼

2026-12-19 に、持ち主と Claude の会話でまとめた。画面のイメージはなし（今の画面に項目を足すだけ）。読む仕様は `docs/spec/phone-create-comike.md` の 6.34 と `engine/docs/spec.md`。

## 作った結果（2026-12-19）

設計から変えた所だけを書く。今の形は `docs/spec/phone-create-comike.md` の 6.34、値と実測は `engine/docs/spec.md`。

- **Z-Image の本体は FP8 ではなく INT8。** 公式（Comfy-Org）に FP8 の本体がないため。手元の一体型 FP8 の約半分の時間で焼ける。
- **Qwen-Image-2.1 は通常の組を勧める側のまま**（1 枚 32 秒）。Turbo は 10 秒で、ガイドに両方を書いた。
- **Qwen-Image-2.1 のネガティブも、公式の値（CFG 1）では効かない。** 欄は CFG で判断して淡色にする。
- **参照画像での編集は作っていない。** ガイドにも書かない。
- **kiln.db は版 16 に上げた。** `images` を読む所が 20 か所以上あり、列を足すだけでは生成結果・傾向に混ざる。依頼の画像は別の表（`app_jobs`・`app_images`）にした。
- **受け口は、スマホ用のサーバーのプロセスの別のポート（`127.0.0.1` だけ）。** `tailscale serve` もループバックから来るので、スマホ用のポートには相乗りさせない。MediaShelf の画面が閉じていても、サーバーが動いていれば Go の「作る」と同じに受けられる。
- **年齢の言葉の表**は Deneb の `minor_terms.json` を写し（`src/MediaShelf.App/Create/`）、見分け方も同じにした。直すときは両方を直す。
- **ComfyUI 0.49.0 は固定メモリーを切って起動する。** 切らないと RAM 32 GB の PC で Z-Image が止まった。

## 目的

- 実写の新しいモデル **Z-Image Turbo** と、編集もできる **Qwen-Image-2.1** を、「作る」で今のモデルと同じように選んで使えるようにする。
- 初めての人が、どのモデルを入れればよいかを「作る」のガイドで分かるようにする。
- Deneb（ローカル LLM のチャット）がキャラの場面画像を作るとき、ComfyUI を別に立てず、生成エンジン（Kiln Engine）の生成の予約に頼めるようにする。12 GB の GPU を 2 つの ComfyUI で取り合わないため。

## 決定

| 項目 | 内容 | 状態 |
| --- | --- | --- |
| ComfyUI の版 | 自動では上げない。今のとおり `engine/comfyui.lock` で版を決め、動くことを確かめてから上げる | 持ち主が決定 |
| 版を上げる | Qwen-Image-2.1 のため、lock を 0.37.0 以上に上げる（今は 0.34.0） | 持ち主が決定 |
| 入手元 | モデルの本体は Hugging Face の公式（作ったところか Comfy-Org の詰め直し）。イラスト向けのチェックポイントと LoRA は今のとおり Civitai | 持ち主が決定 |
| おすすめのモデル | 「作る」のガイド（`guide.json`）に「おすすめのモデル」を足し、それぞれの特徴を書く | 持ち主が決定 |
| Qwen-Image-2.1 の形式 | GGUF ではなく公式の INT8 を使う（下の「GGUF の注意」）。遅すぎたら GGUF ではなく 8 ステップの Turbo の組に替える | 持ち主が決定（2026-12-19） |
| ほかのアプリからの依頼 | Deneb の画像は生成エンジンの予約に入れる。Deneb は ComfyUI を持たない | 持ち主が決定 |
| 依頼の結果の置き場所 | 生成結果には混ぜず、「ほかのアプリの依頼」として分ける | 持ち主が決定（2026-12-19） |

## 1. ComfyUI の版

- 自動の更新は付けない。ComfyUI はほぼ毎週新しい版を出し、正式版のあいだのコミットは拡張ノードを壊すことがある。勝手に上がると、img2vid（ろくろ）やアップスケールがある日動かなくなる。
- `comfyui.lock` を **0.37.0 以上**の正式版に上げる。Qwen-Image-2.1 は 0.37.0 で ComfyUI の本体に入った（公式のテンプレートは 0.37.0 以上が要る）。上げるときは lock の `note` のとおり、生成・img2vid・アップスケールが動くことを確かめ、版・大きさ・SHA-256 をまとめて替える。どの版にしたかは CHANGELOG に書く。
- **モデルが要る版を持つ。** 下の「モデルの組」に、要る ComfyUI の最低の版（`min_comfy`）を持たせる。
  - 同梱の ComfyUI がそれより古いとき: モデルの画面と生成の画面で「このモデルには ComfyUI の更新が要ります」と出し、「更新する」で lock の版に入れ替える。前の ComfyUI のフォルダーは `ComfyUI.前の版` として残し、設定の「作る」から 1 回だけ戻せる（次の更新で消す）。入れ替えの前に、生成の予約とろくろが止まっていることを確かめる。
  - 持ち主が自分で入れた ComfyUI（場所を指定したもの）のとき: 知らせるだけで、触らない。
  - 同梱の版でも足りないとき（lock がまだ古い）: 「MediaShelf の更新を待ってください」と出す。

## 2. モデルの組（`kiln-core::parts` の Family に足す）

Anima と同じく、拡散モデルだけのファイルに、テキストエンコーダー・VAE を別に読ませる。手持ちになければ「Hugging Face から入れる」で公式のファイルを入れ、SHA-256 を照らしてから置く（今の `hf_download`）。ファイル名・大きさ・SHA-256・CLIPLoader の type は、**作るときに公式の ComfyUI のワークフローとモデルのページから取って、`engine/docs/spec.md` に書く**（下の表の名前と大きさは 2026-12-19 に調べた目安）。

| | Z-Image Turbo | Qwen-Image-2.1 |
| --- | --- | --- |
| 作ったところ | Alibaba（Tongyi-MAI） | Alibaba（Qwen）。ComfyUI 用は Comfy-Org の詰め直し |
| 入手元 | Hugging Face `Tongyi-MAI/Z-Image-Turbo`（Comfy-Org の詰め直しがあればそちら） | Hugging Face `Comfy-Org/Qwen-Image-2.1` |
| 拡散モデル（12 GB の GPU 向け） | FP8 の safetensors（約 6 GB） | `qwen_image_2.1_int8_convrot.safetensors`（約 7.3 GB） |
| テキストエンコーダー | Qwen3-4B | Qwen3-VL-8B（公式のテンプレートのもの。軽い W4A8 があればそれ） |
| VAE | `ae.safetensors`（約 335 MB） | `qwen_image_2.1_vae_bf16.safetensors` |
| 要る ComfyUI | 今の 0.34.0 で足りる | 0.37.0 以上 |
| ライセンス | Apache 2.0 | 非商用（研究用）。モデルの画面と `docs/third-party/` に書く |
| 見分け方 | Anima と同じく、ファイルの中の層の名前・Civitai の付随情報のベースモデル・置き場所のフォルダー名で見分ける（層の名前は作るときに確かめてテストに固定する） | 同じ |

- 今のテストの「4B の Qwen3（Z-Image など）は Anima には勧めない」はそのまま。Z-Image には Qwen3-4B を勧める。組ごとに勧めるファイルを分ける。
- **GGUF の注意:** Qwen-Image-2.1 の GGUF は、今入れている city96 版の ComfyUI-GGUF では読めず（「Unknown model architecture!」）、leejet 版が要る。ろくろが city96 版を決めた版で使っているので、2 つは並べられない。Qwen-Image-2.1 は公式の INT8 にし、GGUF は使わない。Z-Image も FP8 の safetensors を既定にし、GGUF に頼らない（今の city96 版が Z-Image の GGUF を読めるかは確かめていない）。
- Qwen Image 2.1 には 8 ステップの Turbo の組もある。12 GB の GPU で通常の組が遅すぎたら、Turbo を勧める側に替える（実機で測ってから決める）。

## 3. 設定をそろえる（`prompt::BaseModel`・`autoset`）

- `BaseModel` に `ZImage` と `QwenImage` を足す。どちらも**文で書くモデル**（`uses_tags` は false。品質タグは付けない）。ローカル LLM がプロンプトを考えるときも、今の Flux と同じ文の書き方にする。
- モデルを選んだときにそろえる定番の値:

| | Z-Image Turbo | Qwen-Image-2.1 | Qwen Image 2.1 Turbo |
| --- | --- | --- | --- |
| ステップ数 | 8〜9（公式のワークフローの値） | 25（公式のテンプレートの値。公開の手順は 40〜50） | 8 |
| CFG | 1.0 前後（蒸留モデル） | 公式のテンプレートの値 | 公式のテンプレートの値 |
| サンプラー・スケジューラー | 公式のワークフローの値 | euler・simple | 公式のテンプレートの値 |
| ネガティブ | **効かない**。欄を灰色にして「このモデルでは効きません」と添える | 使える | 公式のテンプレートどおり |

- 作るときは、上の「公式の値」を ComfyUI の公式のワークフローから写し、`autoset` のテストに固定する。
- 年齢区分（R18 の扱い）・破綻の見分け方・品質ゲートは、今のモデルと同じに働く（変えない）。

## 4. おすすめのモデル（「作る」のガイド）

`src/MediaShelf.App/Create/guide.json` に、`photo` の次に節 `models`「おすすめのモデル」を足す。モデルの画面の見出しの横にも「おすすめを見る」を付け、この節を開く。中身（ガイドの言葉に合わせて直してよい）:

**リード:** はじめての 1 本に迷ったら、実写は Z-Image Turbo、イラストは Illustrious XL から。どれもこの PC（RTX 3060 12 GB）で動きます。

**カード「実写」**
- **Z-Image Turbo**（Hugging Face）: 速くて写実的。1 枚 15〜20 秒ほど。プロンプトは英語の文で書きます。ネガティブは効きません。
- **Qwen-Image-2.1**（Hugging Face）: 画像の編集が得意で、参照画像（10 枚まで）で同じ人物の顔をそろえられます。遅め。非商用のライセンスです。ComfyUI の更新が要ります。

**カード「イラスト」**
- **Illustrious XL**（Civitai）: アニメの土台のモデル。LoRA がいちばん多い。
- **NoobAI-XL**（Civitai）: キャラクターの知識がいちばん広く、タグがよく効きます。v-pred の版はサンプラーに注意。
- **Animagine XL 4.0**（Civitai）: すっきりした今風のアニメ絵。
- **Pony Diffusion V6 XL**（Civitai）: 手持ちの Pony 向けの LoRA を使うとき。
- **Anima**（Hugging Face）: 対応済み。足りない部品は自動で入れます。

**カード「このパソコンでは勧めないもの」**
- **FLUX.2**: 画質は高いが、12 GB では 1 枚 3 分近くかかります。

- 書いた日（2026-12-19）を節の下に小さく出す。モデルは入れ替わりが速いので、古くなったら持ち主が直す。

## 5. ほかのアプリからの依頼（Deneb）

今の生成エンジンは、MediaShelf と名前付きパイプ（トークン付き）でしか話さない。スマホ（Go）の「作る」は、サーバー → MediaShelf → エンジンの道で予約に入れている（`PhoneCreate`）。Deneb の依頼も、この道を使う。

- **受け口:** MediaShelf のサーバーに、**この PC からだけ**受ける口を足す（`127.0.0.1` だけで待ち受け、LAN・Tailscale には出さない）。設定の「作る」に「ほかのアプリからの生成の依頼を受ける」（既定 OFF）。ON にするとトークンを作り、`<KSANHUB_HOME>` の下のファイルに置く（Deneb はそれを読む）。「作る」を機能の入れ外しで切っているときは受けない。
- **頼めること:** 文（英語のプロンプトか作りたい絵の説明）・モデル・向き・枚数（1〜4）・品質・シード・LoRA（名前）・頼んだアプリの名前。ほかは Go の「作る」と同じく、PC の生成の画面の前回の設定を使い、PC の欄は変えない。
- **返すもの:** 受け付けの番号を先に返し、進み具合と、できた画像の場所は Deneb が聞きに来る（Go と同じ）。
- **GPU:** 予約に入ったあとは今のしくみのまま（1 枚ごとに `/system_stats` で空きを確かめ、足りなければ Kiln の Ollama を降ろす）。Deneb の LLM は Kiln からは降ろせないので、**Deneb が頼む前に自分で降ろす**（Deneb の設計書に書いた）。空きが足りないまま待つときは、進み具合に「GPU の空き待ち」と返す。
- **年齢の確かめ:** 依頼の文に未成年を示す言葉があれば受けない。言葉の表は Deneb と同じものを使う（置き場所は作るときに決める）。
- **結果の置き場所:** 生成結果には混ぜず、「ほかのアプリの依頼」としてアプリの名前ごとに分ける（持ち主の作品の傾向・おすすめに入れないため）。7 日たったら消す（除外した画像と同じ）。Deneb は受け取った画像を自分の側に写す。
- MediaShelf の画面が閉じているときに受けられるかは、Go の「作る」と同じにする（作るときにコードで確かめて、この設計書に書く）。

## DB

- スキーマは上げない見込み。ほかのアプリの依頼は `kiln.db` の今の予約の表に「頼んだアプリ」を足すだけで済むなら、そうする（`kiln.db` は `library.db` の版上げに入らない）。足すときは `kiln.db` の決まりに従う。

## テスト

- 層の名前・ベースモデル・フォルダー名から Z-Image・Qwen-Image-2.1 を見分け、それぞれのテキストエンコーダー・VAE を勧める（Anima とは混ざらない）。
- `min_comfy` より古い ComfyUI では「更新が要ります」になり、焼き始めない。持ち主が自分で入れた ComfyUI は入れ替えない。
- Z-Image を選ぶと、ステップ数・CFG がそろい、ネガティブの欄が灰色になる。
- 受け口は `127.0.0.1` 以外から受けない。トークンが違えば受けない。設定が OFF・「作る」を切っているときは受けない。
- 未成年を示す言葉のある依頼は受けない。
- ほかのアプリの依頼の結果は、生成結果・傾向・おすすめに出ない。

## 実機で確かめること（持ち主）

- RTX 3060 12 GB で、Z-Image Turbo（FP8）と Qwen-Image-2.1（INT8・Turbo）の 1 枚の時間と VRAM。
- lock を上げたあと、生成・img2vid・アップスケールが前と同じに動くか。
- Deneb から頼んで、Deneb が LLM を降ろしたあとに 1 枚できるまでの時間。

## 調べたところ（2026-12-19）

- ComfyUI v0.37.0 で Qwen-Image-2.1 に対応（公式テンプレートは 0.37.0 以上）: https://comfyui-wiki.com/en/news/2026-09-21-qwen-image-2-1
- Qwen-Image-2.1 の ComfyUI の公式の手順（テンプレートは 25 ステップ、公開の手順は 40〜50）: https://docs.comfy.org/tutorials/image/qwen/qwen-image-2-1
- Qwen-Image-2.1 の GGUF は leejet 版の ComfyUI-GGUF が要る: https://codersera.com/blog/how-to-run-qwen-image-2-1-locally-2026/
- Qwen-Image-2.1 のファイルの大きさ（INT8 ConvRot 7.26 GB など）: https://openclawdc.com/blog/can-i-run-qwen-image-2-1-locally/
- Z-Image Turbo の RTX 3060 12 GB での時間（約 14 秒・FP8 で約 6 GB）: https://codersera.com/blog/z-image-turbo-install-guide-and-flux-vs-dall-e-comparison
- Z-Image Turbo の 12 GB 以下向けのファイル（`ae.safetensors` 335 MB など）: https://github.com/martin-rizzo/AmazingZImageWorkflow
- イラスト向けのモデルの比較（Illustrious・NoobAI・Animagine・Pony）: https://insiderllm.com/guides/best-anime-stylized-checkpoints-local-image-generation/
