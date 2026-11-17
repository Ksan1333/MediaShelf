# Kiln 仕様の要点

正本は claude.ai の仕様書ドキュメント「Kiln 仕様書（画像生成AI出力支援ソフト）」。ここには実装時に参照する要点だけを置く。

## 前提

- Windows 10/11、NVIDIA GPU（VRAM 8GB 以上、推奨 12〜16GB）
- 生成はローカルの ComfyUI（`127.0.0.1:8188`）に任せる。LLM は Ollama または LM Studio
- ComfyUI と Ollama は、なければ設定から入れられる（0.5.0）。ComfyUI は Comfy-Org/ComfyUI の Releases の `ComfyUI_windows_portable_nvidia.7z` と ip7z/7zip の `7zr.exe` を取り、`<KSANHUB_HOME か %USERPROFILE%\.ksanhub>\Kiln\ComfyUI` に展開する（すでにあれば触らない。NVIDIA の GPU がなければ `--cpu`）。Ollama は公式の `OllamaSetup.exe` を `/VERYSILENT` で入れる。どれも GitHub が示す SHA-256 と合ったものだけを使う（`comfy_setup.rs`・`tool_install.rs`）
- Kiln が自分から通信するのは Civitai と Hugging Face のみ（ろくろ〔F9〕の拡張ノードを入れるときだけ、GitHub と PyPI にも。決めた版を SHA-256 で照らして入れる）（画面の字体も外から読み込まない）。サイトの画面で開いたサイトは、そのサイトの中身をそのまま読む。ComfyUI を LAN に公開しない
- Civitai の接続先は設定の `civitai_base`（既定 `https://civitai.red`）。2026 年から civitai.com は全年齢向けだけを表示し、成人向けを含むすべては civitai.red にある。API・アカウント・API キーはどちらも同じ
- API トークンは OS の資格情報ストアに保存し、ログに出さない

## 機能（優先度）

| ID | 機能 | 優先度 |
| --- | --- | --- |
| F1 | プロンプト管理（レシピ帳、テンプレート、補完、ネガティブのプリセット） | Must / Should |
| F2 | ローカルLLMによる本文づくり。品質タグとネガティブはルールで補う | Must |
| F3 | ワークフロー取り込み、キュー、X/Y比較、ComfyUI 管理、モデル・設定の自動選択 | Must / Should |
| F3-6 | 目標枚数モード（焼き上がりが N 枚そろうまで焼く。試行上限は N×5） | Must |
| F4 | 窯出し（画像管理、メタデータ、再現、比較） | Must / Should |
| F5 | 後処理（アップスケール、書き出し） | Should |
| F6 | 品質向上（設定チェック、Vision LLM レビュー、傾向分析、タグ一致率） | Should / Could |
| F6-5 | 品質ゲート（ひび割れ・素焼きの除外） | Must |
| F7 | Civitai 連携（検索、ダウンロード、ハッシュ検証、自動配置） | Should |
| F7-5 | サイトの画面（Civitai・Hugging Face・AI 画像の投稿サイトを Kiln のウィンドウの中で開く。サムネイルの DL・保存、右の欄でモデル・画像・投稿のページから、要るモデル・プロンプト・設定を焼成の画面とレシピ帳に反映） | Should |
| F7-6 | 作例（Civitai の画像をプロンプト・設定ごと保存し、レシピ帳で見る。投稿ごと、アカウントの保存したもの〔コレクション〕ごとまとめて） | Should |
| F7-7 | 素材の ON / OFF（OFF で退避先へ移して SSD を空ける。削除は両方からごみ箱へ） | Should |
| F7-8 | Civitai への反映（作例に保存した画像に 👍・コレクションに入れる、ダウンロードしたモデルをコレクションに入れる） | Could |
| F8 | 窯の温度（GPU 温度の監視と自動停止） | Must |
| F9 | ろくろ（画像から動画を作る。続きの生成、技術チェック、窯出しで見る）。仕様は [rokuro.md](rokuro.md)。未実装 | Should |

## 品質ゲートの判定（`kiln-core::gate`）

1. ひび割れ（破綻）を先に判定する: 輝度の標準偏差が小さい（真っ黒など）、破綻スコアが上限超え、部位チェック不合格
2. 次に素焼き（指示不足）: 重要タグの欠落、タグ一致率が基準未満（既定 60%、確信度 0.35 以上を検出とみなす）
3. どちらでもなければ焼き上がり

品質タグ（masterpiece 等）はタガーが推定しないため、一致率の計算から外す。

## 窯の温度（`kiln-core::thermal`）

| 段階 | 既定値 | 動作 |
| --- | --- | --- |
| 警告 | 83°C | 通知のみ（1回） |
| 一時停止 | 87°C | 新しい投入を止める。実行中の1枚は最後まで |
| 再開 | 75°C 以下が 180 秒続く | 再開 |
| 緊急停止 | 92°C | 実行中も中断（`/interrupt`） |

既定値は GPU の減速しきい値から `ThermalConfig::from_slowdown` で作れる。

## GPU のメモリ（`kiln-core::vram`）

同じ GPU をほかのアプリ（Basho のローカル AI など）と分け合うため、1 枚焼く前に ComfyUI の `/system_stats` で GPU のメモリを確かめる。

- ComfyUI 自身が持っているメモリで待ち続けないよう、ComfyUI が持っている分は使える側に数える
  - この PC の ComfyUI なら（接続先のポートを待ち受けているプロセス、分からなければ Kiln が起動したもの）: ComfyUI が使える量 = CUDA の空き（`vram_free` − `torch_vram_free`）＋ ComfyUI のプロセスがいま持っている VRAM。プロセスごとの量は Windows のパフォーマンス カウンター「GPU Process Memory\Dedicated Usage」（タスク マネージャーと同じ値）で読む（`gpu_proc.rs`。NVML は WDDM ではプロセスごとの量を返さない）。DynamicVRAM（comfy-aimdo）では読み込んだモデルが PyTorch の外にあり、`torch_vram_total` に入らないため
  - 別の PC の ComfyUI など、プロセスが分からなければ: GPU の空き（`vram_free`）＋ PyTorch がすでに確保している量（`torch_vram_total`）
- これが設定の「焼き始めるのに要る量」（既定 6GB）に届かない間は、一時停止として 3 秒ごとに確かめ直す（温度の一時停止と同じ表示）。0 なら確かめない
  - 足りないと分かったら一度だけ、Kiln が持っているものを空けてから確かめ直す（足りたら戻す）: Kiln の LLM（Ollama）に読み込まれた本文の道具・画像を見るモデルを降ろす（`keep_alive: 0`）。ComfyUI のプロセスが分からないときは、ComfyUI にも `/free`（`unload_models`）でモデルを降ろしてもらう（実行結果のキャッシュは残す）
  - 待つときは、同じ GPU を多く使っているほかのプロセス（256MB 以上の 3 つまで）の名前と量を出す
- `/system_stats` から GPU の情報を取れないときは待たない
- 目標枚数モードと試し焼き（X/Y）で確かめる。アップスケールは確かめない

## サイトの画面（`src-tauri::browser`・`browser_overlay.js`）

- 開けるサイトは Civitai（設定の接続先）・Hugging Face・AIピクターズ・ちちぷい・PixAI・Tensor.Art・Moescape・pixiv（「AIイラスト」タグ）。一覧は `src/lib/site.ts` の `SITES`
- サイトごとに子の WebView（ラベル `site-<id>`）を 1 つ作り、画面の枠（`site_bounds`。CSS の px＝論理ピクセル）に重ねる。表示用データは本体と同じ `.ksanhub\Kiln\webview` なので、ログインは次回も残る。はじめは about:blank で作ってから移る（Kiln の画像の配信の CORS が about: の元を指すので、サイトのページから Kiln の画像は読めない）
- サイトの WebView には Kiln のコマンドを呼ぶ権限を渡さない（capabilities は `webviews: ["main"]`）。ページに重ねるボタンは `initialization_script` で入れ、閉じた Shadow DOM の層に描く。押されたことはページの中の列に積むだけで、Kiln が 400ms ごとに eval で取りに行く（`site_poll`。URL・題名・押されたもの・見えているサムネイルのキー）。Kiln からページへは、ボタンの状態（手持ち・OFF・DL 中と進み具合・保存済み・失敗）だけを渡す（`site_push`）
- ボタンの置き場所はサムネイルの右上。そこにサイト自身のボタン（同じカードの中の要素）があればその左へ、行に入らなければ下の行へよける。サイトのメニュー・重ねて開く画面・固定の帯の下（カードの外の要素）に隠れるときは出さない
- サイトのダウンロード（Civitai の `/api/download/models/<版>`、Hugging Face の `/<リポジトリ>/resolve/<枝>/<ファイル>` の重みのファイル）は、リンクを押したときと `on_download` の両方で止め、Kiln のダウンロードに回す（`site-download`）
- 新しい窓: ログインの窓（Google・Discord・GitHub・X・pixiv など `LOGIN_HOSTS`）と大きさを指定した窓は小さな窓で開き、ほかは同じ WebView で移る。http(s)・about 以外は開かない
- 右の欄（このページ・保存したもの・進み具合）、開いていたサイト・サイトごとの最後のページ・欄の幅と開閉は、画面側の localStorage（`kiln.site.*`）に覚える

## 作例（`src-tauri::refs`、DB の `refs`）

- Civitai の画像を、プロンプト・ネガティブ・生成情報（`gen`）・ベースモデル・作者・元のページと一緒に保存する。同じ画像は 1 回だけ（`UNIQUE(source, source_id)`）
- 画像は作業フォルダの `images\refs\civitai\<投稿の id>\` に、元の大きさと一覧用の小さい版を置く。DB には画像フォルダからの場所を持つ。取るのは Civitai の画像の配信元（image.civitai.com）からだけ
- 投稿ごと保存するときは、投稿の画像をすべて（生成情報のないものも）取る。動画は保存しない
- 保存は裏の仕事（同時に 2 つまで）で、1 枚ずつ進み具合を知らせ（`refs-save`）、途中で止められる。保存済みの画像は飛ばす
- レシピ帳の「作例」で一覧・検索・投稿ごとの絞り込み・削除（画像ファイルも消す）。焼成の画面に反映するときは、使われたモデルを手持ち（ON）・OFF・なしで調べてから（`refs_resolve`。まだ調べていなければ反映のときに調べる）、下の「Civitai の生成情報の写し方」のとおりに反映する（作例のタブとビュワーで同じ `src/lib/refs.ts` の `presetFromRef`）
- `refs_open_folder`: 作例の置き場（画像フォルダの `refs\civitai`。保存と同じ `refs_rel`）をエクスプローラーで開く。まだなければ空のフォルダを作って開く
- 作例のビュワー（`src/components/RefViewer.tsx`。MediaShelf のビューアにならう）: どの画面からでも `openRefViewer()` で開き、App の `RefViewerHost` が窓いっぱいに重ねて描く（お知らせ・右クリックのメニュー・確認のダイアログより下）。並べる作例を渡されなければ `refs_list` で保存したものをすべて新しい順に読む。絞り込み（`scope`: 投稿・Civitai の画像の id）は「すべて」で外せ、絞った先が 1 枚もなければすべてを出す
  - 開くところ: 作例のタブ（ダブルクリック・Enter・右の欄の大きい画像・「ビュワーで見る」・右クリック。いまの一覧の並び・絞り込みのまま）、サイトの画面（保存済みの画像の「保存済み・見る」、投稿の「保存した作例を見る」、進み具合の終わった保存の「作例を見る」、使い方の「保存した作例を見る」）、焼成の画面の「作例から選ぶ」
  - サイトの画面は、ビュワーを開いている間はサイト（子の WebView。Kiln の画面の上に重なる）を隠す
  - キーは窓で受け（capture）、後ろの画面のキー操作（焼成の Ctrl+Enter など）に渡さない。右クリックのメニュー・確認のダイアログが開いている間はそちらに任せる。Tab はビュワーの中を回る
  - 拡大は 100〜400%（100% は舞台に合わせた大きさ）。回転は 90° ずつ。スライドショーの間隔（3・5・10 秒）と情報の欄の開け閉めは、この PC の WebView に覚える
  - 窓が狭いときは一覧と情報の欄を細くし、900px 以下では一覧をしまう。真ん中が 600px 以下なら、前後・スライドショーを上の段に置く

## Civitai の生成情報の写し方（`kiln-core::civitai_page`・`src/lib/civitai.ts`）

画像の生成情報（`/api/v1/images` の `meta`）を、焼成の画面の設定にできるだけそのまま写す。

- プロンプト・ネガティブ・シード（「同じシードで焼く」のとき）・ステップ・CFG・サンプラーとスケジューラー（A1111 の名前は ComfyUI の名前に読み替える。読み替えられなければ焼成の画面のまま）
- 大きさは 1 回目に焼いた大きさ（生成情報の width・height、A1111 の Size）。Hires で拡大した画像でも、画像の大きさで焼かない
- Clip skip: 2 以上なら、最後の LoRA（なければチェックポイント）の CLIP とテキスト入力の間に `CLIPSetLastLayer`（stop_at_clip_layer = −N）を挟む。SDXL 系の CLIP はもともと最後から 2 番目の層を使うので、2 は変わらない
- Hires（A1111 の Hires. fix）: 倍率（Hires resize なら 1 回目の大きさとの比）・ステップ・Denoising strength（書かれていなければ 0.7）・Hires CFG Scale・アップスケーラー。ワークフローでは、1 回目のサンプラーの結果を使っていた入力（VAE デコードなど）の前に、拡大と 2 回目の KSampler（同じモデル・プロンプト・シード、denoise は強さ）を挟む（`workflow::HiresSpec`）
  - 拡大のしかた: Latent 系は潜在空間で（`LatentUpscale`・bilinear）。モデルのもの（R-ESRGAN 4x+・4x-UltraSharp など）は、ComfyUI のアップスケールモデルに同じものがあればそれで拡大してから Lanczos で目的の大きさにそろえ、なければ Lanczos だけで拡大する（`pickUpscaler`）。画像で拡大するには VAE が要るので、1 回目の結果を VAE デコードしているノードが見つからない自作ワークフローでは潜在空間で拡大する
  - 2 回目の大きさは、1 回目の大きさ × 倍率を 8 の倍数に切り下げたもの（倍率は 1〜4）
- LoRA は、Civitai の `civitaiResources`・`additionalResources`（AIR の版の id）・`resources`（A1111 のハッシュ）と、プロンプトの `<lora:名前:強さ>` をすべて集める（同じ版・同じハッシュ・同じ名前は 1 つにまとめ、強さはプロンプトのもの）
  - 手持ち（ON）はその名前で、OFF のものは退避先のファイル名、手持ちにないものは Civitai の版のファイル名（分からなければ `<名前>.safetensors`）で焼成の画面に入れる
  - 焼成の画面は ComfyUI の LoRA の一覧にないものに「ComfyUI にありません」と出し、焼き始めない。一覧を読み直したとき（画面を開いたとき・「読み直す」）に、名前が同じか、フォルダを除いたファイル名が同じものが 1 つだけあれば当てはめ直す（`models::resolve_name` も同じ）
- モデル（Checkpoint）は手持ちのときだけ入れる（なければ焼成の画面で選んでいるモデルのまま）
- 写さないもの: VAE（表に名前を出し、モデルに入っている VAE を使う）・ADetailer・Refiner・ControlNet（表の「反映しないもの」に出す）
- A1111 などで焼いた画像は、乱数の作り方が ComfyUI と違うので、同じ設定・同じシードでも同じ絵にはならない。サンプラーの名前が ComfyUI の書き方（英小文字・数字・_）でなければ、表の「注意」にそう出す

## アカウントの保存したもの（`src-tauri::civitai_saved`）

- 設定で登録した API キーの持ち主のアカウントを読む（`/api/v1/me`）。コレクションは公開の API にないため、サイトが使う内部の API（tRPC の `collection.getAllUser`・`collection.getAllCollectionItems`）をキーで呼ぶ。キーには Collections の読み取りの権限が要る
- 画像・投稿は作例にまとめて保存し、モデルは `/api/v1/models?ids=` で大きさと版を読み、手持ちか（ON・OFF・別の版）を確かめてから、選んだものをまとめてダウンロードする（置き場所は ON か OFF）。記事のコレクションは扱わない

## Civitai への反映（`src-tauri::civitai_sync`・`kiln-core::civitai_sync`）

- 設定の `civitai_sync`: `like_images`（作例に保存した画像に 👍）・`image_collection`（作例の画像を入れるコレクション）・`model_collection`（ダウンロードしたモデルを入れるコレクション）。コレクションは id と、知らせに出す名前を覚える。既定はどれもしない
- 作例の保存が終わったあと、保存した画像（もう作例にあったものも含む）に行う。Civitai のモデルのダウンロードが終わったあと、モデルをコレクションに入れる。中止した保存と、Civitai の「保存したもの」から取り込んだもの（もう Civitai にある。`skipCivitaiSync`）には何もしない
- コレクションに入れる: tRPC の `collection.bulkSaveItems`（POST。100 件ずつ。入っているものは Civitai が飛ばす）。キーに Collections の Write が要る
- 👍: Civitai には付け外しの切り替え（`reaction.toggle`）しかないので、先に `reaction.getMyImageReactions` で付いているかを確かめ（Profile & Settings の Read が要る。確かめられなければ 1 つも切り替えない）、付いていないものにだけ切り替える（Social の Write が要る）。確かめたあとに付いた・読み取りの遅れで外してしまったときは、付け直す
- 👍 の回数の制限（Civitai: 1 分に 60・10 分に 300・1 時間に 1000・1 日に 5000）に収まるよう、Kiln の全体で 2.1 秒ずつあける（保存の仕事が同時に動いても合わせる）。制限に当たったら 60 秒待って 1 度だけやり直す。キーの権限・制限・接続の問題なら、残りはやめて知らせる
- 結果は `civitai-sync` で知らせ、お知らせに出す（5 枚以上に 👍 を付けるときは、始めにも出す）。うまくいかなくても Kiln の保存・ダウンロードはそのまま
- 設定の欄は、自分のコレクション（`collection.getAllUser` のうち持ち主が自分のもの。種類が合うものと、種類の決まっていないもの）を出し、非公開のコレクションを作れる（`collection.upsert`）。`/api/v1/me` の `tokenScope` から、いまのキーでコレクションに入れられるか・👍 を付けられるかを出し、選んだことに権限が足りなければ、キーの作り直しを促す

## モデルの ON / OFF（`src-tauri::archive`）

- OFF: ComfyUI の models から、設定の退避先（`model_archive_dir`）へ移す。ON: 退避先から ComfyUI の models へ戻す。どちらも models からの場所（`checkpoints\Illustrious\…`）は変えず、付随情報（Civitai の情報・プレビュー）も一緒に移す
- 退避先はドライブから始まる場所で、ComfyUI の models と入れ子にできない
- 同じドライブなら名前を変えるだけ。別のドライブへは、空き（ファイルの大きさ＋512MB）を確かめてからコピーし、元を消す。1 つずつ裏で進め、進み具合を知らせる（`model-move`）。元を消せなかったとき（ComfyUI が使っているなど）は、コピーを消して元のままにする
- 削除は ComfyUI の models と退避先の両方から、付随情報ごとごみ箱へ移す
- 手持ちの一覧・照合・ダウンロードの「手持ちか」は、ComfyUI の models と退避先の両方を見る。同じ場所のファイルが退避先にあれば、ダウンロードしない
