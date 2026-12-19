using System.Buffers.Binary;

namespace MediaShelf.Recovery.Ntfs;

/// <summary>NTFS の「内容を圧縮する」で使う圧縮（LZNT1）を解く。</summary>
internal static class Lznt1
{
    private const int ChunkSize = 4096;

    /// <summary>output をちょうど埋める。中身が足りない分は 0。形が壊れていれば失敗にする。</summary>
    public static void Decompress(ReadOnlySpan<byte> input, Span<byte> output)
    {
        output.Clear();
        for (var chunk = 0; chunk < output.Length && input.Length >= 2; chunk += ChunkSize)
        {
            var header = BinaryPrimitives.ReadUInt16LittleEndian(input);
            if (header == 0)
                return; // 終わりの印
            var size = (header & 0xFFF) + 1;
            if (2 + size > input.Length)
                throw Broken();
            var body = input.Slice(2, size);
            var to = output.Slice(chunk, Math.Min(ChunkSize, output.Length - chunk));
            if ((header & 0x8000) == 0)
            {
                if (size > to.Length)
                    throw Broken();
                body.CopyTo(to);
            }
            else
            {
                Expand(body, to);
            }
            input = input[(2 + size)..];
        }
    }

    private static void Expand(ReadOnlySpan<byte> body, Span<byte> to)
    {
        int read = 0, written = 0;
        while (read < body.Length)
        {
            int flags = body[read++];
            for (var bit = 0; bit < 8 && read < body.Length; bit++, flags >>= 1)
            {
                if ((flags & 1) == 0)
                {
                    if (written >= to.Length)
                        throw Broken();
                    to[written++] = body[read++];
                    continue;
                }
                if (read + 2 > body.Length || written == 0)
                    throw Broken();
                var token = BinaryPrimitives.ReadUInt16LittleEndian(body[read..]);
                read += 2;
                // 16 ビットを「どれだけ前か」と「長さ」で分け合う。分け方は、塊の中でどこまで書いたかで変わる
                var distanceBits = 4;
                while (1 << distanceBits < written)
                    distanceBits++;
                var lengthBits = 16 - distanceBits;
                var length = (token & ((1 << lengthBits) - 1)) + 3;
                var distance = (token >> lengthBits) + 1;
                if (distance > written || length > to.Length - written)
                    throw Broken();
                for (var i = 0; i < length; i++, written++)
                    to[written] = to[written - distance]; // 重なることがあるので 1 つずつ
            }
        }
    }

    private static DiskFormatException Broken() => new("圧縮されたファイルの中身が壊れています");
}
