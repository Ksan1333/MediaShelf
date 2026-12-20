using System.Text;

namespace MediaShelf.Core.Model;

/// <summary>文字のファイルの文字コードを見分けて読む。</summary>
public static class TextDecoding
{
    /// <summary>UTF-8（BOM あり・なし）・UTF-16（BOM）、どれでもなければ Shift_JIS として読む。</summary>
    public static string Decode(byte[] bytes)
    {
        if (bytes.Length >= 2 && ((bytes[0] == 0xFF && bytes[1] == 0xFE) || (bytes[0] == 0xFE && bytes[1] == 0xFF)))
            return new StreamReader(new MemoryStream(bytes), detectEncodingFromByteOrderMarks: true).ReadToEnd();
        try
        {
            return new UTF8Encoding(false, throwOnInvalidBytes: true).GetString(bytes).TrimStart('\uFEFF');
        }
        catch (DecoderFallbackException)
        {
            return ZipNames.NameEncoding.GetString(bytes);
        }
    }
}
