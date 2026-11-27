using System.Buffers.Binary;
using System.IO;
using System.Text;
using MediaShelf.Core.Model;

namespace MediaShelf.Tests;

/// <summary>
/// RAR・7z のテスト用の書庫（ADR 0009。2026-11-28）。名前と中身はすべて架空。
/// RAR はここで無圧縮（store）の書庫を書く（RAR 4 と RAR 5 の形式。rarlab の technote の形）。圧縮した RAR は作れないので、
/// 圧縮の展開は SharpCompress に任せ、ここでは書庫の形（目録・ソリッド・分割・パスワード・名前の文字コード）を確かめる。
/// 7z は 7-Zip で作った小さな書庫を埋め込んだもの（中身は「page 1|」などの短い文字列。名前だけ画像・動画）。
/// </summary>
internal static class TestArchives
{
    /// <summary>RAR に入れるファイル。DeclaredLength は目録に書く展開後の大きさ（展開爆弾・大きすぎるページのまね。null なら中身の大きさ）。</summary>
    public sealed record RarEntry(string Name, byte[] Data, long? DeclaredLength = null, bool Encrypted = false);

    public static RarEntry Text(string name, string content) => new(name, Encoding.UTF8.GetBytes(content));

    /// <summary>
    /// RAR 4（RAR 2.9〜4.x）の無圧縮の書庫を書く。solid はソリッドの書庫、splitAfterLast は分割の 1 つ目（最後のファイルが次に続く）、
    /// encryptedHeaders は名前までパスワードで隠した書庫（印だけ。続きは読めない）、legacyNames は Unicode の印のない Shift_JIS の名前（古い RAR）。
    /// </summary>
    public static string Rar(string path, IReadOnlyList<RarEntry> entries, bool solid = false, bool splitAfterLast = false,
        bool encryptedHeaders = false, bool legacyNames = false)
    {
        using var output = new MemoryStream();
        output.Write([0x52, 0x61, 0x72, 0x21, 0x1A, 0x07, 0x00]);
        var mainFlags = (solid ? 0x0008 : 0) | (splitAfterLast ? 0x0001 | 0x0010 | 0x0100 : 0) | (encryptedHeaders ? 0x0080 : 0);
        WriteRar4Block(output, 0x73, (ushort)mainFlags, new byte[6]);
        for (var i = 0; i < entries.Count; i++)
        {
            var entry = entries[i];
            var (name, unicode) = Rar4Name(entry.Name.Replace('/', '\\'), legacyNames);
            var flags = 0x8000; // PACK_SIZE がある
            if (unicode)
                flags |= 0x0200;
            if (entry.Encrypted)
                flags |= 0x0004;
            if (solid && i > 0)
                flags |= 0x0010;
            if (splitAfterLast && i == entries.Count - 1)
                flags |= 0x0002;
            using var body = new MemoryStream();
            using (var writer = new BinaryWriter(body, Encoding.ASCII, leaveOpen: true))
            {
                writer.Write((uint)entry.Data.Length); // PACK_SIZE
                writer.Write((uint)(entry.DeclaredLength ?? entry.Data.Length)); // UNP_SIZE
                writer.Write((byte)2); // HOST_OS: Windows
                writer.Write(Crc32(entry.Data)); // FILE_CRC
                writer.Write(DosTime(new DateTime(2024, 5, 6, 7, 8, 10)));
                writer.Write((byte)29); // UNP_VER
                writer.Write((byte)0x30); // METHOD: 無圧縮
                writer.Write((ushort)name.Length);
                writer.Write(0x20u); // ATTR
                writer.Write(name);
            }
            WriteRar4Block(output, 0x74, (ushort)flags, body.ToArray());
            output.Write(entry.Data);
        }
        WriteRar4Block(output, 0x7B, 0x4000, []);
        return Save(path, output.ToArray());
    }

    /// <summary>RAR 5 の無圧縮の書庫を書く（名前は UTF-8、区切りは「/」）。</summary>
    public static string Rar5(string path, IReadOnlyList<RarEntry> entries, bool solid = false)
    {
        using var output = new MemoryStream();
        output.Write([0x52, 0x61, 0x72, 0x21, 0x1A, 0x07, 0x01, 0x00]);
        WriteRar5Block(output, [.. VInt(1), .. VInt(0), .. VInt(solid ? 0x0004u : 0)]); // 書庫のヘッダー（ソリッドの印）
        for (var i = 0; i < entries.Count; i++)
        {
            var entry = entries[i];
            var name = Encoding.UTF8.GetBytes(entry.Name.Replace('\\', '/'));
            WriteRar5Block(output,
            [
                .. VInt(2), // ファイルのヘッダー
                .. VInt(0x0002), // 中身がある
                .. VInt((ulong)entry.Data.Length),
                .. VInt(0x0004), // CRC32 がある
                .. VInt((ulong)(entry.DeclaredLength ?? entry.Data.Length)),
                .. VInt(0x20), // 属性
                .. BitConverter.GetBytes(Crc32(entry.Data)),
                .. VInt(solid && i > 0 ? 0x40u : 0), // 圧縮の情報: 無圧縮（ソリッドなら印）
                .. VInt(0), // Windows
                .. VInt((ulong)name.Length),
                .. name,
            ]);
            output.Write(entry.Data);
        }
        WriteRar5Block(output, [.. VInt(5), .. VInt(0), .. VInt(0)]);
        return Save(path, output.ToArray());
    }

    /// <summary>7-Zip で作った 7z（<see cref="SevenZipFixture"/>）を書く。</summary>
    public static string SevenZip(string path, SevenZipFixture fixture) => Save(path, Convert.FromBase64String(fixture switch
    {
        SevenZipFixture.Solid => Solid7z,
        SevenZipFixture.NonSolid => NonSolid7z,
        SevenZipFixture.EncryptedFiles => Encrypted7z,
        SevenZipFixture.EncryptedHeaders => Headers7z,
        _ => throw new ArgumentOutOfRangeException(nameof(fixture)),
    }));

    /// <summary>text を times 回つないだバイト列（埋め込んだ 7z の 1.png は Repeat("page 1|", 24)）。</summary>
    public static byte[] Repeat(string text, int times) => Encoding.ASCII.GetBytes(string.Concat(Enumerable.Repeat(text, times)));

    private static string Save(string path, byte[] bytes)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, bytes);
        return path;
    }

    private static void WriteRar4Block(Stream output, byte type, ushort flags, byte[] body)
    {
        var header = new byte[7 + body.Length];
        header[2] = type;
        BinaryPrimitives.WriteUInt16LittleEndian(header.AsSpan(3), flags);
        BinaryPrimitives.WriteUInt16LittleEndian(header.AsSpan(5), (ushort)header.Length);
        body.CopyTo(header, 7);
        BinaryPrimitives.WriteUInt16LittleEndian(header, (ushort)Crc32(header.AsSpan(2)));
        output.Write(header);
    }

    /// <summary>
    /// RAR 4 の名前。ASCII だけならそのまま。ほかは WinRAR と同じく「代わりの名前 + 0 + 符号化した Unicode の名前」
    /// （符号化はいちばん単純な形: 上位バイト 0 のあと、4 文字ごとに印 0xAA と 1 文字 2 バイト）。legacy なら印なしの Shift_JIS。
    /// </summary>
    private static (byte[] Bytes, bool Unicode) Rar4Name(string name, bool legacy)
    {
        if (name.All(c => c < 0x80))
            return (Encoding.ASCII.GetBytes(name), false);
        if (legacy)
            return (ZipNames.NameEncoding.GetBytes(name), false);
        var bytes = new List<byte>(Encoding.ASCII.GetBytes(name)) { 0, 0 };
        for (var i = 0; i < name.Length; i += 4)
        {
            bytes.Add(0xAA);
            foreach (var c in name.Skip(i).Take(4))
            {
                bytes.Add((byte)c);
                bytes.Add((byte)(c >> 8));
            }
        }
        return ([.. bytes], true);
    }

    private static void WriteRar5Block(Stream output, byte[] fields)
    {
        var size = VInt((ulong)fields.Length);
        output.Write(BitConverter.GetBytes(Crc32([.. size, .. fields])));
        output.Write(size);
        output.Write(fields);
    }

    private static byte[] VInt(ulong value)
    {
        var bytes = new List<byte>();
        do
        {
            var b = (byte)(value & 0x7F);
            value >>= 7;
            bytes.Add(value != 0 ? (byte)(b | 0x80) : b);
        }
        while (value != 0);
        return [.. bytes];
    }

    private static uint DosTime(DateTime t) =>
        (uint)(((t.Year - 1980) << 25) | (t.Month << 21) | (t.Day << 16) | (t.Hour << 11) | (t.Minute << 5) | (t.Second / 2));

    private static readonly uint[] CrcTable = [.. Enumerable.Range(0, 256).Select(n =>
    {
        var c = (uint)n;
        for (var k = 0; k < 8; k++)
            c = (c & 1) != 0 ? 0xEDB88320 ^ (c >> 1) : c >> 1;
        return c;
    })];

    private static uint Crc32(ReadOnlySpan<byte> data)
    {
        var crc = 0xFFFFFFFFu;
        foreach (var b in data)
            crc = CrcTable[(crc ^ b) & 0xFF] ^ (crc >> 8);
        return ~crc;
    }

    // ---- 7-Zip で作った 7z（作り直すときのために、作り方を書いておく） ----
    // 中身: 架空の本/1.png = Repeat("page 1|", 24)、2.png = Repeat("page 2|", 24)、10.png = Repeat("page 10|", 24)、3.jpg = Repeat("page 3|", 24)、
    //       動画.mp4 = Repeat("video|", 24)、説明.txt = Repeat("notes|", 10)、空.txt = 0 バイト（Solid だけ。ほかは 1.png・2.png だけ）
    // Solid: 7z a -t7z -ms=on / NonSolid: -ms=off / EncryptedFiles: -ms=off -p（名前は読める） / EncryptedHeaders: -ms=off -p -mhe=on
    // 書庫の中の並び（Solid）: 空.txt・1.png・10.png・2.png・3.jpg・動画.mp4・説明.txt

    private const string Solid7z =
        "N3q8ryccAAQ766oc8gAAAAAAAAAiAAAAAAAAAJ+/d7zgA4MAJF0AOBhJKsK8bdqQ45c2MmtF1nh2rUWnpxu2thrBibhoE5bD4ScAAAAAgTMHrg/QxEs8nz9HQQQPcQ0SUT0Ogf+Pl/qx8tnMqVOE1/mZ6h3T1aerDr4tGS5/WRQ9yYu4bVV3q1LqVoYxe9zxaVDtXf9xuhOZaFdboYSFPCciiPJXWscMjxFQdvSTc4rewb/rsR8+lp8v8ve8Idpc/2gRlbePPV9mOQ8ZrMztXaFG/1NreDQA5Y/ugJ2bQW8T9Cah4fNVc0QGIETa5zLeyrdxmNXPR52xWedLiZFe+HwIoaisWieDTnoZZLwc3kpAdBcGLAEJgMYABwsBAAEjAwEBBV0AEAAADIFmCgFdfBR5AAA=";

    private const string NonSolid7z =
        "N3q8ryccAAQxOUKgngAAAAAAAAAhAAAAAAAAAMgxB5vgAKcADl0AOBhJKsK8bdqPuRPsAAAA4ACnAA5dADgYSSrCvHQVj7kT7AAAAAAAgTMHrjGZwEoMFdXFMlDrLTJ/AbrAOcbeuj3eA+FeCRjcWmDq8fvMAI82Bz3LDLRcbhmyJQJJQAVqx+fedxuysnRVz6qFXqmyaBeHDwbE2PEiisn436ehgve26JzOnjRE06NgUm/kRAM4v8PG/RPgABcGLAEJcgAHCwEAASMDAQEFXQAQAAAMgKoKAUOwVfoAAA==";

    private const string Encrypted7z =
        "N3q8ryccAATzz58s4wAAAAAAAAAiAAAAAAAAAPA63HL3UI2aKD/k2lqsfsrYKjY8rgaxggY554acR/3H5W+sY+CSoph3YXRrwBD8HapvUGoP28wkxchbo/hD84ysg6KHAACBMweuMZpbnuIQai+NJcmt/DhZ0/e2F+1XVdFLNf+kHKFTlcKOCyhWEHx/ln5p8pAKLZZT+d/LywRnmnPeaGa2AH+mlDkvTnrIGcN2wj/npq5PsiTRGn7z2PhZDuSK3qa8r6hmoFjH/tWIvqJpMA05SsnQGH7JAvpEXl4pB5Eu/18vTDtn4MjDMm6Y7sdTtk+rXQ2iDr5FC8y62hOd6YbKABcGQAEJgKMABwsBAAEjAwEBBV0AEAAADIDaCgGEDybcAAA=";

    private const string Headers7z =
        "N3q8ryccAAS4l+4C8AAAAAAAAAA+AAAAAAAAAAtxFvEhkZ/iVBxEIMmPyHa0vO3Z6oN6rA0aAygu9/UF9Imounjo92nav22SEGoDABtg+XsNHEqf9L/5pg5KRLn6Ut7R0X6kxppe3oPxkln9QsPoUoE+gbtUvZzh4mVdFr8J2Xxg18+eUrsiGB1ptLC2QhgrNR1oBmFfcsnWBEedaQxfcIAjhd2jzbt+Wn2plqsuKES4JSFP8y8k3j/V8Ol5LnWqlfqGETkHj+PJIp6VOvVlppqM8AvNSpFCALM3o2nVC06kkyD/jsBH4Un5pi2awq9kOq6NPxmNXVRZ/sBWxon/mEMDygbO2vxo3Q/2YIZfh7gXBkABCYCwAAcLAQACJAbxBwESUw9/wabwv/uKakfmNRsHfPhEIwMBAQVdABAAAAEADICigNoKAaGoIwIAAA==";
}

/// <summary>埋め込んだ 7z（<see cref="TestArchives.SevenZip"/>）。</summary>
internal enum SevenZipFixture
{
    Solid,
    NonSolid,
    EncryptedFiles,
    EncryptedHeaders,
}
