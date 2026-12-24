using System.IO.Compression;
using MediaShelf.Core.Model;

namespace MediaShelf.Reading;

/// <summary>開けない本・読めないページ。Message はそのまま画面に出す。</summary>
public sealed class ReadingException(string message, Exception? inner = null) : Exception(message, inner);

/// <summary>
/// 読むときの上限（§5.5「巨大ページ、展開爆弾への制限」）。
/// 1 ページの大きさ、圧縮率（小さな ZIP が巨大に展開されるもの）、ページ数を抑える。
/// </summary>
public sealed record ReadingLimits(long MaxPageBytes = 256L * 1024 * 1024, int MaxCompressionRatio = 100, int MaxPages = 20_000)
{
    public static readonly ReadingLimits Default = new();

    /// <summary>圧縮率を確かめるのは、展開後がこの大きさを超えるページだけ（小さな画像の高圧縮は問題にしない）。</summary>
    public const long RatioCheckFrom = 16L * 1024 * 1024;
}

/// <summary>本（ZIP・画像の並び）のページ。ページ番号は 0 始まりで、読む順に並ぶ。</summary>
public interface IPageSource : IDisposable
{
    /// <summary>ページの名前（ZIP の中のパス・ファイル名）。</summary>
    IReadOnlyList<string> Pages { get; }

    /// <summary>ページの中身（画像ファイルのバイト列）。読めないときは ReadingException。複数のスレッドから呼んでよい。</summary>
    byte[] ReadPage(int index);
}

/// <summary>
/// ZIP / CBZ の中の画像を、パスの自然順で読む。開いている間はファイルを読み取り専用で開いたままにする（元ファイルは変えない）。
/// 展開はしないので、ZIP の中のパス（..\ など）でほかの場所に書くことはない。
/// </summary>
public sealed class ZipPageSource : IPageSource
{
    private readonly ZipArchive _archive;
    private readonly IReadOnlyList<ZipArchiveEntry> _entries;
    private readonly ReadingLimits _limits;
    private readonly Lock _gate = new();

    private ZipPageSource(ZipArchive archive, IReadOnlyList<ZipArchiveEntry> entries, ReadingLimits limits)
    {
        _archive = archive;
        _entries = entries;
        _limits = limits;
        Pages = entries.Select(e => e.FullName).ToList();
    }

    public IReadOnlyList<string> Pages { get; }

    public static ZipPageSource Open(string path, ReadingLimits? limits = null) => Open(PageFiles.OpenBook(path), limits);

    /// <summary>途中へ飛べるストリームの ZIP を開く（まとめた ZIP の中の巻。閉じるとストリームも閉じる）。</summary>
    public static ZipPageSource Open(Stream stream, ReadingLimits? limits = null)
    {
        limits ??= ReadingLimits.Default;
        ZipArchive archive;
        try
        {
            archive = new ZipArchive(stream, ZipArchiveMode.Read, leaveOpen: false, ZipNames.NameEncoding);
            _ = archive.Entries; // 目録はここで読まれる（壊れていれば投げる）
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException or NotSupportedException)
        {
            stream.Dispose();
            throw new ReadingException("ZIP が壊れているため読めません", ex);
        }
        var entries = archive.Entries
            .Where(e => !e.FullName.EndsWith('/') && !e.FullName.EndsWith('\\') && FileClassifier.Classify(e.Name) == FileCategory.Image)
            .OrderBy(e => e.FullName, NaturalStringComparer.Instance)
            .Take(limits.MaxPages)
            .ToList();
        if (entries.Count == 0)
        {
            archive.Dispose();
            throw new ReadingException("ZIP の中に画像がありません");
        }
        return new ZipPageSource(archive, entries, limits);
    }

    public byte[] ReadPage(int index)
    {
        lock (_gate)
            return ReadEntry(_entries[index], _limits);
    }

    /// <summary>ZIP の中の 1 ページを読む（呼ぶ側が ZIP ごとに 1 つずつ読むよう鍵をかける）。</summary>
    internal static byte[] ReadEntry(ZipArchiveEntry entry, ReadingLimits limits)
    {
        if (entry.Length > limits.MaxPageBytes)
            throw new ReadingException($"ページ「{entry.Name}」が大きすぎるため表示しません（{entry.Length / 1024 / 1024:N0} MB）");
        if (entry.Length > ReadingLimits.RatioCheckFrom && entry.CompressedLength > 0
            && entry.Length / entry.CompressedLength > limits.MaxCompressionRatio)
            throw new ReadingException($"ページ「{entry.Name}」は圧縮率が異常に高いため表示しません");
        try
        {
            using var input = entry.Open();
            // 宣言された大きさを信用せず、読みながら上限を確かめる
            return PageFiles.ReadAll(input, Math.Min(entry.Length, limits.MaxPageBytes), entry.Name);
        }
        catch (Exception ex) when (ex is InvalidDataException or NotSupportedException or IOException)
        {
            throw new ReadingException($"ページ「{entry.Name}」が壊れているため読めません", ex);
        }
    }

    public void Dispose()
    {
        lock (_gate)
            _archive.Dispose();
    }
}

/// <summary>画像ファイルの並び（フォルダーのマンガ・写真を前後に移るとき）。</summary>
public sealed class FilePageSource(IReadOnlyList<string> paths, IReadOnlyList<string>? names = null, ReadingLimits? limits = null) : IPageSource
{
    private readonly ReadingLimits _limits = limits ?? ReadingLimits.Default;

    public IReadOnlyList<string> Pages { get; } = names ?? paths.Select(Path.GetFileName).ToList()!;

    public byte[] ReadPage(int index)
    {
        using var stream = PageFiles.OpenRead(paths[index]);
        if (stream.Length > _limits.MaxPageBytes)
            throw new ReadingException($"「{Path.GetFileName(paths[index])}」が大きすぎるため表示しません（{stream.Length / 1024 / 1024:N0} MB）");
        try
        {
            return PageFiles.ReadAll(stream, stream.Length, Path.GetFileName(paths[index]));
        }
        catch (IOException ex)
        {
            throw new ReadingException($"「{Path.GetFileName(paths[index])}」を読めませんでした: {ex.Message}", ex);
        }
    }

    public void Dispose()
    {
    }
}

internal static class PageFiles
{
    /// <summary>読み取り専用で開く（ほかのアプリの読み書き・名前の変更は妨げない）。</summary>
    public static FileStream OpenRead(string path) =>
        Open(path, p => new FileStream(p, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete));

    /// <summary>本を閉じるまで開いたままにするファイルを開く（フォルダーを動かす間だけ手放せる。<see cref="HeldFiles"/>）。</summary>
    public static FileRangeStream OpenBook(string path) => Open(path, FileRangeStream.Whole);

    private static T Open<T>(string path, Func<string, T> open)
    {
        try
        {
            return open(path);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            throw new ReadingException($"「{Path.GetFileName(path)}」が見つかりません。再走査してください", ex);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new ReadingException($"「{Path.GetFileName(path)}」を開けませんでした: {ex.Message}", ex);
        }
    }

    /// <summary>expected バイトを読む。それより多く出てくる（大きさを偽った）ものは読まない。</summary>
    public static byte[] ReadAll(Stream input, long expected, string name)
    {
        var buffer = new byte[expected];
        var read = 0;
        while (read < buffer.Length)
        {
            var n = input.Read(buffer, read, buffer.Length - read);
            if (n == 0)
                break;
            read += n;
        }
        if (read < buffer.Length)
            Array.Resize(ref buffer, read);
        else if (input.ReadByte() >= 0)
            throw new ReadingException($"ページ「{name}」が宣言された大きさより大きいため表示しません");
        return buffer;
    }
}
