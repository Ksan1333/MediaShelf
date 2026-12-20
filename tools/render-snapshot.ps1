# アプリの画面をウィンドウ表示なしで PNG に書き出す（仕様 §7.3）。
# 例: .\tools\render-snapshot.ps1 docs\devlog\img\2026-10-28-p0-shell.png -Size 1280x800 -Scale 1.0 [-Demo]
# -Demo: 一時フォルダーに架空ライブラリを作って走査し、その一覧を描く（ユーザーの DB には触れない）
# -CardSize small|medium|large / -GroupBy none|kind|folder|auto / -List: 表示設定を指定して描く
# -Page 設定 / -Page フォルダー -Folder 40_voice: サイドバーの項目（とフォルダー画面の場所）を指定して描く
# -Sort size -Descending: 並べ替えを指定して描く（name|date|added|modified|size|kind）
# -Demo -Dialog rename|rename-error|delete|tags: 右クリックの名前の変更・削除・タグの編集で出る画面だけを描く（ファイルは変えない）
# -Favorites / -Tag 名前: お気に入りだけ・そのタグを含む作品に絞り込んで描く
# -Open タイトルの一部 [-OpenNext N]: その作品をアプリ内で開いた画面（ビューアは N 回ページを送る。動画・音声は N 秒の位置で一時停止し、動画は mpv が書き出したコマを *.frame.png に保存する）
# -Contents ファイル名の一部: -Open で開いた音声の作品の中身の画面を出し、そのファイルを選ぶ（'' なら選ばない）
# -Play: -Open の音声の作品はメニューが出るだけなので、「続きから再生」を押して再生する（-Contents がなければメニューを閉じる）
# -Info: -Open で開いたビューア・動画の右に情報の欄を出す（v0.67.0）
# -Tabs: 画面のタブを 3 つにした状態（2 つ目・3 つ目は「動画」「受信箱」。v0.71.0）
# -Page 新着の整理 -InGroup: 一覧の最初のグループ（フォルダーにまとめたカード）に入った状態（v0.80.0）
# -Dialog game-exe: ゲームの「起動の設定…」の画面（v0.37.0）
# -Dialog zip-extract: ZIP のゲームの「展開する…」の確認画面（v0.38.0。ファイルは変えない）
# -Dialog media: 設定の「メディア」の「変える…」の画面（v0.54.0）。-Dialog media-builtin: 基本メディア「画像」の「変える…」（v0.55.1）。-Dialog media-folders|media-grouping|media-video: その画面のフォルダー・作品のまとめ方・名前の形のタブ（v0.64.0。表示のタブは v0.65.0 でなくした）。-Dialog activities: 走査と AI のタグが同時に進んでいる状態欄（v0.54.0）
# -Page 設定 -SettingsTab メディア|受信箱|表示|タグ|削除|その他: 設定のその節までスクロールした状態（v0.65.0 はタブ。v1.0.2 から 1 ページ）
# -Page 整理 -DestinationSearch 言葉: 受信箱の「入れる先を探す」に言葉を入れた状態（v0.81.0）
# -Page 整理 -Preview: 受信箱の「大きく表示」（選んだ作品を右に大きく出す）。-Page 重複 -Preview: 重複を探している途中（v1.12.0）
# -Page 一括命名 -OneByOne: 一括命名の「1 件ずつ確認」
# -Multi: 架空ライブラリの 3 作品を選んだ状態（-Dialog tags / delete でまとめた編集・削除の画面）。-Dialog tag-merge|tag-rename-error: タグ画面の統合・名前の変更
# -Demo -Translate [-Page 設定 | -Page 一括命名]: 架空の外国語の題と翻訳の設定を入れた状態（v0.26.0）
# -Page 要確認 -Hover タイトルの一部 [-OpenNext N] -Size 416x420: 作品にマウスを乗せたときの小さいビューアだけ（v0.29.0）
# -Dialog ai-prompt: AI 生成画像の「AI 生成の情報」の画面（架空のプロンプト。v0.56.0）。-Page メディア別 -Ext 動画: 一覧をメディアで絞り込んだ状態（2026-11-13。前は拡張子）
# -GroupDisplay folders: グループの見せ方（v0.58.0）。folders で -Open にグループの名前を渡すと、そのグループに入った状態
# 注意: Windows PowerShell 5.1 で日本語を正しく読むため、このファイルは UTF-8（BOM 付き）で保存する。
param(
    [Parameter(Mandatory)] [string] $OutputPath,
    [string] $Size = '1280x800',
    [string] $Scale = '1.0',
    [string] $Configuration = 'Release',
    [switch] $Demo,
    [ValidateSet('small', 'medium', 'large')] [string] $CardSize = 'medium',
    [ValidateSet('none', 'kind', 'folder', 'auto', 'topfolder')] [string] $GroupBy = 'none',
    [ValidateSet('sections', 'folders')] [string] $GroupDisplay = 'sections',
    [switch] $List,
    [string] $Page,
    [string] $Folder,
    [ValidateSet('rename', 'rename-error', 'delete', 'tags', 'tag-merge', 'tag-rename-error', 'game-exe', 'zip-extract', 'practice', 'practice-done', 'practice-structure', 'practice-keep', 'plan-practice', 'plan-practice-stopped', 'plan-practice-done', 'open-practice', 'open-practice-video', 'open-practice-audio', 'open-practice-manga', 'open-practice-game', 'open-practice-done', 'grouping-practice', 'grouping-practice-top', 'grouping-practice-menu', 'grouping-practice-cards', 'mirror', 'backup-progress', 'media', 'media-builtin', 'media-folders', 'media-grouping', 'media-video', 'activities', 'ai-prompt')] [string] $Dialog,
    [ValidateSet('name', 'date', 'added', 'modified', 'size', 'kind')] [string] $Sort = 'name',
    [switch] $Descending,
    [switch] $Favorites,
    [string] $Tag,
    [switch] $Multi,
    [string] $Open,
    [int] $OpenNext = 0,
    [string] $Contents,
    [switch] $Play,
    [switch] $Info,
    [switch] $Tabs,
    [switch] $InGroup,
    [switch] $Preview,
    [switch] $OneByOne,
    [switch] $History,
    [switch] $Translate,
    [string] $Hover,
    [string] $Ext,
    [ValidateSet('', 'メディア', '新着の整理', '削除', '表示', 'タグ', 'その他')] [string] $SettingsTab = '',
    [string] $DestinationSearch = ''
)
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot

dotnet build (Join-Path $root 'src\MediaShelf.App\MediaShelf.App.csproj') -c $Configuration -nologo -v q
if ($LASTEXITCODE -ne 0) { throw 'build failed' }

$exe = Join-Path $root "src\MediaShelf.App\bin\$Configuration\net10.0-windows10.0.19041.0\MediaShelf.exe"
$out = [IO.Path]::GetFullPath([IO.Path]::Combine((Get-Location).Path, $OutputPath))
$arguments = @('--render-snapshot', "`"$out`"", '--size', $Size, '--scale', $Scale)
$arguments += @('--card-size', $CardSize, '--group-by', $GroupBy, '--group-display', $GroupDisplay)
if ($Demo) { $arguments += '--demo' }
if ($List) { $arguments += '--list' }
if ($Page) { $arguments += @('--page', $Page) }
if ($Folder) { $arguments += @('--folder', "`"$Folder`"") }
if ($Dialog) { $arguments += @('--dialog', $Dialog) }
$arguments += @('--sort', $Sort)
if ($Descending) { $arguments += '--desc' }
if ($Favorites) { $arguments += '--favorites' }
if ($Multi) { $arguments += '--multi' }
if ($Play) { $arguments += '--play' }
if ($Info) { $arguments += '--info' }
if ($Tabs) { $arguments += '--tabs' }
if ($InGroup) { $arguments += '--in-group' }
if ($Preview) { $arguments += '--preview' }
if ($OneByOne) { $arguments += '--one-by-one' }
if ($History) { $arguments += '--history' }
if ($Translate) { $arguments += '--translate' }
if ($Hover) { $arguments += @('--hover', "`"$Hover`"") }
if ($Ext) { $arguments += @('--ext', $Ext) }
if ($SettingsTab) { $arguments += @('--settings-tab', $SettingsTab) }
if ($DestinationSearch) { $arguments += @('--destination-search', $DestinationSearch) }
if ($Open) { $arguments += @('--open', "`"$Open`"") }
if ($OpenNext -gt 0) { $arguments += @('--open-next', $OpenNext) }
if ($Tag) { $arguments += @('--tag', "`"$Tag`"") }
if ($PSBoundParameters.ContainsKey('Contents')) { $arguments += @('--contents', "`"$Contents`"") }
$p = Start-Process -FilePath $exe -ArgumentList $arguments -Wait -PassThru -WindowStyle Hidden
if ($p.ExitCode -ne 0) { throw "render-snapshot failed (exit $($p.ExitCode))" }
Write-Output $out
