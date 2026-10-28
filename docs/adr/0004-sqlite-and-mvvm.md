# ADR 0004: カタログ DB に Microsoft.Data.Sqlite、UI に CommunityToolkit.Mvvm を使う

- 状態: 採用（P1-1）
- 日付: 2026-10-28
- 関連: 仕様 v0.3 §5.15, §6, §8

## 確認した公式情報（2026-10-28 時点）

| ライブラリ | 版 | ライセンス | 出典 |
| --- | --- | --- | --- |
| Microsoft.Data.Sqlite | 10.0.14（2026-10-25） | MIT | https://www.nuget.org/packages/Microsoft.Data.Sqlite |
| └ SQLitePCLRaw.bundle_e_sqlite3（依存） | ≥ 2.1.13 | Apache-2.0 | https://github.com/ericsink/SQLitePCL.raw |
| └ SQLite 本体 | 同梱 | パブリックドメイン | https://www.sqlite.org/copyright.html |
| CommunityToolkit.Mvvm | 8.4.2（2026-03-25） | MIT | https://www.nuget.org/packages/CommunityToolkit.Mvvm |

## 決定

- DB は SQLite（WAL）。場所は `%LOCALAPPDATA%\MediaShelf\library.db`。
- スキーマは `PRAGMA user_version` で管理し、移行スクリプトは追記だけにする（既存の版は書き換えない）。既存 DB を移行する前に `library.db.v{旧版}.{UTC時刻}.bak` を作る。アプリより新しい版の DB は開かない。
- §6 の「軽量マッパー」は採用しない。SQL と読み出しは `MediaShelf.Data` に手で書く（依存を増やさず、20万件規模の一括書き込みで準備済みコマンドを使い回すため）。必要になったら別 ADR で検討する。
- 接続はプールしない。操作ごとに開閉し、UI スレッドからは呼ばない。
- UI は MVVM。CommunityToolkit.Mvvm のソース生成（`[ObservableProperty]` の partial プロパティ、`[RelayCommand]`）を使う。

## 結果

- 配布物に MIT（Microsoft.Data.Sqlite・CommunityToolkit.Mvvm）と Apache-2.0（SQLitePCLRaw）の表示を含める。
- 検索の全文索引（FTS5）は P1-4 で検討する。e_sqlite3 に FTS5 が含まれるかは、その時点で確認する。
