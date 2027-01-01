# DLsite の試し（dlsite-books-trial.ps1）で 1 つに決まらなかった本が、hitomi.la で何冊見つかるかの試し（docs/design/features/doujin-info.md）。
# 例: .\tools\hitomi-books-trial.ps1  … 画面には数だけを出し、題名の並ぶ表はダウンロードに置く（0.5 秒に 1 回。80 冊で 10 分ほど）
# 読むのは DLsite の試しの表だけで、ライブラリは開かない。題名は hitomi.la へ送らず、題名の索引の要る所だけを読む。絵は取らない。
# 注意: Windows PowerShell 5.1 で日本語を正しく読むため、このファイルは UTF-8（BOM 付き）で保存する。
param(
    [string] $TablePath = (Join-Path $env:USERPROFILE 'Downloads\dlsite-books-trial.html'),
    [string] $OutputPath = (Join-Path $env:USERPROFILE 'Downloads\hitomi-books-trial.html')
)
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$out = [IO.Path]::GetFullPath([IO.Path]::Combine((Get-Location).Path, $OutputPath))
if ($out.StartsWith($root + '\', [StringComparison]::OrdinalIgnoreCase)) { throw '表には作品の名前が並ぶので、リポジトリの中には書き出せません。' }

dotnet build (Join-Path $root 'src\MediaShelf.App\MediaShelf.App.csproj') -c Release -nologo -v q
if ($LASTEXITCODE -ne 0) { throw 'build failed' }

$exe = Join-Path $root 'src\MediaShelf.App\bin\Release\net10.0-windows10.0.19041.0\MediaShelf.exe'
$before = [Console]::OutputEncoding
[Console]::OutputEncoding = New-Object Text.UTF8Encoding $false
try { & $exe --try-hitomi-books $TablePath $out | ForEach-Object { Write-Host $_ } } finally { [Console]::OutputEncoding = $before }
exit $LASTEXITCODE
