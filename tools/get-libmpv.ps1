# 動画・音声の再生に使う libmpv（LGPL ビルド）を取得して lib/libmpv/ に置く（ADR 0001、入手元 A）。
# 取得元はこのリポジトリの依存用 Release（公式 git-release の添付は毎日差し替わるため、そこに保管して固定している）。
# zip と DLL の SHA-256 を照合し、合わなければ置かない。DLL はリポジトリにコミットしない（.gitignore）。
# 例: .\tools\get-libmpv.ps1        （置いてある DLL のハッシュが合えば何もしない）
# 前提: gh（GitHub CLI）でこのリポジトリにログインしていること（非公開リポジトリのため）。
# 版を上げるときは、再生系のテストを通してから下の値をまとめて変え、docs/third-party/libmpv.md と THIRD-PARTY-NOTICES.txt も直す。
# 注意: Windows PowerShell 5.1 で日本語を正しく読むため、このファイルは UTF-8（BOM 付き）で保存する。
$ErrorActionPreference = 'Stop'
$Repo = 'Ksan1333/MediaShelf'
$Tag = 'deps/libmpv-gdc4b285c9'
$Asset = 'libmpv-v0.41.0-dev-gdc4b285c9-40753318951-x86_64-w64-mingw32-lgpl.zip'
$ZipSha256 = '6e1fd3fa52be457058a8088a531c434e4354f5a203201f81567010d894a9e13d'
$DllSha256 = '21c6366f4ba77da78411115e85a1815bcb00a2352fbe06a7020690dd47c182cf'

$root = Split-Path -Parent $PSScriptRoot
$target = Join-Path $root 'lib\libmpv'
$dll = Join-Path $target 'libmpv-2.dll'

function Sha256($path) { (Get-FileHash $path -Algorithm SHA256).Hash.ToLowerInvariant() }

if ((Test-Path $dll) -and (Sha256 $dll) -eq $DllSha256) {
    Write-Output "libmpv は取得済みです: $dll"
    return
}

$work = Join-Path ([IO.Path]::GetTempPath()) "mediashelf-libmpv-$([guid]::NewGuid().ToString('N'))"
New-Item -ItemType Directory $work | Out-Null
try {
    gh release download $Tag -R $Repo -p $Asset -D $work
    if ($LASTEXITCODE -ne 0) { throw "取得に失敗しました（gh release download $Tag）" }
    $zip = Join-Path $work $Asset
    $actual = Sha256 $zip
    if ($actual -ne $ZipSha256) { throw "zip の SHA-256 が合いません（$actual）。置きません" }

    $extract = Join-Path $work 'x'
    Expand-Archive $zip $extract
    $actual = Sha256 (Join-Path $extract 'libmpv-2.dll')
    if ($actual -ne $DllSha256) { throw "libmpv-2.dll の SHA-256 が合いません（$actual）。置きません" }

    if (Test-Path $target) { Remove-Item -Recurse -Force $target }
    New-Item -ItemType Directory -Force $target | Out-Null
    foreach ($name in 'libmpv-2.dll', 'LICENSE.LGPL') { Copy-Item (Join-Path $extract $name) $target }
    Copy-Item -Recurse (Join-Path $extract 'include') $target
    Write-Output "libmpv を置きました: $dll"
}
finally {
    Remove-Item -Recurse -Force $work -ErrorAction SilentlyContinue
}
