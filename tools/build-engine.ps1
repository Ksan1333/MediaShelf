# 生成エンジン（engine/。kiln-engine.exe）の配布物を作る（2026-12-16。Kiln の統合の段階 7）。この PC だけで行い、公開はしない。
# 例: .\tools\build-engine.ps1                  … 手元で試す分（アプリの「手元のzipから入れる」で入れる）
#     .\tools\build-engine.ps1 -Release v3.2.0  … その Release に添付する分（アプリの「生成エンジンを追加する」がここから取る）
# できるもの:
#   artifacts\engine\MediaShelf-Engine-<エンジンの版>-x64.zip
#   src\MediaShelf.Creating\engine-package.json（版・名前・SHA-256・大きさ。MediaShelf に埋め込み、これと同じ zip だけを受け付ける。コミットする）
# このあとに作った MediaShelf だけが、この zip を受け付ける。エンジンを変えない Release では動かさない（前の Release の zip を取りに行く）。
# 注意: Windows PowerShell 5.1 で日本語を正しく読むため、このファイルは UTF-8（BOM 付き）で保存する。
param(
    [ValidatePattern('^(v\d+\.\d+\.\d+)?$')] [string] $Release = '',
    [switch] $SkipTests
)
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$engine = Join-Path $root 'engine'
$target = Join-Path $root 'artifacts\engine-target'
$output = Join-Path $root 'artifacts\engine'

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

$exe = Join-Path $target 'release\kiln-engine.exe'
$info = & $exe version | ConvertFrom-Json
$staging = Join-Path $output 'staging'
if (Test-Path $staging) { Remove-Item -Recurse -Force $staging }
New-Item -ItemType Directory -Force $staging | Out-Null
Copy-Item $exe $staging
$name = "MediaShelf-Engine-$($info.version)-x64.zip"
$zip = Join-Path $output $name
Compress-Archive -Path (Join-Path $staging '*') -DestinationPath $zip -Force
Remove-Item -Recurse -Force $staging

$package = [ordered]@{
    version = $info.version
    release = $Release
    asset   = $name
    sha256  = (Get-FileHash $zip -Algorithm SHA256).Hash.ToLowerInvariant()
    bytes   = (Get-Item $zip).Length
}
$json = ($package | ConvertTo-Json -Compress) + "`n"
[IO.File]::WriteAllText((Join-Path $root 'src\MediaShelf.Creating\engine-package.json'), $json, (New-Object Text.UTF8Encoding $false))
Write-Output $zip
Write-Output $json
