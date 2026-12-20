using System.Buffers.Binary;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace MediaShelf.Remote.Files;

public enum MediaKind { Dir, Image, Video, File }

public enum TakenSource { ExifWithOffset, ExifAssumedLocal, QuickTime }

/// <summary>撮影日時（UTC のエポックミリ秒）と、どこから読んだか。</summary>
public readonly record struct Taken(long AtMs, TakenSource Source)
{
    public string SourceName => Source switch
    {
        TakenSource.ExifWithOffset => "exif",
        TakenSource.ExifAssumedLocal => "exif-local",
        _ => "quicktime",
    };
}

/// <summary>
/// ファイルの種類と撮影日時（MediaRelay の設計書 3 章）。撮影日時はファイルの中から直接読む（外部ツールを使わない）。
/// - 写真：EXIF の DateTimeOriginal（なければ DateTimeDigitized）。時差（OffsetTime…）があればそれを使い、なければ PC の時差とみなす。
///   JPEG・HEIC/HEIF・AVIF・PNG・WebP・TIFF（DNG）に対応。
/// - 動画：MP4/MOV の moov/mvhd の作成日時（UTC の決まり）。
/// </summary>
public static partial class MediaInfo
{
    private static string Ext(string name)
    {
        var e = Path.GetExtension(name);
        return e.Length > 1 ? e[1..].ToLowerInvariant() : "";
    }

    public static MediaKind KindOf(string name) => Ext(name) switch
    {
        "jpg" or "jpeg" or "png" or "gif" or "webp" or "bmp" or "heic" or "heif" or "avif" or "tif" or "tiff" or "dng" => MediaKind.Image,
        "mp4" or "mov" or "m4v" or "3gp" or "3g2" or "mkv" or "webm" or "avi" or "mts" or "m2ts" => MediaKind.Video,
        _ => MediaKind.File,
    };

    public static string KindName(MediaKind k) => k switch
    {
        MediaKind.Dir => "dir",
        MediaKind.Image => "image",
        MediaKind.Video => "video",
        _ => "file",
    };

    public static string MimeOf(string name) => Ext(name) switch
    {
        "jpg" or "jpeg" => "image/jpeg",
        "png" => "image/png",
        "gif" => "image/gif",
        "webp" => "image/webp",
        "bmp" => "image/bmp",
        "heic" => "image/heic",
        "heif" => "image/heif",
        "avif" => "image/avif",
        "tif" or "tiff" => "image/tiff",
        "dng" => "image/x-adobe-dng",
        "mp4" or "m4v" => "video/mp4",
        "mov" => "video/quicktime",
        "3gp" => "video/3gpp",
        "3g2" => "video/3gpp2",
        "mkv" => "video/x-matroska",
        "webm" => "video/webm",
        "avi" => "video/x-msvideo",
        "mts" or "m2ts" => "video/mp2t",
        "mp3" => "audio/mpeg",
        "m4a" or "m4b" => "audio/mp4",
        "aac" => "audio/aac",
        "wav" => "audio/wav",
        "flac" => "audio/flac",
        "ogg" or "oga" or "opus" => "audio/ogg",
        "pdf" => "application/pdf",
        _ => "application/octet-stream",
    };

    /// <summary>
    /// 写真・動画のほかに、スマホの画面で開けるもの（2026-12-16 ユーザー希望「PCデータを閲覧したい」）：音声は audio、文字は text。ほかは null。
    /// 種類（<see cref="KindOf"/>）は増やさない（MediaShelf Pocket も読む値のため）。
    /// </summary>
    public static string? OpenAs(string name) => Ext(name) switch
    {
        "mp3" or "m4a" or "m4b" or "aac" or "wav" or "flac" or "ogg" or "oga" or "opus" => "audio",
        "txt" or "md" or "log" or "csv" or "tsv" or "json" or "xml" or "yml" or "yaml" or "ini" or "cfg" or "conf" or "toml" or "cue" or "nfo"
            or "srt" or "vtt" or "ass" or "ssa" or "lrc" or "bat" or "cmd" or "ps1" or "sh" or "py" or "js" or "ts" or "css" or "cs" or "c" or "h" or "cpp" or "java" or "rs" or "sql" => "text",
        _ => null,
    };

    /// <summary>ブラウザーがそのまま表示できない画像。表示には JPEG に変換する。</summary>
    public static bool NeedsConversion(string name) => Ext(name) is "heic" or "heif" or "avif" or "tif" or "tiff" or "dng";

    /// <summary>撮影日時を読む。local は時差の書いていない EXIF の日時に使う時差（本番は TimeZoneInfo.Local）。</summary>
    public static Taken? ReadTaken(string path, TimeZoneInfo local)
    {
        try
        {
            return KindOf(path) switch
            {
                MediaKind.Image => ReadExifTaken(path, local),
                MediaKind.Video => Mp4.ReadCreated(path) is long ms ? new Taken(ms, TakenSource.QuickTime) : null,
                _ => null,
            };
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or EndOfStreamException or InvalidDataException or ArgumentException or IndexOutOfRangeException or OverflowException)
        {
            return null;
        }
    }

    private static Taken? ReadExifTaken(string path, TimeZoneInfo local) => ReadExif(path) is { } tags ? TakenOf(tags.Dates, local) : null;

    private static ExifReader.Tags? ReadExif(string path)
    {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 16 * 1024);
        return ExifReader.FindTiff(fs) is { } tiff ? ExifReader.ReadTags(tiff) : null;
    }

    /// <summary>
    /// カメラで撮ったものかと、撮影日時・場所（2026-12-20。写真の流れ）。画像は EXIF にメーカー・機種か撮影日時があるもの、動画（MP4・MOV）は
    /// 作成日時と、撮った端末か場所の記録があるもの（記録を書かないカメラもあるので、カメラが付ける名前でもよい）。
    /// 壊れたファイルは「撮ったものではない」。開けなければ IOException。
    /// </summary>
    public static PhotoInfo ReadPhoto(string path, TimeZoneInfo local)
    {
        try
        {
            switch (KindOf(path))
            {
                case MediaKind.Image when ReadExif(path) is { } tags:
                    var taken = DateOf(tags.Dates.Original) ?? DateOf(tags.Dates.Digitized);
                    return new(taken is not null || tags.Make is not null || tags.Model is not null, taken, tags.Place);
                case MediaKind.Video when Mp4.ReadDevice(path) is { } device:
                    DateTime? made = Mp4.ReadCreated(path) is { } ms ? TimeZoneInfo.ConvertTimeFromUtc(DateTimeOffset.FromUnixTimeMilliseconds(ms).UtcDateTime, local) : null;
                    return new(made is not null && (device.HasDevice || device.Place is not null || CameraName().IsMatch(Path.GetFileName(path))), made, device.Place);
                default:
                    return default;
            }
        }
        catch (Exception e) when (e is EndOfStreamException or InvalidDataException or ArgumentException or OverflowException or IndexOutOfRangeException)
        {
            return default;
        }
    }

    private static Taken? TakenOf(ExifReader.DateTags tags, TimeZoneInfo local)
    {
        var (dt, off) = tags.Original is not null ? (tags.Original, tags.OffsetOriginal) : (tags.Digitized, tags.OffsetDigitized);
        if (dt is null) return null;
        if (DateOf(dt) is not { } naive) return null;
        if (off is not null && TryParseOffset(off.Trim(), out var offset))
        {
            return new Taken(new DateTimeOffset(naive, offset).ToUnixTimeMilliseconds(), TakenSource.ExifWithOffset);
        }
        if (local.IsInvalidTime(naive)) return null;
        var o = local.IsAmbiguousTime(naive) ? local.GetAmbiguousTimeOffsets(naive).Max() : local.GetUtcOffset(naive);
        return new Taken(new DateTimeOffset(naive, o).ToUnixTimeMilliseconds(), TakenSource.ExifAssumedLocal);
    }

    private static DateTime? DateOf(string? text) =>
        DateTime.TryParseExact(text?.Trim(), "yyyy:MM:dd HH:mm:ss", CultureInfo.InvariantCulture, DateTimeStyles.None, out var at) && at.Year >= 1900 ? at : null;

    /// <summary>カメラ・スマホが動画に付ける名前。</summary>
    [GeneratedRegex(@"^(DSC|IMG_|MVI_|PXL_|VID_|GOPR|G[HX]\d{6}|DJI_|C\d{4}\.)", RegexOptions.IgnoreCase)]
    private static partial Regex CameraName();

    private static bool TryParseOffset(string s, out TimeSpan offset)
    {
        offset = default;
        if (s.Length != 6 || (s[0] != '+' && s[0] != '-') || s[3] != ':') return false;
        if (!int.TryParse(s.AsSpan(1, 2), NumberStyles.None, CultureInfo.InvariantCulture, out var h)) return false;
        if (!int.TryParse(s.AsSpan(4, 2), NumberStyles.None, CultureInfo.InvariantCulture, out var m)) return false;
        if (h > 14 || m > 59) return false;
        offset = new TimeSpan(h, m, 0) * (s[0] == '-' ? -1 : 1);
        return true;
    }
}

/// <summary>撮影地（度。北と東が正）。</summary>
public readonly record struct GeoPoint(double Lat, double Lon)
{
    /// <summary>範囲の外と、位置を取れなかったカメラが書く 0,0 は null。</summary>
    public static GeoPoint? Of(double lat, double lon) =>
        double.IsFinite(lat) && double.IsFinite(lon) && Math.Abs(lat) <= 90 && Math.Abs(lon) <= 180 && (Math.Abs(lat) > 1e-4 || Math.Abs(lon) > 1e-4) ? new(lat, lon) : null;

    /// <summary>ISO 6709 の「+35.6586+139.7454+010.000/」。度だけの書き方を読む。</summary>
    public static GeoPoint? Parse(string text)
    {
        var second = text.IndexOfAny(['+', '-'], 1);
        if (second < 0) return null;
        var end = text.IndexOfAny(['+', '-', '/', '\0', 'C'], second + 1);
        return double.TryParse(text.AsSpan(0, second), NumberStyles.Float, CultureInfo.InvariantCulture, out var lat)
            && double.TryParse(text.AsSpan(second, (end < 0 ? text.Length : end) - second), NumberStyles.Float, CultureInfo.InvariantCulture, out var lon) ? Of(lat, lon) : null;
    }
}

/// <param name="IsCamera">カメラ・スマホで撮ったもの。</param>
/// <param name="Taken">撮影日時（撮った所の時計のまま）。</param>
public readonly record struct PhotoInfo(bool IsCamera, DateTime? Taken, GeoPoint? Place);

/// <summary>EXIF（TIFF の形）を、JPEG・TIFF・PNG・WebP・HEIF の中から探して、日時の欄だけ読む。</summary>
internal static class ExifReader
{
    public sealed record DateTags(string? Original, string? OffsetOriginal, string? Digitized, string? OffsetDigitized);

    public sealed record Tags(DateTags Dates, string? Make, string? Model, GeoPoint? Place);

    private const int MaxExif = 4 * 1024 * 1024;

    private static byte[] Read(Stream s, long at, int n)
    {
        s.Seek(at, SeekOrigin.Begin);
        var b = new byte[n];
        s.ReadExactly(b);
        return b;
    }

    /// <summary>TIFF の形の EXIF（"II*\0" か "MM\0*" から始まるバイト列）を返す。見つからなければ null。</summary>
    public static byte[]? FindTiff(Stream s)
    {
        if (s.Length < 12) return null;
        var head = Read(s, 0, 12);
        if (head[0] == 0xFF && head[1] == 0xD8) return FromJpeg(s);
        if ((head[0] == 'I' && head[1] == 'I' && head[2] == 42 && head[3] == 0) || (head[0] == 'M' && head[1] == 'M' && head[2] == 0 && head[3] == 42))
            return Read(s, 0, (int)Math.Min(s.Length, MaxExif));
        if (head[0] == 0x89 && head[1] == 'P' && head[2] == 'N' && head[3] == 'G') return FromPng(s);
        if (head.AsSpan(0, 4).SequenceEqual("RIFF"u8) && head.AsSpan(8, 4).SequenceEqual("WEBP"u8)) return FromWebp(s);
        if (head.AsSpan(4, 4).SequenceEqual("ftyp"u8)) return FromHeif(s);
        return null;
    }

    private static byte[]? StripExifPrefix(byte[] b)
        => b.Length >= 6 && b.AsSpan(0, 6).SequenceEqual("Exif\0\0"u8) ? b[6..] : b;

    private static byte[]? FromJpeg(Stream s)
    {
        long pos = 2;
        while (pos + 4 <= s.Length)
        {
            var m = Read(s, pos, 4);
            if (m[0] != 0xFF) return null;
            var marker = m[1];
            if (marker == 0xD8 || (marker >= 0xD0 && marker <= 0xD7) || marker == 0x01) { pos += 2; continue; }
            if (marker == 0xFF) { pos += 1; continue; }
            if (marker == 0xDA || marker == 0xD9) return null; // 画像の本体に入った
            var len = BinaryPrimitives.ReadUInt16BigEndian(m.AsSpan(2));
            if (len < 2) return null;
            if (marker == 0xE1 && len >= 8)
            {
                var data = Read(s, pos + 4, len - 2);
                if (data.AsSpan(0, 6).SequenceEqual("Exif\0\0"u8)) return data[6..];
            }
            pos += 2 + len;
        }
        return null;
    }

    private static byte[]? FromPng(Stream s)
    {
        long pos = 8;
        while (pos + 12 <= s.Length)
        {
            var h = Read(s, pos, 8);
            var len = BinaryPrimitives.ReadUInt32BigEndian(h);
            var type = Encoding.ASCII.GetString(h, 4, 4);
            if (type == "eXIf") return len > MaxExif ? null : StripExifPrefix(Read(s, pos + 8, (int)len));
            if (type == "IDAT" || type == "IEND") return null;
            pos += 12 + len;
        }
        return null;
    }

    private static byte[]? FromWebp(Stream s)
    {
        long pos = 12;
        while (pos + 8 <= s.Length)
        {
            var h = Read(s, pos, 8);
            var type = Encoding.ASCII.GetString(h, 0, 4);
            var len = BinaryPrimitives.ReadUInt32LittleEndian(h.AsSpan(4));
            if (type == "EXIF") return len > MaxExif ? null : StripExifPrefix(Read(s, pos + 8, (int)len));
            pos += 8 + len + (len & 1);
        }
        return null;
    }

    // ---- HEIF（HEIC・AVIF）：meta → iinf で 'Exif' の項目を探し、iloc でその場所を読む ----

    private readonly record struct Box(string Type, long Start, long End);

    private static IEnumerable<Box> Boxes(Stream s, long start, long end)
    {
        var pos = start;
        for (var guard = 0; guard < 100_000 && pos + 8 <= end; guard++)
        {
            var h = Read(s, pos, 8);
            long size = BinaryPrimitives.ReadUInt32BigEndian(h);
            var type = Encoding.ASCII.GetString(h, 4, 4);
            long header = 8;
            if (size == 1) { size = (long)BinaryPrimitives.ReadUInt64BigEndian(Read(s, pos + 8, 8)); header = 16; }
            else if (size == 0) size = end - pos;
            if (size < header) yield break;
            yield return new Box(type, pos + header, Math.Min(pos + size, end));
            pos += size;
        }
    }

    private static ulong ReadN(byte[] b, ref int i, int n)
    {
        ulong v = 0;
        for (var k = 0; k < n; k++) v = (v << 8) | b[i++];
        return v;
    }

    private static byte[]? FromHeif(Stream s)
    {
        var meta = Boxes(s, 0, s.Length).FirstOrDefault(b => b.Type == "meta");
        if (meta.Type is null) return null;
        var children = Boxes(s, meta.Start + 4, meta.End).ToList(); // meta は FullBox（版と印の 4 バイト）
        var iinf = children.FirstOrDefault(b => b.Type == "iinf");
        var iloc = children.FirstOrDefault(b => b.Type == "iloc");
        if (iinf.Type is null || iloc.Type is null) return null;

        // iinf：Exif の項目の番号
        var inf = Read(s, iinf.Start, (int)Math.Min(iinf.End - iinf.Start, 1 << 20));
        var ver = inf[0];
        var entriesAt = ver == 0 ? 6 : 8;
        uint? exifId = null;
        foreach (var e in Boxes(new MemoryStream(inf), entriesAt, inf.Length))
        {
            if (e.Type != "infe") continue;
            var ev = inf[e.Start];
            if (ev < 2) continue;
            var j = (int)e.Start + 4;
            var id = ev == 2 ? (uint)ReadN(inf, ref j, 2) : (uint)ReadN(inf, ref j, 4);
            j += 2; // item_protection_index
            if (j + 4 <= inf.Length && Encoding.ASCII.GetString(inf, j, 4) == "Exif") { exifId = id; break; }
        }
        if (exifId is null) return null;

        // iloc：その項目の場所
        var loc = Read(s, iloc.Start, (int)Math.Min(iloc.End - iloc.Start, 1 << 20));
        var i = 0;
        var lv = loc[i]; i += 4;
        var offSize = loc[i] >> 4; var lenSize = loc[i] & 0xF; i++;
        var baseSize = loc[i] >> 4; var idxSize = lv is 1 or 2 ? loc[i] & 0xF : 0; i++;
        var count = lv < 2 ? ReadN(loc, ref i, 2) : ReadN(loc, ref i, 4);
        for (ulong n = 0; n < count; n++)
        {
            var id = lv < 2 ? ReadN(loc, ref i, 2) : ReadN(loc, ref i, 4);
            var method = 0;
            if (lv is 1 or 2) method = (int)(ReadN(loc, ref i, 2) & 0xF);
            i += 2; // data_reference_index
            var baseOffset = (long)ReadN(loc, ref i, baseSize);
            var extents = (int)ReadN(loc, ref i, 2);
            var parts = new List<(long Off, long Len)>();
            for (var k = 0; k < extents; k++)
            {
                if (idxSize > 0) ReadN(loc, ref i, idxSize);
                var off = (long)ReadN(loc, ref i, offSize);
                var len = (long)ReadN(loc, ref i, lenSize);
                parts.Add((off, len));
            }
            if (id != exifId) continue;
            long dataStart = 0;
            if (method == 1)
            {
                var idat = children.FirstOrDefault(b => b.Type == "idat");
                if (idat.Type is null) return null;
                dataStart = idat.Start;
            }
            else if (method != 0) return null;
            var ms = new MemoryStream();
            foreach (var (off, len) in parts)
            {
                var l = len == 0 ? s.Length - (dataStart + baseOffset + off) : len;
                if (ms.Length + l > MaxExif) return null;
                ms.Write(Read(s, dataStart + baseOffset + off, (int)l));
            }
            var data = ms.ToArray();
            if (data.Length < 4) return null;
            var skip = 4 + (int)BinaryPrimitives.ReadUInt32BigEndian(data);
            return skip < data.Length ? data[skip..] : null;
        }
        return null;
    }

    // ---- TIFF ----

    public static Tags ReadTags(byte[] t)
    {
        if (t.Length < 8) return new(new(null, null, null, null), null, null, null);
        var le = t[0] == 'I';
        uint U32(int at) => at + 4 <= t.Length ? (le ? BinaryPrimitives.ReadUInt32LittleEndian(t.AsSpan(at)) : BinaryPrimitives.ReadUInt32BigEndian(t.AsSpan(at))) : 0;
        ushort U16(int at) => at + 2 <= t.Length ? (le ? BinaryPrimitives.ReadUInt16LittleEndian(t.AsSpan(at)) : BinaryPrimitives.ReadUInt16BigEndian(t.AsSpan(at))) : (ushort)0;

        Dictionary<ushort, (ushort Type, uint Count, int ValueAt)> Ifd(uint at)
        {
            var d = new Dictionary<ushort, (ushort, uint, int)>();
            if (at == 0 || at + 2 > t.Length) return d;
            var n = U16((int)at);
            for (var k = 0; k < n; k++)
            {
                var e = (int)at + 2 + k * 12;
                if (e + 12 > t.Length) break;
                d[U16(e)] = (U16(e + 2), U32(e + 4), e + 8);
            }
            return d;
        }

        string? Ascii(Dictionary<ushort, (ushort Type, uint Count, int ValueAt)> ifd, ushort tag)
        {
            if (!ifd.TryGetValue(tag, out var f) || f.Type != 2 || f.Count == 0) return null;
            var at = f.Count <= 4 ? f.ValueAt : (int)U32(f.ValueAt);
            var n = (int)Math.Min(f.Count, 64);
            if (at < 0 || at + n > t.Length) return null;
            var s = Encoding.ASCII.GetString(t, at, n);
            var z = s.IndexOf('\0');
            return z >= 0 ? s[..z] : s;
        }

        var ifd0 = Ifd(U32(4));
        var exif = ifd0.TryGetValue(0x8769, out var p) ? Ifd(U32(p.ValueAt)) : new();
        string? Find(ushort tag) => Ascii(exif, tag) ?? Ascii(ifd0, tag);
        string? Name(ushort tag) => Ascii(ifd0, tag)?.Trim() is { Length: > 0 } name ? name : null;

        // 場所：度・分・秒が 1 つずつ分数で入っている
        double? Degrees(Dictionary<ushort, (ushort Type, uint Count, int ValueAt)> gps, ushort tag, ushort side, string minus)
        {
            if (!gps.TryGetValue(tag, out var f) || f.Type != 5 || f.Count < 1) return null;
            double sum = 0, unit = 1;
            for (var k = 0; k < Math.Min(f.Count, 3); k++, unit *= 60)
            {
                var at = (long)U32(f.ValueAt) + k * 8;
                if (at + 8 > t.Length) return null;
                var (top, under) = (U32((int)at), U32((int)at + 4));
                if (under == 0)
                {
                    if (top != 0 || k == 0) return null;
                    continue;
                }
                sum += (double)top / under / unit;
            }
            return Ascii(gps, side) is { Length: > 0 } s && s[0] == minus[0] ? -sum : sum;
        }

        var gpsIfd = ifd0.TryGetValue(0x8825, out var g) ? Ifd(U32(g.ValueAt)) : new();
        var place = Degrees(gpsIfd, 2, 1, "S") is { } lat && Degrees(gpsIfd, 4, 3, "W") is { } lon ? GeoPoint.Of(lat, lon) : null;
        return new(new(Find(0x9003), Find(0x9011), Find(0x9004), Find(0x9012)), Name(0x010F), Name(0x0110), place);
    }
}

/// <summary>MP4/MOV の moov/mvhd の作成日時（1904-01-01 UTC からの秒）。</summary>
public static class Mp4
{
    private const ulong From1904 = 2_082_844_800;

    public static long? ReadCreated(string path)
    {
        using var f = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 4096);
        var moov = FindBox(f, 0, f.Length, "moov");
        if (moov is null) return null;
        var mvhd = FindBox(f, moov.Value.Start, moov.Value.End, "mvhd");
        if (mvhd is null) return null;
        f.Seek(mvhd.Value.Start, SeekOrigin.Begin);
        var vf = new byte[4];
        f.ReadExactly(vf);
        ulong secs;
        if (vf[0] == 1)
        {
            var b = new byte[8];
            f.ReadExactly(b);
            secs = BinaryPrimitives.ReadUInt64BigEndian(b);
        }
        else
        {
            var b = new byte[4];
            f.ReadExactly(b);
            secs = BinaryPrimitives.ReadUInt32BigEndian(b);
        }
        // 1971 年より前は「日時なし（0）」とみなす
        if (secs < From1904 + 365 * 86_400) return null;
        return checked((long)(secs - From1904) * 1000);
    }

    /// <summary>撮った端末の記録があるかと、場所。iPhone は moov/meta、Android は moov/udta の「©xyz」に書く。MP4・MOV でなければ null。</summary>
    internal static (bool HasDevice, GeoPoint? Place)? ReadDevice(string path)
    {
        using var f = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 4096);
        if (FindBox(f, 0, f.Length, "moov") is not { } moov) return null;
        var (device, place) = (false, (GeoPoint?)null);
        byte[] Read((long Start, long End) box, int most)
        {
            var b = new byte[(int)Math.Clamp(box.End - box.Start, 0, most)];
            f.Seek(box.Start, SeekOrigin.Begin);
            f.ReadExactly(b);
            return b;
        }
        if (FindBox(f, moov.Start, moov.End, "udta") is { } udta)
        {
            if (FindBox(f, udta.Start, udta.End, "©xyz") is { } xyz && Read(xyz, 256) is { Length: > 4 } text)
                place = GeoPoint.Parse(Encoding.ASCII.GetString(text, 4, text.Length - 4)); // 先頭の 4 バイトは、長さと言語
            device = FindBox(f, udta.Start, udta.End, "©mak") is not null || FindBox(f, udta.Start, udta.End, "©mod") is not null;
        }
        if (FindBox(f, moov.Start, moov.End, "meta") is { } meta)
        {
            // QuickTime の meta はふつうの箱、MP4 の meta は先頭に版と印の 4 バイトがある
            var head = Read(meta, 8);
            if (head.Length == 8 && Encoding.ASCII.GetString(head, 4, 4) != "hdlr") meta.Start += 4;
            if (FindBox(f, meta.Start, meta.End, "keys") is { } keysBox && FindBox(f, meta.Start, meta.End, "ilst") is { } ilst)
            {
                var keys = Read(keysBox, 64 * 1024);
                var at = 8;
                for (uint n = 1; at + 8 <= keys.Length; n++)
                {
                    var size = (int)BinaryPrimitives.ReadUInt32BigEndian(keys.AsSpan(at));
                    if (size < 8 || at + size > keys.Length) break;
                    var key = Encoding.ASCII.GetString(keys, at + 8, size - 8);
                    at += size;
                    if (key is "com.apple.quicktime.make" or "com.apple.quicktime.model" or "com.android.manufacturer" or "com.android.model" or "com.android.version") device = true;
                    var number = new byte[4];
                    BinaryPrimitives.WriteUInt32BigEndian(number, n);
                    if (key == "com.apple.quicktime.location.ISO6709" && FindBox(f, ilst.Start, ilst.End, Encoding.Latin1.GetString(number)) is { } item
                        && FindBox(f, item.Start, item.End, "data") is { } data && Read(data, 256) is { Length: > 8 } value)
                        place = GeoPoint.Parse(Encoding.ASCII.GetString(value, 8, value.Length - 8)); // 先頭の 8 バイトは、種類と地域
                }
            }
        }
        return (device, place);
    }

    private static (long Start, long End)? FindBox(FileStream f, long start, long end, string kind)
    {
        var pos = start;
        var h = new byte[8];
        for (var i = 0; i < 100_000; i++)
        {
            if (pos + 8 > end) return null;
            f.Seek(pos, SeekOrigin.Begin);
            f.ReadExactly(h);
            long size = BinaryPrimitives.ReadUInt32BigEndian(h);
            long header = 8;
            if (size == 1)
            {
                var b = new byte[8];
                f.ReadExactly(b);
                size = (long)BinaryPrimitives.ReadUInt64BigEndian(b);
                header = 16;
            }
            else if (size == 0) size = end - pos;
            if (size < header) return null;
            if (Encoding.Latin1.GetString(h, 4, 4) == kind) return (pos + header, Math.Min(pos + size, end));
            pos = checked(pos + size);
        }
        return null;
    }
}
