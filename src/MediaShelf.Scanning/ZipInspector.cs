using System.IO.Compression;
using MediaShelf.Core.Model;

namespace MediaShelf.Scanning;

public interface IZipInspector
{
    /// <summary>読めない ZIP は例外を投げる。</summary>
    ZipSummary Inspect(string fullPath);
}

/// <summary>ZIP の中央ディレクトリからエントリ名だけを読む（UTF-8 の印のない名前は Shift_JIS）。中身は展開・実行しない。</summary>
public sealed class ZipInspector : IZipInspector
{
    public ZipSummary Inspect(string fullPath)
    {
        using var archive = ZipNames.OpenRead(fullPath);
        int total = 0, images = 0, executables = 0, audio = 0, video = 0, pdf = 0;
        string? root = null;
        var sameRoot = true;
        foreach (var entry in archive.Entries)
        {
            if (ZipNames.IsDirectory(entry))
                continue;
            total++;
            var name = entry.FullName.Replace('\\', '/');
            var top = name.IndexOf('/') is var slash and > 0 ? name[..slash] : null;
            if (top is null || (root is not null && !string.Equals(root, top, StringComparison.OrdinalIgnoreCase)))
                sameRoot = false;
            root ??= top;
            switch (FileClassifier.Classify(entry.Name))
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
