using System.Text;

namespace MediaShelf.Core.Catalog;

/// <summary>
/// 作品が入っている作者のフォルダー（ルートからの相対パス。最後が「作者^名前」のフォルダーか、Dlsite・Booth のフォルダーの中の「[サークル名] 作品名」のフォルダー）と、
/// 作者の名前。
/// </summary>
public sealed record AuthorFolder(string Path, string Name)
{
    /// <summary>同じ作者か比べるキー（大文字小文字・全角半角を区別しない）。</summary>
    public string Key => AuthorFolders.Key(Name);

    /// <summary>作者のフォルダーではなく、作品の置いてある所（ほかの作者の作品もあるので、名前を変えたり、まとめて移したりしない）。</summary>
    public bool IsShared { get; init; }
}

/// <summary>
/// 作者のフォルダー（2026-11-11 ユーザー希望「作者ごとにメディアを横断して確認できる機能」、決定「作者^名前」）。
/// 各メディアのフォルダーの中に「作者^名前」のフォルダーがあれば、同じ名前どうしを 1 人の作者としてつなぐ
/// （例: 2_manga\作者^〇〇 と 5_fan\作者^〇〇）。ユーザーのほかのフォルダーの書き方（「ジャンル^母」「@アニメ^Fate」）に合わせた。
/// DLsite で保存した作品の「Dlsite\[サークル名] 作品名」のフォルダーも、サークル名の作者のフォルダーとして扱う
/// （2026-11-29 ユーザー希望「Dlsite を親フォルダとしてフォルダ名にサークル名を付けてほしい」・回答「サークルも作者として出す」。ADR 0011）。
/// BOOTH で買った商品の「Booth\[ショップ名] 商品名」も同じ（ADR 0027）。
/// </summary>
public static class AuthorFolders
{
    /// <summary>作者のフォルダーの目印。全角の「＾」も同じに扱う。</summary>
    public const string Prefix = "作者^";

    /// <summary>DLsite で保存した作品を入れるフォルダーの名前（各メディアのフォルダーの中。大文字小文字は区別しない）。</summary>
    public const string DlsiteFolder = "Dlsite";

    /// <summary>BOOTH で買った商品を入れるフォルダーの名前（同じ形）。</summary>
    public const string BoothFolder = "Booth";

    /// <summary>
    /// 作品のパス（ルートからの相対パス。作品のフォルダーそのものでもよい）から、いちばん上の作者のフォルダーを探す。なければ null。
    /// 「作者^名前」のフォルダーか、Dlsite・Booth のフォルダーのすぐ下の「[サークル名] 作品名」のフォルダー（作者はサークル名）。
    /// </summary>
    public static AuthorFolder? Find(string relativePath)
    {
        // 速く済ませる: 目印の字が無ければ区切らない（24 万件ぶん呼ばれる）
        var author = relativePath.Contains("作者", StringComparison.Ordinal);
        var shop = relativePath.Contains(DlsiteFolder, StringComparison.OrdinalIgnoreCase) || relativePath.Contains(BoothFolder, StringComparison.OrdinalIgnoreCase);
        if (!author && !shop)
            return null;
        var start = 0;
        var underShop = false;
        while (start <= relativePath.Length)
        {
            var end = relativePath.IndexOfAny(['\\', '/'], start);
            if (end < 0)
                end = relativePath.Length;
            var segment = relativePath.AsSpan(start, end - start);
            if (((author ? NameOf(segment) : null) ?? (underShop ? CircleOf(segment) : null)) is { } name)
                return new AuthorFolder(relativePath[..end].Replace('/', '\\'), name);
            underShop = shop && IsShopFolder(segment);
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

    /// <summary>フォルダーの名前が Dlsite・Booth（買った作品を「[サークル名] 作品名」で入れるフォルダー）か。</summary>
    public static bool IsShopFolder(ReadOnlySpan<char> folderName) =>
        folderName.Trim() is var name && (name.Equals(DlsiteFolder, StringComparison.OrdinalIgnoreCase) || name.Equals(BoothFolder, StringComparison.OrdinalIgnoreCase));

    /// <summary>フォルダーの名前が「[サークル名] 作品名」ならサークル名、そうでなければ null（Dlsite・Booth のフォルダーのすぐ下でだけ使う）。</summary>
    public static string? CircleOf(ReadOnlySpan<char> folderName)
    {
        var name = folderName.Trim();
        if (name.Length < 3 || name[0] != '[')
            return null;
        var close = name.IndexOf(']');
        if (close < 0)
            return null;
        var circle = name[1..close].Trim();
        return circle.Length == 0 ? null : circle.ToString();
    }

    /// <summary>
    /// 作者のフォルダーを入れているフォルダー（ルートからの相対パス。ルートのすぐ下なら空）。
    /// Dlsite・Booth の中の「[サークル名] 作品名」なら、その上のフォルダー（作者の画面でメディアの名前を決めるのに使う。例 6_voice）。
    /// </summary>
    public static string HolderOf(string authorFolderPath)
    {
        var path = authorFolderPath.TrimEnd('\\');
        var slash = path.LastIndexOf('\\');
        if (slash < 0)
            return "";
        var holder = path[..slash];
        if (CircleOf(path.AsSpan(slash + 1)) is null || !IsShopFolder(System.IO.Path.GetFileName(holder.AsSpan())))
            return holder;
        var up = holder.LastIndexOf('\\');
        return up < 0 ? "" : holder[..up];
    }

    /// <summary>作者の名前を比べるキー（全角半角・大文字小文字をそろえ、空白を詰める）。</summary>
    public static string Key(string name)
    {
        var normalized = name.Nfkc().ToUpperInvariant();
        var builder = new StringBuilder(normalized.Length);
        foreach (var c in normalized)
        {
            if (!char.IsWhiteSpace(c))
                builder.Append(c);
        }
        return builder.ToString();
    }
}
