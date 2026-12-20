using System.Globalization;
using System.Text;

namespace MediaShelf.Recovery.Cloning;

/// <summary>複製の、その場所の様子。値は地図のファイル（GNU ddrescue と同じ形）に書く文字。</summary>
public enum CloneState
{
    /// <summary>まだ読んでいない。</summary>
    Untried = '?',

    /// <summary>大きな単位で読めなかった（あとで小さく読み直す）。</summary>
    Skipped = '*',

    /// <summary>中くらいの単位でも読めなかった（このあとセクターごとに読む）。</summary>
    Narrowed = '/',

    /// <summary>そのセクターが読めなかった（複製では 0 のまま）。</summary>
    Bad = '-',

    /// <summary>写した。</summary>
    Done = '+',
}

/// <summary>複製の続いた 1 か所。</summary>
public readonly record struct CloneRegion(long Start, long Length, CloneState State)
{
    public long End => Start + Length;
}

/// <summary>
/// ディスクの複製の、読めた・読めないの地図（.img.map）。いつも先頭から終わりまで、すきまも重なりもなく並ぶ。
/// GNU ddrescue の mapfile と同じ形なので、ほかのツールでも続きから写せる。
/// </summary>
public sealed class CloneMap
{
    private readonly List<CloneRegion> _regions;

    public CloneMap(long length)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(length);
        Length = length;
        _regions = length == 0 ? [] : [new(0, length, CloneState.Untried)];
    }

    private CloneMap(List<CloneRegion> regions) => (_regions, Length) = (regions, regions.Count == 0 ? 0 : regions[^1].End);

    public long Length { get; }

    public IReadOnlyList<CloneRegion> Regions => _regions;

    public IReadOnlyList<CloneRegion> Of(CloneState state) => [.. _regions.Where(r => r.State == state)];

    public long BytesOf(CloneState state) => _regions.Where(r => r.State == state).Sum(r => r.Length);

    /// <summary>
    /// 画面に出すために、同じ幅の枠に分ける。読めない所が少しでもある枠は「読めない」（まだ読み直す所は <see cref="CloneState.Skipped"/>、読み直してもだめなら <see cref="CloneState.Bad"/>）、
    /// 残りは、半分より多く写していれば「写した」。
    /// </summary>
    public IReadOnlyList<CloneState> Cells(int count)
    {
        var cells = new CloneState[Length == 0 ? 0 : count];
        var at = 0;
        for (var i = 0; i < cells.Length; i++)
        {
            var (start, end) = ((long)((Int128)Length * i / count), (long)((Int128)Length * (i + 1) / count));
            while (_regions[at].End <= start && at < _regions.Count - 1)
                at++;
            long done = 0;
            var (waiting, bad) = (false, false);
            for (var r = at; r < _regions.Count && _regions[r].Start < end; r++)
                switch (_regions[r].State)
                {
                    case CloneState.Done: done += Math.Min(end, _regions[r].End) - Math.Max(start, _regions[r].Start); break;
                    case CloneState.Skipped or CloneState.Narrowed: waiting = true; break;
                    case CloneState.Bad: bad = true; break;
                }
            cells[i] = waiting ? CloneState.Skipped : bad ? CloneState.Bad : done * 2 > end - start ? CloneState.Done : CloneState.Untried;
        }
        return cells;
    }

    /// <summary>start から length の様子を変える（隣と同じなら 1 つにまとめる）。</summary>
    public void Set(long start, long length, CloneState state)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(start);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(length, Length - start);
        if (length <= 0)
            return;
        var end = start + length;
        var first = IndexAt(start);
        var last = IndexAt(end - 1);
        List<CloneRegion> put = [];
        if (_regions[first].Start < start)
            put.Add(_regions[first] with { Length = start - _regions[first].Start });
        put.Add(new(start, length, state));
        if (_regions[last].End > end)
            put.Add(new(end, _regions[last].End - end, _regions[last].State));
        // 前と後ろの隣も見て、同じ様子のものをつなぐ
        if (first > 0)
            put.Insert(0, _regions[--first]);
        if (last < _regions.Count - 1)
            put.Add(_regions[++last]);
        for (var i = put.Count - 1; i > 0; i--)
            if (put[i].State == put[i - 1].State)
            {
                put[i - 1] = put[i - 1] with { Length = put[i - 1].Length + put[i].Length };
                put.RemoveAt(i);
            }
        _regions.RemoveRange(first, last - first + 1);
        _regions.InsertRange(first, put);
    }

    private int IndexAt(long position)
    {
        var (low, high) = (0, _regions.Count - 1);
        while (low < high)
        {
            var middle = (low + high + 1) / 2;
            if (_regions[middle].Start <= position)
                low = middle;
            else
                high = middle - 1;
        }
        return low;
    }

    /// <summary>隣に書いてから名前を付け替える（書いている途中で止まっても、前の地図が残る）。</summary>
    public void Save(string path)
    {
        var text = new StringBuilder("# MediaShelf disk clone map (GNU ddrescue mapfile)\n0x00000000     ?               1\n");
        foreach (var r in _regions)
            text.Append(CultureInfo.InvariantCulture, $"0x{r.Start:X8}  0x{r.Length:X8}  {(char)r.State}\n");
        var temporary = path + ".tmp";
        File.WriteAllText(temporary, text.ToString());
        File.Move(temporary, path, overwrite: true);
    }

    /// <summary>地図を読む。形が違う・長さが合わないときは null（初めから写す）。</summary>
    public static CloneMap? Load(string path, long length)
    {
        if (!File.Exists(path))
            return null;
        var regions = new List<CloneRegion>();
        var first = true;
        long at = 0;
        foreach (var line in File.ReadLines(path))
        {
            if (line.StartsWith('#') || line.Trim().Length == 0)
                continue;
            if (first)
            {
                first = false; // 今の位置の行
                continue;
            }
            var parts = line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length < 3 || Number(parts[0]) is not { } start || Number(parts[1]) is not { } size || start != at || size <= 0 || parts[2].Length != 1
                || !Enum.IsDefined((CloneState)parts[2][0]))
                return null;
            regions.Add(new(start, size, (CloneState)parts[2][0]));
            at += size;
        }
        return at == length ? new CloneMap(regions) : null;
    }

    private static long? Number(string text) =>
        text.StartsWith("0x", StringComparison.OrdinalIgnoreCase)
            ? long.TryParse(text.AsSpan(2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var hex) ? hex : null
            : long.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var value) ? value : null;
}
