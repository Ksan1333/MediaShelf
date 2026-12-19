using System.Buffers.Binary;
using System.Text;

namespace MediaShelf.Recovery.Ntfs;

/// <summary>中身をこのディスクから取り出せるか。</summary>
public enum NtfsContentState
{
    Available,
    /// <summary>Windows の「内容を暗号化する」（EFS）。元の Windows のユーザーの鍵がないと読めない。</summary>
    Encrypted,
    /// <summary>OneDrive などで、クラウドにだけあり、このディスクにはない。</summary>
    CloudOnly,
    /// <summary>Windows が自分のファイルを縮めた形（Compact OS・重複除去）。メディアのファイルには使われないので、読まない。</summary>
    Unsupported,
}

/// <summary>フォルダーの中の 1 つ。大きさ・日時は索引に書かれたもの（中身を開くと正しい大きさが分かる）。</summary>
public sealed record NtfsEntry(string Name, NtfsReference Reference, bool IsDirectory, long Size, DateTime CreatedUtc, DateTime ModifiedUtc, uint Attributes, uint ReparseTag)
{
    /// <summary>ほかの場所を指すもの（ジャンクション・シンボリックリンク）。同じものを何度も取り出さないよう、たどらない。</summary>
    public bool IsLink => (ReparseTag & 0x2000_0000) != 0;
}

/// <summary>フォルダーの中身。Damaged は、読めなかった索引の塊の数（0 でなければ、足りないものがあるかもしれない）。</summary>
public sealed record NtfsListing(IReadOnlyList<NtfsEntry> Entries, int Damaged);

/// <summary>開いたファイル。</summary>
public sealed class NtfsFile
{
    private readonly NtfsData? data;

    internal NtfsFile(NtfsData? data, NtfsContentState state, DateTime createdUtc, DateTime modifiedUtc, uint attributes)
    {
        this.data = data;
        State = state;
        CreatedUtc = createdUtc;
        ModifiedUtc = modifiedUtc;
        Attributes = attributes;
    }

    public long Size => data?.Length ?? 0;
    public NtfsContentState State { get; }
    public DateTime CreatedUtc { get; }
    public DateTime ModifiedUtc { get; }
    public uint Attributes { get; }

    public Stream OpenRead() => new NtfsReadStream(Content());

    /// <summary>
    /// 場所を指定して読む。ディスクが読めない所は 0 で埋めて、そのバイト数を bad に返す（まとめて読めなければ、小さく分けて読めるだけ読む）。
    /// 終わりに届いたときだけ、頼んだより少なく返す。
    /// </summary>
    public int ReadTolerant(long offset, Span<byte> buffer, out int bad, CancellationToken ct = default)
    {
        const int Piece = 4096;
        var content = Content();
        bad = 0;
        try
        {
            return content.ReadAt(offset, buffer);
        }
        catch (BadSectorException)
        {
        }
        var total = (int)Math.Clamp(content.Length - offset, 0, buffer.Length);
        for (var done = 0; done < total;)
        {
            ct.ThrowIfCancellationRequested(); // 不良の場所は、1 回の読み出しに何秒もかかる
            var part = buffer.Slice(done, (int)Math.Min(total - done, Piece - ((offset + done) % Piece)));
            try
            {
                content.ReadAt(offset + done, part);
            }
            catch (BadSectorException)
            {
                part.Clear();
                bad += part.Length;
            }
            done += part.Length;
        }
        return total;
    }

    private NtfsData Content() => State switch
    {
        NtfsContentState.Available => data!,
        NtfsContentState.Encrypted => throw new DiskFormatException("Windows で暗号化されたファイルのため、中身を読めません"),
        NtfsContentState.CloudOnly => throw new DiskFormatException("中身がクラウドにだけあり、このディスクにはありません"),
        _ => throw new DiskFormatException("Windows が縮めたファイルのため、中身を読めません"),
    };
}

/// <summary>
/// NTFS のボリュームを、Windows のアクセス権を通さずに読む。読み出し元には書かない。消したファイルは NtfsVolume.Deleted.cs。
/// </summary>
public sealed partial class NtfsVolume
{
    private const int RootRecord = 5, VolumeRecord = 3, FirstUserRecord = 24;
    private const int MaxListBytes = 16 << 20;
    private const uint TagMask = 0xFFFF_0FFF, TagCloud = 0x9000_001A, TagWof = 0x8000_0017, TagDedup = 0x8000_0013;
    /// <summary>FILE_ATTRIBUTE_RECALL_ON_OPEN・FILE_ATTRIBUTE_RECALL_ON_DATA_ACCESS。</summary>
    private const uint AttributeRecall = 0x0004_0000 | 0x0040_0000;

    private readonly IBlockSource source;
    private readonly NtfsGeometry geometry;
    private readonly NtfsData mft;

    private NtfsVolume(IBlockSource source, NtfsGeometry geometry, NtfsData mft)
    {
        this.source = source;
        this.geometry = geometry;
        this.mft = mft;
    }

    public int ClusterSize => geometry.ClusterSize;

    /// <summary>MFT のレコードの数（消したファイルの分も含む）。</summary>
    public long RecordCount => mft.Length / geometry.RecordSize;

    public string Label { get; private set; } = "";

    public static NtfsReference Root { get; } = new(RootRecord | (5UL << 48));

    /// <summary>ボリューム（パーティションの先頭から）を開く。source は閉じない。</summary>
    public static NtfsVolume Open(IBlockSource source)
    {
        var geometry = NtfsGeometry.Parse(source.ReadExactly(0, 512));
        // $MFT の場所は $MFT の最初のレコードに書かれている。読めなければ、控え（$MFTMirr）で引く
        var first = ReadRecordAt(source, geometry, geometry.MftCluster) ?? ReadRecordAt(source, geometry, geometry.MftMirrorCluster)
            ?? throw new DiskFormatException("ファイルの一覧（MFT）の先頭が読めません");
        var parts = first.Attributes.Where(IsMainData).ToList();
        if (parts.Count == 0 || parts[0].Value is not null)
            throw new DiskFormatException("ファイルの一覧（MFT）の場所が分かりません");
        if (first.Attributes.FirstOrDefault(a => a.Type == NtfsAttribute.AttributeList) is { } list)
        {
            // MFT がとても細かく分かれていると、番地の続きが MFT 自身の別のレコードにある。分かったところまでの MFT で、次のレコードを順に読む
            foreach (var entry in ReadAttributeList(source, geometry, list).Where(e => e is { Type: NtfsAttribute.Data, Name: "" } && e.Record.Number != 0).OrderBy(e => e.StartVcn))
            {
                var next = ReadRecord(geometry, KnownPart(source, geometry, parts), entry.Record.Number);
                if (next is null || next.BaseRecord.Number != 0)
                    throw new DiskFormatException("ファイルの一覧（MFT）の続きが読めません");
                parts.AddRange(next.Attributes.Where(a => IsMainData(a) && parts.All(p => p.StartVcn != a.StartVcn)));
            }
        }
        var volume = new NtfsVolume(source, geometry, new NtfsData(source, geometry.ClusterSize, parts));
        volume.Label = volume.ReadLabel();
        return volume;
    }

    /// <summary>フォルダーの中身を、名前の順（索引の順ではない）で返す。管理用のもの（$MFT など）は出さない。</summary>
    public NtfsListing List(NtfsReference folder)
    {
        var record = Load(folder);
        if (!record.IsDirectory)
            throw new DiskFormatException("フォルダーではありません");
        var root = record.Attributes.FirstOrDefault(a => a is { Type: NtfsAttribute.IndexRoot, Name: "$I30", Value.Length: >= 0x20 })?.Value
            ?? throw new DiskFormatException("フォルダーの索引が見つかりません");
        var entries = new Dictionary<(ulong, string), NtfsEntry>();
        var damaged = ReadNode(root.AsSpan(0x10), entries) ? 0 : 1;

        // 大きなフォルダーは、索引の続きが別の場所の塊にある。木の順にはたどらず、使っている塊を全部読む（途中の塊が壊れていても残りを出せる）
        var blockSize = BinaryPrimitives.ReadInt32LittleEndian(root.AsSpan(8));
        var allocation = record.Attributes.Where(a => a is { Type: NtfsAttribute.IndexAllocation, Name: "$I30", Value: null }).ToList();
        if (allocation.Count > 0)
        {
            if (blockSize is < 512 or > 65536 || !int.IsPow2(blockSize))
                throw new DiskFormatException("フォルダーの索引が壊れています");
            var data = new NtfsData(source, geometry.ClusterSize, allocation);
            var used = Collect(record, NtfsAttribute.Bitmap, "$I30")?.ReadAll(MaxListBytes);
            var block = new byte[blockSize];
            for (long i = 0; i < data.Length / blockSize; i++)
            {
                if (used is not null && (i / 8 >= used.Length || (used[i / 8] & (1 << (int)(i % 8))) == 0))
                    continue;
                try
                {
                    data.ReadAt(i * blockSize, block);
                }
                catch (BadSectorException)
                {
                    damaged++;
                    continue;
                }
                if (!block.AsSpan(0, 4).SequenceEqual("INDX"u8) || !Fixup.Apply(block) || !ReadNode(block.AsSpan(0x18), entries))
                    damaged++;
            }
        }
        return new([.. entries.Values.OrderBy(e => e.Name, StringComparer.OrdinalIgnoreCase)], damaged);
    }

    /// <summary>ファイルを開く（中身はまだ読まない）。</summary>
    public NtfsFile Open(NtfsReference reference)
    {
        var record = Load(reference);
        if (record.IsDirectory)
            throw new DiskFormatException("フォルダーは開けません");
        return Open(record);
    }

    private NtfsFile Open(MftRecord record)
    {
        DateTime created = default, modified = default;
        uint attributes = 0;
        if (record.Attributes.FirstOrDefault(a => a is { Type: NtfsAttribute.StandardInformation, Value.Length: >= 0x24 })?.Value is { } info)
        {
            created = NtfsTime.From(BinaryPrimitives.ReadInt64LittleEndian(info));
            modified = NtfsTime.From(BinaryPrimitives.ReadInt64LittleEndian(info.AsSpan(8)));
            attributes = BinaryPrimitives.ReadUInt32LittleEndian(info.AsSpan(0x20));
        }
        var tag = Collect(record, NtfsAttribute.ReparsePoint, "")?.ReadAll(MaxListBytes) is { Length: >= 4 } reparse ? BinaryPrimitives.ReadUInt32LittleEndian(reparse) : 0;
        var main = record.Attributes.Where(IsMainData).ToList();
        if (main.Any(a => a.IsEncrypted))
            return new(null, NtfsContentState.Encrypted, created, modified, attributes);
        if (tag is TagWof or TagDedup)
            return new(null, NtfsContentState.Unsupported, created, modified, attributes);
        var data = Collect(record, NtfsAttribute.Data, "") ?? throw new DiskFormatException("ファイルの中身の場所が分かりません");
        // そのまま読むと全部 0 のファイルができてしまうので、中身がないことを見分ける
        var cloudOnly = (tag & TagMask) == TagCloud && ((attributes & AttributeRecall) != 0 || data.IsAllHoles);
        return new(data, cloudOnly ? NtfsContentState.CloudOnly : NtfsContentState.Available, created, modified, attributes);
    }

    /// <summary>パス（<c>\</c> か <c>/</c> 区切り。大文字と小文字は区別しない）で探す。なければ null。空のパスは一番上のフォルダー。</summary>
    public NtfsEntry? Find(string path)
    {
        var current = new NtfsEntry("", Root, true, 0, default, default, 0, 0);
        foreach (var name in path.Split(['\\', '/'], StringSplitOptions.RemoveEmptyEntries))
        {
            if (!current.IsDirectory || current.IsLink)
                return null;
            var entries = List(current.Reference).Entries;
            if ((entries.FirstOrDefault(e => e.Name == name) ?? entries.FirstOrDefault(e => string.Equals(e.Name, name, StringComparison.OrdinalIgnoreCase))) is not { } next)
                return null;
            current = next;
        }
        return current;
    }

    /// <summary>索引の 1 つの塊に入っている名前を足す。形が壊れていれば false（そこまでに読めた分は残す）。</summary>
    private static bool ReadNode(ReadOnlySpan<byte> node, Dictionary<(ulong, string), NtfsEntry> entries)
    {
        if (node.Length < 0x10)
            return false;
        var at = (long)BinaryPrimitives.ReadUInt32LittleEndian(node);
        var end = (long)BinaryPrimitives.ReadUInt32LittleEndian(node[4..]);
        if (end > node.Length)
            return false;
        while (at + 0x10 <= end)
        {
            var e = node[(int)at..(int)end];
            int length = BinaryPrimitives.ReadUInt16LittleEndian(e[8..]), keyLength = BinaryPrimitives.ReadUInt16LittleEndian(e[0xA..]);
            if ((e[0xC] & 2) != 0)
                return true; // 終わりの印
            if (length < 0x10 || length > e.Length || 0x10 + keyLength > length)
                return false;
            if (NtfsFileName.Parse(e.Slice(0x10, keyLength)) is not { } name)
                return false;
            var reference = new NtfsReference(BinaryPrimitives.ReadUInt64LittleEndian(e));
            if (!name.IsShortNameOnly && reference.Number >= FirstUserRecord)
            {
                var directory = (name.Attributes & 0x1000_0000) != 0;
                entries[(reference.Value, name.Name)] = new(name.Name, reference, directory, directory ? 0 : name.Size, name.CreatedUtc, name.ModifiedUtc,
                    name.Attributes, (name.Attributes & 0x400) != 0 ? name.ReparseTag : 0);
            }
            at += length;
        }
        return false; // 終わりの印がない
    }

    private MftRecord Load(NtfsReference reference)
    {
        var record = ReadRecord(geometry, mft, reference.Number) ?? throw new DiskFormatException("ファイルの情報（MFT のレコード）が壊れています");
        if (!record.InUse || (reference.Sequence != 0 && record.Sequence != reference.Sequence) || record.BaseRecord.Value != 0)
            throw new DiskFormatException("ファイルの情報が、別のファイルに使い直されています");
        if (record.Attributes.FirstOrDefault(a => a.Type == NtfsAttribute.AttributeList) is not { } list)
            return record;

        // 1 つのレコードに収まらない情報は、ほかのレコードに分けて置かれている
        var attributes = record.Attributes.ToList();
        foreach (var extension in ReadAttributeList(source, geometry, list).Select(e => e.Record).Distinct().Where(r => r.Number != reference.Number))
        {
            var part = ReadRecord(geometry, mft, extension.Number);
            if (part is null || !part.InUse || part.Sequence != extension.Sequence || part.BaseRecord.Number != reference.Number)
                throw new DiskFormatException("ファイルの情報の続きが読めません");
            attributes.AddRange(part.Attributes);
        }
        return record with { Attributes = attributes };
    }

    private NtfsData? Collect(MftRecord record, uint type, string name)
    {
        var parts = record.Attributes.Where(a => a.Type == type && a.Name == name).ToList();
        if (parts.Count == 0)
            return null;
        return parts[0].Value is { } value ? new(source, geometry.ClusterSize, value) : new(source, geometry.ClusterSize, parts);
    }

    private string ReadLabel()
    {
        try
        {
            return ReadRecord(geometry, mft, VolumeRecord)?.Attributes.FirstOrDefault(a => a.Type == NtfsAttribute.VolumeName)?.Value is { } v ? Encoding.Unicode.GetString(v) : "";
        }
        catch (Exception ex) when (ex is DiskFormatException or BadSectorException)
        {
            return ""; // 名前が読めないだけなら開ける
        }
    }

    private static bool IsMainData(NtfsAttribute a) => a is { Type: NtfsAttribute.Data, Name: "" };

    private static MftRecord? ReadRecordAt(IBlockSource source, NtfsGeometry geometry, long cluster)
    {
        if (cluster <= 0 || cluster >= geometry.TotalClusters)
            return null;
        try
        {
            return MftRecord.Parse(source.ReadExactly(cluster * geometry.ClusterSize, geometry.RecordSize), geometry.TotalClusters);
        }
        catch (BadSectorException)
        {
            return null;
        }
    }

    private static MftRecord? ReadRecord(NtfsGeometry geometry, NtfsData mft, long number)
    {
        var raw = new byte[geometry.RecordSize];
        return number < 0 || number >= mft.Length / raw.Length || mft.ReadAt(number * raw.Length, raw) != raw.Length ? null : MftRecord.Parse(raw, geometry.TotalClusters);
    }

    /// <summary>MFT のうち、番地が分かったところまで。</summary>
    private static NtfsData KnownPart(IBlockSource source, NtfsGeometry geometry, List<NtfsAttribute> parts)
    {
        var first = parts.MinBy(p => p.StartVcn)!;
        var runs = parts.OrderBy(p => p.StartVcn).SelectMany(p => p.Runs).ToList();
        var known = Math.Min(first.RealSize, runs.Sum(r => r.Clusters) * geometry.ClusterSize);
        return new(source, geometry.ClusterSize, new[] { new NtfsAttribute { Type = NtfsAttribute.Data, Name = "", Flags = 0, Runs = runs, RealSize = known, InitializedSize = known } });
    }

    private readonly record struct ListEntry(uint Type, string Name, long StartVcn, NtfsReference Record);

    private static List<ListEntry> ReadAttributeList(IBlockSource source, NtfsGeometry geometry, NtfsAttribute list)
    {
        var bytes = (list.Value is { } value ? new NtfsData(source, geometry.ClusterSize, value) : new NtfsData(source, geometry.ClusterSize, [list])).ReadAll(MaxListBytes);
        var entries = new List<ListEntry>();
        for (var at = 0; at + 0x1A <= bytes.Length;)
        {
            var e = bytes.AsSpan(at);
            int length = BinaryPrimitives.ReadUInt16LittleEndian(e[4..]), nameLength = e[6] * 2, nameOffset = e[7];
            if (length < 0x1A || length > e.Length || nameOffset + nameLength > length)
                throw new DiskFormatException("ファイルの情報の一覧が壊れています");
            entries.Add(new(BinaryPrimitives.ReadUInt32LittleEndian(e), nameLength == 0 ? "" : Encoding.Unicode.GetString(e.Slice(nameOffset, nameLength)),
                BinaryPrimitives.ReadInt64LittleEndian(e[8..]), new(BinaryPrimitives.ReadUInt64LittleEndian(e[0x10..]))));
            at += length;
        }
        return entries;
    }
}
