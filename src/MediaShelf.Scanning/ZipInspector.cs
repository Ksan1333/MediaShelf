using MediaShelf.Core.Model;

namespace MediaShelf.Scanning;

public interface IZipInspector
{
    /// <summary>読めない書庫は例外を投げる（InvalidDataException・IOException など）。</summary>
    ZipSummary Inspect(string fullPath);
}

/// <summary>
/// 書庫の目録からファイル名だけを読む。中身は展開・実行しない。
/// ZIP は中央ディレクトリ（UTF-8 の印のない名前は Shift_JIS）、RAR・7z は SharpCompress で目録を読む（2026-11-28。ADR 0009）。
/// </summary>
public sealed class ZipInspector : IZipInspector
{
    public ZipSummary Inspect(string fullPath)
    {
        if (ArchiveFormats.Of(fullPath) == ArchiveFormat.Zip)
        {
            try
            {
                using var archive = ZipNames.OpenRead(fullPath);
                return Summarize(archive.Entries.Where(e => !ZipNames.IsDirectory(e)).Select(e => (e.FullName, e.Name)));
            }
            catch (InvalidDataException) when (ArchiveFormats.Detect(fullPath) != ArchiveFormat.Zip)
            {
                // 名前は .zip・.cbz でも中身が RAR・7z のもの（下で読み直す）
            }
        }
        using var reader = ArchiveReader.Open(fullPath);
        return Summarize(reader.Items.Select(i => (i.FullName, i.Name)));
    }

    private static ZipSummary Summarize(IEnumerable<(string FullName, string Name)> files)
    {
        int total = 0, images = 0, executables = 0, audio = 0, video = 0, pdf = 0;
        string? root = null;
        var sameRoot = true;
        foreach (var (fullName, fileName) in files)
        {
            total++;
            var name = fullName.Replace('\\', '/');
            var top = name.IndexOf('/') is var slash and > 0 ? name[..slash] : null;
            if (top is null || (root is not null && !string.Equals(root, top, StringComparison.OrdinalIgnoreCase)))
                sameRoot = false;
            root ??= top;
            switch (FileClassifier.Classify(fileName))
            {
                case FileCategory.Image: images++; break;
                case FileCategory.Executable: executables++; break;
                case FileCategory.Audio: audio++; break;
                case FileCategory.Video: video++; break;
                case FileCategory.Pdf: pdf++; break;
            }
        }
        return new ZipSummary(total, images, executables, audio, video, pdf, sameRoot ? root : null);
    }
}
