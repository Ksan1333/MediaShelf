using System.Text;

namespace MediaShelf.Core.Catalog;

/// <summary>文字の形のそろえ方。</summary>
public static class UnicodeForm
{
    /// <summary>
    /// NFKC（全角・半角などをそろえる）。文字の形が壊れた名前（片割れのサロゲート。Windows のファイル名にはありうる）は、そのまま返す
    /// （string.Normalize は例外を投げるので、1 件で一覧や検索の全体が止まる）。
    /// </summary>
    public static string Nfkc(this string text)
    {
        try
        {
            return text.Normalize(NormalizationForm.FormKC);
        }
        catch (ArgumentException)
        {
            return text;
        }
    }
}
