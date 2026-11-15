# Kiln 0.5.0

## 変更内容

### 追加

- ComfyUI をアプリから入れられるようにしました。設定の「接続」で ComfyUI のインストール先が空のとき、「ComfyUI を入れる」が出ます
  - 公式の配布元（Comfy-Org/ComfyUI の GitHub Releases）からポータブル版（`ComfyUI_windows_portable_nvidia.7z`、約 2GB）を、7-Zip 公式（ip7z/7zip）から展開に使う `7zr.exe` を取ります。どちらも配布元が示す SHA-256 と合ったものだけを使います
  - 入れる場所は `%USERPROFILE%\.ksanhub\Kiln\ComfyUI`（KsanHub でデータの場所を移していれば、その中の `Kiln\ComfyUI`）です。展開すると約 6GB になります。入れ終わると、インストール先が自動で入ります
  - その場所にすでにフォルダがあれば、取らずに「これを使う」だけを出します（中のモデルを消したり上書きしたりしません）
  - NVIDIA の GPU がない PC では、同じポータブル版を CPU で動かします（起動の追加の引数に `--cpu` を足します。とても遅くなります）
- Ollama をアプリから入れられるようにしました。設定の「ローカル LLM」で種類が Ollama のとき、この PC に Ollama が入っていなければ「Ollama を入れる」が出ます。公式の OllamaSetup.exe を取り、SHA-256 を確かめてから画面なしで入れます（ユーザー単位。管理者権限は要りません）

## 注意

- 取っている途中で「やめる」を押すと止まり、もう一度押すと続きから取ります
- ComfyUI の拡張（タグ判定に使う ComfyUI-WD14-Tagger など）とモデルは、これまでどおり別に入れます

## 確かめたこと

- cargo test --workspace・フロントのビルドと、インストーラーのビルドをこの PC で確かめました
- 画面の表示は、ブラウザーでアプリの画面を描いて確かめました。Ollama などを実際に取って入れるところは、実機では未確認です

## 添付

| ファイル | 大きさ | SHA-256 |
|---|---|---|
| `Kiln_0.5.0_x64-setup.exe` | 4,000,555 バイト | `45a89888e123d9e5a1dad3a44d0ded90be856b33c916467bf90047b1982a1f21` |

コード署名はしていません。GitHub Actions は使わず、この PC でビルドしました。

**Full Changelog**: https://github.com/Ksan1333/Kiln/compare/v0.4.1...v0.5.0
