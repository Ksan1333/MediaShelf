using System.Text;

namespace MediaShelf.Core.Catalog;

/// <summary>作品が入っている作者のフォルダー（ルートからの相対パス。最後が「作者^名前」のフォルダー）と、作者の名前。</summary>
public sealed record AuthorFolder(string Path, string Name)
{
    /// <summary>同じ作者か比べるキー（大文字小文字・全角半角を区別しない）。</summary>
    public string Key => AuthorFolders.Key(Name);
}

/// <summary>
/// 作者のフォルダー（2026-11-11 ユーザー希望「作者ごとにメディアを横断して確認できる機能」、決定「作者^名前」）。
/// 各メディアのフォルダーの中に「作者^名前」のフォルダーがあれば、同じ名前どうしを 1 人の作者としてつなぐ
/// （例: 2_manga\作者^〇〇 と 5_fan\作者^〇〇）。ユーザーのほかのフォルダーの書き方（「ジャンル^母」「@アニメ^Fate」）に合わせた。
/// </summary>
public static class AuthorFolders
{
    /// <summary>作者のフォルダーの目印。全角の「＾」も同じに扱う。</summary>
    public const string Prefix = "作者^";

    /// <summary>
    /// 作品のパス（ルートからの相対パス。作品のフォルダーそのものでもよい）から、いちばん上の作者のフォルダーを探す。なければ null。
    /// </summary>
    public static AuthorFolder? Find(string relativePath)
    {
        // 速く済ませる: 目印の字が無ければ区切らない（24 万件ぶん呼ばれる）
        var at = relativePath.IndexOf("作者", StringComparison.Ordinal);
        if (at < 0)
            return null;
        var start = 0;
        while (start <= relativePath.Length)
        {
            var end = relativePath.IndexOfAny(['\\', '/'], start);
            if (end < 0)
                end = relativePath.Length;
            var segment = relativePath.AsSpan(start, end - start);
            if (NameOf(segment) is { } name)
                return new AuthorFolder(relativePath[..end].Replace('/', '\\'), name);
            start = end + 1;
        }
        return null;
    }

    /// <summary>フォルダーの名前が「作者^名前」なら名前、そうでなければ null。</summary>
    public static string? NameOf(ReadOnlySpan<char> folderName)
    {
        var name = folderName.Trim();
        if (name.Length <= 3 || !name.StartsWith("作者", StringComparison.Ordinal) || name[2] is not ('^' or '＾'))
            return null;
        var rest = name[3..].Trim();
        return rest.Length == 0 ? null : rest.ToString();
    }

    /// <summary>作者の名前を比べるキー（全角半角・大文字小文字をそろえ、空白を詰める）。</summary>
    public static string Key(string name)
    {
        var normalized = name.Normalize(NormalizationForm.FormKC).ToUpperInvariant();
        var builder = new StringBuilder(normalized.Length);
        foreach (var c in normalized)
        {
            if (!char.IsWhiteSpace(c))
                builder.Append(c);
        }
        return builder.ToString();
    }
}
