using System.Text.Json;
using System.Text.RegularExpressions;

namespace MediaShelf.Collecting;

/// <summary>
/// 作品のページに載っていた作者とタグ（2026-12-30 ユーザー希望「rule34videoから動画をDLするときにタグや作者も一緒に入れて、移行先の候補に表示する」）。
/// 保存のために開いた作品のページから読むので、サイトへ読みに行く回数は増えない。
/// </summary>
public sealed partial record PageInfo(IReadOnlyList<string> Authors, IReadOnlyList<string> Tags)
{
    public const int MaxAuthors = 10, MaxTags = 60, MaxLength = 60;

    /// <summary>作者とタグを読むサイトか。</summary>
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
          return out.slice(0, 200);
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
            [.. Names(links, "tag").Select(t => t.Replace(':', ' ')).Where(t => !Technical().IsMatch(t)).Take(MaxTags)]);
        return info.Authors.Count + info.Tags.Count > 0 ? info : null;
    }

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
