using System.Text.RegularExpressions;

namespace MediaShelf.Collecting;

/// <summary>提供元ごとの識別子・URL・許可状態。</summary>
public static partial class Sources
{
    public const string Rule34Video = "rule34video";
    public const string Hitomi = "hitomi";
    public const string YouTube = "youtube";
    public const string Pawchive = "pawchive";
    public const string X = "x";
    /// <summary>pixiv のイラスト・マンガ・うごイラ（作者のアカウントの提供元 <see cref="CreatorAccounts.Pixiv"/> と同じ値）。</summary>
    public const string Pixiv = "pixiv";
    /// <summary>DLsite の購入済みの作品（作者のアカウントはサークル。RG12345）。</summary>
    public const string Dlsite = "dlsite";
    /// <summary>ASMR Online（asmr.one）の作品。DLsite の作品番号（RJ…）で見分け、作者のアカウントは DLsite のサークル・声優を使う。</summary>
    public const string AsmrOne = "asmrone";
    /// <summary>Misskey（misskey.io などの、たくさんのサーバー）のノート。</summary>
    public const string Misskey = "misskey";
    /// <summary>BOOTH で買った商品（作者のアカウントはショップ。〇〇.booth.pm の〇〇）。</summary>
    public const string Booth = "booth";
    /// <summary>nhentai の作品（作者のアカウントは作家とサークル。artist/名前）。</summary>
    public const string Nhentai = "nhentai";
    /// <summary>e-hentai のサイトの画面。作品は hitomi.la の同じ番号のものとして扱うので（<see cref="ItemsOf"/>）、保存・記録にこの値は出てこない。</summary>
    public const string EHentai = "ehentai";
    /// <summary>対応していないサイト（作者のリンク先）。前の「URL から保存」で保存した動画の履歴にも残っている（2026-12-17 になくした）。</summary>
    public const string Web = "web";

    /// <summary>ダウンロード画面でサイトごとに扱う提供元。</summary>
    public static readonly string[] Downloadable = [Rule34Video, Hitomi, Nhentai, Pawchive, AsmrOne, YouTube, Pixiv, X, Misskey, Dlsite, Booth];

    /// <summary>作品のページに保存ボタンを重ねるサイトの画面（ほかのサイトのリンクを押したときに、そのサイトの画面へ渡す）。</summary>
    public static readonly string[] Screens = [.. Downloadable, EHentai];

    /// <summary>そのサイトの画面に並ぶ作品の提供元（保存・記録・作者はこれで扱う）。e-hentai の作品は hitomi.la、ほかはそのサイト自身。</summary>
    public static string ItemsOf(string site) => site == EHentai ? Hitomi : site;

    /// <summary>もう持っている作品を頼まれたら、手元のものと比べて、もう一度保存するか聞くサイト（ファイルが 1 作品 1 つで、名前がサイトの題名のもの）。</summary>
    public static bool AsksWhenOwned(string source) => source is Rule34Video or Hitomi or Nhentai;

    public static string DisplayName(string source) => source switch
    {
        Rule34Video => "Rule34Video",
        Hitomi => "hitomi.la",
        YouTube => "YouTube",
        Pawchive => "Pawchive",
        X => "X",
        Pixiv => "pixiv",
        Dlsite => "DLsite",
        AsmrOne => "ASMR Online",
        Misskey => "Misskey",
        Booth => "BOOTH",
        Nhentai => "nhentai",
        EHentai => "e-hentai",
        Web => "その他のサイト",
        _ => source,
    };

    public static string? Normalize(string? value) => value?.Trim().ToLowerInvariant() switch
    {
        "rule34video" or "rule34video.com" => Rule34Video,
        "hitomi" or "hitomi.la" => Hitomi,
        "youtube" => YouTube,
        "pawchive" or "pawchive.pw" => Pawchive,
        "x" or "x.com" or "twitter" or "twitter.com" => X,
        "pixiv" or "pixiv.net" => Pixiv,
        "dlsite" or "dlsite.com" => Dlsite,
        "asmrone" or "asmr.one" => AsmrOne,
        "misskey" or "misskey.io" => Misskey,
        "booth" or "booth.pm" => Booth,
        "nhentai" or "nhentai.net" => Nhentai,
        _ => null,
    };

    /// <summary>作品の個別ページURLから提供元と作品IDを取り出す。</summary>
    public static bool TryParseUrl(string? text, out string source, out string id)
    {
        source = id = "";
        if (string.IsNullOrWhiteSpace(text) || !Uri.TryCreate(text.Trim(), UriKind.Absolute, out var uri)) return false;
        if (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp) return false;
        var host = uri.Host.ToLowerInvariant();
        Match m;
        if (host is "rule34video.com" or "www.rule34video.com")
        {
            m = Rule34Path().Match(uri.AbsolutePath);
            if (!m.Success) return false;
            source = Rule34Video;
        }
        else if (host is "hitomi.la" or "www.hitomi.la")
        {
            m = HitomiPath().Match(uri.AbsolutePath);
            if (!m.Success) return false;
            source = Hitomi;
        }
        else if (MediaShelf.Collecting.Nhentai.IsHost(host))
        {
            m = MediaShelf.Collecting.Nhentai.GalleryPath().Match(uri.AbsolutePath);
            if (!m.Success) return false;
            source = Nhentai;
        }
        else if (MediaShelf.Collecting.EHentai.IsHost(host))
        {
            m = MediaShelf.Collecting.EHentai.GalleryPath().Match(uri.AbsolutePath);
            if (!m.Success) return false;
            source = Hitomi; // hitomi.la の同じ番号の作品
        }
        else if (host is "pawchive.pw" or "www.pawchive.pw")
        {
            if (MediaShelf.Collecting.Pawchive.IdFromPath(uri.AbsolutePath) is not { } pid) return false;
            source = Pawchive;
            id = pid;
            return true;
        }
        else if (host is "x.com" or "www.x.com" or "mobile.x.com" or "twitter.com" or "www.twitter.com" or "mobile.twitter.com")
        {
            m = XPath().Match(uri.AbsolutePath);
            if (!m.Success) return false;
            source = X;
        }
        else if (MediaShelf.Collecting.Pixiv.IsHost(host))
        {
            if (MediaShelf.Collecting.Pixiv.IdFromUrl(uri) is not { } pid) return false;
            source = Pixiv;
            id = pid;
            return true;
        }
        else if (MediaShelf.Collecting.Dlsite.IsHost(host))
        {
            if (MediaShelf.Collecting.Dlsite.IdFromUrl(uri) is not { } did) return false;
            source = Dlsite;
            id = did;
            return true;
        }
        else if (MediaShelf.Collecting.AsmrOne.IsHost(host))
        {
            if (MediaShelf.Collecting.AsmrOne.IdFromUrl(uri) is not { } aid) return false;
            source = AsmrOne;
            id = aid;
            return true;
        }
        else if (MediaShelf.Collecting.Booth.IsHost(host))
        {
            if (MediaShelf.Collecting.Booth.IdFromUrl(uri) is not { } bid) return false;
            source = Booth;
            id = bid;
            return true;
        }
        else if (MediaShelf.Collecting.Misskey.IdFromUrl(uri) is { } note)
        {
            source = Misskey;
            id = note;
            return true;
        }
        else return false;
        id = m.Groups[1].Value;
        return true;
    }

    public static string CanonicalUrl(string source, string id) => source switch
    {
        Rule34Video => $"https://rule34video.com/video/{id}/",
        Hitomi => $"https://hitomi.la/galleries/{id}.html",
        YouTube => $"https://www.youtube.com/watch?v={Uri.EscapeDataString(id)}",
        Pawchive => MediaShelf.Collecting.Pawchive.PostUrl(id),
        X => XDownload.StatusUrl(id),
        Pixiv => MediaShelf.Collecting.Pixiv.ArtworkUrl(id),
        Dlsite => MediaShelf.Collecting.Dlsite.WorkUrl(id),
        AsmrOne => MediaShelf.Collecting.AsmrOne.WorkUrl(id),
        Misskey => MediaShelf.Collecting.Misskey.NoteUrl(id),
        Booth => MediaShelf.Collecting.Booth.ItemUrl(id),
        Nhentai => MediaShelf.Collecting.Nhentai.GalleryUrl(id),
        _ => throw new ArgumentException($"未知の提供元です：{source}", nameof(source)),
    };

    public static bool IsValidId(string source, string id) => source switch
    {
        Rule34Video or Hitomi or Nhentai or X or Pixiv => Digits().IsMatch(id),
        YouTube => YouTubeId().IsMatch(id),
        Pawchive => MediaShelf.Collecting.Pawchive.IsValidId(id),
        Dlsite => MediaShelf.Collecting.Dlsite.IsValidId(id),
        AsmrOne => MediaShelf.Collecting.AsmrOne.IsValidId(id),
        Misskey => MediaShelf.Collecting.Misskey.IsValidId(id),
        Booth => MediaShelf.Collecting.Booth.IsValidId(id),
        Web => WebUrl.IsValidId(id),
        _ => false,
    };

    [GeneratedRegex(@"^/videos?/(\d+)(?:/|$)")]
    private static partial Regex Rule34Path();

    // /galleries/123.html, /reader/123.html, /doujinshi/title-japanese-123.html など
    [GeneratedRegex(@"(?:^/(?:galleries|reader)/|-)(\d+)\.html$")]
    private static partial Regex HitomiPath();

    // /ユーザー名/status/123、/i/status/123、/i/web/status/123（後ろの /video/1・/photo/1 なども可）
    [GeneratedRegex(@"^/(?:[A-Za-z0-9_]{1,15}|i|i/web)/status(?:es)?/(\d+)(?:/|$)")]
    private static partial Regex XPath();

    [GeneratedRegex(@"^\d+$")]
    private static partial Regex Digits();

    [GeneratedRegex(@"^[A-Za-z0-9_-]{6,}$")]
    private static partial Regex YouTubeId();
}
