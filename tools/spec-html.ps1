# 仕様書（docs/APP_SPECIFICATION_v*.md）をブラウザで読める HTML にする。正は .md のまま（上書きしない）。
# 出力: docs/spec/APP_SPECIFICATION_vX.Y.Z.html と docs/spec/index.html（新しい版が上）。スタイルは開発ログと同じ devlog.css。
# 使う Markdown: 見出し（# ## ###）、箇条書き（- と 1.、字下げで入れ子）、表、`コード`、**太字**、[リンク](URL)。
# 使い方: tools/spec-html.ps1   （リリースのたびに実行する。既存の HTML は .md から作り直す）
param(
    [string] $DocsDir = (Join-Path $PSScriptRoot '..\docs')
)
$ErrorActionPreference = 'Stop'
$docs = (Resolve-Path $DocsDir).Path
$outDir = Join-Path $docs 'spec'
New-Item -ItemType Directory -Force $outDir | Out-Null
$utf8 = New-Object System.Text.UTF8Encoding $false

function Escape([string] $text) { [System.Net.WebUtility]::HtmlEncode($text) }

# 行の中の書式。先にコードを取り出して、中の * や [ を書式にしない
function Inline([string] $text) {
    $codes = New-Object System.Collections.Generic.List[string]
    $text = [regex]::Replace($text, '`([^`]+)`', { param($m) $codes.Add($m.Groups[1].Value); "`u{E000}$($codes.Count - 1)`u{E001}" })
    $text = Escape $text
    $text = [regex]::Replace($text, '\*\*(.+?)\*\*', '<strong>$1</strong>')
    $text = [regex]::Replace($text, '\[([^\]]+)\]\(([^)\s]+)\)', '<a href="$2">$1</a>')
    $text = [regex]::Replace($text, '(?<!href=")(https?://[^\s<）、。]+)', '<a href="$1">$1</a>')
    [regex]::Replace($text, "`u{E000}(\d+)`u{E001}", { param($m) '<code>' + (Escape $codes[[int]$m.Groups[1].Value]) + '</code>' })
}

function Slug([string] $text, [int] $n) { 's' + $n }

function Convert-Markdown([string[]] $lines) {
    $html = New-Object System.Text.StringBuilder
    $toc = New-Object System.Collections.Generic.List[string]
    $title = ''
    $lists = New-Object System.Collections.Generic.List[object]  # @{ Indent; Tag }
    $paragraph = New-Object System.Collections.Generic.List[string]
    $section = 0
    $inSection = $false

    $closeParagraph = {
        if ($paragraph.Count -gt 0) {
            [void]$html.AppendLine('<p>' + (($paragraph | ForEach-Object { Inline $_ }) -join '<br>') + '</p>')
            $paragraph.Clear()
        }
    }
    $closeLists = {
        param([int] $toIndent)
        while ($lists.Count -gt 0 -and $lists[$lists.Count - 1].Indent -ge $toIndent) {
            [void]$html.AppendLine("</li></$($lists[$lists.Count - 1].Tag)>")
            $lists.RemoveAt($lists.Count - 1)
        }
    }

    for ($i = 0; $i -lt $lines.Count; $i++) {
        $line = $lines[$i]
        if ($line -match '^(#{1,4})\s+(.*)$') {
            & $closeParagraph; & $closeLists 0
            $level = $Matches[1].Length
            $text = $Matches[2]
            if ($level -eq 1) { $title = $text; continue }
            if ($level -eq 2) {
                if ($inSection) { [void]$html.AppendLine('</section>') }
                [void]$html.AppendLine('<section>')
                $inSection = $true
            }
            $section++
            $id = Slug $text $section
            if ($level -le 3) { $toc.Add("<li class=""l$level""><a href=""#$id"">$(Inline $text)</a></li>") }
            [void]$html.AppendLine("<h$level id=""$id"">$(Inline $text)</h$level>")
            continue
        }
        if ($line -match '^\s*\|') {
            & $closeParagraph; & $closeLists 0
            $rows = New-Object System.Collections.Generic.List[string]
            while ($i -lt $lines.Count -and $lines[$i] -match '^\s*\|') { $rows.Add($lines[$i]); $i++ }
            $i--
            [void]$html.AppendLine('<table>')
            $header = $true
            foreach ($row in $rows) {
                $cells = $row.Trim().Trim('|') -split '(?<!\\)\|' | ForEach-Object { $_.Trim() }
                if ($cells -join '' -match '^[\s:\-]+$') { $header = $false; continue }
                $tag = if ($header) { 'th' } else { 'td' }
                [void]$html.AppendLine('<tr>' + (($cells | ForEach-Object { "<$tag>$(Inline $_)</$tag>" }) -join '') + '</tr>')
            }
            [void]$html.AppendLine('</table>')
            continue
        }
        if ($line -match '^(\s*)([-*]|\d+\.)\s+(.*)$') {
            & $closeParagraph
            $indent = $Matches[1].Length
            $text = $Matches[3]
            $tag = if ($Matches[2] -match '^\d') { 'ol' } else { 'ul' }
            & $closeLists ($indent + 1)
            if ($lists.Count -gt 0 -and $lists[$lists.Count - 1].Indent -eq $indent) {
                [void]$html.Append('</li>')
            } else {
                [void]$html.AppendLine("<$tag>")
                $lists.Add(@{ Indent = $indent; Tag = $tag })
            }
            [void]$html.Append('<li>' + (Inline $text))
            continue
        }
        if ($line.Trim().Length -eq 0) { & $closeParagraph; continue }
        if ($line.Trim() -eq '---') { & $closeParagraph; & $closeLists 0; continue }
        if ($lists.Count -gt 0 -and $line -match '^\s+\S') {
            # 箇条書きの続きの行
            [void]$html.Append('<br>' + (Inline $line.Trim()))
            continue
        }
        & $closeLists 0
        $paragraph.Add($line.Trim())
    }
    & $closeParagraph; & $closeLists 0
    if ($inSection) { [void]$html.AppendLine('</section>') }
    return @{ Title = $title; Body = $html.ToString(); Toc = ($toc -join "`n") }
}

$specs = Get-ChildItem $docs -Filter 'APP_SPECIFICATION_v*.md' |
    ForEach-Object { [pscustomobject]@{ File = $_; Version = [version]($_.BaseName -replace '^APP_SPECIFICATION_v', '') } } |
    Sort-Object Version -Descending
$latest = $specs[0].Version

foreach ($spec in $specs) {
    $doc = Convert-Markdown ([IO.File]::ReadAllLines($spec.File.FullName, $utf8))
    $note = if ($spec.Version -eq $latest) { '最新の版' } else { "古い版（最新は <a href=""APP_SPECIFICATION_v$latest.html"">v$latest</a>）" }
    $page = @"
<!doctype html>
<html lang="ja">
<head>
<meta charset="utf-8">
<meta name="viewport" content="width=device-width, initial-scale=1">
<title>$(Escape $doc.Title)</title>
<link rel="stylesheet" href="../devlog/devlog.css">
<style>
  nav.toc ul { list-style: none; padding-left: 0; margin: 0; columns: 2; column-gap: 32px; font-size: 14px; }
  nav.toc li.l3 { padding-left: 1.2em; }
  @media (max-width: 720px) { nav.toc ul { columns: 1; } }
  section li > ul, section li > ol { margin-top: 2px; }
</style>
</head>
<body>
<main>
  <nav class="crumbs"><a href="index.html">仕様書の一覧</a> ・ <a href="../devlog/index.html">開発ログ</a></nav>
  <h1>$(Escape $doc.Title)</h1>
  <p class="meta">$note。元の文書: <code>docs/$($spec.File.Name)</code>（この HTML は tools/spec-html.ps1 で作ったもの）</p>
  <section><h2>目次</h2><nav class="toc"><ul>
$($doc.Toc)
  </ul></nav></section>
$($doc.Body)
</main>
</body>
</html>
"@
    [IO.File]::WriteAllText((Join-Path $outDir ($spec.File.BaseName + '.html')), $page, $utf8)
}

$items = ($specs | ForEach-Object {
    $first = ([IO.File]::ReadAllLines($_.File.FullName, $utf8) | Where-Object { $_ -match '^- 版:' } | Select-Object -First 1) -replace '^- 版:\s*', ''
    "    <li><a href=""$($_.File.BaseName).html"">v$($_.Version)</a> <span class=""date"">$(Inline $first)</span></li>"
}) -join "`n"
$index = @"
<!doctype html>
<html lang="ja">
<head>
<meta charset="utf-8">
<meta name="viewport" content="width=device-width, initial-scale=1">
<title>MediaShelf 仕様書</title>
<link rel="stylesheet" href="../devlog/devlog.css">
<style> ul.specs li { margin-bottom: 10px; } ul.specs .date { color: var(--muted); font-size: 14px; display: block; } </style>
</head>
<body>
<main>
  <nav class="crumbs"><a href="../devlog/index.html">開発ログ</a></nav>
  <h1>MediaShelf 仕様書</h1>
  <p class="meta">実装に合わせた仕様書（新しい版が上）。正は <code>docs/APP_SPECIFICATION_v*.md</code> で、この HTML はそこから作ったもの。</p>
  <section>
  <ul class="specs">
$items
  </ul>
  </section>
</main>
</body>
</html>
"@
[IO.File]::WriteAllText((Join-Path $outDir 'index.html'), $index, $utf8)
Write-Output "$($specs.Count) 版を HTML にしました: $outDir"
