<!-- 共通ルール（消さない） -->
> **共通ルール：** 作業の前に、Ksan1333 の全プロジェクト共通のルール（非公開リポジトリ `Ksan1333/AgentRules` の `AGENTS.md`）を読み、それに従うこと。この PC では `%USERPROFILE%\Documents\Claude\AgentRules\AGENTS.md`、ない環境では `gh api repos/Ksan1333/AgentRules/contents/AGENTS.md -H "Accept: application/vnd.github.raw"` で読める。特に、GitHub Actions は使わない（ワークフローを作らない・動かさない。テストとビルドはこの PC で行う）。Release（`gh release create`）はユーザーが実行し、エージェントは実行しない。このファイルには、このプロジェクトだけの決まりを書く。

# engine/ — MediaShelf の生成エンジン

もとは Kiln（リポジトリ Ksan1333/Kiln の 2.6.2）。履歴ごと取り込み、窓と画面を外して、MediaShelf が子プロセスとして起動する実行ファイルにした。設計は `docs/design/kiln-integration/`。

- やり取りは名前付きパイプだけ（`src/pipe.rs`）。形を変えたら `PROTOCOL` を上げ、C# 側（`src/MediaShelf.Creating` の `EngineProtocol`）も同じにする
- kiln.db の表の形を変えるのはここだけ（`crates/kiln-core/src/store.rs` の `MIGRATIONS`）。C# は読み書きだけで、表は作らない。設定（`settings` の `app`）は丸ごと上書きしない
- ComfyUI の版は `comfyui.lock`、入れてよい拡張ノードは `nodes.allow.json`。上げる・足すときは、動くことと中身を確かめてから
- モデルは `.safetensors` と `.gguf` だけを取る
- 画面に出る文は統合後の呼び方にする（焼成 → 生成、窯出し → 生成結果 など。設計書の「呼び方」）。コードの名前（rokuro など）は前のまま
- テスト：`engine/` で `cargo test --workspace`。ComfyUI も GPU も要らない。`tests/pipe.rs` は実行ファイルを起動するが、データは一時フォルダーを使う
- 開発中に動かすときは、`KSANHUB_HOME` を一時フォルダーにして kiln.db の写しを使う（本物のデータを使わない）
- `docs/`・`CHANGELOG.md`・`README.md` は Kiln の頃の記録。新しい変更は MediaShelf の CHANGELOG に書く
