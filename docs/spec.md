# Kiln 仕様の要点

正本は claude.ai の仕様書ドキュメント「Kiln 仕様書（画像生成AI出力支援ソフト）」。ここには実装時に参照する要点だけを置く。

## 前提

- Windows 10/11、NVIDIA GPU（VRAM 8GB 以上、推奨 12〜16GB）
- 生成はローカルの ComfyUI（`127.0.0.1:8188`）に任せる。LLM は Ollama または LM Studio
- ComfyUI と Ollama は、なければ設定から入れられる（0.5.0）。ComfyUI は Comfy-Org/ComfyUI の Releases の `ComfyUI_windows_portable_nvidia.7z` と ip7z/7zip の `7zr.exe` を取り、`<KSANHUB_HOME か %USERPROFILE%\.ksanhub>\Kiln\ComfyUI` に展開する（すでにあれば触らない。NVIDIA の GPU がなければ `--cpu`）。Ollama は公式の `OllamaSetup.exe` を `/VERYSILENT` で入れる。どれも GitHub が示す SHA-256 と合ったものだけを使う（`comfy_setup.rs`・`tool_install.rs`）
- 外部通信は Civitai と Hugging Face のみ（画面の字体も外から読み込まない）。ComfyUI を LAN に公開しない
- Civitai のウィンドウ（ラベル `civitai`）には Kiln のコマンドを呼ぶ権限を渡さない。ページに足した「Kiln に取り込む」は、決まった偽の URL（`kiln-import.invalid`）へ移ろうとするだけで、それを `on_navigation` で止めて本体に URL を知らせる。取り込みの中身は Kiln が Civitai の公開 API から取る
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
| F7-5 | Civitai から取り込む（Kiln のウィンドウで Civitai を開き、モデル・画像のページから、要るモデル・プロンプト・設定を焼成の画面とレシピ帳に反映） | Should |
| F8 | 窯の温度（GPU 温度の監視と自動停止） | Must |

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

- ComfyUI が使える量 = GPU の空き（`vram_free`）＋ ComfyUI がすでに確保している量（`torch_vram_total`。読み込み済みのモデルを含む）。自分の分で待ち続けないよう、確保済みの分は使える側に数える
- これが設定の「焼き始めるのに要る量」（既定 6GB）に届かない間は、一時停止として 3 秒ごとに確かめ直す（温度の一時停止と同じ表示）。0 なら確かめない
- `/system_stats` から GPU の情報を取れないときは待たない
- 目標枚数モードと試し焼き（X/Y）で確かめる。アップスケールは確かめない
