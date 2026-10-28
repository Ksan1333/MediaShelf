using System.IO.Compression;
using MediaShelf.Core.Model;

namespace MediaShelf.Scanning;

public interface IZipInspector
{
    /// <summary>読めない ZIP は例外を投げる。</summary>
    ZipSummary Inspect(string fullPath);
}

/// <summary>ZIP の中央ディレクトリからエントリ名だけを読む。中身は展開・実行しない。</summary>
public sealed class ZipInspector : IZipInspector
{
    public ZipSummary Inspect(string fullPath)
    {
        using var archive = ZipFile.OpenRead(fullPath);
        int total = 0, images = 0, executables = 0, audio = 0, video = 0, pdf = 0;
        foreach (var entry in archive.Entries)
        {
            if (entry.FullName.EndsWith('/') || entry.FullName.EndsWith('\\'))
                continue;
            total++;
            switch (FileClassifier.Classify(entry.Name))
            {
                case FileCategory.Image: images++; break;
                case FileCategory.Executable: executables++; break;
                case FileCategory.Audio: audio++; break;
                case FileCategory.Video: video++; break;
                case FileCategory.Pdf: pdf++; break;
            }
        }
        return new ZipSummary(total, images, executables, audio, video, pdf);
    }
}
