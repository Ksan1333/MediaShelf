using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace MediaShelf.App.Create;

/// <summary>参考プロンプト 1 つ（ほかの人が公開しているもの。書き換えない）。</summary>
/// <param name="Title">見出し。</param>
/// <param name="Article">載っていた記事の題名。</param>
/// <param name="Url">載っていたページ。</param>
public sealed record LibraryPrompt(
    [property: JsonPropertyName("title")] string Title,
    [property: JsonPropertyName("article")] string Article,
    [property: JsonPropertyName("url")] string Url,
    [property: JsonPropertyName("tags")] string[] Tags,
    [property: JsonPropertyName("prompt")] string Prompt)
{
    /// <summary>集めた元のサイトの名前。</summary>
    [JsonIgnore]
    public string Site { get; init; } = "";

    /// <summary>ジャンル（「服：和服」のように「：」で見出しを付けられる）。</summary>
    [JsonPropertyName("genre")]
    public string Genre { get; init; } = "";

    /// <summary>作例の画像の場所（元のサイト）。</summary>
    [JsonPropertyName("images")]
    public string[] Images { get; init; } = [];

    /// <summary>作例が、このプロンプトだけのものではなく、同じ見出しのもの。</summary>
    [JsonPropertyName("shared")]
    public bool Shared { get; init; }
}

/// <summary>
/// 参考プロンプト（2026-12-22 ユーザー希望「参考になるプロンプトを全てインプットしてアプリ内で閲覧できる形にしてほしい」）。
/// 生成の記録の場所の prompt-library フォルダーにある JSON を読むだけで、中身はソースにも配布物にも入れない（書いた人の著作物で、転載できないため）。
/// </summary>
public static class PromptLibrary
{
    public const string FolderName = "prompt-library";
    public const string OtherGenre = "そのほか";

    /// <summary>ジャンルと件数。大きな分け方（「：」の前）が同じものを隣に並べ、多い順。「そのほか」は最後。</summary>
    public static IReadOnlyList<(string Genre, int Count)> Genres(IEnumerable<LibraryPrompt> prompts) =>
        [.. prompts.GroupBy(p => p.Genre).Select(g => (Genre: g.Key, Count: g.Count())).GroupBy(g => g.Genre.Split('：')[0])
            .OrderBy(g => g.Key == OtherGenre).ThenByDescending(g => g.Sum(x => x.Count)).SelectMany(g => g.OrderBy(x => x.Genre == OtherGenre).ThenByDescending(x => x.Count))];

    /// <summary>ジャンルを、見出しと名前に分ける（「服：和服」→ 服・和服）。見出しのないジャンルは、ほかに見出しがあれば「そのほか」の中に入れる。</summary>
    public static (string Group, string Name) Split(string genre, bool anyGroup) =>
        genre.IndexOf('：') is > 0 and var at ? (genre[..at], genre[(at + 1)..]) : (anyGroup ? OtherGenre : "", genre);

    private sealed record Source([property: JsonPropertyName("name")] string? Name, [property: JsonPropertyName("items")] LibraryPrompt?[]? Items);

    private static readonly Lock Gate = new();
    private static (string Key, IReadOnlyList<LibraryPrompt> Items) _last = ("", []);

    public static string FolderOf(string dataDir) => Path.Combine(dataDir, FolderName);

    /// <summary>
    /// 作例の控えの場所。元のサイトの画像を画面に直に出さず（直リンクを断っているサイトがある）、見たものだけを 1 回取って、次からはこの控えを出す。
    /// 記事と同じサイトの https の画像でなければ null（取り込んだファイルに書かれた、よその場所へつながない）。
    /// </summary>
    public static string? PictureName(LibraryPrompt prompt, string image)
    {
        if (!Uri.TryCreate(image, UriKind.Absolute, out var at) || !Uri.TryCreate(prompt.Url, UriKind.Absolute, out var page)
            || at.Scheme != Uri.UriSchemeHttps || !at.IsDefaultPort || !at.Host.Equals(page.Host, StringComparison.OrdinalIgnoreCase))
            return null;
        var kind = Path.GetExtension(at.AbsolutePath).ToLowerInvariant();
        return kind is ".webp" or ".png" or ".jpg" or ".jpeg" ? Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(at.AbsoluteUri)).AsSpan(0, 12)) + kind : null;
    }

    public static string PicturesOf(string dataDir) => Path.Combine(FolderOf(dataDir), "images");

    public static bool Any(string dataDir) => Files(dataDir).Length > 0;

    private static FileInfo[] Files(string dataDir)
    {
        try { return new DirectoryInfo(FolderOf(dataDir)) is { Exists: true } folder ? [.. folder.GetFiles("*.json").OrderBy(f => f.Name, StringComparer.OrdinalIgnoreCase)] : []; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return []; }
    }

    /// <summary>全部読む（ファイルが変わっていなければ、前に読んだもの）。読めないファイルは飛ばす。</summary>
    public static IReadOnlyList<LibraryPrompt> Read(string dataDir)
    {
        var files = Files(dataDir);
        var key = string.Join('|', files.Select(f => $"{f.FullName}:{f.Length}:{f.LastWriteTimeUtc.Ticks}"));
        lock (Gate)
        {
            if (key == _last.Key)
                return _last.Items;
            List<LibraryPrompt> all = [];
            foreach (var file in files)
            {
                try
                {
                    using var stream = file.OpenRead();
                    if (JsonSerializer.Deserialize<Source>(stream) is { Items: { } items } source)
                        all.AddRange(items.OfType<LibraryPrompt>().Where(p => p is { Title: not null, Prompt.Length: > 0 })
                            .Select(p => p with { Article = p.Article ?? "", Url = p.Url ?? "", Tags = p.Tags ?? [], Images = p.Images ?? [], Genre = string.IsNullOrWhiteSpace(p.Genre) ? OtherGenre : p.Genre, Site = source.Name ?? "" }));
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException) { }
            }
            _last = (key, all);
            return all;
        }
    }
}
