using System.Text;

namespace MediaShelf.Recovery;

/// <summary>ごみ箱の中の名前：情報は <c>$I</c>、中身は <c>$R</c> のあとに、同じ 6 文字と元の拡張子が続く。</summary>
public static class RecycleNames
{
    private static readonly System.Buffers.SearchValues<char> Letters = System.Buffers.SearchValues.Create("ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789");

    public static bool IsInfo(string name) => IsNamed(name, 'I');

    public static bool IsContent(string name) => IsNamed(name, 'R');

    /// <summary>情報と中身で同じになる部分。</summary>
    public static string KeyOf(string name) => name[2..].ToUpperInvariant();

    /// <summary>元のパスから、ドライブを除いたもの（書き出し先のフォルダーの中に置くため）。</summary>
    public static string WithoutDrive(string path) => path[(path.Length >= 2 && path[1] == ':' ? 2 : 0)..].Replace('/', '\\').Trim('\\');

    private static bool IsNamed(string name, char kind) =>
        name.Length >= 8 && name[0] == '$' && char.ToUpperInvariant(name[1]) == kind && name.AsSpan(2, 6).IndexOfAnyExcept(Letters) < 0 && (name.Length == 8 || name[8] == '.');
}

/// <summary>
/// ごみ箱の情報（<c>$Ixxxxxx.拡張子</c>）の中身：元のパス・移した日時・大きさ。Windows Vista 以降の形式。
/// 今の Windows のごみ箱（<c>MediaShelf.Platform.RecycleBinFolder</c>）と、ディスクから読んだごみ箱の両方で使う。
/// </summary>
public sealed record RecycleInfo(string OriginalPath, DateTime DeletedUtc, long Size)
{
    /// <summary>情報の中身を読む。形式が違えば null。</summary>
    public static RecycleInfo? Parse(byte[] bytes)
    {
        if (bytes.Length < 24)
            return null;
        var version = BitConverter.ToInt64(bytes, 0);
        var size = BitConverter.ToInt64(bytes, 8);
        var time = BitConverter.ToInt64(bytes, 16);
        string path;
        if (version == 1)
        {
            // Vista・7: 260 文字ぶん（520 バイト）の場所に NUL で終わるパス
            path = Encoding.Unicode.GetString(bytes, 24, Math.Min(520, bytes.Length - 24) & ~1);
        }
        else if (version == 2)
        {
            // 8・10・11: 文字数（NUL を含む）のあとにパス
            if (bytes.Length < 28)
                return null;
            var chars = BitConverter.ToInt32(bytes, 24);
            if (chars <= 0 || 28L + (chars * 2L) > bytes.Length)
                return null;
            path = Encoding.Unicode.GetString(bytes, 28, chars * 2);
        }
        else
        {
            return null;
        }
        var end = path.IndexOf('\0');
        if (end >= 0)
            path = path[..end];
        if (path.Length == 0)
            return null;
        DateTime deleted;
        try
        {
            deleted = DateTime.FromFileTimeUtc(time);
        }
        catch (ArgumentOutOfRangeException)
        {
            deleted = DateTime.MinValue;
        }
        return new RecycleInfo(path, deleted, size);
    }
}
