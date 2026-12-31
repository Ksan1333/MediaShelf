using System.Text.RegularExpressions;

namespace MediaShelf.Collecting;

/// <summary>
/// e-hentai（2027-01-01 ユーザー希望）。hitomi.la は e-hentai の作品を同じ番号で載せているので、作品と作者は hitomi.la のものとして扱い、保存も hitomi.la から行う。
/// e-hentai の絵のページ（/s/）と archiver.php は、サイトが自動の読み取りを断っている（robots.txt）ので、裏では開かない。
/// </summary>
public static partial class EHentai
{
    public const string Origin = "https://e-hentai.org";

    /// <summary>hitomi.la に載る種類だけを出す、サイトの絞り込み（f_cats は、出さない種類の合計。洋もの・健全・コスプレ・実写・その他を除く）。</summary>
    public const string Savable = "961";

    /// <summary>最初に開く一覧（hitomi.la に載る種類の、日本語の作品）。</summary>
    public const string Home = Origin + "/?f_cats=" + Savable + "&f_search=language%3Ajapanese";

    public static bool IsHost(string host) => host is "e-hentai.org" or "www.e-hentai.org";

    public static string SearchUrl(string words) => $"{Origin}/?f_cats={Savable}&f_search={Uri.EscapeDataString(words)}";

    /// <summary>作品の番号（/g/123/合い言葉/）。</summary>
    [GeneratedRegex(@"^/g/(\d+)/[0-9a-f]+/?$")]
    public static partial Regex GalleryPath();

    /// <summary>作家・サークルのページ（/tag/artist:some+name）。</summary>
    [GeneratedRegex(@"^/tag/(artist|group):([^/]+)/?$", RegexOptions.IgnoreCase)]
    private static partial Regex CreatorPath();

    /// <summary>作家・サークルのページなら、hitomi.la の同じ作家・サークルのアカウント。</summary>
    public static AccountRef? AccountOf(string path) =>
        CreatorPath().Match(path) is { Success: true } m && NameOf(m.Groups[2].Value) is { Length: > 0 } name
            ? CreatorAccounts.Parse(CreatorAccounts.HitomiJapaneseUrl(m.Groups[1].Value.ToLowerInvariant(), Uri.EscapeDataString(name))) : null;

    /// <summary>URL の中の名前（「some+name」「some_name」）を、ふつうの字にする。</summary>
    internal static string NameOf(string inUrl) => Uri.UnescapeDataString(inUrl.Replace('+', ' ')).Replace('_', ' ').Trim();
}
