using MediaShelf.Recovery.Ntfs;

namespace MediaShelf.Recovery.Carving;

/// <summary>
/// 形で見つけたもの。Offset は探した並びの中の始まり（読むときに使う）、Position は元の場所（名前と、消したファイルとの照らし合わせに使う）。
/// State が Partial なら、終わりまでたどれなかった（途中で上書きされている見込み）。
/// </summary>
public sealed record CarvedFile(long Offset, long Position, long Length, string Extension, FoundState State);

/// <summary>少し探した結果。Next から続きを探す（Total まで）。</summary>
public sealed record CarveChunk(long Next, long Total, IReadOnlyList<CarvedFile> Files);

/// <summary>ファイルの先頭の形を、区切り（クラスターかセクター）の頭だけで探し、形をたどって終わりを決める。</summary>
public static class Carver
{
    /// <summary>1 回に探す量。</summary>
    public const int BytesPerScan = 64 << 20;

    /// <summary>area を from から探す。終わりまで形の合ったものは、その後ろから続ける（中に入っている絵などを、別のものとして出さない）。</summary>
    public static CarveChunk Scan(IBlockSource area, int step, long from, Func<long, long> positionOf, CancellationToken ct = default, int bytes = BytesPerScan)
    {
        var window = new CarveWindow(area, ct);
        var found = new List<CarvedFile>();
        var at = RoundUp(Math.Max(0, from), step);
        var end = Math.Min(area.Length, at + bytes);
        while (at < end)
        {
            var head = window.Peek(at, CarveFormats.HeadSize);
            if (head.Length < CarveFormats.HeadSize || CarveFormats.Measure(window, at, head) is not { } file)
            {
                at += step;
                continue;
            }
            found.Add(new(at, positionOf(at), file.Length, file.Extension, file.IsWhole ? FoundState.Good : FoundState.Partial));
            at = file.IsWhole ? RoundUp(at + file.Length, step) : at + step;
        }
        return new(Math.Min(at, area.Length), area.Length, found);
    }

    private static long RoundUp(long value, int step) => (value + step - 1) / step * step;
}

/// <summary>近くを続けて読むための窓。読めない所は 0 にする。</summary>
internal sealed class CarveWindow(IBlockSource source, CancellationToken ct)
{
    private const int BlockSize = 1 << 20, Blocks = 4;
    private readonly List<(long Index, byte[] Data, int Length)> blocks = [];
    private byte[] joined = new byte[64];

    public long Length => source.Length;

    /// <summary>at から count バイト（終わりに届けば少なくなる）。次に呼ぶまで使える。</summary>
    public ReadOnlySpan<byte> Peek(long at, int count)
    {
        if (at < 0 || at >= Length || count <= 0)
            return [];
        var inBlock = (int)(at % BlockSize);
        if (inBlock + count <= BlockSize)
        {
            var only = Block(at / BlockSize);
            return only.Data.AsSpan(inBlock, Math.Min(count, only.Length - inBlock));
        }
        if (joined.Length < count)
            joined = new byte[count];
        var done = 0;
        while (done < count && at + done < Length)
        {
            var block = Block((at + done) / BlockSize);
            var skip = (int)((at + done) % BlockSize);
            var n = Math.Min(count - done, block.Length - skip);
            block.Data.AsSpan(skip, n).CopyTo(joined.AsSpan(done));
            done += n;
        }
        return joined.AsSpan(0, done);
    }

    /// <summary>at からその塊の終わりまで（1 バイトずつ調べるとき用）。</summary>
    public ReadOnlySpan<byte> Rest(long at) => Peek(at, BlockSize - (int)(at % BlockSize));

    /// <summary>pattern が次に出る場所（limit より手前。なければ -1）。</summary>
    public long Find(long at, long limit, ReadOnlySpan<byte> pattern)
    {
        limit = Math.Min(limit, Length);
        while (at + pattern.Length <= limit)
        {
            var rest = Rest(at);
            if (rest.Length < pattern.Length)
            {
                // 塊の境目をまたぐもの
                if (Peek(at, pattern.Length).SequenceEqual(pattern))
                    return at;
                at++;
                continue;
            }
            var i = rest.IndexOf(pattern);
            if (i >= 0)
                return at + i + pattern.Length <= limit ? at + i : -1;
            at += rest.Length - pattern.Length + 1;
        }
        return -1;
    }

    private (long Index, byte[] Data, int Length) Block(long index)
    {
        var known = blocks.FindIndex(b => b.Index == index);
        if (known >= 0)
            return blocks[known];
        ct.ThrowIfCancellationRequested();
        var data = blocks.Count < Blocks ? new byte[BlockSize] : blocks[0].Data;
        if (blocks.Count >= Blocks)
            blocks.RemoveAt(0);
        var at = index * BlockSize;
        var length = (int)Math.Min(BlockSize, Length - at);
        try
        {
            source.ReadExactly(at, data.AsSpan(0, length));
        }
        catch (BadSectorException)
        {
            ReadPieces(at, data.AsSpan(0, length), 1 << 16);
        }
        var block = (index, data, length);
        blocks.Add(block);
        return block;
    }

    /// <summary>小さく分けて読み、読めない所だけをさらに分ける（4 KB まで）。</summary>
    private void ReadPieces(long at, Span<byte> buffer, int piece)
    {
        for (var done = 0; done < buffer.Length; done += piece)
        {
            ct.ThrowIfCancellationRequested();
            var part = buffer.Slice(done, Math.Min(piece, buffer.Length - done));
            try
            {
                source.ReadExactly(at + done, part);
            }
            catch (BadSectorException)
            {
                if (piece > 4096)
                    ReadPieces(at + done, part, 4096);
                else
                    part.Clear();
            }
        }
    }
}
