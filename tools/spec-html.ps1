# 仕様書（目次の docs/APP_SPECIFICATION.md と、章ごとの docs/spec/*.md）を、ブラウザで読める 1 つの HTML にする。正は .md のまま（上書きしない）。
# 章の順番は目次の表の順（表にない docs/spec/*.md があれば止める）。
# 出力: docs/spec/index.html（仕様書は1つだけ。2026-11-16 までは版ごとの HTML と一覧を作っていた）。スタイルは開発ログと同じ devlog.css。
# 使う Markdown: 見出し（# ## ###）、箇条書き（- と 1.、字下げで入れ子）、表、`コード`、**太字**、[リンク](URL)。
# 使い方: tools/spec-html.ps1   （リリースのたびに実行する。HTML は .md から作り直す）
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
            if ($text -match '^(.*?)\s*\{#([\w-]+)\}$') { $text = $Matches[1]; $id = $Matches[2] }  # ファイルの頭（目次の表から飛ぶ先）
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

$specFile = Join-Path $docs 'APP_SPECIFICATION.md'
$index = [IO.File]::ReadAllText($specFile, $utf8)
$names = @([regex]::Matches($index, '\(spec/([\w-]+)\.md\)') | ForEach-Object { $_.Groups[1].Value })
$missing = @(Get-ChildItem $outDir -Filter *.md | Where-Object { $names -notcontains $_.BaseName })
if ($names.Count -eq 0 -or $missing.Count -gt 0) { throw "docs\APP_SPECIFICATION.md の表にない章があります: $($missing.Name -join ', ')" }
$lines = New-Object System.Collections.Generic.List[string]
$lines.AddRange([string[]](($index -replace '\(spec/([\w-]+)\.md\)', '(#f-$1)' -replace '\(history/', '(../history/') -split '\r?\n'))
foreach ($name in $names) {
    $chapter = [IO.File]::ReadAllLines((Join-Path $outDir "$name.md"), $utf8)
    $lines.Add('')
    $lines.Add(($chapter[0] -replace '^# ', '## ') + " {#f-$name}")
    # ファイルの頭の案内の行は要らない。章（##）は 1 段下げて、ファイルの題名の下に置く
    foreach ($line in ($chapter | Select-Object -Skip 1)) { if ($line -notmatch '^仕様書の一部（') { $lines.Add(($line -replace '^## ', '### ')) } }
}
$doc = Convert-Markdown $lines.ToArray()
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
  <nav class="crumbs"><a href="../devlog/index.html">開発ログ</a></nav>
  <h1>$(Escape $doc.Title)</h1>
  <p class="meta">元の文書: <code>docs/APP_SPECIFICATION.md</code> と <code>docs/spec/*.md</code>（この HTML は tools/spec-html.ps1 で作ったもの）。前の版の仕様書は、各版のタグの <code>docs/APP_SPECIFICATION_v&lt;版&gt;.md</code> にある。</p>
  <section><h2>目次</h2><nav class="toc"><ul>
$($doc.Toc)
  </ul></nav></section>
$($doc.Body)
</main>
</body>
</html>
"@
$outFile = Join-Path $outDir 'index.html'
[IO.File]::WriteAllText($outFile, $page, $utf8)
Write-Output "仕様書を HTML にしました: $outFile"
