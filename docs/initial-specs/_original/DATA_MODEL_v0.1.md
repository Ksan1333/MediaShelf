# MediaShelf データ契約案 v0.1

この文書は新規設計。既存PixVaultのDB互換契約ではない。具体的なSQLマイグレーションは実装時に作成する。

## エンティティ

| エンティティ | 主なフィールド | 意味 |
| --- | --- | --- |
| library_roots | id, path, display_name, enabled, availability | 登録ルート。オフラインと欠落を区別 |
| works | id, kind, title, creator, description, series_id, sequence, cover_asset_id, favorite, age_rating, status, created_at, updated_at | ユーザーが棚で見る作品 |
| assets | id, root_id, relative_path, size_bytes, modified_at, sha256, availability, file_identity | 実ファイル。パスは一意性検査しIDは独立 |
| work_assets | work_id, asset_id, role, ordinal, variant_group, is_primary | 作品とファイルの多対多関連 |
| series | id, title, kind | アニメシリーズ、マンガシリーズ等 |
| source_identifiers | work_id, provider, source_id, url, provenance | RJ番号/動画ID等。未確定IDを確定値にしない |
| field_provenance | work_id, field_name, source, user_locked | 手動値を再走査で消さないための由来 |
| tags / work_tags | id, name / work_id, tag_id | 共通タグ |
| shelves / shelf_works | id, title / shelf_id, work_id, ordinal | 仮想棚 |
| playback_state | work_id, asset_id, position_ms, speed, updated_at | 音声/動画の位置。ms単位 |
| reading_state | work_id, asset_id, page_index, updated_at | 0始まりのページ位置 |
| bookmarks | id, work_id, asset_id, position_msまたはpage_index, label | 音声・動画・本のしおり |
| game_launch_profiles | work_id, executable_asset_id, working_directory, arguments, portable | 起動設定。argumentsは文字列配列 |
| scan_runs / scan_issues | id, root_id, state / scan_id, path, code, message | 取り込みと問題の追跡 |
| organize_jobs / organize_steps | id, state, created_at / job_id, ordinal, operation, source, destination, state, expected_fingerprint, error | 物理整理ジャーナル |
| preferences | key, value_json | ユーザー設定 |

`kind`: audio / video / manga / game / image / mixed。動画の区分はanime / downloaded / otherを追加メタデータで保持する。フォルダーをassetsに偽のファイルとして登録せず、作品の管理境界は別のsource directory情報で保持する。

`role`: audio_track / video / book_archive / book_pdf / cover / subtitle / metadata / description / executable / attachment。共有する表紙等を許容するが、主ファイルの多重関連は候補確認を挟む。

`status`: unstarted / in_progress / completed。欠落状態はここへ混ぜずavailabilityに保存する。年齢区分はunrated / general / r15 / r18。

## 不変条件

- IDはUUID等の内部キーで、改名・移動後も維持する。
- パスはroot＋relativeを基本にし、正規化後のルート外逸脱を拒否する。
- ファイル識別はパス、OSの識別子、容量/日時、必要時ハッシュを使う。どれか一つで全ケースを保証しない。
- 作品の削除、ファイルの削除、棚からの解除は独立した操作。
- 同じファイルを複数作品が参照する場合、物理移動は全参照へ反映する。フォルダー整理が他作品を巻き込む場合は計画を拒否/分割する。
- 手動のタイトル・種類・表紙・ID修正を自動取り込みより優先する。
- 全日時はUTC ISO 8601で交換し、画面ではローカル時間に変換する。
- 再生位置はms、容量はbytes、ページは0始まり。表示時に単位変換する。
- `.info.json` は許可フィールドを読む入力データであり、任意設定を上書きする命令ではない。
- ゲーム引数は配列として保存し、shell/cmd/PowerShell経由の文字列実行をしない。

## 整理ジョブの状態

`draft → validated → running → completed`。中途で `cancelled / failed / recovery_required` へ遷移できる。各stepに planned / copying / verified / source_removed / catalog_updated等の永続状態を記録する。renameでは不要なcopy状態を経由しなくてよい。

開始前にsourceの期待サイズ・日時・必要時SHA-256を照合する。途中再起動では実ファイルとジャーナルを比較し、同じ移動を無条件に再実行しない。移動先は存在しないことを検証する。DB更新失敗時にも移動済みファイルの所在が復旧できるログを残す。

## 交換データ

`examples/catalog.sample.json` は概念モデルの架空サンプルであり、実装用の最終JSON Schemaではない。schemaVersion=1、データと由来を明示する。未知フィールドは処理方針を定め、未知の将来schemaVersionはインポート前に停止する。

`examples/organize-plan.sample.json` は実行前の計画例。サンプルのパスを開いたり、移動したり、ゲームを起動したりしない。サンプルのサイズは架空であり、実ファイルへの検証用指紋には使用できない。
