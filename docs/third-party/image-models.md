# 画像モデルのライセンス（「作る」で入れるもの）

MediaShelf はモデルを配らない。利用者が押したときに、Hugging Face の公式の置き場所から直接入れる。ファイル名・大きさ・SHA-256 は `engine/crates/kiln-core/src/parts.rs`、使い方の値は `engine/docs/spec.md`。確かめた日は 2026-12-19。

| モデル | 置き場所 | ライセンス | 注意 |
| --- | --- | --- | --- |
| Z-Image Turbo（本体・テキストエンコーダー・VAE） | https://huggingface.co/Comfy-Org/z_image_turbo | Apache-2.0 | |
| Qwen-Image-2.1（通常・Turbo。本体・テキストエンコーダー・VAE） | https://huggingface.co/Comfy-Org/Qwen-Image-2.1 | qwen-research | **非商用（研究用）**。入れる所とガイドに書く |
| Anima（テキストエンコーダー・VAE） | https://huggingface.co/circlestone-labs/Anima | circlestone-labs-non-commercial-license | **非商用** |
