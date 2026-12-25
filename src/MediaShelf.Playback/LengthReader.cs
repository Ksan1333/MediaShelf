using System.Buffers.Binary;
using System.Globalization;
using System.Runtime.InteropServices;

namespace MediaShelf.Playback;

/// <summary>
/// 曲の長さを読む（音は出さない。mp3・wav・ZIP の中の曲も、再生と同じ mpv で読むので、再生バーの長さと同じになる）。
/// 1 つの mpv を使い回す。画面のスレッドでは呼ばない。
/// </summary>
public sealed class LengthReader : IDisposable
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(20);

    private nint _handle;

    public LengthReader()
    {
        _handle = LibMpv.mpv_create();
        if (_handle == 0)
            return;
        foreach (var (name, value) in new[]
        {
            ("config", "no"), ("load-scripts", "no"), ("ytdl", "no"), ("terminal", "no"), ("resume-playback", "no"), ("save-position-on-quit", "no"), ("sub-auto", "no"), ("audio-file-auto", "no"),
            ("idle", "yes"), ("pause", "yes"), ("vid", "no"), ("sid", "no"), ("vo", "null"), ("ao", "null"), ("cache", "no"), ("cover-art-auto", "no"),
        })
        {
            if (LibMpv.mpv_set_option_string(_handle, name, value) < 0)
            {
                Dispose();
                return;
            }
        }
        if (LibMpv.mpv_initialize(_handle) < 0 || ZipMedia.Register(_handle) < 0)
            Dispose();
    }

    /// <summary>長さ（秒）。読めなければ null。</summary>
    public double? Read(string path, CancellationToken cancel) => WaveSeconds(path)
        ?? (Load(path, cancel) && double.TryParse(LibMpv.Property(_handle, "duration"), CultureInfo.InvariantCulture, out var seconds) && seconds > 0 ? seconds : null);

    /// <summary>動画の大きさ（見える向き）。映像がない・読めないなら null。映像は 1 コマも作らないので速い。</summary>
    public (int Width, int Height)? ReadSize(string path, CancellationToken cancel)
    {
        if (!Load(path, cancel))
            return null;
        for (var i = 0; i < Number("track-list/count"); i++)
        {
            var track = $"track-list/{i}/";
            var (width, height) = (Number(track + "demux-w"), Number(track + "demux-h"));
            if (LibMpv.Property(_handle, track + "type") == "video" && LibMpv.Property(_handle, track + "albumart") != "yes" && width > 0 && height > 0)
                return Number(track + "demux-rotation") is 90 or 270 ? (height, width) : (width, height);
        }
        return null;

        int Number(string name) => int.TryParse(LibMpv.Property(_handle, name), CultureInfo.InvariantCulture, out var value) ? value : 0;
    }

    private bool Load(string path, CancellationToken cancel)
    {
        if (_handle == 0)
            return false;
        LibMpv.Command(_handle, wait: true, ["loadfile", path]);
        var until = DateTime.UtcNow + Patience;
        var started = false;
        while (!cancel.IsCancellationRequested && DateTime.UtcNow < until)
        {
            var e = Marshal.PtrToStructure<LibMpv.Event>(LibMpv.mpv_wait_event(_handle, 0.5));
            switch (e.EventId)
            {
                case LibMpv.EventId.StartFile:
                    started = true;
                    break;
                case LibMpv.EventId.FileLoaded when started:
                    return true;
                case LibMpv.EventId.EndFile when started: // 前の曲の終わりは、始まりより先に届く
                case LibMpv.EventId.Shutdown:
                    return false;
            }
        }
        return false;
    }

    /// <summary>wav は先頭に長さが書いてあるので、そこだけを読む（mpv で開くと、混んでいるディスクで 5 倍かかる）。wav でなければ null。</summary>
    private static double? WaveSeconds(string path)
    {
        if (!Path.GetExtension(path).Equals(".wav", StringComparison.OrdinalIgnoreCase) || path.StartsWith(ZipMedia.Protocol, StringComparison.Ordinal))
            return null;
        try
        {
            using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            Span<byte> head = stackalloc byte[24];
            if (file.ReadAtLeast(head[..12], 12, false) < 12 || !head[..4].SequenceEqual("RIFF"u8) || !head[8..12].SequenceEqual("WAVE"u8))
                return null;
            var rate = 0u;
            for (var at = 12L; at + 8 <= file.Length;)
            {
                file.Position = at;
                var read = file.ReadAtLeast(head, head.Length, false);
                var size = BinaryPrimitives.ReadUInt32LittleEndian(head[4..]);
                if (head[..4].SequenceEqual("fmt "u8) && read >= 20)
                    rate = BinaryPrimitives.ReadUInt32LittleEndian(head[16..]); // 1 秒のバイト数
                else if (head[..4].SequenceEqual("data"u8))
                    return rate > 0 && Math.Min(size, file.Length - at - 8) is > 0 and var bytes ? (double)bytes / rate : null;
                at += 8L + size + (size & 1);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // mpv で読めるかもしれない
        }
        return null;
    }

    public void Dispose()
    {
        if (_handle != 0)
            LibMpv.mpv_terminate_destroy(_handle);
        _handle = 0;
    }
}
