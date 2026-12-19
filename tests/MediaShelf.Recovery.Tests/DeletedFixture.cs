using System.Buffers.Binary;
using System.Text;

namespace MediaShelf.Recovery.Tests;

/// <summary>
/// 複製（ntfs-live.zip）の「消した.bin」は、書いてすぐ消したので、中身がディスクに届いていない（「書き終えた大きさ」が 0）。
/// ふつうに消したファイルの形にする：空いている番地に中身を置き、書き終えた大きさを直す。MediaShelf.Tests でも使う。
/// </summary>
internal static class DeletedFixture
{
    public const string Name = "消した.bin";
    public static byte[] Content { get; } = Encoding.ASCII.GetBytes(string.Concat(Enumerable.Range(0, 3000).Select(i => $"deleted {i:D8}\r\n")))[..20000];

    /// <summary>中身の番地（パーティションの先頭から）。</summary>
    public static long Start { get; private set; }

    public static byte[] Fill(byte[] original)
    {
        const int Cluster = 4096;
        var image = (byte[])original.Clone();
        var partition = BinaryPrimitives.ReadUInt32LittleEndian(image.AsSpan(0x1BE + 8)) * 512L;
        var name = Encoding.Unicode.GetBytes(Name);
        for (var at = 0; (at = IndexOf(image, name, at)) >= 0; at++)
        {
            var record = image.AsSpan(0, at).LastIndexOf("FILE"u8);
            if (record < 0 || at - record > 1024 || (image[record + 0x16] & 1) != 0)
                continue; // 生きているもの・索引の中の名前
            var attribute = record + image[record + 0x14];
            while (BinaryPrimitives.ReadInt32LittleEndian(image.AsSpan(attribute)) != 0x80)
                attribute += BinaryPrimitives.ReadInt32LittleEndian(image.AsSpan(attribute + 4));
            BinaryPrimitives.WriteInt64LittleEndian(image.AsSpan(attribute + 0x38), Content.Length);
            var runs = attribute + image[attribute + 0x20]; // 21 05 9C 22：5 クラスターが、0x229C から
            if (image[runs] != 0x21)
                throw new InvalidOperationException("複製の形が変わっています");
            Start = BinaryPrimitives.ReadInt16LittleEndian(image.AsSpan(runs + 2)) * (long)Cluster;
            Content.CopyTo(image, partition + Start);
            return image;
        }
        throw new InvalidOperationException("複製に、消したファイルがありません");
    }

    private static int IndexOf(byte[] image, byte[] pattern, int from) => image.AsSpan(from).IndexOf(pattern) is >= 0 and var i ? from + i : -1;
}
