using System.Text;

namespace MediaShelf.Core.Catalog;

/// <summary>検索の比較用に整えた文字列。NFKC（全角英数・半角カナをそろえる）と小文字。部分一致は Ordinal で比べる。</summary>
public static class SearchKeys
{
    public static string Normalize(string text) => text.Normalize(NormalizationForm.FormKC).ToLowerInvariant();
}