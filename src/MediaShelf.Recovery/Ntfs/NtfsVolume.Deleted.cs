namespace MediaShelf.Recovery.Ntfs;

/// <summary>見つけたものを取り出せる見込み。</summary>
public enum FoundState
{
    /// <summary>中身の場所が全部空いたまま（上書きされていない見込み）。</summary>
    Good,
    /// <summary>中身の一部が、ほかのファイルに使われている。形で探したものでは、途中までしかない。</summary>
    Partial,
    /// <summary>中身の場所が分からないか、全部使われている。</summary>
    Lost,
}

/// <summary>MFT のフォルダー（消したものも）。消したファイルの元の場所を組み立てるのに使う。</summary>
public sealed record MftFolder(long Number, ushort Sequence, bool InUse, ulong Parent, string Name);

/// <summary>
/// MFT に残っている、消したファイル。Start は中身の始まり（パーティションの先頭からのバイト数。レコードの中にあるか、分からなければ -1）。
/// RecycleInfo は、ごみ箱の情報（$I…）だったときの中身。
/// </summary>
public sealed record MftFile(ulong Reference, ulong Parent, string Name, long Size, DateTime ModifiedUtc, FoundState State, long Start, byte[]? RecycleInfo);

/// <summary>MFT を少し読んだ結果。Next から続きを読む（Total まで）。</summary>
public sealed record MftChunk(long Next, long Total, IReadOnlyList<MftFolder> Folders, IReadOnlyList<MftFile> Files);

public sealed partial class NtfsVolume
{
    private const int BitmapRecord = 6, RecordsPerScan = 16384, MaxRecycleInfo = 4096;
    private readonly Lock allocationLock = new();
    private byte[]? allocation;

    /// <summary>MFT を from のレコードから少し読み、消したファイルと、すべてのフォルダーを返す。壊れたレコードは飛ばす。</summary>
    public MftChunk ScanMft(long from, CancellationToken ct = default)
    {
        var total = RecordCount;
        from = Math.Max(from, FirstUserRecord);
        var next = Math.Min(total, from + RecordsPerScan);
        var folders = new List<MftFolder>();
        var files = new List<MftFile>();
        var recordSize = geometry.RecordSize;
        var perBlock = Math.Max(1, (1 << 20) / recordSize);
        var block = new byte[perBlock * recordSize];
        for (var at = from; at < next; at += perBlock)
        {
            ct.ThrowIfCancellationRequested();
            var count = (int)Math.Min(perBlock, next - at);
            ReadRecords(at, block.AsSpan(0, count * recordSize));
            for (var i = 0; i < count; i++)
            {
                var raw = block.AsSpan(i * recordSize, recordSize);
                if ((raw[0x16] & 3) == 1)
                    continue; // 生きているファイル
                if (MftRecord.Parse(raw, geometry.TotalClusters) is not { BaseRecord.Value: 0 } record)
                    continue;
                if (record.IsDirectory)
                {
                    if (NameOf(record) is { } folder)
                        folders.Add(new(at + i, record.Sequence, record.InUse, folder.Parent.Value, folder.Name));
                }
                else if (Describe(at + i, record) is { } file)
                {
                    files.Add(file);
                }
            }
        }
        return new(Math.Max(next, from), total, folders, files);
    }

    /// <summary>消したファイルを開く。調べたあとで、ほかのファイルに使い直されていれば失敗にする。</summary>
    public NtfsFile OpenDeleted(NtfsReference reference)
    {
        if (ReadRecord(geometry, mft, reference.Number) is not { InUse: false, IsDirectory: false } record || record.Sequence != reference.Sequence)
            throw new DiskFormatException("調べたあとで、ほかのファイルに使い直されました");
        return Open(WithExtensions(reference.Number, record));
    }

    /// <summary>空いている場所だけを続けて並べたもの。</summary>
    public FreeSpaceSource FreeSpace()
    {
        var bits = Allocation() ?? throw new DiskFormatException("空いている場所の表（$Bitmap）が読めません。「全部の場所」で探してください");
        var runs = new List<(long Start, long Length)>();
        long start = -1;
        for (long c = 0; c <= geometry.TotalClusters; c++)
        {
            if ((c & 7) == 0 && start < 0)
            {
                while (c + 8 <= geometry.TotalClusters && bits[c >> 3] == 0xFF)
                    c += 8; // 使っている所は 8 つずつ飛ばす
            }
            var free = c < geometry.TotalClusters && !IsUsed(bits, c);
            if (free && start < 0)
            {
                start = c;
            }
            else if (!free && start >= 0)
            {
                runs.Add((start * geometry.ClusterSize, (c - start) * geometry.ClusterSize));
                start = -1;
            }
        }
        return new(source, runs);
    }

    private MftFile? Describe(long number, MftRecord record)
    {
        var whole = WithExtensions(number, record);
        if (NameOf(whole) is not { } name)
            return null;
        var reference = (ulong)number | ((ulong)record.Sequence << 48);
        NtfsFile file;
        try
        {
            file = Open(whole);
        }
        catch (Exception ex) when (ex is DiskFormatException or BadSectorException)
        {
            return new(reference, name.Parent.Value, name.Name, name.Size, name.ModifiedUtc, FoundState.Lost, -1, null);
        }
        var runs = whole.Attributes.Where(IsMainData).OrderBy(a => a.StartVcn).SelectMany(a => a.Runs).Where(r => !r.IsHole).ToList();
        var resident = whole.Attributes.Any(a => IsMainData(a) && a.Value is not null);
        // 書いてすぐ消したものは、場所だけ取って、中身がディスクに届いていないことがある（書き終えた大きさが 0。読んでも 0 しか出ない）
        var written = whole.Attributes.Where(IsMainData).Any(a => a.StartVcn == 0 && a.InitializedSize > 0);
        var state = file.State != NtfsContentState.Available || file.Size == 0 || !written ? FoundState.Lost : resident ? FoundState.Good : StateOf(runs);
        byte[]? info = null;
        if (RecycleNames.IsInfo(name.Name) && state == FoundState.Good && file.Size <= MaxRecycleInfo)
        {
            info = new byte[file.Size];
            try
            {
                using var stream = file.OpenRead();
                stream.ReadExactly(info);
            }
            catch (Exception ex) when (ex is DiskFormatException or IOException)
            {
                info = null;
            }
        }
        return new(reference, name.Parent.Value, name.Name, file.Size, file.ModifiedUtc == default ? name.ModifiedUtc : file.ModifiedUtc, state,
            resident || runs.Count == 0 ? -1 : runs[0].Lcn * geometry.ClusterSize, info);
    }

    /// <summary>中身のクラスターが、今ほかのファイルに使われているか。</summary>
    private FoundState StateOf(List<DataRun> runs)
    {
        if (runs.Count == 0)
            return FoundState.Lost;
        if (Allocation() is not { } bits)
            return FoundState.Partial; // 表が読めないので、上書きされていないとは言えない
        long used = 0, all = 0;
        foreach (var run in runs)
        {
            all += run.Clusters;
            for (var c = run.Lcn; c < run.Lcn + run.Clusters; c++)
                used += IsUsed(bits, c) ? 1 : 0;
        }
        return used == 0 ? FoundState.Good : used == all ? FoundState.Lost : FoundState.Partial;
    }

    private static bool IsUsed(byte[] bits, long cluster) => (bits[cluster >> 3] & (1 << (int)(cluster & 7))) != 0;

    /// <summary>クラスターごとの「使用中」の印（$Bitmap）。読めない所は、使用中として扱う。表ごと読めなければ null。</summary>
    private byte[]? Allocation()
    {
        const int Piece = 1 << 16;
        lock (allocationLock)
        {
            if (allocation is not null)
                return allocation;
            try
            {
                if (ReadRecord(geometry, mft, BitmapRecord) is not { InUse: true } record || Collect(record, NtfsAttribute.Data, "") is not { } data)
                    return null;
                var bits = new byte[(geometry.TotalClusters + 7) / 8];
                Array.Fill(bits, (byte)0xFF);
                for (var at = 0; at < Math.Min(bits.Length, data.Length); at += Piece)
                {
                    var part = bits.AsSpan(at, Math.Min(Piece, bits.Length - at));
                    try
                    {
                        data.ReadAt(at, part);
                    }
                    catch (BadSectorException)
                    {
                        part.Fill(0xFF);
                    }
                }
                return allocation = bits;
            }
            catch (Exception ex) when (ex is DiskFormatException or BadSectorException)
            {
                return null;
            }
        }
    }

    /// <summary>レコードをまとめて読む。読めない所は 1 つずつ読み、だめなら 0 にする（印が合わないので飛ばされる）。</summary>
    private void ReadRecords(long first, Span<byte> buffer)
    {
        var size = geometry.RecordSize;
        try
        {
            mft.ReadAt(first * size, buffer);
        }
        catch (BadSectorException)
        {
            for (var at = 0; at < buffer.Length; at += size)
            {
                try
                {
                    mft.ReadAt((first * size) + at, buffer.Slice(at, size));
                }
                catch (BadSectorException)
                {
                    buffer.Slice(at, size).Clear();
                }
            }
        }
    }

    /// <summary>消したファイルの、別のレコードに分けて置かれた情報を足す。もう使い直されていれば足さない（番地が途中までになり、開くときに分かる）。</summary>
    private MftRecord WithExtensions(long number, MftRecord record)
    {
        if (record.Attributes.FirstOrDefault(a => a.Type == NtfsAttribute.AttributeList) is not { } list)
            return record;
        var attributes = record.Attributes.ToList();
        try
        {
            foreach (var extension in ReadAttributeList(source, geometry, list).Select(e => e.Record.Number).Distinct().Where(n => n != number))
            {
                if (ReadRecord(geometry, mft, extension) is { InUse: false } part && part.BaseRecord.Number == number)
                    attributes.AddRange(part.Attributes);
            }
        }
        catch (Exception ex) when (ex is DiskFormatException or BadSectorException)
        {
            // 一覧そのものが上書きされている
        }
        return record with { Attributes = attributes };
    }

    private static NtfsFileName? NameOf(MftRecord record)
    {
        NtfsFileName? shortName = null;
        foreach (var attribute in record.Attributes)
        {
            if (attribute is not { Type: NtfsAttribute.FileName, Value: { } value } || NtfsFileName.Parse(value) is not { } name)
                continue;
            if (!name.IsShortNameOnly)
                return name;
            shortName = name;
        }
        return shortName;
    }
}
