using System.Text.RegularExpressions;

namespace MediaShelf.Core.Model;

/// <summary>書庫の形式（ADR 0009）。</summary>
public enum ArchiveFormat
{
    /// <summary>書庫ではない（分割された RAR の一部も含む）。</summary>
    None,

    /// <summary>ZIP・CBZ（.NET の標準で読む）。</summary>
    Zip,

    /// <summary>RAR・CBR（SharpCompress で読む。2026-11-28）。</summary>
    Rar,

    /// <summary>7z・CB7（SharpCompress で読む。2026-11-28）。</summary>
    SevenZip,
}

/// <summary>
/// 書庫の形式を拡張子で決める（ADR 0009。2026-11-28 ユーザー「MediaShelfってrarひらけない？」→「すすめて」）。
/// 分割された RAR（「名前.part2.rar」など。DLsite の分割のダウンロードなど）は、1 つだけでは中身がそろわないので書庫にしない。
/// </summary>
public static partial class ArchiveFormats
{
    public static ArchiveFormat Of(string path)
    {
        var extension = Path.GetExtension(path.AsSpan());
        if (extension.Equals(".zip", StringComparison.OrdinalIgnoreCase) || extension.Equals(".cbz", StringComparison.OrdinalIgnoreCase))
            return ArchiveFormat.Zip;
        if (extension.Equals(".rar", StringComparison.OrdinalIgnoreCase) || extension.Equals(".cbr", StringComparison.OrdinalIgnoreCase))
            return IsSplitRar(path) ? ArchiveFormat.None : ArchiveFormat.Rar;
        if (extension.Equals(".7z", StringComparison.OrdinalIgnoreCase) || extension.Equals(".cb7", StringComparison.OrdinalIgnoreCase))
            return ArchiveFormat.SevenZip;
        return ArchiveFormat.None;
    }

    /// <summary>
    /// 中身の先頭の印で形式を決める（.cbz という名前の RAR など、拡張子と中身が違う書庫がある）。
    /// 書庫の拡張子でなければ None。印が分からないとき・ファイルを読めないときは拡張子で決める。
    /// </summary>
    public static ArchiveFormat Detect(string path)
    {
        var byName = Of(path);
        if (byName == ArchiveFormat.None)
            return ArchiveFormat.None;
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            Span<byte> head = stackalloc byte[6];
            var read = stream.ReadAtLeast(head, head.Length, throwOnEndOfStream: false);
            return Sniff(head[..read]) ?? byName;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return byName;
        }
    }

    /// <summary>先頭のバイト列の印（ZIP「PK」・RAR「Rar!」・7z「7z¼¯'」）。分からなければ null。</summary>
    public static ArchiveFormat? Sniff(ReadOnlySpan<byte> head) =>
        head.StartsWith(RarSignature) ? ArchiveFormat.Rar
        : head.StartsWith(SevenZipSignature) ? ArchiveFormat.SevenZip
        : head.StartsWith(ZipSignature) ? ArchiveFormat.Zip
        : null;

    private static ReadOnlySpan<byte> RarSignature => [0x52, 0x61, 0x72, 0x21, 0x1A, 0x07];
    private static ReadOnlySpan<byte> SevenZipSignature => [0x37, 0x7A, 0xBC, 0xAF, 0x27, 0x1C];
    private static ReadOnlySpan<byte> ZipSignature => [0x50, 0x4B];

    /// <summary>ZIP・CBZ か（拡張子で。音声の再生・ゲームの展開は ZIP だけ）。</summary>
    public static bool IsZip(string path) => Of(path) == ArchiveFormat.Zip;

    /// <summary>画面に出す形式の名前（「ZIP」「RAR」「7z」）。書庫でなければ「ZIP」（前からの文言のまま）。</summary>
    public static string Label(string path) => Label(Of(path));

    public static string Label(ArchiveFormat format) => format switch
    {
        ArchiveFormat.Rar => "RAR",
        ArchiveFormat.SevenZip => "7z",
        _ => "ZIP",
    };

    /// <summary>分割された RAR の一部（「名前.part1.rar」「名前.part2.rar」など）。</summary>
    public static bool IsSplitRar(string path)
    {
        var name = Path.GetFileName(path.AsSpan());
        return (name.EndsWith(".rar", StringComparison.OrdinalIgnoreCase) || name.EndsWith(".cbr", StringComparison.OrdinalIgnoreCase))
            && SplitRarPattern().IsMatch(name);
    }

    [GeneratedRegex(@"\.part\d+\.(?:rar|cbr)$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex SplitRarPattern();
}
