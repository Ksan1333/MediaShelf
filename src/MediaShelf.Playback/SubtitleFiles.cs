using System.Runtime.InteropServices;

namespace MediaShelf.Playback;

/// <summary>
/// 動画の隣にある、同じ名前で始まる字幕のファイル（「動画名.ass」「動画名.ja.srt」など）を探す。
/// 再生部品に任せると、動画を開くたびにフォルダーの全部のファイルの名前を読み終えるまで、映像が始まらない
/// （HDD の何千ものファイルのあるフォルダーで数秒。保存と重なると 20 秒を超えた）。ここでは、始まってから、名前の合うものだけを引く。
/// </summary>
internal static partial class SubtitleFiles
{
    private static readonly HashSet<string> Extensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".ass", ".idx", ".lrc", ".mks", ".pgs", ".rt", ".sbv", ".scc", ".smi", ".srt", ".ssa", ".sub", ".sup", ".utf", ".utf8", ".utf-8", ".vtt",
    };

    /// <summary>合うもの（動画と同じ名前 → 後ろに言葉の付いたもの の順）。読めなければ空。</summary>
    public static IReadOnlyList<(string Path, string? Language)> Find(string video)
    {
        if (video.Contains("://", StringComparison.Ordinal) || Path.GetDirectoryName(video) is not { Length: > 0 } folder)
            return [];
        var name = Path.GetFileNameWithoutExtension(video);
        List<string> files;
        try
        {
            files = Names(folder, name).Where(f => f.StartsWith(name, StringComparison.OrdinalIgnoreCase) && Extensions.Contains(Path.GetExtension(f))).ToList();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return [];
        }
        // 絵の字幕（.idx と .sub の組）は、.idx だけを足す
        files.RemoveAll(f => Path.GetExtension(f).Equals(".sub", StringComparison.OrdinalIgnoreCase)
            && files.Contains(Path.ChangeExtension(f, ".idx"), StringComparer.OrdinalIgnoreCase));
        return files.Select(f => (File: f, After: Path.GetFileNameWithoutExtension(f) is { } stem && stem.Length > name.Length ? stem[name.Length..] : ""))
            .OrderBy(f => f.After.Length > 0).ThenBy(f => f.File, StringComparer.OrdinalIgnoreCase)
            .Select(f => (Path.Combine(folder, f.File), LanguageOf(f.After))).ToList();
    }

    /// <summary>「.ja」「.ja-JP」「[jpn]」のような、名前の後ろの言葉の印。</summary>
    internal static string? LanguageOf(string rest)
    {
        var last = rest.TrimEnd(']', ')').Split('.', '[', '(', ' ', '_')[^1];
        var code = last.Split('-')[0];
        return code.Length is 2 or 3 && code.All(char.IsAsciiLetter) ? last : null;
    }

    private static IEnumerable<string> Names(string folder, string start)
    {
        if (!OperatingSystem.IsWindows())
            return Directory.EnumerateFiles(folder).Select(f => Path.GetFileName(f)!);
        return NamesStartingWith(folder, start);
    }

    /// <summary>
    /// 名前の初めが合うものだけを、ファイルシステムに引かせる（NTFS は名前の順の索引から、合う所だけを読む）。
    /// .NET の Directory.EnumerateFiles は、型を渡しても全部の名前を読んでから選ぶので使わない。
    /// </summary>
    private static List<string> NamesStartingWith(string folder, string start)
    {
        const int invalid = -1, basicInfo = 1, nameMatch = 0, directory = 0x10;
        var found = new List<string>();
        var handle = FindFirstFileExW(Long(Path.Combine(folder, start + "*")), basicInfo, out var data, nameMatch, 0, 0);
        if (handle == invalid)
            return found;
        try
        {
            do
            {
                if ((data.Attributes & directory) == 0)
                    found.Add(data.Name);
            }
            while (FindNextFileW(handle, out data));
        }
        finally
        {
            FindClose(handle);
        }
        return found;
    }

    /// <summary>260 文字を超えるパスも引けるようにする。</summary>
    private static string Long(string path) => path.StartsWith(@"\\", StringComparison.Ordinal) ? path : @"\\?\" + Path.GetFullPath(path);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode, Pack = 4)] // 日時（FILETIME）は 4 バイト境界
    private struct FindData
    {
        public uint Attributes;
        public long Created, Accessed, Written;
        public uint SizeHigh, SizeLow, Reserved0, Reserved1;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string Name;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 14)] public string ShortName;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern nint FindFirstFileExW(string pattern, int infoLevel, out FindData data, int search, nint filter, int flags);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool FindNextFileW(nint handle, out FindData data);

    [DllImport("kernel32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool FindClose(nint handle);
}
