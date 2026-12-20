using System.Buffers.Binary;
using System.IO;
using System.Text;
using MediaShelf.Reading;

namespace MediaShelf.App.Services;

/// <summary>PNG に入っている絵のほかの記録（AI の作り方・説明・撮影の情報）を、WebP の塊にする（docs/design/features/shrink.md）。</summary>
internal static class PictureRecords
{
    private const string XmpKey = "XML:com.adobe.xmp";

    // ComfyUI は EXIF のどの欄からも「workflow:」「prompt:」を読む。メーカー・機種の欄に書くと、カメラで撮った写真に見えるので使わない
    private const ushort WorkflowTag = 0xE000, PromptTag = 0xE001;

    /// <summary>撮影の情報（eXIf）をそのまま移せない理由。移せるなら null。</summary>
    public static string? ExifProblem(ReadOnlySpan<byte> exif)
    {
        var little = exif.StartsWith("II*\0"u8);
        if (exif.Length < 10 || (!little && !exif.StartsWith("MM\0*"u8)))
            return "画像の撮影の情報が読めないので変換しません";
        var at = little ? BinaryPrimitives.ReadUInt32LittleEndian(exif[4..]) : BinaryPrimitives.ReadUInt32BigEndian(exif[4..]);
        ushort Short(ReadOnlySpan<byte> b) => little ? BinaryPrimitives.ReadUInt16LittleEndian(b) : BinaryPrimitives.ReadUInt16BigEndian(b);
        if (at > exif.Length - 2)
            return "画像の撮影の情報が読めないので変換しません";
        var count = Short(exif[(int)at..]);
        for (var (i, entry) = (0, (long)at + 2); i < count && entry + 12 <= exif.Length; i++, entry += 12)
            if (Short(exif[(int)entry..]) == 0x0112 && Short(exif[((int)entry + 8)..]) is not (0 or 1))
                return "画像に向きの情報が入っているので変換しません"; // PNG では使わず WebP では使うアプリがあり、向きが変わって見える
        return null;
    }

    /// <summary>WebP の絵の後ろに置く塊。</summary>
    public static IReadOnlyList<(string Name, byte[] Content)> ForWebp(IEnumerable<(string Type, byte[] Content)> chunks)
    {
        byte[]? exif = null, xmp = null;
        using var texts = new MemoryStream();
        var known = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (type, content) in chunks)
        {
            if (type == "eXIf")
                exif = content;
            if (type is not ("tEXt" or "zTXt" or "iTXt"))
                continue;
            if (AiPromptReader.Decode(type, content) is { } text)
            {
                if (text.Key == XmpKey && xmp is null)
                {
                    xmp = Encoding.UTF8.GetBytes(text.Value);
                    continue;
                }
                known.TryAdd(text.Key, text.Value);
            }
            texts.Write(Big((uint)content.Length));
            texts.Write(Encoding.ASCII.GetBytes(type));
            texts.Write(content);
        }
        var made = new List<(string, byte[])>();
        if ((exif ?? ExifOf(known)) is { } e)
            made.Add(("EXIF", e));
        if (xmp is not null)
            made.Add(("XMP ", xmp));
        if (texts.Length > 0)
            made.Add((AiPromptReader.WebpTexts, texts.ToArray()));
        return made;
    }

    /// <summary>文字の記録が、元と同じに読めるか。</summary>
    public static bool SameTexts(byte[] png, byte[] webp)
    {
        var after = AiPromptReader.ReadTexts(new MemoryStream(webp));
        return AiPromptReader.ReadTexts(new MemoryStream(png)).All(t => t.Key == XmpKey || (after.TryGetValue(t.Key, out var text) && text == t.Value));
    }

    /// <summary>AI の作り方を、ほかの道具が WebP から読む形（WebUI は UserComment、ComfyUI は「名前:中身」の文字）の EXIF にする。</summary>
    private static byte[]? ExifOf(Dictionary<string, string> texts)
    {
        var entries = new List<(ushort Tag, ushort Type, byte[] Value)>();
        if (texts.TryGetValue("workflow", out var workflow))
            entries.Add((WorkflowTag, 2, Encoding.UTF8.GetBytes($"workflow:{workflow}\0")));
        if (texts.TryGetValue("prompt", out var prompt))
            entries.Add((PromptTag, 2, Encoding.UTF8.GetBytes($"prompt:{prompt}\0")));
        var comment = texts.TryGetValue("parameters", out var parameters) ? (byte[])[.. "UNICODE\0"u8, .. Encoding.BigEndianUnicode.GetBytes(parameters)] : null;
        if (entries.Count == 0 && comment is null)
            return null;
        using var made = new MemoryStream();
        made.Write("MM\0*\0\0\0\b"u8);
        if (comment is not null) // UserComment は、別の表（EXIF）の中に置く。表の場所は 1 つ目の表のすぐ後ろ
            entries.Insert(0, (0x8769, 4, Big((uint)(8 + TableSize(entries.Count + 1)))));
        var after = 8 + TableSize(entries.Count) + (comment is null ? 0 : TableSize(1));
        List<byte[]> values = [];
        WriteTable(made, entries, values, ref after);
        if (comment is not null)
            WriteTable(made, [(0x9286, 7, comment)], values, ref after);
        foreach (var value in values)
            made.Write(value);
        return made.ToArray();
    }

    private static int TableSize(int count) => 2 + (count * 12) + 4;

    private static void WriteTable(MemoryStream to, List<(ushort Tag, ushort Type, byte[] Value)> entries, List<byte[]> values, ref int after)
    {
        to.Write(Big((uint)entries.Count).AsSpan(2));
        foreach (var (tag, type, value) in entries)
        {
            to.Write(Big(((uint)tag << 16) | type));
            to.Write(Big(type == 4 ? 1 : (uint)value.Length));
            if (value.Length <= 4)
            {
                to.Write(value);
                to.Write(new byte[4 - value.Length]);
                continue;
            }
            to.Write(Big((uint)after));
            values.Add((value.Length & 1) == 0 ? value : [.. value, 0]);
            after += values[^1].Length;
        }
        to.Write(Big(0));
    }

    private static byte[] Big(uint value)
    {
        var bytes = new byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(bytes, value);
        return bytes;
    }
}
