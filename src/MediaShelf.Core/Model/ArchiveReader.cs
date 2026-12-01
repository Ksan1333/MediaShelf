using System.IO.Compression;
using SharpCompress.Archives;
using SharpCompress.Archives.Rar;
using SharpCompress.Archives.SevenZip;
using SharpCompress.Common;
using SharpCompress.Readers;

namespace MediaShelf.Core.Model;

/// <summary>
/// 書庫の中のファイル（フォルダーは入れない）。Index は書庫の中の並び（<see cref="ArchiveReader.Items"/> の位置。
/// ソリッドの書庫は、この順にしか速く読めない）。FullName は書庫の中のパス（区切りは書庫のまま）。
/// </summary>
public sealed record ArchiveItem(int Index, string FullName, long Length, long CompressedLength, bool Encrypted, DateTime? ModifiedUtc)
{
    /// <summary>ファイル名（最後の区切りのあと）。</summary>
    public string Name => FullName[(FullName.LastIndexOfAny(['/', '\\']) + 1)..];
}

/// <summary>
/// 書庫（ZIP・RAR・7z）を読み取り専用で開いたもの（ADR 0009。2026-11-28）。ディスクへの展開・中のファイルの実行はしない。
/// ZIP は .NET の標準（名前は UTF-8 の印がなければ Shift_JIS。<see cref="ZipNames"/>）、RAR・7z は SharpCompress で読む
/// （古い RAR の Unicode でない名前も Shift_JIS として読む）。
/// 読めない書庫（壊れている・名前までパスワードで隠してある・分割された書庫の一部）は、開くときに InvalidDataException（Message は画面に出せる文）。
/// 中身を読む途中で壊れていると分かったときも、ストリームの Read が InvalidDataException を投げる（ディスクの IOException はそのまま）。
/// 1 つの書庫を複数のスレッドから同時に読まない（呼ぶ側が鍵をかける）。ほかのアプリの読み書き・削除は妨げない。
/// </summary>
public sealed class ArchiveReader : IDisposable
{
    /// <summary>書庫をもう 1 回開く（ソリッドの書庫を先頭から読み直すとき）。</summary>
    private readonly Func<Stream>? _open;
    private readonly ZipArchive? _zip;
    private readonly IReadOnlyList<ZipArchiveEntry> _zipEntries = [];
    private readonly IArchive? _archive;
    private readonly IReadOnlyList<IArchiveEntry> _entries = [];

    private ArchiveReader(ArchiveFormat format, ZipArchive zip)
    {
        Format = format;
        _zip = zip;
        _zipEntries = zip.Entries.Where(e => !ZipNames.IsDirectory(e)).ToList();
        Items = _zipEntries.Select((e, i) => new ArchiveItem(i, e.FullName, e.Length, e.CompressedLength, e.IsEncrypted, e.LastWriteTime.UtcDateTime))
            .ToList();
    }

    private ArchiveReader(ArchiveFormat format, Func<Stream> open, IArchive archive, IReadOnlyList<IArchiveEntry> entries)
    {
        Format = format;
        _open = open;
        _archive = archive;
        _entries = entries;
        IsSolid = archive.IsSolid;
        // 7z の中身のない（0 バイトの）項目は、パスワードがなくても「暗号化」と報告されるので、中身のあるものだけを見る
        Items = entries.Select((e, i) => new ArchiveItem(i, e.Key ?? "", Math.Max(0, e.Size), Math.Max(0, e.CompressedSize), e.IsEncrypted && e.Size > 0,
            e.LastModifiedTime is { } time ? time.ToUniversalTime() : null)).ToList();
    }

    public ArchiveFormat Format { get; }

    /// <summary>中のファイル（フォルダーは入れない。書庫の中の並び）。</summary>
    public IReadOnlyList<ArchiveItem> Items { get; }

    /// <summary>
    /// ソリッドの書庫（前のファイルから順に展開しないと中身が出ない）。<see cref="OpenItem"/> は前のファイルを読み飛ばすぶん遅いので、
    /// いくつものファイルを読むときは <see cref="InOrder"/> を使う。
    /// </summary>
    public bool IsSolid { get; }

    /// <summary>
    /// 書庫を開いて目録を読む。形式は中身の先頭の印で決める（<see cref="ArchiveFormats.Detect"/>）。
    /// 書庫でない拡張子・読めない書庫は InvalidDataException。見つからない・開けないファイルは IOException など。
    /// </summary>
    public static ArchiveReader Open(string path)
    {
        var format = ArchiveFormats.Detect(path);
        if (format == ArchiveFormat.Zip)
            return new ArchiveReader(format, ZipNames.OpenRead(path));
        if (format is not (ArchiveFormat.Rar or ArchiveFormat.SevenZip))
            throw new InvalidDataException($"「{Path.GetFileName(path)}」は読める書庫（ZIP・RAR・7z）ではありません");
        return OpenSharp(format, () => new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete));
    }

    /// <summary>
    /// 途中へ飛べるストリームの書庫を開く（まとめた ZIP の中の巻を、取り出さずに読む。<see cref="ZipEntryRanges"/>）。
    /// open は開くたびに新しいストリームを返すこと（ソリッドの書庫は読み直すときにもう 1 回開く）。形式は中身の先頭の印で決め、分からなければ name の拡張子。
    /// </summary>
    public static ArchiveReader Open(Func<Stream> open, string name)
    {
        ArchiveFormat format;
        using (var head = open())
        {
            Span<byte> bytes = stackalloc byte[6];
            var read = head.ReadAtLeast(bytes, bytes.Length, throwOnEndOfStream: false);
            format = ArchiveFormats.Sniff(bytes[..read]) ?? ArchiveFormats.Of(name);
        }
        if (format == ArchiveFormat.Zip)
        {
            var stream = open();
            try
            {
                return new ArchiveReader(format, new ZipArchive(stream, ZipArchiveMode.Read, leaveOpen: false, ZipNames.NameEncoding));
            }
            catch
            {
                stream.Dispose();
                throw;
            }
        }
        if (format is not (ArchiveFormat.Rar or ArchiveFormat.SevenZip))
            throw new InvalidDataException($"「{name}」は読める書庫（ZIP・RAR・7z）ではありません");
        return OpenSharp(format, open);
    }

    private static ArchiveReader OpenSharp(ArchiveFormat format, Func<Stream> open)
    {
        var label = ArchiveFormats.Label(format);
        var stream = open();
        IArchive? archive = null;
        try
        {
            archive = OpenSharp(format, stream);
            var entries = archive.Entries.Where(e => !e.IsDirectory).ToList(); // ここで目録を読む（壊れた書庫はここで分かる）
            // 分割された書庫の一部（1 つ目だけ・途中だけ）は中身がそろわない
            if (entries.Any(e => e.IsSplitAfter || e.VolumeIndexFirst != e.VolumeIndexLast) || archive.Volumes.Count() > 1)
                throw new InvalidDataException($"分割された {label} の一部なので読めません（すべての部分をそろえて展開してください）");
            return new ArchiveReader(format, open, archive, entries);
        }
        catch (Exception ex) when (ex is not InvalidDataException && IsFailure(ex))
        {
            var message = ex is CryptographicException || IsEncryptedArchive(archive)
                ? $"パスワード付きの {label} は読めません"
                : $"{label} が壊れているため読めません";
            archive?.Dispose();
            stream.Dispose();
            throw new InvalidDataException(message, ex);
        }
        catch
        {
            archive?.Dispose();
            stream.Dispose();
            throw;
        }
    }

    /// <summary>
    /// 1 つのファイルの中身を読むストリーム（ZIP・ソリッドでない書庫は、どの順に開いても速い）。
    /// ソリッドの書庫は、先頭から順に展開してそのファイルまで読み飛ばす（前のファイルの大きさのぶん時間がかかる）。
    /// </summary>
    public Stream OpenItem(ArchiveItem item)
    {
        if (_zip is not null)
            return _zipEntries[item.Index].Open();
        try
        {
            if (!IsSolid)
                return new GuardedStream(_entries[item.Index].OpenEntryStream(), null);
            var pass = SequentialPass.Open(this);
            try
            {
                var next = 0;
                var seen = new HashSet<int>();
                while (pass.Reader.MoveToNextEntry())
                {
                    if (pass.Reader.Entry.IsDirectory || Locate(pass.Reader.Entry.Key, ref next, seen) is not { } index)
                        continue;
                    if (index == item.Index)
                        return new GuardedStream(pass.Reader.OpenEntryStream(), pass, pass.Reader);
                }
            }
            catch
            {
                pass.Dispose();
                throw;
            }
            pass.Dispose();
            throw new InvalidDataException($"「{item.Name}」が {ArchiveFormats.Label(Format)} の中に見つかりません");
        }
        catch (Exception ex) when (ex is not InvalidDataException && IsFailure(ex))
        {
            throw new InvalidDataException(ex.Message, ex);
        }
    }

    /// <summary>
    /// 書庫の中の並びの順に、ファイルとその中身を読む（ソリッドの書庫も、先頭から 1 回展開するだけで全部読める）。
    /// 中身のストリームは、次のファイルに進むまでのあいだだけ使える。読まずに進んでもよい（読み飛ばす）。
    /// </summary>
    public IEnumerable<(ArchiveItem Item, Stream Content)> InOrder()
    {
        if (_zip is not null || !IsSolid)
        {
            foreach (var item in Items)
            {
                using var content = OpenItem(item);
                yield return (item, content);
            }
            yield break;
        }

        using var pass = Guard(() => SequentialPass.Open(this));
        var reader = pass.Reader;
        var next = 0;
        var seen = new HashSet<int>();
        while (Guard(reader.MoveToNextEntry))
        {
            if (reader.Entry.IsDirectory || Locate(reader.Entry.Key, ref next, seen) is not { } index)
                continue;
            var content = new GuardedStream(Guard(reader.OpenEntryStream), null);
            var resumed = false;
            try
            {
                yield return (Items[index], content);
                resumed = true;
            }
            finally
            {
                // 呼ぶ側が途中でやめた（列挙を閉じた）ときは、読みかけのファイルの残りを展開して読み飛ばさない
                if (!resumed)
                    reader.Cancel();
                content.Dispose();
            }
        }
    }

    private static IArchive OpenSharp(ArchiveFormat format, Stream stream)
    {
        var options = new ReaderOptions
        {
            LeaveStreamOpen = false,
            ArchiveEncoding = new ArchiveEncoding { Default = ZipNames.NameEncoding },
        };
        return format == ArchiveFormat.Rar ? RarArchive.Open(stream, options) : SevenZipArchive.Open(stream, options);
    }

    /// <summary>
    /// ソリッドの書庫を先頭から順に読む 1 回分。SharpCompress は同じ書庫から 2 回目の順の読み出しを作れない（Index was out of range）ので、
    /// 1 回ごとに書庫を開き直す（目録を読むだけなので速い）。閉じると書庫とファイルも閉じる。
    /// </summary>
    private sealed class SequentialPass : IDisposable
    {
        private readonly IArchive _archive;

        private SequentialPass(IArchive archive, IReader reader)
        {
            _archive = archive;
            Reader = reader;
        }

        public IReader Reader { get; }

        public static SequentialPass Open(ArchiveReader owner)
        {
            var stream = owner._open!();
            IArchive? archive = null;
            try
            {
                archive = OpenSharp(owner.Format, stream);
                return new SequentialPass(archive, archive.ExtractAllEntries());
            }
            catch
            {
                archive?.Dispose();
                stream.Dispose();
                throw;
            }
        }

        public void Dispose()
        {
            Reader.Dispose();
            _archive.Dispose();
        }
    }

    /// <summary>
    /// 順に読んでいる書庫のファイルが、<see cref="Items"/> のどれか（目録と同じ並びのはずだが、違っても名前で探す。同じ名前が 2 つあれば前から順に）。
    /// 見つからなければ null。
    /// </summary>
    private int? Locate(string? key, ref int next, HashSet<int> seen)
    {
        key ??= "";
        for (var pass = 0; pass < 2; pass++)
        {
            for (var i = pass == 0 ? next : 0; i < (pass == 0 ? Items.Count : Math.Min(next, Items.Count)); i++)
            {
                if (!seen.Contains(i) && Items[i].FullName == key)
                {
                    seen.Add(i);
                    next = i + 1;
                    return i;
                }
            }
        }
        return null;
    }

    public void Dispose()
    {
        _zip?.Dispose();
        _archive?.Dispose();
    }

    private static T Guard<T>(Func<T> action)
    {
        try
        {
            return action();
        }
        catch (Exception ex) when (ex is not InvalidDataException && IsFailure(ex))
        {
            throw new InvalidDataException(ex.Message, ex);
        }
    }

    /// <summary>
    /// 書庫の中身が読めないことを示す例外か（SharpCompress は壊れた書庫で、いろいろな種類の例外を投げる）。
    /// 途中で切れた書庫（ダウンロードの途中など。EndOfStreamException）も含める。
    /// ディスクの読み書きの失敗（ほかの IOException）・権限・メモリ不足・取り消しは含めない（そのまま伝える）。
    /// </summary>
    internal static bool IsFailure(Exception ex) =>
        ex is EndOfStreamException
        || ex is not (IOException or UnauthorizedAccessException or OutOfMemoryException or OperationCanceledException or ObjectDisposedException);

    private static bool IsEncryptedArchive(IArchive? archive)
    {
        try
        {
            return archive switch
            {
                RarArchive rar => rar.IsEncrypted,
                SevenZipArchive sevenZip => sevenZip.IsEncrypted,
                _ => false,
            };
        }
        catch (Exception ex) when (IsFailure(ex))
        {
            return false;
        }
    }

    /// <summary>
    /// SharpCompress のストリームの例外を InvalidDataException にそろえる（閉じるときに owner も閉じる）。
    /// cancel を渡したら、閉じるときに順の読み出しを止める（読みかけのまま閉じても、残りを展開して読み飛ばさない）。
    /// </summary>
    private sealed class GuardedStream(Stream inner, IDisposable? owner, IReader? cancel = null) : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            try
            {
                return inner.Read(buffer, offset, count);
            }
            catch (Exception ex) when (ex is not InvalidDataException && IsFailure(ex))
            {
                throw new InvalidDataException(ex.Message, ex);
            }
        }

        public override int Read(Span<byte> buffer)
        {
            try
            {
                return inner.Read(buffer);
            }
            catch (Exception ex) when (ex is not InvalidDataException && IsFailure(ex))
            {
                throw new InvalidDataException(ex.Message, ex);
            }
        }

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                try
                {
                    cancel?.Cancel();
                    inner.Dispose();
                }
                catch (Exception ex) when (IsFailure(ex))
                {
                    // 読みかけで閉じたときに残りを読み飛ばす途中で壊れていても、閉じることはできる
                }
                owner?.Dispose();
            }
            base.Dispose(disposing);
        }
    }
}
