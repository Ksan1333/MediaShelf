using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using MediaShelf.Core.Model;

namespace MediaShelf.Reading;

/// <summary>動画のページを持つページの並び（ビューアは動画のページを絵にせず、その場で再生する）。</summary>
public interface IVideoPageSource
{
    /// <summary>index のページが動画か。</summary>
    bool IsVideo(int index);

    /// <summary>
    /// 動画のページを再生できるファイルの場所。ZIP の中の動画は cacheFolder に書き出してその場所を返す
    /// （ライブラリのファイルは変えない。同じ動画は 2 度目から書き出さない）。読めなければ ReadingException。
    /// </summary>
    string VideoFile(int index, string cacheFolder);
}

/// <summary>
/// ファンサイトの投稿のページ（2026-11-13 ユーザー希望「混在のファイルもファンサイトとして見れるように」「画像と動画を同じ欄で並べてほしい」
/// 「pngとzipが保存されるファンサイトがある」、決定「展開せずアプリで中を読む」「投稿のビューアのページ」）。
/// 投稿のファイルを並びのまま 1 つのページの並びにする: 画像はそのまま、動画は動画のページ、ZIP はその場所に中の画像・動画を
/// （パスの自然順で）入れる。ZIP は展開しない（中を読むだけ）。読めない ZIP・中に画像も動画もない ZIP は飛ばす。
/// RAR・7z も ZIP と同じに入れる（2026-11-28。ADR 0009。ソリッドの書庫は <see cref="ArchivePageSource"/> と同じく一時フォルダーを使う）。
/// </summary>
public sealed class PostPageSource : IPageSource, IVideoPageSource
{
    /// <summary>ページ。ZIP の中なら Entry、RAR・7z の中なら Packed（Archive はその書庫の番号）。</summary>
    private sealed record Item(string Name, string Path, ZipArchiveEntry? Entry, ArchiveItem? Packed, int Archive, bool Video);

    private readonly IReadOnlyList<Item> _items;
    /// <summary>開いた書庫（ZIP は ZipArchive、RAR・7z は ArchiveContent）。</summary>
    private readonly IReadOnlyList<IDisposable> _archives;
    private readonly IReadOnlyList<Lock> _gates;
    private readonly ReadingLimits _limits;

    private PostPageSource(IReadOnlyList<Item> items, IReadOnlyList<IDisposable> archives, ReadingLimits limits)
    {
        _items = items;
        _archives = archives;
        _gates = archives.Select(_ => new Lock()).ToList();
        _limits = limits;
        Pages = items.Select(i => i.Name).ToList();
    }

    public IReadOnlyList<string> Pages { get; }

    /// <summary>投稿のファイル（読む順に並べたフルパス）から作る。見られるページがひとつもなければ ReadingException。</summary>
    public static PostPageSource Open(IReadOnlyList<string> files, ReadingLimits? limits = null, string? cacheRoot = null)
    {
        limits ??= ReadingLimits.Default;
        var items = new List<Item>();
        var archives = new List<IDisposable>();
        foreach (var file in files)
        {
            switch (FileClassifier.Classify(file))
            {
                case FileCategory.Image:
                    items.Add(new Item(Path.GetFileName(file), file, null, null, -1, false));
                    break;
                case FileCategory.Video:
                    items.Add(new Item(Path.GetFileName(file), file, null, null, -1, true));
                    break;
                case FileCategory.Archive when ArchiveFormats.Detect(file) != ArchiveFormat.Zip:
                    // RAR・7z（読めない書庫は飛ばす。パスワード付きのファイルは入れない）
                    if (ArchiveContent.TryOpen(file, limits, cacheRoot ?? ArchivePageSource.DefaultCacheRoot) is not { } content)
                        break;
                    var packed = content.Items
                        .Where(i => !i.Encrypted && FileClassifier.Classify(i.Name) is FileCategory.Image or FileCategory.Video)
                        .OrderBy(i => i.FullName, NaturalStringComparer.Instance)
                        .ToList();
                    if (packed.Count == 0)
                    {
                        content.Dispose();
                        break;
                    }
                    archives.Add(content);
                    foreach (var item in packed)
                        items.Add(new Item($"{Path.GetFileName(file)} › {item.FullName}", file, null, item, archives.Count - 1,
                            FileClassifier.Classify(item.Name) == FileCategory.Video));
                    break;
                case FileCategory.Archive when OpenArchive(file) is { } archive:
                    var entries = archive.Entries
                        .Where(e => !e.FullName.EndsWith('/') && !e.FullName.EndsWith('\\')
                            && FileClassifier.Classify(e.Name) is FileCategory.Image or FileCategory.Video)
                        .OrderBy(e => e.FullName, NaturalStringComparer.Instance)
                        .ToList();
                    if (entries.Count == 0)
                    {
                        archive.Dispose();
                        break;
                    }
                    archives.Add(archive);
                    foreach (var entry in entries)
                        items.Add(new Item($"{Path.GetFileName(file)} › {entry.FullName}", file, entry, null, archives.Count - 1,
                            FileClassifier.Classify(entry.Name) == FileCategory.Video));
                    break;
            }
            if (items.Count >= limits.MaxPages)
                break;
        }
        if (items.Count == 0)
        {
            foreach (var archive in archives)
                archive.Dispose();
            throw new ReadingException("投稿の中に見られる画像・動画がありません");
        }
        return new PostPageSource(items.Take(limits.MaxPages).ToList(), archives, limits);
    }

    private static ZipArchive? OpenArchive(string path)
    {
        Stream? stream = null;
        try
        {
            stream = PageFiles.OpenRead(path);
            var archive = new ZipArchive(stream, ZipArchiveMode.Read);
            _ = archive.Entries; // 目録はここで読まれる（壊れていれば投げる）
            return archive;
        }
        catch (Exception ex) when (ex is ReadingException or InvalidDataException or IOException or NotSupportedException)
        {
            stream?.Dispose(); // 壊れた ZIP・ZIP でないもの（.cbz の名前の別の形式など）は飛ばす
            return null;
        }
    }

    public bool IsVideo(int index) => _items[index].Video;

    public byte[] ReadPage(int index)
    {
        var item = _items[index];
        if (item.Video)
            throw new ReadingException($"「{item.Name}」は動画です");
        if (item.Packed is { } packed)
            return ((ArchiveContent)_archives[item.Archive]).ReadPage(packed);
        if (item.Entry is not { } entry)
            return new FilePageSource([item.Path], limits: _limits).ReadPage(0);
        lock (_gates[item.Archive])
            return ZipPageSource.ReadEntry(entry, _limits);
    }

    public string VideoFile(int index, string cacheFolder)
    {
        var item = _items[index];
        if (!item.Video)
            throw new ReadingException($"「{item.Name}」は動画ではありません");
        if (item.Packed is { } packed)
            return PackedVideoFile(item, packed, cacheFolder);
        if (item.Entry is not { } entry)
            return item.Path;
        var key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
            $"{item.Path}|{entry.FullName}|{entry.Length}|{entry.LastWriteTime.UtcTicks}")))[..24];
        var target = Path.Combine(cacheFolder, key + Path.GetExtension(entry.Name).ToLowerInvariant());
        if (File.Exists(target))
            return target;
        lock (_gates[item.Archive])
        {
            if (File.Exists(target))
                return target;
            Directory.CreateDirectory(cacheFolder);
            var partial = target + ".part";
            try
            {
                using (var input = entry.Open())
                using (var output = new FileStream(partial, FileMode.Create, FileAccess.Write, FileShare.None))
                {
                    var buffer = new byte[1 << 20];
                    int read;
                    while ((read = input.Read(buffer, 0, buffer.Length)) > 0)
                    {
                        if (_disposed)
                            throw new IOException("閉じました"); // 閉じる側（画面）を、書き出しが終わるまで待たせない
                        output.Write(buffer, 0, read);
                    }
                }
                File.Move(partial, target, overwrite: true);
            }
            catch (Exception ex) when (ex is InvalidDataException or NotSupportedException or IOException or UnauthorizedAccessException)
            {
                try
                {
                    File.Delete(partial);
                }
                catch (IOException)
                {
                }
                throw new ReadingException($"「{entry.Name}」を ZIP から読めませんでした: {ex.Message}", ex);
            }
        }
        return target;
    }

    /// <summary>RAR・7z の中の動画を cacheFolder に書き出す（ZIP と同じく、同じ動画は 2 度目から書き出さない）。</summary>
    private string PackedVideoFile(Item item, ArchiveItem packed, string cacheFolder)
    {
        var key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
            $"{item.Path}|{packed.FullName}|{packed.Length}|{packed.ModifiedUtc?.Ticks ?? 0}")))[..24];
        var target = Path.Combine(cacheFolder, key + Path.GetExtension(packed.Name).ToLowerInvariant());
        if (File.Exists(target))
            return target;
        lock (_gates[item.Archive])
        {
            if (File.Exists(target))
                return target;
            Directory.CreateDirectory(cacheFolder);
            var partial = target + ".part";
            var content = (ArchiveContent)_archives[item.Archive];
            try
            {
                content.CopyTo(packed, partial);
                File.Move(partial, target, overwrite: true);
            }
            catch (Exception ex) when (ex is ReadingException or IOException or UnauthorizedAccessException or ObjectDisposedException)
            {
                try
                {
                    File.Delete(partial);
                }
                catch (IOException)
                {
                }
                if (ex is ReadingException or ObjectDisposedException)
                    throw;
                throw new ReadingException($"「{packed.Name}」を {content.Label} から読めませんでした: {ex.Message}", ex);
            }
        }
        return target;
    }

    private volatile bool _disposed;

    public void Dispose()
    {
        _disposed = true;
        for (var i = 0; i < _archives.Count; i++)
        {
            // RAR・7z は自分の鍵を持ち、書き出しの途中でも止められる（鍵を待たずに閉じる）
            if (_archives[i] is ArchiveContent content)
            {
                content.Dispose();
                continue;
            }
            lock (_gates[i])
                _archives[i].Dispose();
        }
    }
}
