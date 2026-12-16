# 版数入りのインストーラーを作り、GitHub Release を公開する（CLAUDE.md「リリース完了条件」、ADR 0003）。
# 例: .\tools\release.ps1 -Version 0.1.0
# 前提:
#   - Directory.Build.props の <Version> が -Version と一致している
#   - CHANGELOG.md に "## [版] - 日付" の節がある
#   - docs/APP_SPECIFICATION.md の見出しが v版 になっている（仕様書は1つだけ）
#   - 作業ツリーがきれい（コミット済み）で、main ブランチにいる
# どこかで失敗したら、そこで止まる（テストが失敗したら公開しない）。
# 注意: Windows PowerShell 5.1 で日本語を正しく読むため、このファイルは UTF-8（BOM 付き）で保存する。
param(
    [Parameter(Mandatory)] [ValidatePattern('^\d+\.\d+\.\d+$')] [string] $Version
)
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
Set-Location $root
$tag = "v$Version"

function Step($text) { Write-Output "== $text" }
function Check($ok, $message) { if (-not $ok) { throw $message } }
# git は進捗を stderr に書くので、Stop のままだと成功しても止まる。終了コードで判定する
function Invoke-Git {
    $saved = $ErrorActionPreference
    $ErrorActionPreference = 'Continue'
    try { & git.exe @args 2>&1 | ForEach-Object { "$_" } } finally { $ErrorActionPreference = $saved }
    Check ($LASTEXITCODE -eq 0) "git $($args -join ' ') に失敗しました"
}

Step '前提の確認'
Check ((git branch --show-current) -eq 'main') 'main ブランチで実行してください'
Check (-not (git status --porcelain)) '作業ツリーに未コミットの変更があります'
$props = [xml](Get-Content (Join-Path $root 'Directory.Build.props') -Raw -Encoding UTF8)
Check ($props.Project.PropertyGroup.Version -eq $Version) "Directory.Build.props の Version が $Version ではありません"
$changelog = Get-Content (Join-Path $root 'CHANGELOG.md') -Raw -Encoding UTF8
$section = [regex]::Match($changelog, "(?ms)^## \[$([regex]::Escape($Version))\][^\n]*\n(.*?)(?=^## \[|\z)")
Check $section.Success "CHANGELOG.md に [$Version] の節がありません"
$specPath = Join-Path $root 'docs\APP_SPECIFICATION.md'
Check (Test-Path $specPath) 'docs\APP_SPECIFICATION.md がありません'
$specTitle = Get-Content $specPath -TotalCount 1 -Encoding UTF8
Check ($specTitle -match "v$([regex]::Escape($Version))(?!\d)") "docs\APP_SPECIFICATION.md の見出しが v$Version になっていません（$specTitle）"
Check (-not (git ls-remote --tags origin "refs/tags/$tag")) "タグ $tag は GitHub に既にあります（過去の版は消さない）"
# 途中で止まった回の、まだ push していないタグは HEAD を指していれば使い直す
$localTag = git tag --list $tag
if ($localTag) { Check ((git rev-parse "$tag^{commit}") -eq (git rev-parse HEAD)) "ローカルのタグ $tag が HEAD を指していません" }

Step 'テスト'
dotnet test MediaShelf.slnx -c Release -nologo
Check ($LASTEXITCODE -eq 0) 'テストが失敗しました。公開しません'

Step 'インストーラーの作成'
$publish = Join-Path $root "artifacts\publish\$Version"
$output = Join-Path $root "artifacts\release\$Version"
foreach ($dir in $publish, $output) { if (Test-Path $dir) { Remove-Item -Recurse -Force $dir } }
dotnet publish src\MediaShelf.App\MediaShelf.App.csproj -c Release -r win-x64 --self-contained false -o $publish -nologo
Check ($LASTEXITCODE -eq 0) 'publish に失敗しました'
dotnet tool restore
# 2026-11-30: スマホから見るサーバー（MediaShelf.exe --server）が ASP.NET Core を使うので、デスクトップに加えて ASP.NET Core のランタイムも入れてもらう
# 発行元（「インストールされているアプリ」の発行元）は Ksan1333（2026-12-01 ユーザー決定。exe の「会社」は MediaShelf.App.csproj）
dotnet vpk pack --packId MediaShelf --packVersion $Version --packDir $publish --mainExe MediaShelf.exe --runtime win-x64 --icon src\MediaShelf.App\Assets\MediaShelf.ico `
    --packTitle MediaShelf --packAuthors Ksan1333 --framework net10.0-x64-desktop,net10.0-x64-aspnetcore --outputDir $output
Check ($LASTEXITCODE -eq 0) 'vpk pack に失敗しました'
# Portable.zip は使わない（KsanHub は Setup.exe で入れ、更新は nupkg と releases.win.json で足りる）ので、容量を節約するため添付しない
Get-ChildItem $output -File -Filter '*-Portable.zip' | Remove-Item -Force
$assets = Get-ChildItem $output -File
Check ($assets | Where-Object Name -like '*Setup.exe') 'Setup.exe ができていません'
# 生成エンジンの zip（tools\build-engine.ps1 -Release $tag で作り、engine-package.json をコミットしてから）。この Release に添付すると決めたときだけ
$engine = Get-Content (Join-Path $root 'src\MediaShelf.Creating\engine-package.json') -Raw -Encoding UTF8 | ConvertFrom-Json
if ($engine.release -eq $tag) {
    $engineZip = Join-Path $root "artifacts\engine\$($engine.asset)"
    Check ((Test-Path $engineZip) -and (Get-FileHash $engineZip -Algorithm SHA256).Hash -eq $engine.sha256) "生成エンジンの zip が engine-package.json と合いません（$engineZip）"
    $assets = @($assets) + (Get-Item $engineZip)
}
$hashes = $assets | ForEach-Object { '{0}  {1}' -f (Get-FileHash $_.FullName -Algorithm SHA256).Hash.ToLowerInvariant(), $_.Name }

Step 'タグとプッシュ'
if (-not $localTag) { Invoke-Git tag -a $tag -m "MediaShelf $Version" }
Invoke-Git push origin main
Invoke-Git push origin $tag
Invoke-Git fetch origin
Check ((git rev-parse HEAD) -eq (git rev-parse origin/main)) 'ローカルの HEAD と origin/main が一致しません'

Step 'GitHub Release'
$notes = @"
## 変更内容
$($section.Groups[1].Value.Trim())

## 確認内容
- ``dotnet test -c Release`` 合格
- 確認の詳細と未確認の項目は docs/devlog を参照

## 既知の問題
- コード署名をしていないため、初回の実行で SmartScreen などの警告が出ることがあります
- 画面なしでは確かめられない項目（見た目・DPI・インストーラーの外観）は未確認です

## 成果物（SHA-256）
``````
$($hashes -join "`n")
``````
"@
$notesFile = Join-Path $output 'release-notes.md'
[IO.File]::WriteAllText($notesFile, $notes, (New-Object Text.UTF8Encoding $false))
gh release create $tag ($assets.FullName) --title "MediaShelf $Version" --notes-file $notesFile
Check ($LASTEXITCODE -eq 0) 'gh release create に失敗しました'

Step '公開後の確認'
$release = gh release view $tag --json tagName,isDraft,assets,url | ConvertFrom-Json
Check (-not $release.isDraft) 'Release が下書きのままです'
Check ($release.assets.Count -eq $assets.Count) "添付の数が合いません（$($release.assets.Count) / $($assets.Count)）"
Write-Output $release.url

Step '片付け'
# 作業用の publish と、前の版のインストーラー（Release に上がっているので手元には要らない）を消して、PC の容量を空ける
Remove-Item -Recurse -Force $publish -ErrorAction SilentlyContinue
Get-ChildItem (Join-Path $root 'artifacts\release') -Directory | Where-Object Name -ne $Version | Remove-Item -Recurse -Force -ErrorAction SilentlyContinue
