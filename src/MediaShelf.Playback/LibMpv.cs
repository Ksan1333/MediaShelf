using System.Runtime.InteropServices;

namespace MediaShelf.Playback;

/// <summary>
/// libmpv の client API（include/mpv/client.h、API 2.x）のうち使う分だけ（ADR 0001）。
/// libmpv-2.dll は exe の隣に置く（LGPL のため単一ファイルに含めず、差し替えられるようにする）。
/// </summary>
internal static partial class LibMpv
{
    private const string Library = "libmpv-2";

    public enum Format
    {
        None = 0,
        String = 1,
        Flag = 3,
        Int64 = 4,
        Double = 5,
    }

    public enum EventId
    {
        None = 0,
        Shutdown = 1,
        StartFile = 6,
        EndFile = 7,
        FileLoaded = 8,
        PlaybackRestart = 21,
        PropertyChange = 22,
    }

    public enum EndFileReason
    {
        Eof = 0,
        Stop = 2,
        Quit = 3,
        Error = 4,
        Redirect = 5,
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct Event
    {
        public EventId EventId;
        public int Error;
        public ulong ReplyUserdata;
        public nint Data;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct EventProperty
    {
        public nint Name;
        public Format Format;
        public nint Data;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct EventEndFile
    {
        public EndFileReason Reason;
        public int Error;
        public long PlaylistEntryId;
        public long PlaylistInsertId;
        public int PlaylistInsertNumEntries;
    }

    [LibraryImport(Library)]
    public static partial nint mpv_create();

    [LibraryImport(Library)]
    public static partial int mpv_initialize(nint handle);

    /// <summary>コアを止めて破棄する。mpv_wait_event と同時に呼ばない（イベントのスレッドから呼ぶ）。</summary>
    [LibraryImport(Library)]
    public static partial void mpv_terminate_destroy(nint handle);

    [LibraryImport(Library)]
    public static partial nint mpv_error_string(int error);

    [LibraryImport(Library, StringMarshalling = StringMarshalling.Utf8)]
    public static partial int mpv_set_option_string(nint handle, string name, string data);

    [LibraryImport(Library, StringMarshalling = StringMarshalling.Utf8)]
    public static partial int mpv_observe_property(nint handle, ulong replyUserdata, string name, Format format);

    [LibraryImport(Library)]
    public static partial int mpv_command(nint handle, nint[] args);

    [LibraryImport(Library)]
    public static partial int mpv_command_async(nint handle, ulong replyUserdata, nint[] args);

    [LibraryImport(Library)]
    public static partial nint mpv_wait_event(nint handle, double timeout);

    public static string ErrorText(int error) => Marshal.PtrToStringUTF8(mpv_error_string(error)) ?? error.ToString();

    /// <summary>NULL 終端の UTF-8 文字列の配列を作って command を呼ぶ（mpv は呼び出し中に引数を複写する）。</summary>
    public static int Command(nint handle, bool wait, IReadOnlyList<string> args)
    {
        var argv = new nint[args.Count + 1];
        try
        {
            for (var i = 0; i < args.Count; i++)
                argv[i] = Marshal.StringToCoTaskMemUTF8(args[i]);
            return wait ? mpv_command(handle, argv) : mpv_command_async(handle, 0, argv);
        }
        finally
        {
            foreach (var arg in argv)
                Marshal.FreeCoTaskMem(arg);
        }
    }
}
