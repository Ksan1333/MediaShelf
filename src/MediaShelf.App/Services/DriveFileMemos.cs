using System.IO;
using MediaShelf.Core.Platform;
using MediaShelf.Data;

namespace MediaShelf.App.Services;

/// <summary>
/// ファイルのメモを、NTFS ではファイルそのもの（名前付きストリーム。<see cref="Platform.StreamFileMemos"/>）に、
/// それ以外のこの PC のドライブ（exFAT・FAT）では、ドライブの直下の控え（<see cref="MemoBook"/>）に書く（ADR 0028）。
/// </summary>
/// <param name="bookFolder">控えを置くフォルダー（置けないドライブなら null）。テストで差し替える。</param>
public sealed class DriveFileMemos(IFileMemos streams, Func<string, string?>? bookFolder = null) : IFileMemos, IDisposable
{
    private readonly Dictionary<string, MemoBook> _books = new(StringComparer.OrdinalIgnoreCase);

    public bool CanWrite(string path) => streams.CanWrite(path) || BookFolder(path) is not null;

    public bool FollowsFile(string path) => streams.CanWrite(path);

    public string? Read(string path)
    {
        if (FollowsFile(path))
            return streams.Read(path);
        return BookFolder(path) is { } folder && MemoFileId.Of(path) is { } id ? BookOf(folder).Read(Relative(folder, path), id) : null;
    }

    public bool IsUpToDate(string path) =>
        FollowsFile(path) || BookFolder(path) is { } folder && MemoFileId.Of(path) is { } id && BookOf(folder).Has(Relative(folder, path), id);

    public void Write(string path, string text)
    {
        if (FollowsFile(path))
            streams.Write(path, text);
        else if (BookFolder(path) is not { } folder)
            throw new IOException("このドライブには、メモを書けません");
        else
            BookOf(folder).Write(Relative(folder, path), MemoFileId.Of(path) ?? throw new FileNotFoundException("メモを付けるファイルがありません", path), text);
    }

    public void Flush()
    {
        MemoBook[] books;
        lock (_books)
            books = [.. _books.Values];
        foreach (var book in books)
            book.Flush();
    }

    public void Dispose()
    {
        lock (_books)
        {
            foreach (var book in _books.Values)
                book.Dispose();
            _books.Clear();
        }
    }

    private string? BookFolder(string path) => bookFolder is null ? DriveOf(path) : bookFolder(path);

    /// <summary>この PC につながっているドライブの直下（ネットワークの先・光学ドライブは null）。</summary>
    private static string? DriveOf(string path)
    {
        if (Path.GetPathRoot(Path.GetFullPath(path)) is not { Length: > 0 } root || root.StartsWith(@"\\", StringComparison.Ordinal))
            return null;
        try
        {
            return new DriveInfo(root) is { DriveType: DriveType.Fixed or DriveType.Removable, IsReady: true } ? root : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return null;
        }
    }

    private static string Relative(string folder, string path) => Path.GetRelativePath(folder, Path.GetFullPath(path));

    private MemoBook BookOf(string folder)
    {
        lock (_books)
            return _books.TryGetValue(folder, out var book) ? book : _books[folder] = new MemoBook(folder);
    }
}
