# このパソコンに入っている MediaShelf（インストール版。%LOCALAPPDATA%\MediaShelf\current）を、今のソースで入れ替える。
# 版は上げず、Release もしない（2026-11-13 ユーザー指定「インストール版更新してというのは、このパソコンに入ってるインストール版を更新してということ」）。
# 前は Documents\Claude\MediaShelf.exe に 1 ファイルで置いていたが、「邪魔」と言われたのでやめた。
# 例: .\tools\publish-local.ps1
# MediaShelf を起動中（裏の書き戻しを含む）なら、止めずに中止する（プロセスを勝手に終了しない）。
# 注意: Windows PowerShell 5.1 で日本語を正しく読むため、このファイルは UTF-8（BOM 付き）で保存する。
param(
    [string] $InstallDir = (Join-Path $env:LOCALAPPDATA 'MediaShelf\current')
)
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
if (-not (Test-Path (Join-Path $InstallDir 'MediaShelf.exe'))) {
    throw "インストール版が見つかりません（$InstallDir）。KsanHub か Setup.exe で入れてからやりなおしてください。"
}

# いっしょに入れる生成エンジンが、今の engine/ から作ったものか
node (Join-Path $PSScriptRoot 'engine-source.mjs') check
if ($LASTEXITCODE -ne 0) { throw '生成エンジンが今のソースと合いません。先に tools\build-engine.ps1 を動かしてください' }

# 中間の置き場は毎回新しく作る
$staging = Join-Path $root "artifacts\local\$(Get-Date -Format yyyyMMdd-HHmmss)"
# Release（tools\release.ps1）と同じ形（単一ファイルにしない）で作る
dotnet publish (Join-Path $root 'src\MediaShelf.App\MediaShelf.App.csproj') -c Release -r win-x64 --self-contained false -o $staging -nologo -v q
if ($LASTEXITCODE -ne 0) { throw 'publish failed' }

# 2026-11-30: スマホから見るサーバー（MediaShelf.exe --server。タスクトレイに常駐）が動いていたら、終わってもらう（終了を頼むだけで、プロセスは終了させない）。
# サーバーは、このあと MediaShelf を開いたときに戻る（「Windows の起動時に起動」を入れているとき）
# 頼むのは今作った exe（入っている版がサーバーより前の版だと --server-quit を知らず、ふつうの MediaShelf が窓を出して -Wait が終わらない）
$serverQuit = Start-Process -FilePath (Join-Path $staging 'MediaShelf.exe') -ArgumentList '--server-quit' -Wait -PassThru -WindowStyle Hidden
if ($serverQuit.ExitCode -ne 0) { Write-Warning 'スマホから見るサーバーが 15 秒で終わりませんでした（トレイのアイコンから終了してください）' }

$installRoot = (Resolve-Path $InstallDir).Path.TrimEnd('\')
function Get-InstalledProcess {
    Get-Process MediaShelf, ruffle, kiln-engine -ErrorAction SilentlyContinue | Where-Object { $_.Path -and $_.Path.StartsWith($installRoot + '\', [StringComparison]::OrdinalIgnoreCase) }
}
# サーバーは終わる合図（Mutex）を出してから少しのあいだ残るので、10 秒まで消えるのを待つ
$until = (Get-Date).AddSeconds(10)
while (($running = Get-InstalledProcess) -and (Get-Date) -lt $until) { Start-Sleep -Milliseconds 500 }
if ($running) {
    Remove-Item -Recurse -Force $staging
    throw "MediaShelf を起動中のため入れ替えられません（PID $($running.Id -join ', ')。閉じたあとの書き戻しの途中のこともあります）。アプリを閉じてからやりなおしてください。"
}

# Velopack の版の記録（sq.version）はそのまま残す（KsanHub・自動更新は公開した版を見る）
Copy-Item (Join-Path $staging '*') $InstallDir -Recurse -Force
Remove-Item -Recurse -Force $staging
$version = (Get-Item (Join-Path $InstallDir 'MediaShelf.exe')).VersionInfo.ProductVersion
Write-Output "$InstallDir\MediaShelf.exe ($version)"
