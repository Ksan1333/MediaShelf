using System.Runtime.InteropServices;

namespace MediaShelf.Playback;

/// <summary>
/// libmpv の client API（include/mpv/client.h、API 2.x）のうち使う分だけ（ADR 0001）。
/// libmpv-2.dll は exe の隣に置く（LGPL のため単一ファイルに含めず、差し替えられるようにする）。
/// </summary>
internal static partial class LibMpv
{
    internal const string Library = "libmpv-2";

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
        LogMessage = 2,
        CommandReply = 5,
        StartFile = 6,
        EndFile = 7,
        FileLoaded = 8,
        ClientMessage = 16,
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

    /// <summary>script-message の引数（const char **）。</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct EventClientMessage
    {
        public int NumArgs;
        public nint Args;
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

    [StructLayout(LayoutKind.Sequential)]
    public struct EventLogMessage
    {
        public nint Prefix;
        public nint Level;
        public nint Text;
        public int LogLevel;

        /// <summary>失敗の記録（MPV_LOG_LEVEL_ERROR か、もっと重いもの）。</summary>
        public readonly bool IsError => LogLevel is > 0 and <= 20;
    }

    /// <summary>mpv_node（値の入れ物）。Value は形式ごとの中身か、その場所。</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct Node
    {
        public nint Value;
        public int Format;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct NodeList
    {
        public int Count;
        public nint Values;
        public nint Keys;
    }

    private const int NodeMap = 8;

    /// <summary>loadfile の返事から、開くファイルの番号（playlist_entry_id）を読む。なければ 0。</summary>
    public static long EntryOf(nint reply)
    {
        if (reply == 0 || Marshal.PtrToStructure<Node>(reply) is not { Format: NodeMap, Value: not 0 } result)
            return 0;
        var map = Marshal.PtrToStructure<NodeList>(result.Value);
        for (var i = 0; i < map.Count; i++)
        {
            if (Marshal.PtrToStringUTF8(Marshal.ReadIntPtr(map.Keys, i * nint.Size)) == "playlist_entry_id")
                return Marshal.PtrToStructure<Node>(map.Values + (i * Marshal.SizeOf<Node>())) is { Format: (int)Format.Int64 } id ? id.Value : 0;
        }
        return 0;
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

    [LibraryImport(Library, StringMarshalling = StringMarshalling.Utf8)]
    private static partial nint mpv_get_property_string(nint handle, string name);

    [LibraryImport(Library)]
    private static partial void mpv_free(nint data);

    /// <summary>今の値を文字で読む（まだ分からなければ null）。</summary>
    public static string? Property(nint handle, string name)
    {
        var data = mpv_get_property_string(handle, name);
        if (data == 0)
            return null;
        try
        {
            return Marshal.PtrToStringUTF8(data);
        }
        finally
        {
            mpv_free(data);
        }
    }

    [LibraryImport(Library)]
    public static partial int mpv_command(nint handle, nint[] args);

    [LibraryImport(Library)]
    public static partial int mpv_command_async(nint handle, ulong replyUserdata, nint[] args);

    [LibraryImport(Library)]
    public static partial nint mpv_wait_event(nint handle, double timeout);

    /// <summary>mpv_wait_event で待っている所を起こす（どのスレッドからでもよい）。</summary>
    [LibraryImport(Library)]
    public static partial void mpv_wakeup(nint handle);

    /// <summary>再生部品の記録を、この細かさから受け取る（「no」でやめる）。</summary>
    [LibraryImport(Library, StringMarshalling = StringMarshalling.Utf8)]
    public static partial int mpv_request_log_messages(nint handle, string minLevel);

    public const int ErrorLoadingFailed = -13;
    public const int ErrorGeneric = -20;

    /// <summary>include/mpv/stream_cb.h の mpv_stream_cb_info。関数は mpv の読み込みのスレッドから呼ばれる。</summary>
    [StructLayout(LayoutKind.Sequential)]
    public unsafe struct StreamCallbacks
    {
        public nint Cookie;
        public delegate* unmanaged<nint, byte*, ulong, long> Read;
        public delegate* unmanaged<nint, long, long> Seek;
        public delegate* unmanaged<nint, long> Size;
        public delegate* unmanaged<nint, void> Close;
        public delegate* unmanaged<nint, void> Cancel;
    }

    /// <summary>独自のプロトコル（protocol://…）を開く関数を登録する。</summary>
    [LibraryImport(Library, StringMarshalling = StringMarshalling.Utf8)]
    public static unsafe partial int mpv_stream_cb_add_ro(nint handle, string protocol, nint userData,
        delegate* unmanaged<nint, byte*, StreamCallbacks*, int> open);

    // ---- 映像をメモリに描く（include/mpv/render.h。ScreenPainter） ----

    public enum RenderParamType
    {
        None = 0,
        ApiType = 1,
        BlockForTargetTime = 12,
        SoftwareSize = 17,
        SoftwareFormat = 18,
        SoftwareStride = 19,
        SoftwarePointer = 20,
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct RenderParam
    {
        public RenderParamType Type;
        public nint Data;
    }

    /// <summary>mpv_render_context_update の結果: 描くコマがある。</summary>
    public const ulong RenderUpdateFrame = 1;

    [LibraryImport(Library)]
    public static unsafe partial int mpv_render_context_create(nint* context, nint handle, RenderParam* parameters);

    [LibraryImport(Library)]
    public static unsafe partial void mpv_render_context_set_update_callback(nint context, delegate* unmanaged[Cdecl]<nint, void> callback, nint data);

    [LibraryImport(Library)]
    public static partial ulong mpv_render_context_update(nint context);

    [LibraryImport(Library)]
    public static unsafe partial int mpv_render_context_render(nint context, RenderParam* parameters);

    [LibraryImport(Library)]
    public static partial void mpv_render_context_free(nint context);

    public static string ErrorText(int error) => Marshal.PtrToStringUTF8(mpv_error_string(error)) ?? error.ToString();

    /// <summary>NULL 終端の UTF-8 文字列の配列を作って command を呼ぶ（mpv は呼び出し中に引数を複写する）。待たないときは、reply を付けて返事（CommandReply）を受け取れる。</summary>
    public static int Command(nint handle, bool wait, IReadOnlyList<string> args, ulong reply = 0)
    {
        var argv = new nint[args.Count + 1];
        try
        {
            for (var i = 0; i < args.Count; i++)
                argv[i] = Marshal.StringToCoTaskMemUTF8(args[i]);
            return wait ? mpv_command(handle, argv) : mpv_command_async(handle, reply, argv);
        }
        finally
        {
            foreach (var arg in argv)
                Marshal.FreeCoTaskMem(arg);
        }
    }
}
