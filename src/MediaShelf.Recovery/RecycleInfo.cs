using System.Text;

namespace MediaShelf.Recovery;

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
