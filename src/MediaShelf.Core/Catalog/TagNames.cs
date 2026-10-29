using System.Text;
using System.Text.RegularExpressions;

namespace MediaShelf.Core.Catalog;

/// <summary>
/// タグ名の整え方（§5.3）。「軸:値」形式（例「原作:東方」）と、軸のない形（例「お気に入りの声」）の両方を使える。
/// 表記の揺れ（全角/半角・大文字/小文字・前後や「:」まわりの空白）は同じタグとして扱う。
/// </summary>
public static partial class TagNames
{
    public const int MaxLength = 100;

    /// <summary>表示用に整えた名前。NFKC（全角英数・全角コロンを半角に）、空白の連続を 1 つに、「:」の前後の空白を除く。</summary>
    public static string Clean(string name)
    {
        var text = Spaces().Replace(name.Normalize(NormalizationForm.FormKC), " ").Trim();
        return ColonSpaces().Replace(text, ":");
    }

    /// <summary>同じタグかを判定するキー（整えた名前を小文字にしたもの）。</summary>
    public static string Key(string name) => Clean(name).ToLowerInvariant();

    /// <summary>使えない名前なら理由を返す。</summary>
    public static string? Validate(string name)
    {
        var clean = Clean(name);
        if (clean.Length == 0)
            return "タグ名を入力してください";
        if (clean.Length > MaxLength)
            return $"タグ名は {MaxLength} 文字までです";
        if (clean.StartsWith(':') || clean.EndsWith(':'))
            return "「軸:値」の形では、軸と値の両方を入力してください";
        if (clean.Any(char.IsControl))
            return "タグ名に使えない文字が含まれています";
        return null;
    }

    /// <summary>「軸:値」の軸（なければ null）。</summary>
    public static string? Axis(string name)
    {
        var colon = name.IndexOf(':');
        return colon > 0 ? name[..colon] : null;
    }

    /// <summary>入力欄の文字列を、読点・カンマ・改行で区切ってタグ名の一覧にする（空は除く）。</summary>
    public static IReadOnlyList<string> Split(string input) =>
        input.Split([',', '、', '，', '\n', '\r'], StringSplitOptions.RemoveEmptyEntries)
            .Select(Clean)
            .Where(s => s.Length > 0)
            .ToList();

    [GeneratedRegex(@"\s+")]
    private static partial Regex Spaces();

    [GeneratedRegex(@"\s*:\s*")]
    private static partial Regex ColonSpaces();
}
