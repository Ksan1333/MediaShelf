# リポジトリの親フォルダー（app の 1 つ上）に、最新の MediaShelf.exe を 1 ファイルで置く（ユーザー指定 2026-10-29）。
# 例: .\tools\publish-local.ps1
# 起動中の MediaShelf.exe は上書きできないので、そのときは止めずに中止する（プロセスを勝手に終了しない）。
# 注意: Windows PowerShell 5.1 で日本語を正しく読むため、このファイルは UTF-8（BOM 付き）で保存する。
param(
    [string] $Destination
)
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
if (-not $Destination) { $Destination = Split-Path -Parent $root }

# 中間の置き場は毎回新しく作る（前回の置き場の exe が起動中でも止まらないように）
$staging = Join-Path $root "artifacts\local\$(Get-Date -Format yyyyMMdd-HHmmss)"
dotnet publish (Join-Path $root 'src\MediaShelf.App\MediaShelf.App.csproj') -c Release -r win-x64 --self-contained false `
    -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:DebugType=none -o $staging -nologo -v q
if ($LASTEXITCODE -ne 0) { throw 'publish failed' }

$target = Join-Path $Destination 'MediaShelf.exe'
$running = Get-Process MediaShelf -ErrorAction SilentlyContinue | Where-Object { $_.Path -eq $target }
if ($running) { throw "MediaShelf.exe を起動中のため置き換えられません（PID $($running.Id -join ', ')）。アプリを閉じてからやりなおしてください。" }
$ruffle = Join-Path $Destination 'ruffle\ruffle.exe'
if (Get-Process ruffle -ErrorAction SilentlyContinue | Where-Object { $_.Path -eq $ruffle }) { throw "ruffle.exe を起動中のため置き換えられません。Flash のゲームを閉じてからやりなおしてください。" }

Copy-Item (Join-Path $staging 'MediaShelf.exe') $target -Force
# 再生部品 libmpv（LGPL のため exe に含めず、差し替えられるように隣に置く。ADR 0001）と、第三者ソフトウェアの表示も exe の隣に置く
Copy-Item (Join-Path $staging 'libmpv-2.dll') (Join-Path $Destination 'libmpv-2.dll') -Force
Copy-Item (Join-Path $staging 'THIRD-PARTY-NOTICES.txt') (Join-Path $Destination 'THIRD-PARTY-NOTICES.txt') -Force
# Flash のゲームを起動する Ruffle（ADR 0005）
New-Item -ItemType Directory -Force (Join-Path $Destination 'ruffle') | Out-Null
Copy-Item (Join-Path $staging 'ruffle\*') (Join-Path $Destination 'ruffle') -Force
Remove-Item -Recurse -Force $staging
$version = (Get-Item $target).VersionInfo.ProductVersion
Write-Output "$target ($version)"
