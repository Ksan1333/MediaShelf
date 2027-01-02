using System.IO.Compression;
using MediaShelf.Remote.Shelf;

namespace MediaShelf.Remote.Tests;

/// <summary>テストと開発用の、本の読み方（ZIP の中の JPEG だけ。本物は RAR・7z・PDF も MediaShelf 本体の読み方で開く）。</summary>
public sealed class DevBooks : IBookFiles
{
    /// <summary>棚にある作品のファイル（絶対パス → 作品の ID）。</summary>
    public Dictionary<string, string> Works { get; } = new(StringComparer.OrdinalIgnoreCase);

    public bool CanOpen(string fileName) => Path.GetExtension(fileName).ToLowerInvariant() is ".zip" or ".cbz";

    public string? WorkOf(string path) => Works.GetValueOrDefault(path);

    /// <summary>1 冊の作品の中の巻（絶対パス → 作品の ID と始めのページ）。</summary>
    public Dictionary<string, (string WorkId, int Page)> Volumes { get; } = new(StringComparer.OrdinalIgnoreCase);

    public (string WorkId, int Page)? VolumeOf(string path) => Volumes.TryGetValue(path, out var v) ? v : null;

    private static List<ZipArchiveEntry> Pages(ZipArchive zip) => [.. zip.Entries.Where(e => e.Name.EndsWith(".jpg", StringComparison.OrdinalIgnoreCase)).OrderBy(e => e.FullName, StringComparer.Ordinal)];

    public FileBook? Open(string path)
    {
        using var zip = ZipFile.OpenRead(path);
        return Pages(zip) is { Count: > 0 } pages ? new([.. pages.Select(p => p.FullName)], $"{new FileInfo(path).Length:x}", []) : null;
    }

    public async Task<byte[]?> PageAsync(string path, int index, CancellationToken ct)
    {
        using var zip = ZipFile.OpenRead(path);
        if (Pages(zip) is not { } pages || index < 0 || index >= pages.Count) return null;
        await using var page = pages[index].Open();
        using var ms = new MemoryStream();
        await page.CopyToAsync(ms, ct);
        return ms.ToArray();
    }

    /// <summary>ページが count 枚の本を作る。</summary>
    public static void Write(string path, int count, Func<int, byte[]>? page = null)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using var zip = ZipFile.Open(path, ZipArchiveMode.Create);
        for (var i = 0; i < count; i++)
        {
            using var entry = zip.CreateEntry($"{i + 1:000}.jpg", CompressionLevel.NoCompression).Open();
            entry.Write(page?.Invoke(i) ?? Samples.TinyJpeg);
        }
    }
}
