using System.IO.Compression;
using System.Runtime.InteropServices;
using MediaShelf.Core.Model;

namespace MediaShelf.Playback;

/// <summary>
/// ZIP の中の音声・動画を、展開せずに再生する（音声作品の ZIP。§5.6）。
/// mpv の ZIP 読み込みは UTF-8 でないエントリ名（DLsite の ZIP に多い Shift_JIS）を探せないため、
/// アプリがエントリを開いて mpv に渡す（mpv_stream_cb_add_ro）。ディスクには書き出さない。
/// 圧縮されたエントリは前へしか読めないので、後ろへのシークは先頭から読み直す。
/// </summary>
public static unsafe class ZipMedia
{
    public const string Protocol = "mediashelf-zip";

    /// <summary>ZIP の中の 1 つのファイルを指す再生用の URL（mediashelf-zip://ZIP のパス|エントリ名）。</summary>
    public static string Url(string zipPath, string entryName) =>
        $"{Protocol}://{Uri.EscapeDataString(zipPath)}|{Uri.EscapeDataString(entryName)}";

    public static bool TryParse(string url, out string zipPath, out string entryName)
    {
        (zipPath, entryName) = ("", "");
        var prefix = Protocol + "://";
        if (!url.StartsWith(prefix, StringComparison.Ordinal) || url.IndexOf('|', prefix.Length) is not (var bar and > 0))
            return false;
        zipPath = Uri.UnescapeDataString(url[prefix.Length..bar]);
        entryName = Uri.UnescapeDataString(url[(bar + 1)..]);
        return zipPath.Length > 0 && entryName.Length > 0;
    }

    /// <summary>mpv に「mediashelf-zip://」を登録する（mpv_initialize の後）。</summary>
    /// <summary>この ZIP を読む前に待つ（詰まるディスクのまね。テスト用）。</summary>
    internal static System.Collections.Concurrent.ConcurrentDictionary<string, Action> SlowDisks { get; } = new(StringComparer.OrdinalIgnoreCase);

    internal static int Register(nint handle) =>
        LibMpv.mpv_stream_cb_add_ro(handle, Protocol, 0, &Open);

    [UnmanagedCallersOnly]
    private static int Open(nint userData, byte* uri, LibMpv.StreamCallbacks* info)
    {
        try
        {
            if (!TryParse(Marshal.PtrToStringUTF8((nint)uri) ?? "", out var zipPath, out var entryName))
                return LibMpv.ErrorLoadingFailed;
            var reader = EntryReader.Open(zipPath, entryName);
            if (reader is null)
                return LibMpv.ErrorLoadingFailed;
            info->Cookie = GCHandle.ToIntPtr(GCHandle.Alloc(reader));
            info->Read = &Read;
            info->Seek = &Seek;
            info->Size = &Size;
            info->Close = &Close;
            info->Cancel = null;
            return 0;
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return LibMpv.ErrorLoadingFailed;
        }
    }

    private static EntryReader Reader(nint cookie) => (EntryReader)GCHandle.FromIntPtr(cookie).Target!;

    [UnmanagedCallersOnly]
    private static long Read(nint cookie, byte* buffer, ulong count)
    {
        try
        {
            return Reader(cookie).Read(new Span<byte>(buffer, (int)Math.Min(count, int.MaxValue)));
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or ObjectDisposedException)
        {
            return -1;
        }
    }

    [UnmanagedCallersOnly]
    private static long Seek(nint cookie, long offset)
    {
        try
        {
            return Reader(cookie).Seek(offset) ? offset : LibMpv.ErrorGeneric;
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or ObjectDisposedException)
        {
            return LibMpv.ErrorGeneric;
        }
    }

    [UnmanagedCallersOnly]
    private static long Size(nint cookie) => Reader(cookie).Length;

    [UnmanagedCallersOnly]
    private static void Close(nint cookie)
    {
        var handle = GCHandle.FromIntPtr(cookie);
        (handle.Target as EntryReader)?.Dispose();
        handle.Free();
    }

    /// <summary>ZIP の 1 エントリを読む。シークできないエントリは、前へは読み飛ばし、後ろへは開き直す。</summary>
    internal sealed class EntryReader : IDisposable
    {
        private readonly ZipArchive _archive;
        private readonly ZipArchiveEntry _entry;
        private readonly Lock _gate = new();
        private Stream _stream;
        private long _position;
        private Action? _beforeRead;

        private EntryReader(ZipArchive archive, ZipArchiveEntry entry)
        {
            (_archive, _entry) = (archive, entry);
            _stream = entry.Open();
        }

        public long Length => _entry.Length;

        public static EntryReader? Open(string zipPath, string entryName)
        {
            var archive = ZipNames.OpenRead(zipPath);
            try
            {
                var entry = archive.GetEntry(entryName);
                if (entry is null || ZipNames.IsDirectory(entry))
                {
                    archive.Dispose();
                    return null;
                }
                return new EntryReader(archive, entry) { _beforeRead = SlowDisks.GetValueOrDefault(zipPath) };
            }
            catch
            {
                archive.Dispose();
                throw;
            }
        }

        public int Read(Span<byte> buffer)
        {
            _beforeRead?.Invoke();
            lock (_gate)
            {
                var read = _stream.Read(buffer);
                _position += read;
                return read;
            }
        }

        public bool Seek(long offset)
        {
            if (offset < 0 || offset > Length)
                return false;
            lock (_gate)
            {
                if (_stream.CanSeek)
                {
                    _position = _stream.Seek(offset, SeekOrigin.Begin);
                    return true;
                }
                if (offset < _position)
                {
                    _stream.Dispose();
                    _stream = _entry.Open();
                    _position = 0;
                }
                var skip = new byte[81920];
                while (_position < offset)
                {
                    var read = _stream.Read(skip, 0, (int)Math.Min(skip.Length, offset - _position));
                    if (read == 0)
                        return false;
                    _position += read;
                }
                return true;
            }
        }

        public void Dispose()
        {
            lock (_gate)
            {
                _stream.Dispose();
                _archive.Dispose();
            }
        }
    }
}
