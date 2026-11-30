# MediaShelf

Windows 11（x64）向けのローカルメディア管理アプリ。音声作品・動画・マンガ（ZIP/CBZ/PDF）・ゲーム・画像を「作品＋関連ファイル」単位で一つの棚に集める。開発中（P0）。

## 必要なもの

- .NET SDK 10.0

## ビルド・テスト

```powershell
dotnet build MediaShelf.slnx -c Release
dotnet test  MediaShelf.slnx -c Release
```

### スマホから見る（MediaShelf.Remote）のテスト

`MediaShelf.Remote`（スマホ・ブラウザー向けの HTTP サーバーの中身）のテストは、NuGet なしで回せる小さな仕組みで書いてあり、`dotnet test` には入らない。push の前に別に回す（失敗があれば終了コード 1。ffmpeg があればサムネイル・低画質版も確かめる）。

```powershell
dotnet run -c Release --project tests/MediaShelf.Remote.Tests
```

架空の棚と公開フォルダーつきで本物のサーバーを立てるとき（画面を確かめる。1 行目に port・token を出す）：

```powershell
dotnet run -c Release --project tests/MediaShelf.Remote.Tests -- --serve 8770 $env:TEMP\msremote-dev
```

## 画面の書き出し（ウィンドウを表示しない）

```powershell
.\tools\render-snapshot.ps1 out\shell.png -Size 1280x800 -Scale 1.0
# または: MediaShelf.exe --render-snapshot out\shell.png --size 1280x800 --scale 1.0
```

既存ファイルは上書きしない（終了コード 1）。`-Demo`（`--demo`）を付けると、一時フォルダーに架空ライブラリを作って走査し、その一覧を描く（ユーザーのライブラリ DB には触れない）。

## データの場所

`%LOCALAPPDATA%\MediaShelf\library.db`（SQLite）。元のメディアファイルは変更しない。

## 構成

| プロジェクト | 役割 |
| --- | --- |
| `MediaShelf.Core` | ドメイン・パターン辞書 |
| `MediaShelf.Data` | DB |
| `MediaShelf.Scanning` | 走査・作品判定 |
| `MediaShelf.Playback` | 動画・音声（libmpv） |
| `MediaShelf.Reading` | ZIP/PDF/画像 |
| `MediaShelf.Games` | ゲーム起動 |
| `MediaShelf.Organizing` | 整理計画・ジャーナル・完全バックアップの比較と中身の照合 |
| `MediaShelf.Platform` | Windows API アダプター |
| `MediaShelf.App` | WPF |
| `MediaShelf.Tests` | xUnit |

設計判断は `docs/adr/`、変更履歴は `CHANGELOG.md`、開発ログは `docs/devlog/index.html`（HTML、雛形は `TEMPLATE.html`）。
