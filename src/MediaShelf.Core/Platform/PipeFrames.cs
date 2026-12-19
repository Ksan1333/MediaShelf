using System.Buffers.Binary;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace MediaShelf.Core.Platform;

/// <summary>名前付きパイプの 1 つの電文：長さ（4 バイト・小さい桁が先）＋ JSON（UTF-8）。生成エンジンと、データの救出の Helper で使う。</summary>
public static class PipeFrames
{
    private const int MaxFrame = 64 << 20;

    public static async Task WriteAsync(Stream stream, JsonNode message, CancellationToken ct)
    {
        var body = JsonSerializer.SerializeToUtf8Bytes(message);
        var frame = new byte[body.Length + 4];
        BinaryPrimitives.WriteInt32LittleEndian(frame, body.Length);
        body.CopyTo(frame, 4);
        await stream.WriteAsync(frame, ct).ConfigureAwait(false);
        await stream.FlushAsync(ct).ConfigureAwait(false);
    }

    public static async Task<JsonElement> ReadAsync(Stream stream, CancellationToken ct)
    {
        var head = new byte[4];
        await stream.ReadExactlyAsync(head, ct).ConfigureAwait(false);
        var n = BinaryPrimitives.ReadInt32LittleEndian(head);
        if (n is < 0 or > MaxFrame)
            throw new IOException("電文の長さが正しくありません");
        var body = new byte[n];
        await stream.ReadExactlyAsync(body, ct).ConfigureAwait(false);
        using var doc = JsonDocument.Parse(body);
        return doc.RootElement.Clone();
    }
}
