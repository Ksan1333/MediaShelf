# ADR 0003: インストーラーに Velopack を使う

- 状態: 採用（2026-10-28 ユーザー決定）
- 日付: 2026-10-28
- 関連: 仕様 v0.3 §6, §7.4、CLAUDE.md「リリース完了条件」

## 背景

版数入りの Windows インストーラーを作り、GitHub Release に添付する。他の利用者にも配る（§3）。候補は Velopack / Inno Setup / MSIX（§6）。

## 候補（2026-10-28 時点）

| 候補 | 版 | ライセンス | 所見 |
| --- | --- | --- | --- |
| **Velopack** | 1.2.161（2026-09-29） | MIT | `vpk` 1 コマンドでインストーラーと更新パッケージを生成。`Setup.exe` は質問なしのワンクリックで、既定の配置は利用者ごとの `%LocalAppData%\{packId}`（`--installto` で変更可）。MSI は PerUser なら昇格不要。更新は静的ファイル置き場（GitHub Releases 等）から取得できる。.NET 用クライアントライブラリあり |
| Inno Setup | 7.1.0（2026-08-12） | 独自ライセンス（無償・商用含む利用可。サイトでは商用利用者にライセンス購入を「依頼」） | 実績が長く、ウィザードを細かく作れる。自動更新は自前実装が必要。.iss スクリプトの保守が増える |
| MSIX | OS 機能 | — | **インストール前に署名が必須**。信頼された証明書がないと、利用者が証明書を手動で入れる必要がある。コンテナー内ではファイル・レジストリの書き込みが仮想化される場合がある。任意のドライブを読み、任意の EXE（ゲーム）を起動するアプリには制約の確認が要る |

出典: https://www.nuget.org/packages/Velopack 、https://github.com/velopack/velopack 、https://docs.velopack.io/packaging/installer 、https://jrsoftware.org/isdl.php 、https://jrsoftware.org/files/is/license.txt 、https://learn.microsoft.com/en-us/windows/msix/overview

## 決定

- **Velopack** を採用する。版数入りの `MediaShelf-<版>-win-Setup.exe` と更新パッケージを生成し、Release に添付して SHA-256 を記載する。
- インストール先は利用者ごと（管理者権限不要）。アプリデータ（DB・設定・サムネイルキャッシュ）は `%LOCALAPPDATA%\MediaShelf\` 以下に、インストール先とは別に置く。アンインストールでライブラリ DB を消さない。
- 自動更新の確認はオフライン完結（§3）と衝突するため、**既定は無効**。利用者が手動で「更新を確認」したときだけ通信する（P6 で詳細を決める）。
- `vpk` の版は `dotnet tool` マニフェストで固定する（P6 で追加）。

## 結果

- コード署名証明書がないため、初回実行時に SmartScreen の警告が出る見込み（未確認。インストーラーの外観は画面なしでは確認できない）。
- インストール・更新・アンインストールの実機確認は P6 で、ユーザー確認項目として扱う。
- P0 ではパッケージを追加していない。
