using System.Globalization;
using System.Text.RegularExpressions;

namespace MediaShelf.App.Services;

/// <summary>
/// まとめて名前を変える決まり（2026-11-22 ユーザー希望「整理の 3: 複数選択での一括の名前の変更（連番・置換）」）。
/// Numbering が false なら置換（Find を Replace に。空の Find は何もしない）、true なら連番（Template の「#」を番号に。「###」なら 3 桁にそろえる。
/// 「#」がなければ「名前 (1)」の形で後ろに付ける）。どちらも拡張子は変えない（名前の部分だけ）。
/// </summary>
public sealed record BulkRenameRule(bool Numbering, string Find, string Replace, string Template, int Start = 1, bool IgnoreCase = true)
{
    private static readonly Regex Hashes = new("#+", RegexOptions.Compiled);

    /// <summary>index 番目（0 から）の作品の新しい名前（拡張子を除いた部分）。</summary>
    public string Apply(string name, int index)
    {
        if (!Numbering)
            return Find.Length == 0 ? name
                : name.Replace(Find, Replace ?? "", IgnoreCase ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
        var number = Start + index;
        var template = Template.Trim();
        if (template.Length == 0)
            template = name + " (#)";
        else if (!template.Contains('#'))
            template += " (#)";
        // いちばん最初の「#」の並びだけを番号にする（桁数はその長さ）
        var match = Hashes.Match(template);
        var digits = number.ToString(CultureInfo.InvariantCulture).PadLeft(match.Length, '0');
        return template[..match.Index] + digits + template[(match.Index + match.Length)..];
    }
}
