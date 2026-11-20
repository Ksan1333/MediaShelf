using System.Text;
using System.Text.RegularExpressions;

namespace MediaShelf.Organizing;

/// <summary>
/// 完全バックアップの除外の型（2026-11-20 完全バックアップの改善の段階⑤。組ごと）。当たるものは、バックアップ元・バックアップ先のどちらも比べない・写さない・
/// バックアップ先から消さない（ごみ箱フォルダーへ移さない）。型は組のフォルダーからの相対パスで書く（\ か / で区切る。大文字小文字は区別しない）。
/// * は区切りをまたがない何文字でも、** は何階層でも（0 階層も）、? は 1 文字。\ を含まない型（*.tmp・Thumbs.db など）は、どの階層の名前にも当てはめ、
/// \ を含む型は組のフォルダーからの相対パスとして当てはめる。頭の \ は組のフォルダーのすぐ下だけ。末尾の \** は、そのフォルダー自身にも当てはめる
/// （中が全部除外なら、フォルダーも作らない）。末尾の \ だけ（Cache\）は、どの階層のそのフォルダーとその中にも当てはめる。
/// </summary>
public sealed class BackupExclusions
{
    public static readonly BackupExclusions None = new([]);

    /// <summary>除外の型の例（画面でクリックすると行を足す）。</summary>
    public static readonly IReadOnlyList<string> Examples = [@"**\Cache\**", "*.tmp", "Thumbs.db", @".ksanhub\**\webview\**"];

    private readonly Regex[] _patterns;

    public BackupExclusions(IEnumerable<string> patterns)
    {
        Patterns = [.. patterns.Select(Normalize).Where(p => p.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase)];
        _patterns = [.. Patterns.Select(ToRegex)];
    }

    /// <summary>そろえた型（空の行・同じ型を除く）。</summary>
    public IReadOnlyList<string> Patterns { get; }

    public bool IsEmpty => _patterns.Length == 0;

    /// <summary>組のフォルダーからの相対パス（ファイルかフォルダー）が除外の型に当たるか。</summary>
    public bool Excludes(string relative)
    {
        foreach (var pattern in _patterns)
        {
            if (pattern.IsMatch(relative))
                return true;
        }
        return false;
    }

    /// <summary>入力（1 行に 1 つ）を型の一覧にする（前後の空白・空の行・同じ型を除き、/ は \ にそろえる）。</summary>
    public static IReadOnlyList<string> Parse(string text) => new BackupExclusions(text.Split('\n')).Patterns;

    /// <summary>入力に書けない型があれば理由（どの行か）。なければ null。</summary>
    public static string? Validate(string text)
    {
        var lines = text.Split('\n');
        for (var i = 0; i < lines.Length; i++)
        {
            var pattern = Normalize(lines[i]);
            if (pattern.Length == 0)
                continue;
            var reason = pattern.Contains(':') ? "ドライブ名（:）は書けません。組のフォルダーからの相対パスで書きます"
                : pattern.IndexOfAny(['<', '>', '|', '"']) >= 0 ? "使えない文字（< > | \"）があります"
                : pattern.StartsWith(@"\\", StringComparison.Ordinal) ? @"\\ で始まる場所は書けません。組のフォルダーからの相対パスで書きます"
                : pattern.Split('\\').Any(s => s is "." or "..") ? "「.」「..」は書けません"
                : null;
            if (reason is not null)
                return $"{i + 1} 行目: {reason}";
        }
        return null;
    }

    private static string Normalize(string pattern) => pattern.Trim().Replace('/', '\\');

    /// <summary>型を正規表現にする（相対パス全体に当てる）。</summary>
    internal static Regex ToRegex(string pattern)
    {
        var anchored = pattern.StartsWith('\\');
        var body = pattern.TrimStart('\\');
        // 末尾の \ はフォルダーとその中（Cache\ は、どの階層の Cache フォルダーにも当たる。区切りが末尾だけなら名前だけの型と同じ扱い）
        var trailing = body.EndsWith('\\');
        body = body.TrimEnd('\\');
        if (!anchored && !body.Contains('\\'))
            body = @"**\" + body; // 名前だけの型は、どの階層にも
        if (trailing)
            body += @"\**";
        var folderItself = body.EndsWith(@"\**", StringComparison.Ordinal);
        if (folderItself)
            body = body[..^3];
        var regex = new StringBuilder("^");
        for (var i = 0; i < body.Length; i++)
        {
            if (body[i] == '*' && i + 1 < body.Length && body[i + 1] == '*')
            {
                if (i + 2 < body.Length && body[i + 2] == '\\')
                {
                    regex.Append(@"(?:.*\\)?"); // **\ は 0 階層以上
                    i += 2;
                }
                else
                {
                    regex.Append(".*");
                    i++;
                }
            }
            else if (body[i] == '*')
                regex.Append(@"[^\\]*");
            else if (body[i] == '?')
                regex.Append(@"[^\\]");
            else
                regex.Append(Regex.Escape(body[i].ToString()));
        }
        if (folderItself)
            regex.Append(@"(?:\\.*)?");
        regex.Append('$');
        return new Regex(regex.ToString(), RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);
    }
}
