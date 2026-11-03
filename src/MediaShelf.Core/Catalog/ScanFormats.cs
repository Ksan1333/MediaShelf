using MediaShelf.Core.Model;

namespace MediaShelf.Core.Catalog;

/// <summary>
/// 走査で作品にする新しい形式（v0.56.0。設計 D11・D14）。メディアの拡張子に入っているものだけを作品にする（初期は外してあるので出ない）。
/// Files は既定のアプリで開くファイルの拡張子と、その作品の種類（拡張子を入れたメディアのうち、並びが先のものの開き方）。
/// HtmlGames は「html」を入れたメディアがあるとき、index.html のあるフォルダーを HTML5 ゲームにする。
/// </summary>
public sealed record ScanFormats(IReadOnlyDictionary<string, MediaKind> Files, bool HtmlGames)
{
    public static ScanFormats None { get; } = new(new Dictionary<string, MediaKind>(), false);

    public static ScanFormats From(IEnumerable<MediaDefinition> media)
    {
        var files = new Dictionary<string, MediaKind>(StringComparer.Ordinal);
        var html = false;
        foreach (var definition in media.OrderBy(m => m.SortOrder))
        {
            foreach (var extension in definition.Extensions.Select(MediaExtensions.Normalize).OfType<string>())
            {
                if (MediaExtensions.IsHtml(extension))
                    html = true;
                else if (MediaExtensions.IsExternal(extension))
                    files.TryAdd(extension, definition.OpenAs);
            }
        }
        return new ScanFormats(files, html);
    }

    /// <summary>ファイル名の拡張子が、既定のアプリで開く作品にする形式なら、その作品の種類。</summary>
    public MediaKind? KindOf(string fileName) =>
        MediaExtensions.OfPath(fileName) is { } extension && Files.TryGetValue(extension, out var kind) ? kind : null;

    /// <summary>作品にする形式が同じか（違えば走査し直す）。</summary>
    public bool SameAs(ScanFormats other) =>
        HtmlGames == other.HtmlGames && Files.Count == other.Files.Count
        && Files.All(f => other.Files.TryGetValue(f.Key, out var kind) && kind == f.Value);

    /// <summary>other にはなく、こちらで新しく作品にする拡張子（バックアップへ写す予定に積まないため）。</summary>
    public IReadOnlySet<string> AddedSince(ScanFormats other)
    {
        var added = new HashSet<string>(Files.Keys.Where(k => !other.Files.ContainsKey(k)), StringComparer.Ordinal);
        if (HtmlGames && !other.HtmlGames)
            added.Add("html");
        return added;
    }
}
