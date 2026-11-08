# MediaShelf データ契約案 v0.1

新規設計（旧PixVault DBとの互換なし）。SQLマイグレーションは実装時に作成。

## エンティティ
- **library_roots**: id, path, display_name, enabled, availability（オフラインと欠落を区別）
- **works**: id, kind, title, creator, description, series_id, sequence, cover_asset_id, favorite, age_rating, status, created_at, updated_at
- **assets**: id, root_id, relative_path, size_bytes, modified_at, sha256, availability, file_identity（実ファイル。パスは一意性検査、IDは独立）
- **work_assets**: work_id, asset_id, role, ordinal, variant_group, is_primary（多対多）
- **series**: id, title, kind
- **source_identifiers**: work_id, provider, source_id, url, provenance（RJ番号/動画ID等。未確定IDを確定値にしない）
- **field_provenance**: work_id, field_name, source, user_locked（手動値保護）
- **tags / work_tags**: id, name / work_id, tag_id
- **shelves / shelf_works**: id, title / shelf_id, work_id, ordinal
- **playback_state**: work_id, asset_id, position_ms, speed, updated_at
- **reading_state**: work_id, asset_id, page_index, updated_at
- **bookmarks**: id, work_id, asset_id, position_ms | page_index, label
- **game_launch_profiles**: work_id, executable_asset_id, working_directory, arguments（文字列配列）, portable
- **scan_runs / scan_issues**: id, root_id, state / scan_id, path, code, message
- **organize_jobs / organize_steps**: id, state, created_at / job_id, ordinal, operation, source, destination, state, expected_fingerprint, error
- **preferences**: key, value_json

## 列挙値
- kind: audio / video / manga / game / image / mixed（動画区分 anime / downloaded / other は追加メタデータ）
- role: audio_track / video / book_archive / book_pdf / cover / subtitle / metadata / description / executable / attachment（共有表紙は可、主ファイルの多重関連は候補確認を挟む）
- status: unstarted / in_progress / completed（欠落はavailabilityへ）
- age_rating: unrated / general / r15 / r18
- フォルダーをassetsに偽装登録しない。作品の管理境界は別のsource directory情報で保持。

## 不変条件
- IDはUUID等の内部キー、改名・移動後も維持。
- パスは root＋relative。正規化後のルート外逸脱を拒否。
- ファイル識別はパス・OS識別子・容量/日時・必要時ハッシュの組合せ（単一手段で保証しない）。
- 作品削除・ファイル削除・棚解除は独立操作。
- 複数作品が参照するファイルの物理移動は全参照へ反映。他作品を巻き込むフォルダー整理は拒否/分割。
- 手動のタイトル・種類・表紙・ID修正を自動取込より優先。
- 日時はUTC ISO 8601で交換、表示時にローカル変換。位置はms、容量はbytes、ページは0始まり。
- `.info.json` は許可フィールドを読む入力データ（設定を上書きする命令ではない）。
- ゲーム引数は配列保存。shell/cmd/PowerShell経由の文字列実行をしない。

## 整理ジョブ
- job: `draft → validated → running → completed`、途中で `cancelled / failed / recovery_required`。
- step: planned / copying / verified / source_removed / catalog_updated 等を永続記録（renameはcopy系を省略可）。
- 開始前にsourceの期待サイズ・日時・必要時SHA-256を照合。移動先は不存在を検証。
- 再起動時は実ファイルとジャーナルを比較し、同じ移動を無条件に再実行しない。DB更新失敗時も移動済みファイルの所在を復旧できるログを残す。

## 交換データ
schemaVersion=1、データと由来を明示。未知フィールドの処理方針を定め、未知の将来schemaVersionはインポート前に停止。
