# 同人誌・CG 集を DLsite で探す決め方の試し（docs/design/features/doujin-info.md の段 1）。選んだメディアの本を 100 冊まで調べて、結果の表を出す。
# 例: .\tools\dlsite-books-trial.ps1                … 選べるメディアの名前と冊数を出す（DLsite には聞かない）
#     .\tools\dlsite-books-trial.ps1 -Media 同人誌  … 調べる（10 秒に 1 冊。100 冊で 17 分ほど）
# ライブラリには何も書かない。表には作品の名前が並ぶので、リポジトリの外（既定はダウンロード）に置く。MediaShelf は閉じておく。
# 注意: Windows PowerShell 5.1 で日本語を正しく読むため、このファイルは UTF-8（BOM 付き）で保存する。
param(
    [string[]] $Media = @(),
    [ValidateRange(1, 100)] [int] $Count = 100,
    [string] $OutputPath = (Join-Path $env:USERPROFILE 'Downloads\dlsite-books-trial.html')
)
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$out = [IO.Path]::GetFullPath([IO.Path]::Combine((Get-Location).Path, $OutputPath))
if ($out.StartsWith($root + '\', [StringComparison]::OrdinalIgnoreCase)) { throw '表には作品の名前が並ぶので、リポジトリの中には書き出せません。' }

dotnet build (Join-Path $root 'src\MediaShelf.App\MediaShelf.App.csproj') -c Release -nologo -v q
if ($LASTEXITCODE -ne 0) { throw 'build failed' }

$exe = Join-Path $root 'src\MediaShelf.App\bin\Release\net10.0-windows10.0.19041.0\MediaShelf.exe'
$arguments = @('--try-dlsite-books', $out, '--count', $Count)
foreach ($name in $Media) { $arguments += @('--media', $name) }
$before = [Console]::OutputEncoding
[Console]::OutputEncoding = New-Object Text.UTF8Encoding $false
try { & $exe $arguments | ForEach-Object { Write-Host $_ } } finally { [Console]::OutputEncoding = $before }
if ($Media.Count -gt 0 -and $LASTEXITCODE -eq 0) { Start-Process $out }
exit $LASTEXITCODE
