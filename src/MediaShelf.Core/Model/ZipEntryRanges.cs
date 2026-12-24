using System.Buffers.Binary;

namespace MediaShelf.Core.Model;

/// <summary>
/// ZIP の中の無圧縮のファイルが、ZIP の中のどこにあるか（中身の始まりと大きさ）。
/// 巻ごとの書庫をまとめた ZIP（ADR 0015。中の巻は無圧縮）の巻を、一時フォルダーに取り出さずに、ZIP の中の場所から直接読むのに使う
/// （2026-12-01 ユーザー指摘「ビュワーのサイドバーでクリックしてもなかなか漫画が開かない。読み込みが遅い」: 前は開くたびに、すべての巻を取り出していた）。
/// .NET の ZipArchive は場所を教えず、無圧縮でも途中へ飛べないので、目録（セントラルディレクトリ）を自分で読む。
/// </summary>
public static class ZipEntryRanges
{
    /// <summary>
    /// 中のファイル（フォルダーの項目は除く。ZipArchive.Entries からフォルダーを除いた並びと同じ順）の場所。
    /// 圧縮されたもの・パスワード付きのものは null。ZIP として読めなければ InvalidDataException。
    /// </summary>
    public static IReadOnlyList<(long Offset, long Length)?> Of(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1 << 16);
        var (directoryOffset, directorySize, count) = FindDirectory(stream);
        if (directorySize > 256L * 1024 * 1024)
            throw new InvalidDataException("ZIP の目録が大きすぎます");
        var directory = new byte[directorySize];
        stream.Position = directoryOffset;
        stream.ReadExactly(directory);
        var result = new List<(long, long)?>();
        var header = new byte[30];
        var at = 0;
        for (long k = 0; k < count; k++)
        {
            if (at + 46 > directory.Length || BinaryPrimitives.ReadUInt32LittleEndian(directory.AsSpan(at)) != 0x02014b50)
                throw new InvalidDataException("ZIP の目録が壊れています");
            var span = directory.AsSpan(at);
            var flags = BinaryPrimitives.ReadUInt16LittleEndian(span[8..]);
            var method = BinaryPrimitives.ReadUInt16LittleEndian(span[10..]);
            long compressed = BinaryPrimitives.ReadUInt32LittleEndian(span[20..]);
            long length = BinaryPrimitives.ReadUInt32LittleEndian(span[24..]);
            int nameLength = BinaryPrimitives.ReadUInt16LittleEndian(span[28..]);
            int extraLength = BinaryPrimitives.ReadUInt16LittleEndian(span[30..]);
            int commentLength = BinaryPrimitives.ReadUInt16LittleEndian(span[32..]);
            long local = BinaryPrimitives.ReadUInt32LittleEndian(span[42..]);
            if (at + 46 + nameLength + extraLength + commentLength > directory.Length)
                throw new InvalidDataException("ZIP の目録が壊れています");
            var name = span.Slice(46, nameLength);
            ReadZip64(span.Slice(46 + nameLength, extraLength), ref length, ref compressed, ref local);
            at += 46 + nameLength + extraLength + commentLength;
            // フォルダーの項目（名前が / か \ で終わる。Shift_JIS の 2 バイト目の \ は、名前の最後には来ない）
            if (nameLength > 0 && (name[^1] == (byte)'/' || name[^1] == (byte)'\\'))
                continue;
            if (method != 0 || (flags & 1) != 0 || compressed != length)
            {
                result.Add(null);
                continue;
            }
            stream.Position = local;
            stream.ReadExactly(header);
            if (BinaryPrimitives.ReadUInt32LittleEndian(header) != 0x04034b50)
                throw new InvalidDataException("ZIP のファイルの見出しが壊れています");
            var dataOffset = local + 30 + BinaryPrimitives.ReadUInt16LittleEndian(header.AsSpan(26)) + BinaryPrimitives.ReadUInt16LittleEndian(header.AsSpan(28));
            if (dataOffset + length > stream.Length)
                throw new InvalidDataException("ZIP の中のファイルが ZIP の外にはみ出しています");
            result.Add((dataOffset, length));
        }
        return result;
    }

    /// <summary>目録の場所・大きさ・数（ZIP64 にも対応）。</summary>
    private static (long Offset, long Size, long Count) FindDirectory(FileStream stream)
    {
        var tailLength = (int)Math.Min(stream.Length, 22 + 65535 + 20);
        var tail = new byte[tailLength];
        stream.Position = stream.Length - tailLength;
        stream.ReadExactly(tail);
        for (var at = tailLength - 22; at >= 0; at--)
        {
            if (BinaryPrimitives.ReadUInt32LittleEndian(tail.AsSpan(at)) != 0x06054b50)
                continue;
            long count = BinaryPrimitives.ReadUInt16LittleEndian(tail.AsSpan(at + 10));
            long size = BinaryPrimitives.ReadUInt32LittleEndian(tail.AsSpan(at + 12));
            long offset = BinaryPrimitives.ReadUInt32LittleEndian(tail.AsSpan(at + 16));
            if ((count == 0xFFFF || size == 0xFFFFFFFF || offset == 0xFFFFFFFF) && at >= 20
                && BinaryPrimitives.ReadUInt32LittleEndian(tail.AsSpan(at - 20)) == 0x07064b50)
            {
                var zip64 = (long)BinaryPrimitives.ReadUInt64LittleEndian(tail.AsSpan(at - 20 + 8));
                var record = new byte[56];
                stream.Position = zip64;
                stream.ReadExactly(record);
                if (BinaryPrimitives.ReadUInt32LittleEndian(record) != 0x06064b50)
                    throw new InvalidDataException("ZIP64 の目録が壊れています");
                count = (long)BinaryPrimitives.ReadUInt64LittleEndian(record.AsSpan(32));
                size = (long)BinaryPrimitives.ReadUInt64LittleEndian(record.AsSpan(40));
                offset = (long)BinaryPrimitives.ReadUInt64LittleEndian(record.AsSpan(48));
            }
            if (offset < 0 || size < 0 || offset + size > stream.Length)
                throw new InvalidDataException("ZIP の目録の場所が壊れています");
            return (offset, size, count);
        }
        throw new InvalidDataException("ZIP の目録が見つかりません");
    }

    /// <summary>ZIP64 の追加の欄（0x0001）: 0xFFFFFFFF にした欄だけが、展開後・圧縮後・見出しの場所の順に入っている。</summary>
    private static void ReadZip64(ReadOnlySpan<byte> extra, ref long length, ref long compressed, ref long local)
    {
        while (extra.Length >= 4)
        {
            var id = BinaryPrimitives.ReadUInt16LittleEndian(extra);
            int size = BinaryPrimitives.ReadUInt16LittleEndian(extra[2..]);
            if (4 + size > extra.Length)
                return;
            if (id == 0x0001)
            {
                var data = extra.Slice(4, size);
                var at = 0;
                if (length == 0xFFFFFFFF && at + 8 <= data.Length)
                {
                    length = (long)BinaryPrimitives.ReadUInt64LittleEndian(data[at..]);
                    at += 8;
                }
                if (compressed == 0xFFFFFFFF && at + 8 <= data.Length)
                {
                    compressed = (long)BinaryPrimitives.ReadUInt64LittleEndian(data[at..]);
                    at += 8;
                }
                if (local == 0xFFFFFFFF && at + 8 <= data.Length)
                    local = (long)BinaryPrimitives.ReadUInt64LittleEndian(data[at..]);
                return;
            }
            extra = extra[(4 + size)..];
        }
    }
}

/// <summary>ファイルの一部（offset から length バイト）だけを読む、途中へ飛べるストリーム（ほかのアプリの読み書き・削除は妨げない）。</summary>
public sealed class FileRangeStream : Stream
{
    private readonly Lock _gate = new();
    private readonly long _offset;
    private readonly long _length;
    /// <summary>開いたときのファイルの大きさと更新日時（手放している間に替わったファイルを読まない）。</summary>
    private readonly (long Length, DateTime Written) _stamp;
    /// <summary>手放している間は null（<see cref="HeldFiles"/>）。</summary>
    private FileStream? _file;
    private bool _disposed;
    private long _position;

    public FileRangeStream(string path, long offset, long length)
        : this(path, offset, (long?)length)
    {
    }

    private FileRangeStream(string path, long offset, long? length)
    {
        FilePath = path;
        HeldFiles.Add(this);
        try
        {
            _file = Open();
            _stamp = StampOf(_file);
        }
        catch
        {
            HeldFiles.Remove(this);
            throw;
        }
        _offset = offset;
        _length = length ?? _stamp.Length;
    }

    /// <summary>ファイルの全体を読む。</summary>
    public static FileRangeStream Whole(string path) => new(path, 0, (long?)null);

    /// <summary>今の場所（開いたままフォルダーを動かすと、動かした先になる）。</summary>
    internal string FilePath { get; private set; }

    private FileStream Open() => new(FilePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1 << 16);

    private static (long, DateTime) StampOf(FileStream file) => (file.Length, File.GetLastWriteTimeUtc(file.SafeFileHandle));

    /// <summary>ファイルを手放す（次に読むときに開き直す）。</summary>
    internal void LetGo()
    {
        lock (_gate)
        {
            _file?.Dispose();
            _file = null;
        }
    }

    internal void Moved(string path)
    {
        lock (_gate)
            FilePath = path;
    }

    /// <summary>手放していたファイルを開き直す。</summary>
    private FileStream Reopen()
    {
        FileStream file;
        try
        {
            file = Open();
        }
        catch (UnauthorizedAccessException ex)
        {
            throw new IOException(ex.Message, ex);
        }
        if (StampOf(file) == _stamp)
            return file;
        file.Dispose();
        throw new IOException($"「{Path.GetFileName(FilePath)}」は、読んでいる間に変わりました");
    }

    public override bool CanRead => true;
    public override bool CanSeek => true;
    public override bool CanWrite => false;
    public override long Length => _length;

    public override long Position
    {
        get => _position;
        set => _position = Math.Clamp(value, 0, _length);
    }

    public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

    public override int Read(Span<byte> buffer)
    {
        var left = _length - _position;
        if (left <= 0)
            return 0;
        if (buffer.Length > left)
            buffer = buffer[..(int)left];
        while (true)
        {
            lock (_gate)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                if (_file is not null || !HeldFiles.IsMoving(FilePath))
                {
                    _file ??= Reopen();
                    _file.Position = _offset + _position;
                    var read = _file.Read(buffer);
                    _position += read;
                    return read;
                }
            }
            HeldFiles.WaitWhileMoving(FilePath); // 鍵の外で待つ（動かす側がこのファイルを手放せるように）
        }
    }

    public override long Seek(long offset, SeekOrigin origin)
    {
        Position = origin switch
        {
            SeekOrigin.Begin => offset,
            SeekOrigin.Current => _position + offset,
            _ => _length + offset,
        };
        return _position;
    }

    public override void Flush()
    {
    }

    public override void SetLength(long value) => throw new NotSupportedException();

    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            HeldFiles.Remove(this);
            lock (_gate)
            {
                _disposed = true;
                _file?.Dispose();
                _file = null;
            }
        }
        base.Dispose(disposing);
    }
}
