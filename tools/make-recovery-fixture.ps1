# データの救出のテストで読む、小さな NTFS のディスクの複製（ntfs-live.zip）を作る（docs/design/data-recovery.md「テスト」）。
# 64 MB の VHD のファイルを新しく作り、その中だけを書式化して、ファイルを置いて外す。今あるディスクには触らない。
# 管理者の PowerShell で動かす（VHD をつなぐのに要る）。記録は artifacts\recovery-fixture.log。
# 例: .\tools\make-recovery-fixture.ps1
# 注意: Windows PowerShell 5.1 で日本語を正しく読むため、このファイルは UTF-8（BOM 付き）で保存する。
param(
    [string] $OutFile = (Join-Path (Split-Path -Parent $PSScriptRoot) 'tests\MediaShelf.Recovery.Tests\Fixtures\ntfs-live.zip')
)
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
New-Item -ItemType Directory -Force (Join-Path $root 'artifacts') | Out-Null
Start-Transcript -Path (Join-Path $root 'artifacts\recovery-fixture.log') -Force | Out-Null

$principal = New-Object Security.Principal.WindowsPrincipal ([Security.Principal.WindowsIdentity]::GetCurrent())
if (-not $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
    Stop-Transcript | Out-Null
    throw '管理者の PowerShell で動かしてください'
}

Add-Type -TypeDefinition @'
using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;

public static class RecoveryFixture
{
    // 64 バイトごとに番号が入るので、クラスターを 1 つ取り違えても中身が変わる
    public static byte[] Lines(string seed, int size)
    {
        var text = new StringBuilder(size + 64);
        for (int i = 0; text.Length < size; i++)
            text.Append((seed + " " + i.ToString("D8") + " ").PadRight(62, '.')).Append("\r\n");
        return Encoding.ASCII.GetBytes(text.ToString(0, size));
    }

    // 縮まないデータ（圧縮したファイルの中に、縮めずに置かれる部分を作る）
    public static byte[] Noise(int size)
    {
        var bytes = new byte[size];
        uint x = 2463534242;
        for (int i = 0; i < size; i++) { x ^= x << 13; x ^= x >> 17; x ^= x << 5; bytes[i] = (byte)(x >> 11); }
        return bytes;
    }

    // 番地がたくさんに分かれたファイル。圧縮したファイルは 64 KB ごとに区切って置かれるので、空きの並びによらず必ず分かれる
    // （1 つの区切りで番地が 2 つ。レコードに入りきらず、続きが別のレコードに置かれる）。path は圧縮の印を付けた空のファイル
    public static void WriteUnits(string path, byte[] content)
    {
        using (var stream = new FileStream(path, FileMode.Open, FileAccess.Write, FileShare.None, 1))
        {
            for (int at = 0; at < content.Length; at += 65536)
            {
                stream.Write(content, at, Math.Min(65536, content.Length - at));
                stream.Flush(true); // 縮めてから次を書く（縮める前の大きさの場所を取らせない）
            }
        }
    }

    // 種類・パス・大きさ・SHA-256・作成日時・更新日時（FILETIME）
    public static string Describe(string root)
    {
        var text = new StringBuilder();
        Walk(new DirectoryInfo(root), "", text);
        return text.ToString();
    }

    static void Walk(DirectoryInfo folder, string prefix, StringBuilder text)
    {
        foreach (var item in folder.GetFileSystemInfos())
        {
            if (prefix.Length == 0 && (item.Name == "System Volume Information" || item.Name == "$RECYCLE.BIN")) continue;
            var path = prefix + item.Name;
            var times = "\t" + item.CreationTimeUtc.ToFileTimeUtc() + "\t" + item.LastWriteTimeUtc.ToFileTimeUtc() + "\n";
            var inner = item as DirectoryInfo;
            if ((item.Attributes & FileAttributes.ReparsePoint) != 0) text.Append("L\t" + path + "\t0\t" + times);
            else if (inner != null) { text.Append("D\t" + path + "\t0\t" + times); Walk(inner, path + "\\", text); }
            else
            {
                using (var sha = SHA256.Create())
                using (var stream = File.OpenRead(item.FullName))
                    text.Append("F\t" + path + "\t" + stream.Length + "\t" + BitConverter.ToString(sha.ComputeHash(stream)).Replace("-", "").ToLowerInvariant() + times);
            }
        }
    }
}
'@

$work = Join-Path $env:TEMP ('mediashelf-fixture-' + [Guid]::NewGuid().ToString('N'))
$mount = Join-Path $work 'mnt'
$vhd = Join-Path $work 'disk.vhd'
New-Item -ItemType Directory -Force $mount | Out-Null

function Invoke-DiskPart([string[]] $lines) {
    $script = Join-Path $work 'diskpart.txt'
    Set-Content -Path $script -Value $lines -Encoding Default
    diskpart.exe /s $script | Write-Host
    if ($LASTEXITCODE -ne 0) { throw "diskpart が失敗しました（$LASTEXITCODE）" }
}

function Invoke-Tool([string] $name, [string[]] $arguments) {
    & $name @arguments | Write-Host
    if ($LASTEXITCODE -ne 0) { throw "$name が失敗しました（$LASTEXITCODE）" }
}

$attached = $false
try {
    # 選んでいるのは、今作った VHD だけ（つなげなければ diskpart はそこで止まり、あとの行は動かない）
    $attached = $true
    Invoke-DiskPart @(
        "create vdisk file=""$vhd"" maximum=64 type=fixed",
        "select vdisk file=""$vhd""",
        'attach vdisk',
        'create partition primary',
        'format fs=ntfs label=FIXTURE unit=4096 quick',
        "assign mount=""$mount""")

    # 先にごみを書いて消す（あとのファイルの一部は、前のごみが残った場所に書かれる）
    $filler = Join-Path $mount 'filler.bin'
    [IO.File]::WriteAllBytes($filler, [Text.Encoding]::ASCII.GetBytes('f' * 4MB))
    # 書き出すのは、今作ったボリュームだけ
    try { Get-Partition | Where-Object { $_.AccessPaths -contains ($mount + '\') } | Get-Volume | Write-VolumeCache } catch { Write-Host "書き出せませんでした: $_" }
    [IO.File]::Delete($filler)

    $split = Join-Path $mount 'ばらばら.bin'
    [IO.File]::WriteAllBytes($split, (New-Object byte[] 0))
    Invoke-Tool 'compact.exe' @('/c', '/i', '/q', $split)
    [RecoveryFixture]::WriteUnits($split, [RecoveryFixture]::Lines('split', 240 * 65536 + 777))
    $extents = @(fsutil.exe file queryextents $split).Count
    Write-Host "ばらばら.bin の番地の数: $extents"
    if ($extents -lt 400) { throw 'ばらばら.bin が細かく分かれていません' }

    $deep = Join-Path $mount 'フォルダー\中のフォルダー\もっと中'
    New-Item -ItemType Directory -Force $deep | Out-Null
    [IO.File]::WriteAllText((Join-Path $mount '小さい.txt'), "レコードの中に入る短い文です。`r`n")
    [IO.File]::WriteAllBytes((Join-Path $mount '空.dat'), (New-Object byte[] 0))
    [IO.File]::WriteAllBytes((Join-Path $deep '大きい.bin'), [RecoveryFixture]::Lines('large', 1000003))
    [IO.File]::WriteAllText((Join-Path $deep 'とても長い名前のファイル（8.3 の短い名前が別に付く）その 1.txt'), 'long name')

    $many = Join-Path $mount 'たくさん'
    New-Item -ItemType Directory -Force $many | Out-Null
    foreach ($i in 1..300) { [IO.File]::WriteAllText((Join-Path $many ('項目 {0:D3}.txt' -f $i)), "item $i") }

    # 内容を圧縮する（縮む・縮まない・途中で終わる）
    $packed = Join-Path $mount '圧縮.txt'
    $bytes = [RecoveryFixture]::Lines('packed', 131072) + [RecoveryFixture]::Noise(65536) + [RecoveryFixture]::Lines('tail', 40001)
    [IO.File]::WriteAllBytes($packed, [byte[]] $bytes)
    Invoke-Tool 'compact.exe' @('/c', '/i', '/q', $packed)

    # まばら（途中に場所のない部分）
    $sparse = Join-Path $mount 'まばら.bin'
    [IO.File]::WriteAllBytes($sparse, (New-Object byte[] 0))
    Invoke-Tool 'fsutil.exe' @('sparse', 'setflag', $sparse)
    $stream = [IO.File]::OpenWrite($sparse)
    $part = [RecoveryFixture]::Lines('sparse', 5000)
    $stream.Write($part, 0, $part.Length)
    $null = $stream.Seek(700000, 'Begin')
    $stream.Write($part, 0, $part.Length)
    $stream.SetLength(1000000)
    $stream.Close()

    # 大きさだけ決めて、後ろを書いていない
    $stream = [IO.File]::Create((Join-Path $mount '書きかけ.bin'))
    $stream.Write($part, 0, 1000)
    $stream.SetLength(100000)
    $stream.Close()

    # 別のストリーム・ハードリンク・ジャンクション
    [IO.File]::WriteAllText((Join-Path $mount 'ストリーム.txt'), 'main')
    Set-Content -LiteralPath (Join-Path $mount 'ストリーム.txt') -Stream 'Zone.Identifier' -Value '[ZoneTransfer]'
    New-Item -ItemType HardLink -Path (Join-Path $mount 'フォルダー\同じ中身.bin') -Target (Join-Path $deep '大きい.bin') | Out-Null
    New-Item -ItemType Junction -Path (Join-Path $mount 'リンク') -Target $many | Out-Null

    # 消したもの（生きているファイルとしては出ない）
    [IO.File]::WriteAllBytes((Join-Path $mount '消した.bin'), [RecoveryFixture]::Lines('deleted', 20000))
    [IO.File]::Delete((Join-Path $mount '消した.bin'))

    $when = [DateTime]::SpecifyKind([DateTime]'2015-03-04T05:06:07', 'Utc')
    [IO.File]::SetCreationTimeUtc((Join-Path $mount '小さい.txt'), $when)
    [IO.File]::SetLastWriteTimeUtc((Join-Path $mount '小さい.txt'), $when.AddDays(1))

    $expected = [RecoveryFixture]::Describe($mount)
    Invoke-DiskPart @("select vdisk file=""$vhd""", 'select partition 1', "remove mount=""$mount""", 'detach vdisk')
    $attached = $false

    # 固定の大きさの VHD は、生のバイト列のあとに 512 バイトの情報が付いたもの。終わりを切ると .img になる
    $all = [IO.File]::ReadAllBytes($vhd)
    if ([Text.Encoding]::ASCII.GetString($all, $all.Length - 512, 8) -ne 'conectix') { throw 'VHD の終わりの形が思っていたものと違います' }

    New-Item -ItemType Directory -Force (Split-Path -Parent $OutFile) | Out-Null
    Add-Type -AssemblyName System.IO.Compression
    $file = [IO.File]::Create($OutFile)
    $zip = New-Object IO.Compression.ZipArchive ($file, [IO.Compression.ZipArchiveMode]::Create)
    $entry = $zip.CreateEntry('disk.img', [IO.Compression.CompressionLevel]::Optimal).Open()
    $entry.Write($all, 0, $all.Length - 512)
    $entry.Close()
    $entry = $zip.CreateEntry('expected.tsv', [IO.Compression.CompressionLevel]::Optimal).Open()
    $utf8 = (New-Object Text.UTF8Encoding $false).GetBytes($expected)
    $entry.Write($utf8, 0, $utf8.Length)
    $entry.Close()
    $zip.Dispose()
    $file.Dispose()
    Write-Host ('できました: {0}（{1:N0} KB。元は {2:N0} KB）' -f $OutFile, ((Get-Item $OutFile).Length / 1KB), (($all.Length - 512) / 1KB))
}
catch {
    Write-Host "失敗: $_"
    Write-Host $_.ScriptStackTrace
    throw
}
finally {
    if ($attached -and (Test-Path $vhd)) {
        try { Invoke-DiskPart @("select vdisk file=""$vhd""", 'detach vdisk') } catch { Write-Host "外せませんでした: $_" }
    }
    # つないだ場所（mnt）が残っていたら、中をたどって消さない
    if (-not (Test-Path (Join-Path $mount '*'))) { Remove-Item -Recurse -Force $work -ErrorAction SilentlyContinue }
    Stop-Transcript | Out-Null
}
