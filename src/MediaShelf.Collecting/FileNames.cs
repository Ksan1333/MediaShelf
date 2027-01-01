using System.Text;
using System.Text.RegularExpressions;

namespace MediaShelf.Collecting;

/// <summary>保存ファイル名と保存先の決定。</summary>
public static partial class FileNames
{
    const int MaxTitleLength = 120;

    /// <summary>
    /// 「タイトル.拡張子」。タイトルがなければ作品ID。作者名のフォルダに保存するので、提供元とIDは付けない
    /// （同じ名前のファイルがあれば <see cref="Unique"/> で番号を付ける）。
    /// </summary>
    public static string Titled(string? title, string id, string extension)
    {
        var name = Sanitize(title);
        if (name.Length == 0) name = Sanitize(id) is { Length: > 0 } i ? i : "download";
        if (!extension.StartsWith('.')) extension = "." + extension;
        return name + extension;
    }

    /// <summary>題名がまだ分からないか（空・サイトの名前だけ・「ID 123」・番号そのもの）。</summary>
    public static bool IsNameless(string? title, string id) =>
        Sanitize(title) is var name && (name.Length == 0 || name == id || name == "ID " + id);

    /// <summary>
    /// 何枚かのファイルに分かれる作品の、ファイル名の元（番号と拡張子の前）。元から作るファイルのどれかと同じ名前のファイルが
    /// フォルダにあれば「元 (2)」「元 (3)」…と番号を付ける。拡張子だけ違うファイルも同じ名前とみなす
    /// （同じ元のファイルは1つの作品のファイルとして扱うので、別の作品と元が重ならないようにする）。
    /// </summary>
    public static string UniqueBase(string folder, string baseName, Func<string, IEnumerable<string>> files)
    {
        bool Taken(string file)
        {
            var stem = Path.GetFileNameWithoutExtension(file);
            return Directory.Exists(folder) && Directory.EnumerateFiles(folder, stem + ".*")
                .Any(f => string.Equals(Path.GetFileNameWithoutExtension(f), stem, StringComparison.OrdinalIgnoreCase));
        }
        for (int i = 1; ; i++)
        {
            var b = i == 1 ? baseName : $"{baseName} ({i})";
            if (!files(b).Any(Taken)) return b;
        }
    }

    /// <summary>Windows で使えない文字を置き換え、サイト名の接尾辞を外し、長さを制限する。</summary>
    public static string Sanitize(string? title)
    {
        if (string.IsNullOrWhiteSpace(title)) return "";
        var s = Spaces().Replace(SiteSuffix().Replace(title.Trim(), ""), " ");
        var sb = new StringBuilder(s.Length);
        foreach (var ch in s)
            sb.Append(ch < 32 || "<>:\"/\\|?*".Contains(ch) ? '_' : ch);
        s = Spaces().Replace(sb.ToString(), " ").Trim().TrimEnd('.', ' ');
        if (s.Length > MaxTitleLength) s = s.Cut(MaxTitleLength).TrimEnd('.', ' ');
        return s;
    }

    /// <summary>同名のファイルがあれば「名前 (2).拡張子」のように番号を付ける。</summary>
    public static string Unique(string path)
    {
        if (!File.Exists(path)) return path;
        var dir = Path.GetDirectoryName(path) ?? "";
        var name = Path.GetFileNameWithoutExtension(path);
        var ext = Path.GetExtension(path);
        for (int i = 2; ; i++)
        {
            var candidate = Path.Combine(dir, $"{name} ({i}){ext}");
            if (!File.Exists(candidate)) return candidate;
        }
    }

    /// <summary>
    /// 提供元の保存先: その提供元で決めた場所（<see cref="OwnFolder"/>）、なければ前に決めた共通の保存先、それもなければ MediaShelf に任せる。
    /// </summary>
    public static string? ResolveFolder(Store store, string source) =>
        OwnFolder(store, source) ?? store.GetSetting(SettingKeys.SaveFolder) ?? AutoFolder(store, source);

    /// <summary>その提供元で決めた場所: 例外として指定したフォルダー、なければ入れるメディアのフォルダー。どちらも決めていなければ null。</summary>
    public static string? OwnFolder(Store store, string source) =>
        store.GetSetting(SettingKeys.SaveFolderFor(source))
        ?? (store.GetSetting(SettingKeys.SaveMediaFor(source)) is { Length: > 0 } media
            ? media == SettingKeys.AutoMedia ? AutoFolder(store, source) : store.MediaFolder?.Invoke(source, media) ?? AutoFolder(store, source)
            : null);

    /// <summary>MediaShelf に任せたときの場所（提供元に合うメディアのフォルダー）。</summary>
    public static string? AutoFolder(Store store, string source) => store.MediaFolder?.Invoke(source, null);

    /// <summary>実際に保存するフォルダ（保存先の下のサイト名のフォルダ）。保存先が未設定なら null。</summary>
    public static string? ResolveSaveFolder(Store store, string source) =>
        ResolveFolder(store, source) is { } folder ? SiteFolder(folder, source) : null;

    /// <summary>サイト名のフォルダ名（YouTube は再生リスト名のフォルダを使うので付けない）。</summary>
    public static string? SiteFolderName(string source) => source switch
    {
        Sources.Rule34Video => "rule34video",
        Sources.Hitomi => "hitomi.la",
        Sources.Nhentai => "nhentai",
        Sources.Pawchive => "pawchive",
        Sources.X => "x",
        Sources.Pixiv => "pixiv",
        Sources.Dlsite => "dlsite",
        Sources.Misskey => "misskey",
        Sources.Booth => CreatorFolders.BoothFolderName,
        Sources.Web => "web",
        _ => null,
    };

    /// <summary>
    /// 保存先の下にサイト名のフォルダを付ける。保存先そのものがサイト名のフォルダ（例：D:\hitomi.la）なら二重にしない。
    /// </summary>
    public static string SiteFolder(string folder, string source)
    {
        if (SiteFolderName(source) is not { } name) return folder;
        var trimmed = folder.TrimEnd('\\', '/');
        return string.Equals(Path.GetFileName(trimmed), name, StringComparison.OrdinalIgnoreCase) ? folder : Path.Combine(folder, name);
    }

    [GeneratedRegex(@"\s*[-|–—]\s*(?:Rule34Video(?:\.com)?|Hitomi\.la)\s*$", RegexOptions.IgnoreCase)]
    private static partial Regex SiteSuffix();

    [GeneratedRegex(@"\s+")]
    private static partial Regex Spaces();
}
