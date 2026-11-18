# Kiln 仕様の要点

正本は claude.ai の仕様書ドキュメント「Kiln 仕様書（画像生成AI出力支援ソフト）」。ここには実装時に参照する要点だけを置く。

## 前提

- Windows 10/11、NVIDIA GPU（VRAM 8GB 以上、推奨 12〜16GB）
- 生成はローカルの ComfyUI（`127.0.0.1:8188`）に任せる。LLM は Ollama または LM Studio
- ComfyUI と Ollama は、なければ設定から入れられる（0.5.0）。ComfyUI は Comfy-Org/ComfyUI の Releases の `ComfyUI_windows_portable_nvidia.7z` と ip7z/7zip の `7zr.exe` を取り、`<KSANHUB_HOME か %USERPROFILE%\.ksanhub>\Kiln\ComfyUI` に展開する（すでにあれば触らない。NVIDIA の GPU がなければ `--cpu`）。Ollama は公式の `OllamaSetup.exe` を `/VERYSILENT` で入れる。どれも GitHub が示す SHA-256 と合ったものだけを使う（`comfy_setup.rs`・`tool_install.rs`）
- Kiln が自分から通信するのは Civitai と Hugging Face のみ（ろくろ〔F9〕の拡張ノードを入れるときだけ、GitHub と PyPI にも。決めた版を SHA-256 で照らして入れる）（画面の字体も外から読み込まない）。サイトの画面で開いたサイトは、そのサイトの中身をそのまま読む。ComfyUI を LAN に公開しない
- Civitai の接続先は設定の `civitai_base`（既定 `https://civitai.red`）。2026 年から civitai.com は全年齢向けだけを表示し、成人向けを含むすべては civitai.red にある。API・アカウント・API キーはどちらも同じ
- API トークンは OS の資格情報ストアに保存し、ログに出さない
- KsanHub のデータの場所（`KSANHUB_HOME`）を移したあとも、ComfyUI の場所が前の場所の Kiln の ComfyUI（`<前の場所>\Kiln\ComfyUI`）を指したままなら、起動時に今のデータの場所の同じフォルダへ付け替える（今の場所に ComfyUI がそろっているときだけ。自分で別の場所に入れた ComfyUI は変えない。前の場所は控えとして残る）。付け替えたことは、画面が開いたあとにお知らせで出す（`rebase_comfy_dir`・`take_notices`）
- ドライブ・ネットワークを使うコマンド（ファイルの読み書き・削除、モデルのファイルの見出しを読む焼成・試し焼きの始めなど）は、画面のスレッドの外（`off_main`＝spawn_blocking、または async）で動かす。画面が固まらないように

## 機能（優先度）

| ID | 機能 | 優先度 |
| --- | --- | --- |
| F1 | プロンプト管理（レシピ帳、テンプレート、補完、ネガティブのプリセット） | Must / Should |
| F2 | ローカルLLMによる本文づくり。品質タグとネガティブはルールで補う | Must |
| F3 | ワークフロー取り込み、キュー、X/Y比較、ComfyUI 管理、モデル・設定の自動選択、img2img、拡散モデルだけのモデル（テキストエンコーダー・VAE を別に読む） | Must / Should |
| F3-6 | 目標枚数モード（焼き上がりが N 枚そろうまで焼く。試行上限は N×5） | Must |
| F4 | 窯出し（画像管理、メタデータ、再現、比較。作例のタブと、焼いた画像と同じ設定の作例） | Must / Should |
| F5 | 後処理（アップスケール、書き出し） | Should |
| F6 | 品質向上（設定チェック、Vision LLM レビュー、傾向分析、タグ一致率） | Should / Could |
| F6-5 | 品質ゲート（ひび割れ・素焼きの除外） | Must |
| F7 | Civitai 連携（検索、ダウンロード、ハッシュ検証、自動配置） | Should |
| F7-5 | サイトの画面（Civitai・Hugging Face・AI 画像の投稿サイトを Kiln のウィンドウの中で開く。サムネイルの DL・保存、右の欄でモデル・画像・投稿のページから、要るモデル・プロンプト・設定を焼成の画面とレシピ帳に反映） | Should |
| F7-6 | 作例（Civitai の画像・動画をプロンプト・設定ごと保存し、レシピ帳と窯出しで見る。投稿をまるごと〔投稿と投稿者の情報も〕、アカウントの保存したもの〔コレクション〕ごとまとめて。お気に入り・まとめて削除・使われたモデルのダウンロード） | Should |
| F7-7 | 素材の ON / OFF（OFF で退避先へ移して SSD を空ける。削除は両方からごみ箱へ） | Should |
| F7-8 | Civitai への反映（作例に保存した画像に 👍・コレクションに入れる、ダウンロードしたモデルをコレクションに入れる） | Could |
| F8 | 窯の温度（GPU 温度の監視と自動停止） | Must |
| F9 | ろくろ（画像から動画を作る。続きの生成、技術チェック、窯出しで見る）。仕様は [rokuro.md](rokuro.md)。未実装 | Should |
| F10 | 目利き（★・採用・2 枚の比較から好みを学び、窯出しを好みの順に並べる）。仕様は [rokuro.md](rokuro.md) の 12 章。未実装。MediaShelf との役割分担は同じ文書の 11 章 | Could |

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

## 焼成（`src-tauri::runner`・`kiln-core::run`・`kiln-core::comfy`）

- シード: 固定しなければ 1 枚ごとに新しく作る。固定（`fixed_seed`）なら、1 枚目はそのシード、2 枚目からは試した数だけ足す（A1111 の Batch count と同じ。`Run::seed_for`）。同じシードでは同じ画像になり、ComfyUI もキャッシュから同じ画像を返すため
- 生成を待つ決まり（`WaitPolicy`・`ComfyClient::wait_for_images`）: 問い合わせに返事がない（ほかの生成・モデルの読み込みで忙しい）のは 5 分まで、つながらない（落ちた・起動し直している）のは 20 秒まで待ってから「止まりました」とする。順番待ち・実行中かは、答えている間だけ 10 秒ごとに `/queue` で確かめる。時間切れは ComfyUI が実行していた時間で数え（順番待ちの間は数えない）、過ぎたら生成を取り消す（順番待ちなら外し、実行中なら中断する。`cancel_prompt`）。順番待ちにも履歴にもないことが 2 回続いたら、消えたとみなす
- 失敗したとき（`runner::describe_failure`・`comfy::explain_failure`）: ComfyUI の失敗の文（`exception_message`）から分かる原因を日本語で先に出す（ComfyUI の文は 1 行目だけ添える）
  - 何度焼いても同じになる失敗（テキストエンコーダー〔`clip input is invalid`〕・VAE〔`VAE is invalid`〕がない、組み合わせが合わない〔`mat1 and mat2 shapes cannot be multiplied`・`size mismatch for`〕）は、ひび割れに数えずにすぐ止める
  - それ以外も、同じ失敗が 2 回続いたら止める（試行の上限まで繰り返さない）。焼けた 1 枚があれば数え直す。GPU のメモリ不足は説明を付けるが、すぐには止めない
  - 試し焼き（X/Y）は、マスごとに失敗の説明を残して次のマスへ進む
- 温度による緊急中断で失敗した 1 枚は数えない（これまでどおり）
- 焼き上がったらアップスケール（`RunRequest.upscale`。焼成の画面の「詳しい設定」の「焼き上がったらアップスケールする」）: 焼き上がり（ひび割れ・素焼きは除く）を 1 枚ずつ、焼いたすぐあとに窯出しの「アップスケール」と同じ処理（`postproc::upscale_saved`。設定の倍率・アップスケールモデル）で大きくし、`{元の名前}-up{倍率}x.png` に置いて `images.upscaled` に入れる。進み具合とは別の client_id（`kiln`）で送り、知らせ（`run-upscale`: `{ runId, id, state: start|done|error, path, message }`）で画面の器の画像をアップスケールしたものに替える。失敗したら知らせて、その焼成ではもうアップスケールしない（焼成は続ける）。窯が熱くて止めるときは、その 1 枚はアップスケールしない（窯出しで、あとからできる）。画面には焼いたあとの大きさ（高解像度化のあとの大きさ × 倍率）を出す
- 進み具合（`src-tauri::progress`・`kiln-core::comfy_ws`）: 焼成・試し焼きごとに、その焼成だけの client_id（`kiln-run-<id>-<時刻>`・`kiln-xy-…`。ComfyUI は同じ client_id のつなぎ直しで新しいほうを外すため、毎回変える）でプロンプトを送り、ComfyUI の WebSocket（`/ws?clientId=`）で `progress`・`executing`・`execution_cached` を受ける
  - 1 枚の進み具合（`PromptProgress`）: グラフの中で `inputs.steps` が数のノード（名前が `Scheduler` で終わるものを除く）を、ステップ数で重み付けして足す（KSamplerAdvanced は end − start のステップだけ）。高解像度化の 2 回目のサンプラーも入る。知らないノードの `progress` は max を重みにして足す。`executing` で次のノードへ移ったら前のノードを終わりにし、`execution_cached` のノードは終わりとする。値は戻さない（単調）
  - 知らせ（`run-progress`・`xy-progress`）は `StepProgress { id, attempt, fraction, step, steps }`。同じ値と 100ms 未満の間隔は間引く（1 に達したときは送る）。`attempt` は送ったときの試行の数（焼成は焼き上がり＋ひび割れ＋素焼き、試し焼きは焼けたマスの数）で、画面はいまの数と同じときだけ使う。プロンプトの id が分かる前に届いたものは取っておき、分かってから当てはめる
  - 画面の全体の進み具合 = （焼き上がりの枚数 ＋ 1 枚の進み具合）÷ 目標の枚数（試し焼きは（焼けたマス ＋ 今のマス）÷ マスの数）。WebSocket につながらないとき（http 以外・プロキシなど）は知らせを送らず、画面は枚数だけで進む。切れたら 2 秒あけてつなぎ直す

## img2img（`workflow::InitImage`・`runner::check_init_image`・`runner::upload_init_image`）

- もとの画像（この PC の PNG・JPEG・WebP）と強さ（denoise。0.05〜1）を `GenParams.init_image` で渡す。焼成の画面の「画像を選んで img2img にする」、窯出しの画像・作例の右クリックの「この画像で img2img」で入れる（動画は使えない）
- 焼き始める前に、ファイルがあるか・形式・ワークフローに VAE があるかを確かめる。焼成の最初に 1 回だけ ComfyUI の input フォルダ（`kiln\`）に上げる（名前は中身のハッシュ。試し焼きは全マスで 1 回）
- ワークフロー: `LoadImage` → `ImageScale`（焼く大きさへ。縦横比が違うときは真ん中で切る・lanczos）→ `VAEEncode` を 1 回目のサンプラーの潜在の入力にする。KSampler は denoise、KSamplerAdvanced は始めるステップで強さを表す。使わなくなった `EmptyLatentImage` は残す
- 焼く大きさ（画面）: もとの画像の縦横比で、ベースモデルのおすすめの画素数の 0.6〜1.5 倍ならそのまま（8 の倍数）、外れていればおすすめと同じくらいの画素数にする
- 焼いた画像に、もとの画像と強さを残す（DB v12）。「同じ設定で再生成」は同じ画像から焼く

## 拡散モデルだけのモデル（`kiln-core::parts`・`workflow::ModelParts`・`src-tauri::model_parts`）

Anima など、モデルのファイルに拡散モデルだけが入っていて（UNET 型）、テキストエンコーダー・VAE が別のファイルのもの。ComfyUI の `CheckpointLoaderSimple` は拡散モデルを読めるが、CLIP は None・VAE は空になり、`CLIPTextEncode` で「clip input is invalid: None」と失敗する。

- 見分け方（`parts::inspect`）: safetensors の見出し（先頭 8 バイトの長さ＋JSON。64MB まで）のキーの前置き。テキストエンコーダーは `cond_stage_model.`・`conditioner.embedders.`・`text_encoders.`・`text_encoder.`、VAE は `first_stage_model.`・`vae.`・`pretransform.model.`。`llm_adapter.` があれば Anima。ファイルがこの PC にない・safetensors でなければ見ない
- 種類（`parts::family_of`）: 見出しの Anima の印、付随情報のベースモデル「Anima」、`checkpoints\Anima\…` のフォルダのどれか。ファイル名に anima と入っているだけでは決めない
  - Anima: テキストエンコーダー `qwen_3_06b_base.safetensors`（CLIPLoader の type は stable_diffusion）、VAE `qwen_image_vae.safetensors`。どちらも Hugging Face の `circlestone-labs/Anima` の `split_files\…`（大きさと SHA-256 を持つ。非商用のライセンス）。手持ちから選ぶときは、同じファイル名（フォルダ・大文字小文字は問わない）を先に、なければ「qwen と 0.6b」「qwen と vae」を含む名前
- 焼成の画面（`model_parts` コマンド）: モデルを選ぶたびに調べ、足りなければモデルの下に「別に読み込むもの」を出す。ComfyUI の `/object_info/CLIPLoader`（clip_name・type）と `VAELoader` の一覧から選ぶ。Anima なら勧めるものを先に選び、手持ちになければ「Hugging Face から入れる」（`hf_download`。種類 TextEncoder → `models\text_encoders`、VAE → `models\vae`。ベースモデルのフォルダは作らない）。入れ終わったら一覧を読み直して当てはめる。種類が分からなければ type も選ぶ。選んだものはモデルごとにこの PC の WebView に覚える（`kiln.fire.parts`）。選ぶまで「火を入れる」を押せない
- ワークフロー（`workflow::insert_parts`）: `CLIPLoader`（`kiln_text_encoder`）・`VAELoader`（`kiln_vae`）を足し、チェックポイントの CLIP（出力 1）・VAE（出力 2）を使っていた入力をつなぎ替える。LoRA の CLIP もテキストエンコーダーから取る。テキストエンコーダーを別に読むときは Clip skip を掛けない（SD の CLIP の層の話のため）。img2img・高解像度化の潜在への変換も別の VAE で行う
- 焼き始める前（`runner::check_model_parts`）: モデルのファイルを見て、足りないものを選んでいなければ焼かずに知らせる（Anima なら入れるファイルの名前も）。試し焼きは、モデルを変えるマスでは、そのモデルに要るときだけ別に読み込むものを使う
- 種類は Civitai の付随情報の「TextEncoder」としても扱う（素材の一覧・Hugging Face の配置する種類）

## 窯出し（`src/screens/KilnOutScreen.tsx`・`out_items`・`kiln-core::similar`）

- タブ: 焼き上がり・ひび割れ・素焼き・作例・すべて（焼き上がりと作例）・傾向。作例も焼いた画像と同じく日ごとに区切り、タグ（作例はプロンプトのタグ。品質タグは除く）で絞る（`out_items`・`out_facets`）
- 一覧はレシピ帳の作例と同じ形（2026-11-18）: 日ごとに区切ったカード（画像と、モデル・大きさ・プロンプトの見出し。左上に判定〔ひび割れ・素焼き〕か「作例」、右上にアップスケール済み〔HD〕・★）。クリックで選ぶと、右の欄（一覧をスクロールしても見えたまま）に中身と操作が出る。Ctrl＋クリック・Shift＋クリック・Ctrl+A で複数選び、焼いた画像 2 枚なら並べて比べる（`ComparePanel`）、まとめて書き出す・ビュワーで見る。1〜5 のキーで★（0 で外す）。画像の大きさ（小・中・大）は覚える
- 焼いた画像は、ダブルクリック（Enter）で焼いた画像のビュワー（`OutViewer`）。画像を大きく出すだけの形（2026-11-18。前は MediaShelf にならって左に一覧・右に情報の欄・画像だけ〔F11〕があった。画像の中身は一覧の右の欄で見る）で、作例のビュワーと同じく、舞台・下の帯・キーは `viewerKit.tsx` を共通に使う。黒い舞台の左右に前後のボタン（`StageWithArrows`。最初・最後ではその側を出さない）、上に戻る・何枚目か・元の画像とアップスケール後の切り替え、下に位置のつまみ・前後の日（Ctrl+← →）・前後・スライドショー・拡大縮小・回すと、操作の帯（★・同じ設定で再生成・シードだけ変える・プロンプトをコピー・場所を開く・その他〔img2img・アップスケール・書き出す・LLM に見てもらう・判定を直す〕）。閉じると（戻る・Esc）、一覧で最後に見ていた画像を選ぶ。判定を直して一覧から外れたら、同じ位置の次の画像を出す
- アップスケールした画像の扱い: 右の欄とビュワーは、アップスケールした画像があればそちらを出し（大きさはその画像の大きさ）、元の画像に切り替えられる。「同じ設定で再生成」「シードだけ変える」は、焼き上がったらアップスケールもする（焼成の「焼き上がったらアップスケールする」を入れる）。アップスケール後を出しているときの img2img（「アップスケール後で img2img」）は、アップスケールした画像をもとの画像にし、強さ 0.35・その画像の大きさのまま焼く（`FirePreset.initImage.fullSize`。2048 × 2048 の画素数を超えるときは縦横比のまま縮める）。元の画像での img2img は、これまでどおり焼いたときの大きさで、焼き上がったらアップスケールもする
- 作例は、右の欄にレシピ帳と同じ中身（`RefDetail`）、ダブルクリックで作例のビュワー、右クリックで「この設定で焼く」「この画像で img2img」・お気に入り・プロンプトをコピー・元のページ・エクスプローラーで表示・削除
- 焼いた画像の「同じ設定の作例」（`refs_like_image`）: プロンプトのタグの重なり（品質タグ・BREAK は除く）を主に、モデル・LoRA（Civitai の版の id、ハッシュ、ファイル名。手持ちのモデルは付随情報 `.civitai.json` も見る）とシード・ステップ・CFG・サンプラー・大きさが同じかを見て、近い順に並べる

## ガイド（`src/screens/GuideScreen.tsx`・`src/lib/guide.ts`）

- サイドバーの下の段（設定の上）の「ガイド」で開く読み物。上手に焼くコツ（イラスト・実写）と、Kiln での進め方。節は進め方・イラスト・実写・設定の意味・うまくいかないとき
- 中身は `guide.ts` に書く（段落・箇条書き・コピーできるプロンプトの例・2 列の表。文中の `` `…` `` はタグ・語として等幅で出す）。品質タグ・ネガティブ・ベースモデルごとの既定の設定は kiln-core（`prompt.rs`・`autoset.rs`）と同じことを書く（変えたらガイドも直す）。数字は目安で、モデルのページの設定を優先するよう書く。例に実在の人や作品の名前を使わない
- 1 ページに節を並べ、左に目次（設定と同じ `TocPage.tsx` の `useTocScroll`・`TocNav`・`TocSectionBox`）。最後に見ていた節は、アプリを閉じるまで覚える

## サイトの画面（`src-tauri::browser`・`browser_overlay.js`）

- 開けるサイトは Civitai（設定の接続先）・Hugging Face・AIピクターズ・ちちぷい・PixAI・Tensor.Art・Moescape・pixiv（「AIイラスト」タグ）。一覧は `src/lib/site.ts` の `SITES`
- サイトごとに子の WebView（ラベル `site-<id>`）を 1 つ作り、画面の枠（`site_bounds`。CSS の px＝論理ピクセル）に重ねる。表示用データは本体と同じ `.ksanhub\Kiln\webview` なので、ログインは次回も残る。はじめは about:blank で作ってから移る（Kiln の画像の配信の CORS が about: の元を指すので、サイトのページから Kiln の画像は読めない）
- サイトの WebView には Kiln のコマンドを呼ぶ権限を渡さない（capabilities は `webviews: ["main"]`）。ページに重ねるボタンは `initialization_script` で入れ、閉じた Shadow DOM の層に描く。押されたことはページの中の列に積むだけで、Kiln が 400ms ごとに eval で取りに行く（`site_poll`。URL・題名・押されたもの・見えているサムネイルのキー）。Kiln からページへは、ボタンの状態（手持ち・OFF・DL 中と進み具合・保存済み・失敗）だけを渡す（`site_push`）
- ボタンの置き場所はサムネイルの右上。そこにサイト自身のボタン（同じカードの中の要素）があればその左へ、行に入らなければ下の行へよける。サイトのメニュー・重ねて開く画面・固定の帯の下（カードの外の要素）に隠れるときは出さない
- サイトのダウンロード（Civitai の `/api/download/models/<版>`、Hugging Face の `/<リポジトリ>/resolve/<枝>/<ファイル>` の重みのファイル）は、リンクを押したときと `on_download` の両方で止め、Kiln のダウンロードに回す（`site-download`）
- 新しい窓: ログインの窓（Google・Discord・GitHub・X・pixiv など `LOGIN_HOSTS`）と大きさを指定した窓は小さな窓で開き、ほかは同じ WebView で移る。http(s)・about 以外は開かない
- 右の欄（このページ・保存したもの・進み具合）、開いていたサイト・サイトごとの最後のページ・欄の幅と開閉は、画面側の localStorage（`kiln.site.*`）に覚える
- 右の欄の中身は開いたページごとに覚えて使い回す。読み込めなかったとき・投稿の画像が 0 枚のときは「もう一度読み込む」で、覚えた結果を捨てて取り直す
- 使われたモデル・LoRA の行（`CivitaiView` の `ResourceRow`・作例の `RefInfo`）には、版の作例を 4 枚まで 2×2 で並べる（`ModelThumbs`）。左の列を文字が要る幅（`auto`）にし、作例は残りの幅にだけ出す（CSS のコンテナークエリーで、1 列も入らなければ出さない）ので、行の高さは作例がないときと同じ

## 作例（`src-tauri::refs`、DB の `refs`）

- Civitai の画像を、プロンプト・ネガティブ・生成情報（`gen`）・ベースモデル・作者・元のページと一緒に保存する。同じ画像は 1 回だけ（`UNIQUE(source, source_id)`）
- 画像は作業フォルダの `images\refs\civitai\<投稿の id>\` に、元の大きさと一覧用の小さい版を置く。DB には画像フォルダからの場所を持つ。取るのは Civitai の画像の配信元（image.civitai.com）からだけ
- 投稿の画像（`CivitaiClient::post_images`。`/api/v1/images?postId=`）: Civitai はキーの持ち主によって見せる画像を変えるので、API キーがあれば、キーなしとキーありの両方で読み、画像の id で合わせる（片方が失敗したらもう片方を使い、両方とも失敗したら最初の失敗を出す）
- Civitai の GET は、429（回数の制限）と 502〜504（混み合い）を 2 回までやり直す（`Retry-After` の秒、なければ 2・4 秒。長くても 10 秒）。それでもだめなら「Civitai が混み合っています（503）」などと出す（`CivitaiError::Busy`）
- 投稿ごと保存するときは、投稿の画像・動画をすべて（生成情報のないものも）取る。サイトの画面の画像の「保存」は、既定でその画像の投稿をまるごと保存する（`wholePost`。右の欄の「この 1 枚だけ保存」で 1 枚だけ）。アカウントの保存したものは、まるごとにするかを選ぶ（既定はしない。数百枚が数千枚になることがあるため）
- 動画も保存する（元の動画と、一覧用に 1 コマを JPEG にした静止画。拡張子は Content-Type から、分からなければ URL の末尾、それでもなければ mp4。ファイルに書きながら取る）。一覧では「▶ 動画」の印を付け、ビュワーで再生する。img2img のもとの画像にはできない
- 保存した画像の投稿の情報（題名・説明・タグ・投稿者。DB の `ref_posts`）と、投稿者のアカウント（名前・アイコン。`ref_accounts`）も取って覚える（DB v11）。アイコンは `images\refs\civitai\users\<ユーザーの id>.<拡張子>` に置き、30 日たったら取り直す。取れなくても画像の保存は失敗にしない
- お気に入り（Kiln の中だけ。`refs.favorite_at`）: カードのハート・F・右クリック・右の欄で付け外しし、「お気に入りだけ」で絞る。保存し直してもお気に入りのまま
- 一覧はエクスプローラーと同じく、クリックで 1 枚、Ctrl＋クリックで足す・外す、Shift＋クリックで範囲、Ctrl+A ですべてを選び、Delete・右クリック・ボタンでまとめて削除する（`refs_delete_many`。画像のファイルも消す）。右の欄は一覧をスクロールしても見えたまま
- 右の欄の「使われたモデル」で手持ちにないモデル・LoRA はその場でダウンロードして配置でき、OFF のものは ON にできる（終わったら調べ直す）
- 保存は裏の仕事（同時に 2 つまで）で、1 枚ずつ進み具合を知らせ（`refs-save`）、途中で止められる。保存済みの画像は飛ばす
- レシピ帳の「作例」で一覧・検索・投稿ごとの絞り込み・削除（画像ファイルも消す）。焼成の画面に反映するときは、使われたモデルを手持ち（ON）・OFF・なしで調べてから（`refs_resolve`。まだ調べていなければ反映のときに調べる）、下の「Civitai の生成情報の写し方」のとおりに反映する（作例のタブとビュワーで同じ `src/lib/refs.ts` の `presetFromRef`）
- `refs_open_folder`: 作例の置き場（画像フォルダの `refs\civitai`。保存と同じ `refs_rel`）をエクスプローラーで開く。まだなければ空のフォルダを作って開く
- 作例のビュワー（`src/components/RefViewer.tsx`）: 作例を大きく出すだけの形（2026-11-18。前は MediaShelf のビューアにならって左に一覧・右に情報の欄・画像だけ〔F11〕があった。作例の中身は一覧の右の欄で見る）。黒い舞台の左右に前後のボタン、上に戻る・何枚目か・絞り込みの札と「すべての作例」、下に位置のつまみ・前後の投稿（Ctrl+← →）・前後・スライドショー・拡大縮小・回すと、操作の帯（お気に入り・焼成の画面に反映・プロンプトをコピー・元のページ・場所を開く・削除・その他〔作例のフォルダを開く・同じ投稿／投稿者／お気に入りだけにする・img2img・ネガティブと場所のコピー・回す〕）。どの画面からでも `openRefViewer()` で開き、App の `RefViewerHost` が窓いっぱいに重ねて描く（お知らせ・右クリックのメニュー・確認のダイアログより下）。並べる作例を渡されなければ `refs_list` で保存したものをすべて新しい順に読む。絞り込み（`scope`: 投稿・Civitai の画像の id）は「すべての作例」で外せ、絞った先が 1 枚もなければすべてを出す
  - 開くところ: 作例のタブ（ダブルクリック・Enter・右の欄の大きい画像・「ビュワーで見る」・右クリック。いまの一覧の並び・絞り込みのまま）、サイトの画面（保存済みの画像の「保存済み・見る」、投稿の「保存した作例を見る」、進み具合の終わった保存の「作例を見る」、使い方の「保存した作例を見る」）、焼成の画面の「作例から選ぶ」
  - サイトの画面は、ビュワーを開いている間はサイト（子の WebView。Kiln の画面の上に重なる）を隠す
  - キーは窓で受け（capture）、後ろの画面のキー操作（焼成の Ctrl+Enter など）に渡さない。右クリックのメニュー・確認のダイアログが開いている間はそちらに任せる。Tab はビュワーの中を回る
  - 拡大は 100〜400%（100% は舞台に合わせた大きさ）。回転は 90° ずつ。スライドショーの間隔（3・5・10 秒）は、この PC の WebView に覚える
  - キー: ← → ↑ ↓・Space・Backspace・PageUp/PageDown で前後、Home/End で最初と最後、Ctrl+← → で前後の投稿（焼いた画像は前後の日）、Ctrl+ホイール・Ctrl+＋/－ で拡大縮小、Ctrl+0 で合わせる、R で回す、S でスライドショー、Esc で閉じる。作例は F でお気に入り・Delete で削除、焼いた画像は 1〜5 で★（0 で外す）
  - 窓の幅が 600px 以下なら、前後・スライドショーを上の段に置く

## Civitai の生成情報の写し方（`kiln-core::civitai_page`・`src/lib/civitai.ts`）

画像の生成情報（`/api/v1/images` の `meta`）を、焼成の画面の設定にできるだけそのまま写す。

- プロンプト・ネガティブ・シード（「同じシードで焼く」のとき）・ステップ・CFG・サンプラーとスケジューラー（A1111 の名前は ComfyUI の名前に読み替える。表にない書き方は、区切り・大文字小文字を除いて ComfyUI のサンプラーの名前と照らす〔`ER SDE` → `er_sde`、`Res Multistep` → `res_multistep`〕。読み替えられなければ焼成の画面のまま）。保存してある作例も、DB から読むときに、前の版で読み替えられなかったサンプラーを読み替え直す（`ImageGen::remap_sampler`）
- ComfyUI で焼いた画像（meta の `comfy` にワークフロー）は、読み込みのノード（`ckpt_name`・`unet_name`・`lora_name`・LoRA Manager の `loras`・`vae_name`・`clip_name`）からモデル・LoRA・VAE を拾う（名前だけ。手持ちとはファイル名で照らし合わせる）。UNET 型のモデルなら「反映しないもの」に、焼成の画面の「別に読み込むもの」で選ぶよう出す。名前しか分からないモデルは、右の欄の「サイトで探す」で Civitai の検索を開ける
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
- 作例（`Sidecar.previews`・`CivitaiVersion.previews`。`civitai::version_previews`）: ダウンロード・照合のときに、版の画像（動画を除く）を 4 枚まで付随情報に覚える（1 枚目は前からの `preview_url`）。前からある付随情報で作例がないものは、素材の画面を開いたときに Civitai から取って書き足す（`materials_fill_previews`。API キーは使わない。ComfyUI の models・退避先の中のファイルだけ。1 回の起動で 1 つの版は 1 回だけ。混み合い・回数の制限で止める。6 件ずつ、0.25 秒あけて読む）
- 素材の画面の行（`.model-row`）の作例は、名前・情報の欄が要る幅（max-content）を先に取り、残りの幅に 4 枚まで出す。並べる段を決めるときは幅 0 として扱うので、ボタンが次の段へ押し出されず、行の高さは作例がないときと同じ
