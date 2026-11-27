using MediaShelf.Core.Model;

namespace MediaShelf.Reading;

/// <summary>
/// RAR・7z の中の画像を、パスの自然順で読む（ADR 0009。2026-11-28 ユーザー「MediaShelfってrarひらけない？」→「すすめて」）。
/// 開いている間は書庫を読み取り専用で開いたままにする（元ファイルは変えない）。ZIP と同じ上限（1 ページの大きさ・圧縮率・ページ数）をかける。
/// ソリッドの書庫（7z の既定など）は前のファイルから順に展開しないと中身が出ないので、順に読みながら通り過ぎたページを一時フォルダーに置き、
/// 閉じるときに消す（書庫の中のパスはファイル名に使わない）。パスワード付きの書庫は読まない。
/// </summary>
public sealed class ArchivePageSource : IPageSource
{
    private readonly ArchiveContent _content;
    private readonly IReadOnlyList<ArchiveItem> _pages;

    private ArchivePageSource(ArchiveContent content, IReadOnlyList<ArchiveItem> pages)
    {
        _content = content;
        _pages = pages;
        Pages = pages.Select(p => p.FullName).ToList();
    }

    /// <summary>ソリッドの書庫のページを置く一時フォルダーの親（開くたびに、この下に別のフォルダーを作る）。</summary>
    public static string DefaultCacheRoot { get; } = Path.Combine(Path.GetTempPath(), "MediaShelf", "archive-pages");

    public IReadOnlyList<string> Pages { get; }

    /// <summary>ソリッドの書庫か（テスト・診断用）。</summary>
    public bool IsSolid => _content.IsSolid;

    /// <summary>RAR・7z を開く。読めない書庫・画像のない書庫・パスワード付きの書庫は ReadingException。</summary>
    public static ArchivePageSource Open(string path, ReadingLimits? limits = null, string? cacheRoot = null)
    {
        limits ??= ReadingLimits.Default;
        var content = ArchiveContent.Open(path, limits, cacheRoot ?? DefaultCacheRoot);
        try
        {
            var pages = content.Items
                .Where(i => FileClassifier.Classify(i.Name) == FileCategory.Image)
                .OrderBy(i => i.FullName, NaturalStringComparer.Instance)
                .Take(limits.MaxPages)
                .ToList();
            if (pages.Count == 0)
                throw new ReadingException($"{content.Label} の中に画像がありません");
            if (pages.Any(p => p.Encrypted))
                throw new ReadingException($"パスワード付きの {content.Label} は読めません");
            return new ArchivePageSource(content, pages);
        }
        catch
        {
            content.Dispose();
            throw;
        }
    }

    public byte[] ReadPage(int index) => _content.ReadPage(_pages[index]);

    public void Dispose() => _content.Dispose();
}

/// <summary>書庫（ZIP・RAR・7z）の本を開く入り口（ADR 0009）。形式は中身の先頭の印で決める（.cbz という名前の RAR などもある）。</summary>
public static class BookArchive
{
    /// <summary>書庫の中の画像をページにして開く（ZIP は <see cref="ZipPageSource"/>、RAR・7z は <see cref="ArchivePageSource"/>）。</summary>
    public static IPageSource Open(string path, ReadingLimits? limits = null) =>
        ArchiveFormats.Detect(path) == ArchiveFormat.Zip ? ZipPageSource.Open(path, limits) : ArchivePageSource.Open(path, limits);

    /// <summary>
    /// 書庫の中の最初の画像（パスの自然順。空のもの・maxBytes を超えるもの・パスワード付きのものは飛ばす）。サムネイル・マンガの表紙に使う。
    /// 画像がなければ null。読めない書庫は InvalidDataException（ZIP も RAR・7z も）・IOException など。
    /// </summary>
    public static byte[]? ReadFirstImage(string path, long maxBytes)
    {
        using var reader = ArchiveReader.Open(path);
        var first = reader.Items
            .Where(i => FileClassifier.Classify(i.Name) == FileCategory.Image && i.Length > 0 && i.Length <= maxBytes && !i.Encrypted)
            .OrderBy(i => i.FullName, NaturalStringComparer.Instance)
            .FirstOrDefault();
        if (first is null)
            return null;
        // ソリッドの書庫は前のファイルも展開するので、書庫全体が展開爆弾でないかを先に見る
        if (reader.Format != ArchiveFormat.Zip && ArchiveContent.ExpansionError(reader, path, ReadingLimits.Default) is { } error)
            throw new InvalidDataException(error);
        using var stream = reader.OpenItem(first);
        return PageFiles.ReadAll(stream, first.Length, first.Name);
    }
}

/// <summary>
/// RAR・7z の中身を、上限を確かめながら読む（<see cref="ArchivePageSource"/> とファンサイトの投稿の <see cref="PostPageSource"/> が使う）。
/// 複数のスレッドから呼んでよい（1 つずつ読む）。閉じると、読みかけの順の読み出しも途中で止める。
/// </summary>
internal sealed class ArchiveContent : IDisposable
{
    /// <summary>一時フォルダーに残ったものを消すまでの時間（落ちたときの残り。開いているビューアのものは消さない長さ）。</summary>
    private static readonly TimeSpan StaleCache = TimeSpan.FromHours(12);
    private const int Chunk = 1024 * 1024;

    private readonly ArchiveReader _reader;
    private readonly ReadingLimits _limits;
    private readonly string _cacheRoot;
    private readonly Lock _gate = new();
    private readonly Dictionary<int, string> _cached = [];
    private readonly HashSet<int> _passed = [];
    private IEnumerator<(ArchiveItem Item, Stream Content)>? _pass;
    private string? _cacheFolder;
    private volatile bool _disposed;

    private ArchiveContent(ArchiveReader reader, ReadingLimits limits, string cacheRoot)
    {
        _reader = reader;
        _limits = limits;
        _cacheRoot = cacheRoot;
        Label = ArchiveFormats.Label(reader.Format);
    }

    public IReadOnlyList<ArchiveItem> Items => _reader.Items;

    public bool IsSolid => _reader.IsSolid;

    /// <summary>画面に出す形式の名前（「RAR」「7z」）。</summary>
    public string Label { get; }

    /// <summary>開いて目録を読む。読めない書庫・展開すると大きくなりすぎる書庫は ReadingException。</summary>
    public static ArchiveContent Open(string path, ReadingLimits limits, string cacheRoot)
    {
        ArchiveReader reader;
        try
        {
            reader = ArchiveReader.Open(path);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            throw new ReadingException($"「{Path.GetFileName(path)}」が見つかりません。再走査してください", ex);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new ReadingException($"「{Path.GetFileName(path)}」を開けませんでした: {ex.Message}", ex);
        }
        catch (InvalidDataException ex)
        {
            throw new ReadingException(ex.Message, ex);
        }
        if (ExpansionError(reader, path, limits) is { } error)
        {
            reader.Dispose();
            throw new ReadingException(error);
        }
        return new ArchiveContent(reader, limits, cacheRoot);
    }

    /// <summary>開けなければ null（投稿の中の読めない書庫は飛ばす）。</summary>
    public static ArchiveContent? TryOpen(string path, ReadingLimits limits, string cacheRoot)
    {
        try
        {
            return Open(path, limits, cacheRoot);
        }
        catch (ReadingException)
        {
            return null;
        }
    }

    /// <summary>
    /// 書庫全体が展開爆弾でないか（RAR・7z。7z は 1 つずつの圧縮後の大きさが分からず、ソリッドの書庫は前のファイルも展開するので、書庫全体で見る）。
    /// 展開後の合計が <see cref="ReadingLimits.RatioCheckFrom"/> を超え、書庫の大きさの <see cref="ReadingLimits.MaxCompressionRatio"/> 倍を超えれば、その理由。
    /// </summary>
    public static string? ExpansionError(ArchiveReader reader, string path, ReadingLimits limits)
    {
        var total = reader.Items.Sum(i => i.Length);
        if (total <= ReadingLimits.RatioCheckFrom)
            return null;
        long size;
        try
        {
            size = new FileInfo(path).Length;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null; // 大きさを調べられなければ、ページごとの上限で止める
        }
        return total / Math.Max(1, size) > limits.MaxCompressionRatio
            ? $"{ArchiveFormats.Label(reader.Format)} を展開すると大きくなりすぎるため読めません"
            : null;
    }

    /// <summary>1 つの画像を読む（ページの上限を確かめる）。読めなければ ReadingException。</summary>
    public byte[] ReadPage(ArchiveItem item)
    {
        CheckPage(item);
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_reader.IsSolid && _cached.TryGetValue(item.Index, out var file))
            {
                try
                {
                    return File.ReadAllBytes(file);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    _cached.Remove(item.Index); // 消されていたら、書庫から読み直す
                }
            }
            var bytes = Through(item, stream => PageFiles.ReadAll(stream, item.Length, item.Name));
            if (_reader.IsSolid)
                TryCache(item, bytes);
            return bytes;
        }
    }

    /// <summary>1 つのファイルを target に書き出す（投稿の中の動画を再生するとき。大きさの上限はかけない）。読めなければ ReadingException。</summary>
    public void CopyTo(ArchiveItem item, string target)
    {
        if (item.Encrypted)
            throw new ReadingException($"パスワード付きの {Label} は読めません");
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            Through(item, stream =>
            {
                using var output = new FileStream(target, FileMode.Create, FileAccess.Write, FileShare.None);
                Copy(stream, output, long.MaxValue);
                return true;
            });
        }
    }

    private void CheckPage(ArchiveItem item)
    {
        if (item.Encrypted)
            throw new ReadingException($"パスワード付きの {Label} は読めません");
        if (item.Length > _limits.MaxPageBytes)
            throw new ReadingException($"ページ「{item.Name}」が大きすぎるため表示しません（{item.Length / 1024 / 1024:N0} MB）");
        if (item.Length > ReadingLimits.RatioCheckFrom && item.CompressedLength > 0
            && item.Length / item.CompressedLength > _limits.MaxCompressionRatio)
            throw new ReadingException($"ページ「{item.Name}」は圧縮率が異常に高いため表示しません");
    }

    /// <summary>
    /// item の中身を consume に渡す。ソリッドでない書庫はその場所から、ソリッドの書庫は順の読み出しを続けて（通り過ぎたページは一時フォルダーに置く）。
    /// </summary>
    private T Through<T>(ArchiveItem item, Func<Stream, T> consume)
    {
        try
        {
            if (!_reader.IsSolid)
            {
                using var stream = _reader.OpenItem(item);
                return consume(stream);
            }
            // 通り過ぎたのに一時フォルダーにない（書けなかった）ものは、先頭から読み直す
            if (_pass is null || _passed.Contains(item.Index))
                RestartPass();
            while (_pass!.MoveNext())
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                var (current, content) = _pass.Current;
                _passed.Add(current.Index);
                if (current.Index == item.Index)
                    return consume(content);
                if (IsCacheable(current) && !_cached.ContainsKey(current.Index))
                    CacheFrom(current, content);
                else
                    Copy(content, Stream.Null, long.MaxValue);
            }
            EndPass();
            throw new ReadingException($"「{item.Name}」が {Label} の中に見つかりません");
        }
        catch (Exception ex) when (ex is InvalidDataException or NotSupportedException or IOException)
        {
            EndPass(); // 途中で壊れていたら、次は先頭から読み直す
            throw new ReadingException($"ページ「{item.Name}」が壊れているため読めません", ex);
        }
        catch (Exception ex) when (ex is ReadingException or ObjectDisposedException)
        {
            EndPass();
            throw;
        }
    }

    private void RestartPass()
    {
        EndPass();
        _pass = _reader.InOrder().GetEnumerator();
    }

    private void EndPass()
    {
        _pass?.Dispose();
        _pass = null;
        _passed.Clear();
    }

    /// <summary>通り過ぎるときに一時フォルダーに置くもの（上限の中の画像）。</summary>
    private bool IsCacheable(ArchiveItem item) =>
        FileClassifier.Classify(item.Name) == FileCategory.Image && !item.Encrypted && item.Length > 0 && item.Length <= _limits.MaxPageBytes
        && !(item.Length > ReadingLimits.RatioCheckFrom && item.CompressedLength > 0 && item.Length / item.CompressedLength > _limits.MaxCompressionRatio);

    /// <summary>通り過ぎるページを一時フォルダーに書く。書けなければ（ディスクがいっぱいなど）残りを読み飛ばす（あとで先頭から読み直す）。</summary>
    private void CacheFrom(ArchiveItem item, Stream content)
    {
        string? target = null;
        try
        {
            target = Path.Combine(CacheFolder(), $"{item.Index}.page");
            using (var output = new FileStream(target, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                if (!Copy(content, output, item.Length))
                {
                    // 宣言された大きさより多く出てくるものは置かない
                    output.Dispose();
                    File.Delete(target);
                    Copy(content, Stream.Null, long.MaxValue);
                    return;
                }
            }
            _cached[item.Index] = target;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            TryDelete(target);
            Copy(content, Stream.Null, long.MaxValue);
        }
    }

    private void TryCache(ArchiveItem item, byte[] bytes)
    {
        if (_cached.ContainsKey(item.Index))
            return;
        string? target = null;
        try
        {
            target = Path.Combine(CacheFolder(), $"{item.Index}.page");
            File.WriteAllBytes(target, bytes);
            _cached[item.Index] = target;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            TryDelete(target);
        }
    }

    /// <summary>
    /// input の残りを output に写す（小分けにして、閉じられたら止める）。limit バイトより多く出てきたら、そこで止めて false。
    /// </summary>
    private bool Copy(Stream input, Stream output, long limit)
    {
        var buffer = new byte[Chunk];
        long copied = 0;
        while (true)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            var n = input.Read(buffer, 0, buffer.Length);
            if (n == 0)
                return true;
            copied += n;
            if (copied > limit)
                return false;
            output.Write(buffer, 0, n);
        }
    }

    private string CacheFolder()
    {
        if (_cacheFolder is not null)
            return _cacheFolder;
        Directory.CreateDirectory(_cacheRoot);
        RemoveStale(_cacheRoot);
        var folder = Path.Combine(_cacheRoot, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        return _cacheFolder = folder;
    }

    /// <summary>落ちたときなどに残った古い一時フォルダーを消す（消せなければそのまま）。</summary>
    private static void RemoveStale(string root)
    {
        try
        {
            foreach (var folder in new DirectoryInfo(root).EnumerateDirectories())
            {
                if (DateTime.UtcNow - folder.LastWriteTimeUtc > StaleCache)
                {
                    try
                    {
                        folder.Delete(recursive: true);
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                    }
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    private static void TryDelete(string? file)
    {
        if (file is null)
            return;
        try
        {
            File.Delete(file);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    public void Dispose()
    {
        _disposed = true; // 読みかけの順の読み出しを止める（鍵を早く放させる）
        lock (_gate)
        {
            try
            {
                _pass?.Dispose();
            }
            catch (Exception ex) when (ex is InvalidDataException or IOException or ObjectDisposedException)
            {
            }
            _pass = null;
            _reader.Dispose();
            if (_cacheFolder is not null)
            {
                try
                {
                    Directory.Delete(_cacheFolder, recursive: true);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // 消せなければ、次に開いたときに古いものとして消す
                }
                _cacheFolder = null;
            }
        }
    }
}
