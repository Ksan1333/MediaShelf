using System.IO;
using System.IO.Compression;
using MediaShelf.Core.Model;
using MediaShelf.Reading;
using SkiaSharp;

namespace MediaShelf.App.Services;

/// <summary>
/// ファイルの見張りで、初めて読むファイルが開けるかを試す（画像は描き、書庫は中身を最後まで読み、PDF は開く）。ファイルは変えない。
/// 分からない形式・パスワード付きは、問題にしない。
/// </summary>
public static class FileOpenCheck
{
    /// <summary>これより大きい画像は、描かずに見出しだけを見る（メモリーを使いすぎない）。</summary>
    private const long MaxPixels = 100_000_000;

    private static readonly HashSet<string> SkiaFormats = new(StringComparer.OrdinalIgnoreCase) { ".jpg", ".jpeg", ".png", ".webp", ".gif", ".bmp" };
    private static readonly HashSet<string> Mp4Formats = new(StringComparer.OrdinalIgnoreCase) { ".mp4", ".m4v", ".mov", ".m4a" };
    private static readonly uint[] CrcTable = MakeCrcTable();

    /// <summary>開けない理由（null は開けた・分からない）。</summary>
    public static string? Problem(string path, CancellationToken cancellationToken = default)
    {
        try
        {
            return FileClassifier.Classify(path) switch
            {
                FileCategory.Image when SkiaFormats.Contains(Path.GetExtension(path)) => ImageProblem(path),
                FileCategory.Archive => ArchiveProblem(path, cancellationToken),
                FileCategory.Pdf => PdfProblem(path),
                FileCategory.Video or FileCategory.Audio => MediaProblem(path),
                _ => null,
            };
        }
        catch (FileNotFoundException)
        {
            return null;
        }
        catch (IOException ex) when ((ex.HResult & 0xFFFF) is 32 or 33)
        {
            return null; // ほかのアプリが使っている
        }
        catch (IOException ex)
        {
            return ex.Message;
        }
        catch (UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static string? ImageProblem(string path)
    {
        using var file = Open(path);
        Span<byte> head = stackalloc byte[12];
        var read = file.ReadAtLeast(head, head.Length, throwOnEndOfStream: false);
        if (read == head.Length && head[4..8].SequenceEqual("ftyp"u8))
            return null; // 名前は jpg でも、中身は HEIC・AVIF
        file.Position = 0;
        using var stream = new SKManagedStream(file);
        using var codec = SKCodec.Create(stream);
        if (codec is null)
            return IsZero(head[..read]) ? "中身がありません（0 だけです）" : "画像として開けません";
        if ((long)codec.Info.Width * codec.Info.Height > MaxPixels)
            return null;
        using var bitmap = new SKBitmap(codec.Info.WithColorType(SKColorType.Rgba8888).WithAlphaType(SKAlphaType.Premul));
        return codec.GetPixels(bitmap.Info, bitmap.GetPixels()) switch
        {
            SKCodecResult.IncompleteInput => "途中で切れています",
            SKCodecResult.ErrorInInput => "画像の途中が壊れています",
            _ => null,
        };
    }

    private static string? ArchiveProblem(string path, CancellationToken cancellationToken)
    {
        try
        {
            if (ArchiveFormats.Detect(path) == ArchiveFormat.Zip)
                return ZipProblem(path, cancellationToken);
            using var archive = ArchiveReader.Open(path);
            if (archive.Items.Any(i => i.Encrypted))
                return null;
            var buffer = new byte[128 * 1024];
            foreach (var (_, content) in archive.InOrder())
            {
                while (content.Read(buffer) > 0)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    Core.Jobs.JobPause.Checkpoint();
                }
            }
            return null;
        }
        catch (InvalidDataException ex)
        {
            // 書庫でないもの（.exe の中の書庫など）・分割の一部・パスワード付きは、壊れているとは言えない
            return ex.Message.Contains("パスワード") || ex.Message.Contains("分割") || ex.Message.Contains("ではありません") ? null : "書庫が壊れています";
        }
    }

    /// <summary>ZIP の全項目を読み、書いてある CRC と比べる（.NET の ZipArchive は CRC を確かめない）。</summary>
    private static string? ZipProblem(string path, CancellationToken cancellationToken)
    {
        using var zip = ZipNames.OpenRead(path);
        var buffer = new byte[128 * 1024];
        foreach (var entry in zip.Entries)
        {
            if (ZipNames.IsDirectory(entry) || entry.IsEncrypted)
                continue;
            Stream content;
            try
            {
                content = entry.Open();
            }
            catch (InvalidDataException ex) when (ex.Message.Contains("compression", StringComparison.OrdinalIgnoreCase) || ex.Message.Contains("圧縮"))
            {
                continue; // 読めない圧縮の形式
            }
            using (content)
            {
                var crc = 0xFFFFFFFF;
                int read;
                while ((read = content.Read(buffer)) > 0)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    Core.Jobs.JobPause.Checkpoint();
                    for (var i = 0; i < read; i++)
                        crc = CrcTable[(crc ^ buffer[i]) & 0xFF] ^ (crc >> 8);
                }
                if (~crc != entry.Crc32)
                    return $"中の「{entry.Name}」が壊れています";
            }
        }
        return null;
    }

    private static string? PdfProblem(string path)
    {
        try
        {
            using var pdf = PdfPageSource.Open(path);
            return null;
        }
        catch (ReadingException ex)
        {
            return ex.Message.Contains("壊れて") || ex.Message.Contains("ページがありません") ? ex.Message : null;
        }
    }

    private static string? MediaProblem(string path)
    {
        using var file = Open(path);
        Span<byte> head = stackalloc byte[64];
        var read = file.ReadAtLeast(head, head.Length, throwOnEndOfStream: false);
        if (IsZero(head[..read]))
            return "中身がありません（0 だけです）";
        return Mp4Formats.Contains(Path.GetExtension(path)) && MediaLength.IsMp4WithoutIndex(file) ? "途中で切れています（再生に要る目次がありません）" : null;
    }

    private static bool IsZero(ReadOnlySpan<byte> bytes) => !bytes.ContainsAnyExcept((byte)0);

    private static FileStream Open(string path) => new(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 64 * 1024);

    private static uint[] MakeCrcTable()
    {
        var table = new uint[256];
        for (uint i = 0; i < 256; i++)
        {
            var c = i;
            for (var k = 0; k < 8; k++)
                c = (c & 1) != 0 ? 0xEDB88320 ^ (c >> 1) : c >> 1;
            table[i] = c;
        }
        return table;
    }
}
