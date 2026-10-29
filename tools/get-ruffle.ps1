# Flash（SWF）のゲームの起動に使う Ruffle を取得して lib/ruffle/ に置く（ADR 0005）。
# 取得元はこのリポジトリの依存用 Release（公式の nightly は古いものが消えるため、そこに保管して固定している）。
# zip と ruffle.exe の SHA-256 を照合し、合わなければ置かない。exe はリポジトリにコミットしない（.gitignore の /lib/）。
# 例: .\tools\get-ruffle.ps1        （置いてある exe のハッシュが合えば何もしない）
# 前提: gh（GitHub CLI）でこのリポジトリにログインしていること（非公開リポジトリのため）。
# 版を上げるときは、下の値をまとめて変え、docs/adr/0005-flash-ruffle.md と THIRD-PARTY-NOTICES.txt も直す。
# 注意: Windows PowerShell 5.1 で日本語を正しく読むため、このファイルは UTF-8（BOM 付き）で保存する。
$ErrorActionPreference = 'Stop'
$Repo = 'Ksan1333/MediaShelf'
$Tag = 'deps/ruffle-nightly-2026-10-15'
$Asset = 'ruffle-nightly-2026_10_15-windows-x86_64.zip'
$ZipSha256 = 'b8f68cb639d65cda307ed450e48cffb2d73a06a18abfd3791813464bec6f5341'
$ExeSha256 = '45cc1be1d9d76d27ccd051ce5470c7d455573c0f74ee50eb5c664e5bc7d26c28'

$root = Split-Path -Parent $PSScriptRoot
$target = Join-Path $root 'lib\ruffle'
$exe = Join-Path $target 'ruffle.exe'

function Sha256($path) { (Get-FileHash $path -Algorithm SHA256).Hash.ToLowerInvariant() }

if ((Test-Path $exe) -and (Sha256 $exe) -eq $ExeSha256) {
    Write-Output "Ruffle は取得済みです: $exe"
    return
}

$work = Join-Path ([IO.Path]::GetTempPath()) "mediashelf-ruffle-$([guid]::NewGuid().ToString('N'))"
New-Item -ItemType Directory $work | Out-Null
try {
    gh release download $Tag -R $Repo -p $Asset -D $work
    if ($LASTEXITCODE -ne 0) { throw "取得に失敗しました（gh release download $Tag）" }
    $zip = Join-Path $work $Asset
    $actual = Sha256 $zip
    if ($actual -ne $ZipSha256) { throw "zip の SHA-256 が合いません（$actual）。置きません" }

    $extract = Join-Path $work 'x'
    Expand-Archive $zip $extract
    $actual = Sha256 (Join-Path $extract 'ruffle.exe')
    if ($actual -ne $ExeSha256) { throw "ruffle.exe の SHA-256 が合いません（$actual）。置きません" }

    if (Test-Path $target) { Remove-Item -Recurse -Force $target }
    New-Item -ItemType Directory -Force $target | Out-Null
    # setup.msi（インストーラー）は使わない
    foreach ($name in 'ruffle.exe', 'LICENSE.md') { Copy-Item (Join-Path $extract $name) $target }
    Write-Output "Ruffle を置きました: $exe"
}
finally {
    Remove-Item -Recurse -Force $work -ErrorAction SilentlyContinue
}