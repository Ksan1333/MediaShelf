using System.Text.Json;
using System.Text.RegularExpressions;

namespace MediaShelf.Collecting;

/// <summary>
/// 作品のページに載っていた作者とタグ（2026-12-30 ユーザー希望「rule34videoから動画をDLするときにタグや作者も一緒に入れて、移行先の候補に表示する」）。
/// 保存のために開いた作品のページか、保存のために読んだ作品の記録から取る（hitomi.la だけは、記録を 1 回読む）。
/// </summary>
public sealed partial record PageInfo(IReadOnlyList<string> Authors, IReadOnlyList<string> Tags)
{
    public const int MaxAuthors = 10, MaxTags = 60, MaxLength = 60;

    /// <summary>サイトに投稿した日（ファイルの名前に日付が付くサイトでは要らない）。</summary>
    public DateOnly? Posted { get; init; }

    public bool IsEmpty => Authors.Count + Tags.Count == 0 && Posted is null;

    /// <summary>hitomi.la の作品の記録から。作者は、フォルダーの名前から分かる。</summary>
    public static PageInfo Of(HitomiGallery gallery) =>
        new([], [.. HitomiWords.TagsOf(gallery.Parodies, gallery.Characters, gallery.Tags).Take(MaxTags)]) { Posted = DayOf(gallery.Posted) };

    public static PageInfo Of(NhentaiGallery gallery)
    {
        IEnumerable<string> In(string type) => gallery.Tags.Where(t => t.Type == type).Select(t => t.Name);
        return new([], [.. HitomiWords.TagsOf(In("parody"), In("character"), In("tag")).Take(MaxTags)]) { Posted = DayOf(gallery.Posted) };
    }

    /// <summary>pixiv の作品のタグ（年齢の区分と「〇〇users入り」は除く）。</summary>
    public static PageInfo Of(PixivIllust illust) =>
        new([], [.. illust.Tags.Select(t => t.Replace(':', '：').Trim()).Where(t => t.Length is > 0 and <= MaxLength && !PixivMark().IsMatch(t)).Distinct(StringComparer.OrdinalIgnoreCase).Take(MaxTags)]) { Posted = illust.Date };

    /// <summary>Pawchive の投稿のタグ。作者はフォルダーの名前から、日付はファイルの名前からも分かる。</summary>
    public static PageInfo Of(PawchivePost post) =>
        new([], [.. post.Tags.Select(t => t.Replace(':', '：').Trim()).Where(t => t.Length is > 0 and <= MaxLength && !PixivMark().IsMatch(t)).Distinct(StringComparer.OrdinalIgnoreCase).Take(MaxTags)]) { Posted = post.Date };

    /// <summary>YouTube の動画のチャンネルと、投稿した日（yt-dlp の upload_date。yyyyMMdd）。</summary>
    public static PageInfo? OfVideo(string channel, string day) =>
        new PageInfo(channel.Trim() is { Length: > 0 and <= MaxLength } name ? [name] : [], [])
        {
            Posted = DateOnly.TryParseExact(day, "yyyyMMdd", System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out var at) ? at : null,
        } is { IsEmpty: false } info ? info : null;

    [GeneratedRegex(@"^R-?18G?$|users入り", RegexOptions.IgnoreCase)]
    private static partial Regex PixivMark();

    private static DateOnly? DayOf(DateTimeOffset? at) => at is { } time ? DateOnly.FromDateTime(time.LocalDateTime) : null;

    /// <summary>作者とタグを、作品のページのリンクから読むサイトか。</summary>
    public static bool Applies(string source) => source == Sources.Rule34Video;

    /// <summary>ページの作者とタグのリンクの文字を集めるスクリプト（関連作品などの欄は除く）。返す値：[{ kind, text }]。</summary>
    public static string Script(string source) => """
        (() => {
          const kinds = __KINDS__, host = location.hostname.replace(/^www\./, ''), out = [];
          for (const a of document.querySelectorAll('a[href]')) {
            if (a.closest(__EXCLUDE__)) continue;
            try {
              const u = new URL(a.href);
              if (u.hostname.replace(/^www\./, '') !== host) continue;
              const kind = Object.keys(kinds).find(k => new RegExp(kinds[k]).test(u.pathname));
              if (kind) out.push({ kind, text: (a.textContent || '').replace(/\s+/g, ' ').trim() });
            } catch { }
          }
          const day = [...document.querySelectorAll('script[type="application/ld+json"]')].map(s => /"(?:uploadDate|datePublished)"\s*:\s*"(\d{4}-\d{2}-\d{2})/.exec(s.textContent)?.[1]).find(d => d);
          return [...(day ? [{ kind: 'posted', text: day }] : []), ...out.slice(0, 200)];
        })()
        """.Replace("__KINDS__", JsonSerializer.Serialize(Paths(source)))
        .Replace("__EXCLUDE__", JsonSerializer.Serialize(CreatorFolders.AuthorLinkExclusions));

    private static Dictionary<string, string> Paths(string source) => source switch
    {
        Sources.Rule34Video => new() { ["author"] = @"^/(?:models|artists)/[^/]+/?$", ["tag"] = @"^/(?:tags|categories)/[^/]+/?$" },
        _ => throw new ArgumentOutOfRangeException(nameof(source)),
    };

    /// <summary><see cref="Script"/> の返事を読む。1 つもなければ null。</summary>
    public static PageInfo? Parse(string json)
    {
        List<Link> links;
        try { links = JsonSerializer.Deserialize<List<Link>>(json) ?? []; }
        catch (JsonException) { return null; }
        var info = new PageInfo(
            [.. Names(links, "author").Take(MaxAuthors)],
            [.. Names(links, "tag").Select(t => t.Replace(':', ' ')).Where(t => !Technical().IsMatch(t)).Take(MaxTags)])
        {
            Posted = ParseDay(links.Find(l => l.Kind == "posted")?.Text),
        };
        return info.IsEmpty ? null : info;
    }

    internal static DateOnly? ParseDay(string? text) =>
        DateOnly.TryParseExact(text, "yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out var day) ? day : null;

    private static IEnumerable<string> Names(IEnumerable<Link> links, string kind) =>
        links.Where(l => l.Kind == kind).Select(l => (l.Text ?? "").Trim())
            .Where(t => t.Length is > 0 and <= MaxLength && !t.StartsWith('+')) // 「+ Suggest」（タグを足すボタン）は名前ではない
            .Distinct(StringComparer.OrdinalIgnoreCase);

    /// <summary>画質や形式だけのタグ（探すのにも、入れる先を決めるのにも使えない）。</summary>
    [GeneratedRegex(@"^(?:\d{3,4}p(?:\d+)?|[248]k|\d+\s?fps|u?hd|full ?hd|high (?:quality|resolution|definition)|hi-?res|mp4|webm|video|videos|tagme|longer than .*|shorter than .*)$", RegexOptions.IgnoreCase)]
    private static partial Regex Technical();

    private sealed record Link([property: System.Text.Json.Serialization.JsonPropertyName("kind")] string? Kind,
        [property: System.Text.Json.Serialization.JsonPropertyName("text")] string? Text);
}
