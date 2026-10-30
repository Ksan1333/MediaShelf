# アプリのアイコン（src/MediaShelf.App/Assets/AppLogo.xaml の図形）を .ico と確認用の PNG に書き出す（v0.27.0）。
# ウィンドウは表示しない（WPF の描画を画像に書き出すだけ）。図形を変えたら実行し直して、できた .ico をコミットする。
# 使い方: .\tools\make-icon.ps1 [-PreviewPath 確認用.png]
# 注意: Windows PowerShell 5.1 で日本語を正しく読むため、このファイルは UTF-8（BOM 付き）で保存する。
param([string] $PreviewPath)
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName PresentationCore, PresentationFramework, WindowsBase
$root = Split-Path -Parent $PSScriptRoot
$xaml = Join-Path $root 'src\MediaShelf.App\Assets\AppLogo.xaml'
$ico = Join-Path $root 'src\MediaShelf.App\Assets\MediaShelf.ico'

$dictionary = [Windows.Markup.XamlReader]::Parse([IO.File]::ReadAllText($xaml, [Text.Encoding]::UTF8))
$logo = $dictionary['AppLogo']

function Render([int] $size) {
    $visual = New-Object Windows.Media.DrawingVisual
    $context = $visual.RenderOpen()
    $context.DrawImage($logo, (New-Object Windows.Rect 0, 0, $size, $size))
    $context.Close()
    $bitmap = New-Object Windows.Media.Imaging.RenderTargetBitmap $size, $size, 96, 96, ([Windows.Media.PixelFormats]::Pbgra32)
    $bitmap.Render($visual)
    $encoder = New-Object Windows.Media.Imaging.PngBitmapEncoder
    $encoder.Frames.Add([Windows.Media.Imaging.BitmapFrame]::Create($bitmap))
    $stream = New-Object IO.MemoryStream
    $encoder.Save($stream)
    return ,$stream.ToArray()
}

# .ico: 見出し → 各サイズの目録 → PNG のまま並べる（Windows Vista 以降は PNG の項目を読める）
$sizes = 16, 20, 24, 32, 40, 48, 64, 96, 128, 256
$images = $sizes | ForEach-Object { ,(Render $_) }
$out = New-Object IO.MemoryStream
$writer = New-Object IO.BinaryWriter $out
$writer.Write([uint16]0); $writer.Write([uint16]1); $writer.Write([uint16]$sizes.Count)
$offset = 6 + 16 * $sizes.Count
for ($i = 0; $i -lt $sizes.Count; $i++) {
    $size = $sizes[$i]
    $writer.Write([byte]($size % 256)); $writer.Write([byte]($size % 256)) # 256 は 0 と書く
    $writer.Write([byte]0); $writer.Write([byte]0)
    $writer.Write([uint16]1); $writer.Write([uint16]32)
    $writer.Write([uint32]$images[$i].Length); $writer.Write([uint32]$offset)
    $offset += $images[$i].Length
}
foreach ($image in $images) { $writer.Write($image) }
$writer.Flush()
[IO.File]::WriteAllBytes($ico, $out.ToArray())
Write-Output $ico

if ($PreviewPath) {
    # 確認用: 大きさごとに暗い背景と明るい背景に並べる
    $preview = [IO.Path]::GetFullPath([IO.Path]::Combine((Get-Location).Path, $PreviewPath))
    $visual = New-Object Windows.Media.DrawingVisual
    $context = $visual.RenderOpen()
    $context.DrawRectangle((New-Object Windows.Media.SolidColorBrush ([Windows.Media.Color]::FromRgb(0x14, 0x12, 0x1C))), $null, (New-Object Windows.Rect 0, 0, 760, 300))
    $context.DrawRectangle((New-Object Windows.Media.SolidColorBrush ([Windows.Media.Color]::FromRgb(0xF3, 0xF3, 0xF3))), $null, (New-Object Windows.Rect 0, 300, 760, 300))
    $x = 20
    foreach ($size in 16, 24, 32, 48, 64, 128, 256) {
        foreach ($y in 20, 320) {
            $context.DrawImage($logo, (New-Object Windows.Rect $x, $y, $size, $size))
        }
        $x += $size + 20
    }
    $context.Close()
    $bitmap = New-Object Windows.Media.Imaging.RenderTargetBitmap 760, 600, 96, 96, ([Windows.Media.PixelFormats]::Pbgra32)
    $bitmap.Render($visual)
    $encoder = New-Object Windows.Media.Imaging.PngBitmapEncoder
    $encoder.Frames.Add([Windows.Media.Imaging.BitmapFrame]::Create($bitmap))
    $file = [IO.File]::Create($preview)
    $encoder.Save($file)
    $file.Close()
    Write-Output $preview
}
