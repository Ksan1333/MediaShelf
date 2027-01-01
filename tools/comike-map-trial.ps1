# 公式の「サークルスペース地図」（PDF）を読む部分の試し（docs/design/features/event-route.md の段 1）。読めた数を出す。何も保存しない。
# 例: .\tools\comike-map-trial.ps1                  … C109 を読み、手元の配置図と比べる（4 枚。10 秒ほど）
#     .\tools\comike-map-trial.ps1 -Comiket C106,C107 … ほかの回
# 注意: Windows PowerShell 5.1 で日本語を正しく読むため、このファイルは UTF-8（BOM 付き）で保存する。
param([string[]] $Comiket = @('C109'))
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
dotnet build (Join-Path $root 'src\MediaShelf.App\MediaShelf.App.csproj') -c Release -nologo -v q
if ($LASTEXITCODE -ne 0) { throw 'build failed' }
$exe = Join-Path $root 'src\MediaShelf.App\bin\Release\net10.0-windows10.0.19041.0\MediaShelf.exe'
$arguments = @('--try-comike-maps') + ($Comiket -split ',') # powershell -File で呼ぶと、「C106,C107」が 1 つの文字で届く
$before = [Console]::OutputEncoding
[Console]::OutputEncoding = New-Object Text.UTF8Encoding $false
try { & $exe $arguments | ForEach-Object { Write-Host $_ } } finally { [Console]::OutputEncoding = $before }
exit $LASTEXITCODE
