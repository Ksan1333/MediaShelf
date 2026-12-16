# 生成エンジン（engine/ の kiln-engine.exe）を作り、lib\engine に置く（2026-12-16。Kiln の統合の段階 7）。この PC だけで行い、公開はしない。
# MediaShelf をビルドすると、ここにある exe がいっしょに入る（2026-12-16 ユーザー決定「エンジンをインストーラーに入れる」。前は別の zip で配る作りだった）。
# 例: .\tools\build-engine.ps1              … テストしてから作る
#     .\tools\build-engine.ps1 -SkipTests   … 作るだけ
# engine/ を変えたら動かす。変えたのに動かしていなければ、publish-local.ps1 と release.ps1 が止まる（lib\engine\source.txt で見分ける）。
# 注意: Windows PowerShell 5.1 で日本語を正しく読むため、このファイルは UTF-8（BOM 付き）で保存する。
param([switch] $SkipTests)
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$engine = Join-Path $root 'engine'
$target = Join-Path $root 'artifacts\engine-target'
$output = Join-Path $root 'lib\engine'

function Invoke-Cargo {
    # cargo は進み具合を stderr に書くので、Stop のままだと成功しても止まる。終了コードで判定する
    $saved = $ErrorActionPreference
    $ErrorActionPreference = 'Continue'
    Push-Location $engine
    try { & cargo.exe @args 2>&1 | ForEach-Object { "$_" } } finally { Pop-Location; $ErrorActionPreference = $saved }
    if ($LASTEXITCODE -ne 0) { throw "cargo $($args -join ' ') に失敗しました" }
}

$env:CARGO_TARGET_DIR = $target
# Visual C++ の再頒布可能パッケージが入っていない PC でも動くように、C のランタイムを exe に入れる
$env:RUSTFLAGS = '-C target-feature=+crt-static'
if (-not $SkipTests) { Invoke-Cargo test --workspace --locked --release }
Invoke-Cargo build --release --locked

New-Item -ItemType Directory -Force $output | Out-Null
Copy-Item (Join-Path $target 'release\kiln-engine.exe') $output -Force
node (Join-Path $PSScriptRoot 'engine-source.mjs') notices (Join-Path $output 'THIRD-PARTY-NOTICES.txt')
if ($LASTEXITCODE -ne 0) { throw '使っている部品のライセンスの一覧を作れませんでした' }
node (Join-Path $PSScriptRoot 'engine-source.mjs') stamp
if ($LASTEXITCODE -ne 0) { throw 'lib\engine\source.txt を書けませんでした' }
& (Join-Path $output 'kiln-engine.exe') version
Write-Output (Join-Path $output 'kiln-engine.exe')
