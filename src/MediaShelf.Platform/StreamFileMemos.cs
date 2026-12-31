using System.Runtime.InteropServices;
using System.Text;
using MediaShelf.Core.Platform;

namespace MediaShelf.Platform;

/// <summary>
/// NTFS の名前付きストリーム（代替データストリーム）に書くファイルのメモ。中身の外にあるので、ファイルは壊れず、ほかのアプリからも前と同じに見える。
/// 名前を変えても、NTFS のドライブの間で写しても付いていく。FAT・exFAT・ネットワークの先・zip の中へは付いていかない。
/// </summary>
public sealed class StreamFileMemos : IFileMemos
{
    /// <summary>メモの場所（ファイルの場所の後ろに付ける）。</summary>
    public const string StreamName = ":MediaShelf.json";

    /// <summary>これより大きいものは、自分の書いたメモではないとみて読まない。</summary>
    private const int MaxLength = 256 * 1024;

    private const uint NamedStreams = 0x00040000; // FILE_NAMED_STREAMS

    private readonly Dictionary<string, bool> _canWrite = new(StringComparer.OrdinalIgnoreCase);

    public bool CanWrite(string path)
    {
        if (Path.GetPathRoot(Path.GetFullPath(path)) is not { Length: > 0 } root)
            return false;
        lock (_canWrite)
        {
            if (!_canWrite.TryGetValue(root, out var can))
                _canWrite[root] = can = GetVolumeInformationW(root, null, 0, out _, out _, out var flags, null, 0) && (flags & NamedStreams) != 0;
            return can;
        }
    }

    public string? Read(string path)
    {
        try
        {
            using var stream = new FileStream(path + StreamName, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            if (stream.Length > MaxLength)
                return null;
            using var reader = new StreamReader(stream, Encoding.UTF8);
            return reader.ReadToEnd();
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return null;
        }
    }

    public void Write(string path, string text)
    {
        var marks = File.GetAttributes(path);
        var isFolder = marks.HasFlag(FileAttributes.Directory);
        var modified = File.GetLastWriteTimeUtc(path);
        var isReadOnly = !isFolder && marks.HasFlag(FileAttributes.ReadOnly);
        if (isReadOnly)
            File.SetAttributes(path, marks & ~FileAttributes.ReadOnly);
        try
        {
            using var stream = new FileStream(path + StreamName, FileMode.OpenOrCreate, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
            stream.SetLength(0);
            stream.Write(Encoding.UTF8.GetBytes(text));
        }
        finally
        {
            // メモを書くと、ファイルの更新日時も今になる。一覧の日付・重複・バックアップが見ているので、元に戻す
            if (isFolder)
                Directory.SetLastWriteTimeUtc(path, modified);
            else
                File.SetLastWriteTimeUtc(path, modified);
            if (isReadOnly)
                File.SetAttributes(path, marks);
        }
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetVolumeInformationW(string rootPath, char[]? volumeName, int volumeNameSize, out uint serial, out uint maxNameLength, out uint flags,
        char[]? fileSystem, int fileSystemSize);
}
