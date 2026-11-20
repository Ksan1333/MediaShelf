using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace MediaShelf.Core.Model;

/// <summary>
/// エクスプローラーと同じ名前の並び（2026-11-20 ユーザー指摘「ギャラリーの名前での並び順などがエクスプローラーの並び方と一致しない」）。
/// エクスプローラーの名前の並び（StrCmpLogicalW）は、CompareStringEx（ユーザーの既定のロケール・NORM_IGNORECASE | SORT_DIGITSASNUMBERS）と同じ
/// （この PC の ja-JP で、記号・数字・全角・かな・漢字などの 160 個の名前の全部の組で確かめた）。記号 → 数字（数として 1・2・10）→ 英字（大文字小文字は区別しない）
/// → かな（ひらがなとカタカナは音で混ぜる）→ 漢字（ja-JP は読みの順）。ハイフンとアポストロフィは飛ばして比べる（「co-op」は「coop」の隣）。
/// ただし CompareStringEx は、丸数字（①②）と数字が混ざると推移律が破れる（「3第」＜「15」＜「②」なのに「3第」＞「②」）ので、並べ替え・二分探索には使えない。
/// ここでは同じフラグの並べ替えのキー（LCMapStringEx の LCMAP_SORTKEY）をバイト列で比べる。いつも同じ順になり、StrCmpLogicalW と違うのは、
/// 丸数字と数字が同じ位置で比べられるときだけ。キーが同じ（大文字小文字だけが違うなど）ならコードの順。Windows でなければ NaturalStringComparer と同じ。
/// 作品の中のページの並び（しおり・続きのページ番号が指す）は変えないので、ページには使わない（NaturalStringComparer のまま）。
/// </summary>
public sealed class ExplorerOrder : IComparer<string>
{
    public static readonly ExplorerOrder Instance = new();

    // NORM_IGNORECASE | SORT_DIGITSASNUMBERS（StrCmpLogicalW と同じ）
    private const uint SortFlags = 0x00000001 | 0x00000008;
    private const uint LcmapSortKey = 0x00000400;
    private const int ErrorInsufficientBuffer = 122;

    // ふつうの名前のキーはこれに収まる（収まらなければ配列を使う）
    private const int StackKeyBytes = 512;

    /// <summary>Windows の並べ替えのキーを作れるか（作れなければ自然順で比べる）。</summary>
    public static bool IsAvailable { get; } = OperatingSystem.IsWindows() && Probe();

    private ExplorerOrder()
    {
    }

    public int Compare(string? x, string? y)
    {
        if (ReferenceEquals(x, y)) return 0;
        if (x is null) return -1;
        if (y is null) return 1;
        return Compare(x.AsSpan(), y.AsSpan());
    }

    /// <summary>2 つの名前を比べる（キーで比べ、同じならコードの順）。</summary>
    public static int Compare(ReadOnlySpan<char> x, ReadOnlySpan<char> y)
    {
        if (!IsAvailable)
            return NaturalStringComparer.Instance.Compare(x.ToString(), y.ToString());
        Span<byte> bufferX = stackalloc byte[StackKeyBytes];
        Span<byte> bufferY = stackalloc byte[StackKeyBytes];
        var byKey = KeyInto(x, bufferX).SequenceCompareTo(KeyInto(y, bufferY));
        return byKey != 0 ? Math.Sign(byKey) : Math.Sign(x.SequenceCompareTo(y));
    }

    /// <summary>
    /// 並べ替えのキー（バイト列で比べるとこの並びになる。キーが同じものはコードの順で比べる）。
    /// たくさん並べるときは 1 つずつ作っておく（比べるたびに作るより速い）。Windows でなければ使えない（<see cref="IsAvailable"/>）。
    /// </summary>
    public static byte[] KeyOf(ReadOnlySpan<char> text) => KeyInto(text, stackalloc byte[StackKeyBytes]).ToArray();

    /// <summary>キーを比べ、同じならコードの順（<see cref="KeyOf"/> で作ったキーと、その元の名前）。</summary>
    public static int CompareKeys(byte[] keyX, ReadOnlySpan<char> x, byte[] keyY, ReadOnlySpan<char> y)
    {
        var byKey = keyX.AsSpan().SequenceCompareTo(keyY);
        return byKey != 0 ? Math.Sign(byKey) : Math.Sign(x.SequenceCompareTo(y));
    }

    /// <summary>
    /// 名前で並べる（安定。名前が同じものは前の順のまま）。多いときはキーを先に作ってから並べる（15 万件で比べるたびに作ると 4 倍かかる）。
    /// </summary>
    public static List<T> Sort<T>(IEnumerable<T> items, Func<T, string> name)
    {
        var list = items as IReadOnlyList<T> ?? items.ToList();
        if (list.Count < 2)
            return [.. list];
        if (!IsAvailable)
            return [.. list.OrderBy(name, NaturalStringComparer.Instance)];
        var names = new string[list.Count];
        var keys = new byte[list.Count][];
        if (list.Count >= 4_096)
            Parallel.For(0, list.Count, i => keys[i] = KeyOf(names[i] = name(list[i])));
        else
        {
            for (var i = 0; i < list.Count; i++)
                keys[i] = KeyOf(names[i] = name(list[i]));
        }
        var order = new int[list.Count];
        for (var i = 0; i < order.Length; i++)
            order[i] = i;
        Array.Sort(order, (a, b) => CompareKeys(keys[a], names[a], keys[b], names[b]) is var c && c != 0 ? c : a.CompareTo(b));
        var sorted = new List<T>(list.Count);
        foreach (var i in order)
            sorted.Add(list[i]);
        return sorted;
    }

    /// <summary>
    /// 場所（\ で区切る）をフォルダーの木の順で比べる: 区切りごとに名前で比べ、親が先（「A」→「A\B」→「A B」。文字列のまま比べると「A B」が「A\B」より先になる）。
    /// </summary>
    public static int ComparePaths(string? x, string? y) => CompareSegments(x, y, "\\");

    /// <summary>区切り（「 › 」など）でつないだ見出しを、区切りごとに名前で比べる（親が先）。</summary>
    public static int CompareSegments(string? x, string? y, string separator)
    {
        if (ReferenceEquals(x, y)) return 0;
        if (x is null) return -1;
        if (y is null) return 1;
        ReadOnlySpan<char> restX = x, restY = y;
        while (true)
        {
            var atX = restX.IndexOf(separator.AsSpan(), StringComparison.Ordinal);
            var atY = restY.IndexOf(separator.AsSpan(), StringComparison.Ordinal);
            var segmentX = atX < 0 ? restX : restX[..atX];
            var segmentY = atY < 0 ? restY : restY[..atY];
            var c = Compare(segmentX, segmentY);
            if (c != 0)
                return c;
            if (atX < 0 || atY < 0)
                return (atX < 0 ? 0 : 1) - (atY < 0 ? 0 : 1); // 先に終わった方（親）が先
            restX = restX[(atX + separator.Length)..];
            restY = restY[(atY + separator.Length)..];
        }
    }

    /// <summary>キーを buffer に作る（収まらなければ配列に作る）。作れなければ、どの名前より後ろになるキー（コードの順）。</summary>
    private static ReadOnlySpan<byte> KeyInto(ReadOnlySpan<char> text, Span<byte> buffer)
    {
        if (text.IsEmpty)
            return [];
        ref var source = ref MemoryMarshal.GetReference(text);
        var written = LCMapStringEx(null, LcmapSortKey | SortFlags, ref source, text.Length, ref MemoryMarshal.GetReference(buffer), buffer.Length, 0, 0, 0);
        if (written > 0)
            return buffer[..written];
        if (Marshal.GetLastPInvokeError() == ErrorInsufficientBuffer)
        {
            var size = LCMapStringEx(null, LcmapSortKey | SortFlags, ref source, text.Length, ref Unsafe.NullRef<byte>(), 0, 0, 0, 0);
            if (size > 0)
            {
                var heap = new byte[size];
                written = LCMapStringEx(null, LcmapSortKey | SortFlags, ref source, text.Length, ref heap[0], heap.Length, 0, 0, 0);
                if (written > 0)
                    return heap.AsSpan(0, written);
            }
        }
        // 作れない名前（ふつうはない）: 0xFF のあとにコードを並べる（どの名前より後ろで、いつも同じ順）
        var fallback = new byte[1 + text.Length * 2];
        fallback[0] = 0xFF;
        for (var i = 0; i < text.Length; i++)
        {
            fallback[1 + i * 2] = (byte)(text[i] >> 8);
            fallback[2 + i * 2] = (byte)text[i];
        }
        return fallback;
    }

    private static bool Probe()
    {
        try
        {
            Span<byte> buffer = stackalloc byte[64];
            ReadOnlySpan<char> text = "a1";
            return LCMapStringEx(null, LcmapSortKey | SortFlags, ref MemoryMarshal.GetReference(text), text.Length,
                ref MemoryMarshal.GetReference(buffer), buffer.Length, 0, 0, 0) > 0;
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            return false;
        }
    }

    // ロケール名が null ならユーザーの既定のロケール（LOCALE_NAME_USER_DEFAULT）。LCMAP_SORTKEY のときの出力はバイト列で、長さもバイト数
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern int LCMapStringEx(string? localeName, uint mapFlags, ref char source, int sourceLength, ref byte destination, int destinationLength,
        nint versionInformation, nint reserved, nint sortHandle);
}
