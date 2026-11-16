# Kiln

ローカルで動く ComfyUI を「窯」に見立てた、画像生成AIの出力支援デスクトップアプリ。
プロンプト作成から焼成（生成）、品質チェック、整理、モデル調達までを1つにまとめる。

- 依頼文から本文を作り、品質タグとネガティブプロンプトはベースモデル別のルールで確実に補う
- 「焼き上がり」が目標枚数そろうまで自動で焼き続け、破綻した画像は除外する
  - 焼き上がり＝採用、ひび割れ＝破綻で棄却、素焼き＝指示不足で棄却
- GPU が熱くなりすぎたら自動で一時停止し、冷えたら再開する
- Civitai と Hugging Face からモデルを探して、ComfyUI の正しいフォルダへ自動で配置する

> 個人利用が前提。生成は ComfyUI に任せ、Kiln 自体は推論を行わない。外部通信は Civitai と Hugging Face のみ。

## 状況

| 段階 | 内容 | 状態 |
| --- | --- | --- |
| P0 技術検証 | ComfyUI で1枚焼いて取り込む | 実装済み |
| P1 MVP | 目標枚数モード、品質ゲート（技術チェック）、窯出し、窯の温度 | 実装済み |
|  | 設定、レシピ帳、テンプレート変数・ワイルドカード、LLM支援 | 実装済み |
|  | タグ判定（素焼きの判定）、窯出しからの再生成 | 実装済み（タグ判定には ComfyUI-WD14-Tagger が必要） |
| P2 調達と量産 | Civitai 連携（検索・ダウンロード・自動配置・照合）、LoRA | 実装済み |
|  | 試し焼き（X/Y 比較）、後処理（アップスケール・書き出し） | 実装済み |
| P3 品質向上 | 破綻判定（破綻タグ・学習する破綻スコア）、焼成前の設定チェック、再生成 | 実装済み |
|  | 傾向分析（★の高い画像の設定とタグ） | 実装済み |
|  | LLM の改善案・バリエーション、2枚の比較表示、自作ワークフローの読み込み | 実装済み |
| P4 拡張 | ComfyUI の起動・停止の管理、バックアップと復元、Vision LLM レビュー | 実装済み |
|  | 設定の自動選択、焼成キュー・予約焼成 | 実装済み |
|  | ディスク管理、窯出しのページ送り、ネガティブのプリセット、キャラクターシート | 実装済み |
| P5 導入と取り込み | ComfyUI・Ollama をアプリから入れる | 実装済み（実機では未確認） |
|  | Civitai から取り込む（Kiln のウィンドウで Civitai を開き、モデル・画像のページから、要るモデル・プロンプト・設定を反映） | 実装済み（実機では未確認） |

P0〜P4 は、2026-11-15 に実機（ComfyUI と NVIDIA の GPU）で試した。

作業の記録は [docs/devlog](docs/devlog) に、仕様の要点は [docs/spec.md](docs/spec.md) にある。

## 構成

```
crates/kiln-core/   中核ロジック（UIに依存しない。単体テストあり）
  workflow.rs       ComfyUI ワークフローのスロット検出と値の差し込み
  comfy.rs          ComfyUI との通信（投入・完了待ち・画像取得・中断）
  metadata.rs       PNG に埋め込まれた生成情報の読み取り
  prompt.rs         品質タグとネガティブの補完、推奨解像度
  gate.rs           品質ゲート（焼き上がり / ひび割れ / 素焼き）
  run.rs            目標枚数モードの進行管理
  thermal.rs        温度による一時停止・再開
  store.rs          保存（SQLite）
  settings.rs       アプリの設定
  template.rs       テンプレート変数とワイルドカード
  llm.rs            ローカル LLM（Ollama / OpenAI 互換）による本文づくり
  civitai.rs        Civitai の検索・照合・ダウンロード
  huggingface.rs    Hugging Face の検索・ファイルの一覧・ダウンロード
  download.rs       ダウンロードの共通部分（再開・SHA256 検証・中止）
  models.rs         ComfyUI のモデルフォルダ（配置先・手持ちの一覧・付随情報）
  crack.rs          ひび割れの判定材料（破綻タグ、タグから学習する破綻スコア）
  check.rs          焼成前の設定チェック
  autoset.rs        モデル・設定の自動選択
  disk.rs           ディスクの使い方の集計
  launch.rs         ComfyUI の起動コマンドの組み立てと出力の保持
  backup.rs         バックアップと復元
  export.rs         書き出し（リサイズ・形式変換・生成情報の保持／削除）とアップスケールの仕上げ
  xy.rs             試し焼き（X/Y 比較）の軸・値の読み取り・マスの展開
  trend.rs          傾向分析（★の高い画像に多い設定とタグ）
src-tauri/          デスクトップアプリ（Tauri 2）。画面から呼ぶコマンド
  runner.rs         目標枚数モードの実行ループと温度の見張り
  gpu.rs            NVIDIA GPU の温度・負荷（NVML）
  materials.rs      素材のダウンロード管理と API トークンの保存（OS の資格情報ストア）
  xyrun.rs          試し焼きの実行ループ
  postproc.rs       アップスケールと書き出し
  comfyproc.rs      Kiln から起動した ComfyUI のプロセス管理
  queue.rs          焼成キュー（予約焼成）の見張り役
  disk.rs           ディスク管理（使用量、棄却画像をごみ箱へ）
  doctor.rs         動作の確認（自己診断）
src/                画面（React + TypeScript）
docs/               仕様の要点、デザイン方針、devlog
```

## 入れ方

ふだんは KsanHub から入れる。手で入れるときは、GitHub の Releases からインストーラーを取る（リポジトリは非公開なので、GitHub にログインしたうえで）。

1. [Releases](https://github.com/Ksan1333/Kiln/releases) のいちばん新しい版から `Kiln_<版>_x64-setup.exe` をダウンロードする（`gh release download --repo Ksan1333/Kiln --pattern "*_x64-setup.exe"` でも取れる）
2. 実行する（自分のユーザーにだけ入る。管理者権限はいらない）
   - 署名していないため「Windows によって PC が保護されました」と出る。**詳細情報** → **実行** で進める
3. Kiln を開き、**設定** → **動作の確認** で足りないものを確かめる。結果は「結果をコピー」で貼り付けられる。ComfyUI と Ollama は、なければ設定から入れられる

おすすめの順番: ComfyUI のインストール先を設定（または「ComfyUI を入れる」）→ Kiln から ComfyUI を起動 → 素材の「Civitai から取り込む」でモデルと作例を取り込む → 目標 1 枚で焼成 → 窯出しで確認。

焼成の画面では、下の帯の **火を入れる**（Ctrl+Enter）で焼く。窯出しの画像・レシピ・手持ちの素材などは右クリックでメニューが出る。画像の詳細では 1〜5 のキーで★を付けられる。

## Civitai から取り込む

素材の画面の「Civitai から取り込む」で **Civitai を開く** を押すと、Civitai を Kiln のウィンドウで開く（ログインは次回も残る）。モデルか画像のページで右下の **Kiln に取り込む** を押すと、Kiln の画面に読み込む。URL を貼っても取り込める。

- 画像のページ: プロンプト・ネガティブ・大きさ・シード・ステップ・CFG・サンプラー（A1111 の名前は ComfyUI の名前に読み替える）と、使われたモデル・LoRA（強さつき）・Embedding を出す。手持ちにないものはその場でダウンロードして配置でき、**焼成の画面に反映** で設定をまとめて移す。レシピ帳にも保存できる
- モデルのページ: 版・トリガー語・手持ちかどうかを出し、ダウンロードや「この素材で焼く」ができる。プロンプトが公開されている作例を並べ、作例ごとに取り込める
- Civitai のウィンドウには Kiln を操作する権限を渡していない。「Kiln に取り込む」は見ているページの URL を Kiln に渡すだけで、取り込みの中身は Kiln が Civitai の公開 API から取る
- 作者が生成情報を公開していない画像は取り込めない

## exe で動かす

インストールせずに使うなら、自分でビルドした exe 単体を使う。前提ソフト（下の「動かし方」）を入れたうえで `npm install` → `npm run build:exe`。`target\release\kiln.exe` ができる（初回は 10 分ほど）。

exe は1ファイルで動く（画面も中に入っている）。設定と記録はアプリのデータフォルダ（`%USERPROFILE%\.ksanhub\Kiln`。自作アプリのデータをまとめる場所）に、画像は作業フォルダ（既定は同じ場所）に置く。前の場所（`%APPDATA%\com.ksan1333.kiln`）にデータがあれば、初めて開いたときにフォルダーごと移し、記録にある画像の場所も付け替える（使用中で移せなければ前の場所のまま使い、次に開いたときにまた試す）。表示用データ（WebView2）も `.ksanhub\Kiln\webview` に置き、前の `%LOCALAPPDATA%\com.ksan1333.kiln\EBWebView` にあれば同じように移す。

## 動かし方（Windows）

前提: Node.js 22 以上、Rust（stable）、[Tauri の前提ソフト](https://v2.tauri.app/start/prerequisites/)、起動済みの ComfyUI（`127.0.0.1:8188`。入っていなければ、設定の「接続」の「ComfyUI を入れる」で公式のポータブル版を `.ksanhub\Kiln\ComfyUI` に入れられる）。Ollama も、設定の「ローカル LLM」の「Ollama を入れる」で入れられる。本文づくりを使う場合は Ollama か LM Studio。タグ判定を使う場合は ComfyUI に [ComfyUI-WD14-Tagger](https://github.com/pythongosssss/ComfyUI-WD14-Tagger) を入れておく。

```powershell
npm install
npm run tauri dev
```

テスト:

```powershell
cargo test -p kiln-core
```
