using System.Buffers.Binary;

namespace MediaShelf.App.Services;

/// <summary>
/// 編集した画像に写す撮影の情報（EXIF）を作る。日時・位置・カメラの設定は残し、元の絵が分かるものは写さない:
/// 中に入っている小さい見本には切り落とした所が写っていて、メーカーだけの記録（MakerNote）にも見本が入ることがある。
/// </summary>
internal static class ExifCopy
{
    private const ushort Orientation = 0x0112, ExifPlace = 0x8769, GpsPlace = 0x8825, PixelWidth = 0xA002, PixelHeight = 0xA003;

    /// <summary>写さない項目: 縦横・画像の置き場所・見本・色の決まり・ほかの形の記録・メーカーだけの記録。</summary>
    private static readonly HashSet<ushort> Dropped =
    [
        0x0100, 0x0101, 0x0102, 0x0103, 0x0106, 0x0111, 0x0115, 0x0116, 0x0117, 0x011C, 0x0142, 0x0143, 0x0144, 0x0145, 0x014A, 0x0201, 0x0202,
        0x02BC, 0x83BB, 0x8649, 0x8773, 0x927C, 0xA005, 0xC4A5, 0xEA1C,
    ];

    private sealed record Entry(ushort Tag, ushort Type, uint Count, byte[] Value);

    /// <summary>向きは「そのまま」、縦横は新しい大きさにした撮影の情報（TIFF の形）。読めなければ null。</summary>
    public static byte[]? ForEdited(byte[] tiff, int width, int height)
    {
        try
        {
            if (tiff.Length < 8)
                return null;
            bool little;
            if (tiff[0] == 'I' && tiff[1] == 'I')
                little = true;
            else if (tiff[0] == 'M' && tiff[1] == 'M')
                little = false;
            else
                return null;
            var reader = new Reader(tiff, little);
            if (reader.Short(2) != 42)
                return null;
            var top = reader.Directory(reader.Long(4));
            var exif = top.Find(e => e.Tag == ExifPlace) is { } e1 ? reader.Directory(reader.LongOf(e1)) : [];
            var gps = top.Find(e => e.Tag == GpsPlace) is { } e2 ? reader.Directory(reader.LongOf(e2)) : [];
            top.RemoveAll(e => Dropped.Contains(e.Tag) || e.Tag is ExifPlace or GpsPlace);
            exif.RemoveAll(e => Dropped.Contains(e.Tag));
            Replace(top, Orientation, 3, reader.Bytes((ushort)1));
            Replace(exif, PixelWidth, 4, reader.Bytes((uint)width));
            Replace(exif, PixelHeight, 4, reader.Bytes((uint)height));
            if (exif.Count > 0)
                top.Add(new(ExifPlace, 4, 1, new byte[4]));
            if (gps.Count > 0)
                top.Add(new(GpsPlace, 4, 1, new byte[4]));
            if (top.Count == 0)
                return null;
            var exifAt = 8 + SizeOf(top);
            var gpsAt = exifAt + (exif.Count > 0 ? SizeOf(exif) : 0);
            if (exif.Count > 0)
                Replace(top, ExifPlace, 4, reader.Bytes((uint)exifAt));
            if (gps.Count > 0)
                Replace(top, GpsPlace, 4, reader.Bytes((uint)gpsAt));
            var to = new byte[gpsAt + (gps.Count > 0 ? SizeOf(gps) : 0)];
            tiff.AsSpan(0, 4).CopyTo(to);
            reader.Bytes(8u).CopyTo(to, 4);
            Write(to, 8, top, reader);
            if (exif.Count > 0)
                Write(to, exifAt, exif, reader);
            if (gps.Count > 0)
                Write(to, gpsAt, gps, reader);
            return to;
        }
        catch (Exception ex) when (ex is ArgumentException or IndexOutOfRangeException or OverflowException)
        {
            return null; // 壊れた記録は写さない
        }
    }

    private static void Replace(List<Entry> entries, ushort tag, ushort type, byte[] value)
    {
        var at = entries.FindIndex(e => e.Tag == tag);
        if (at >= 0)
            entries[at] = new(tag, type, 1, value);
    }

    private static int SizeOf(List<Entry> entries) => 2 + (entries.Count * 12) + 4 + entries.Where(e => e.Value.Length > 4).Sum(e => e.Value.Length + (e.Value.Length & 1));

    private static void Write(byte[] to, int at, List<Entry> entries, Reader form)
    {
        entries.Sort((a, b) => a.Tag.CompareTo(b.Tag));
        form.Bytes((ushort)entries.Count).CopyTo(to, at);
        var far = at + 2 + (entries.Count * 12) + 4;
        at += 2;
        foreach (var entry in entries)
        {
            form.Bytes(entry.Tag).CopyTo(to, at);
            form.Bytes(entry.Type).CopyTo(to, at + 2);
            form.Bytes(entry.Count).CopyTo(to, at + 4);
            if (entry.Value.Length <= 4)
                entry.Value.CopyTo(to, at + 8);
            else
            {
                form.Bytes((uint)far).CopyTo(to, at + 8);
                entry.Value.CopyTo(to, far);
                far += entry.Value.Length + (entry.Value.Length & 1);
            }
            at += 12;
        }
    }

    private sealed class Reader(byte[] tiff, bool little)
    {
        public ushort Short(long at) => little ? BinaryPrimitives.ReadUInt16LittleEndian(tiff.AsSpan(checked((int)at))) : BinaryPrimitives.ReadUInt16BigEndian(tiff.AsSpan(checked((int)at)));

        public uint Long(long at) => little ? BinaryPrimitives.ReadUInt32LittleEndian(tiff.AsSpan(checked((int)at))) : BinaryPrimitives.ReadUInt32BigEndian(tiff.AsSpan(checked((int)at)));

        public uint LongOf(Entry entry) => little ? BinaryPrimitives.ReadUInt32LittleEndian(entry.Value) : BinaryPrimitives.ReadUInt32BigEndian(entry.Value);

        public byte[] Bytes(ushort value)
        {
            var bytes = new byte[2];
            if (little)
                BinaryPrimitives.WriteUInt16LittleEndian(bytes, value);
            else
                BinaryPrimitives.WriteUInt16BigEndian(bytes, value);
            return bytes;
        }

        public byte[] Bytes(uint value)
        {
            var bytes = new byte[4];
            if (little)
                BinaryPrimitives.WriteUInt32LittleEndian(bytes, value);
            else
                BinaryPrimitives.WriteUInt32BigEndian(bytes, value);
            return bytes;
        }

        /// <summary>1 つの表の項目。中身の置き場所が外れている項目は飛ばす。</summary>
        public List<Entry> Directory(long at)
        {
            var entries = new List<Entry>();
            var count = Short(at);
            for (var i = 0; i < count; i++)
            {
                var place = at + 2 + (i * 12L);
                if (place + 12 > tiff.Length)
                    break;
                var (tag, type, number) = (Short(place), Short(place + 2), Long(place + 4));
                var size = type switch { 1 or 2 or 6 or 7 => 1, 3 or 8 => 2, 4 or 9 or 11 or 13 => 4, 5 or 10 or 12 => 8, _ => 0 } * (long)number;
                if (size == 0 || entries.Exists(e => e.Tag == tag))
                    continue;
                var from = size <= 4 ? place + 8 : Long(place + 8);
                if (from + size <= tiff.Length)
                    entries.Add(new(tag, type, number, tiff.AsSpan((int)from, (int)size).ToArray()));
            }
            return entries;
        }
    }
}
