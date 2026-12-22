using System.IO;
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
}

/// <summary>
/// 参考プロンプト（2026-12-22 ユーザー希望「参考になるプロンプトを全てインプットしてアプリ内で閲覧できる形にしてほしい」）。
/// 生成の記録の場所の prompt-library フォルダーにある JSON を読むだけで、中身はソースにも配布物にも入れない（書いた人の著作物で、転載できないため）。
/// </summary>
public static class PromptLibrary
{
    public const string FolderName = "prompt-library";

    private sealed record Source([property: JsonPropertyName("name")] string? Name, [property: JsonPropertyName("items")] LibraryPrompt?[]? Items);

    private static readonly Lock Gate = new();
    private static (string Key, IReadOnlyList<LibraryPrompt> Items) _last = ("", []);

    public static string FolderOf(string dataDir) => Path.Combine(dataDir, FolderName);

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
                            .Select(p => p with { Article = p.Article ?? "", Url = p.Url ?? "", Tags = p.Tags ?? [], Site = source.Name ?? "" }));
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException) { }
            }
            _last = (key, all);
            return all;
        }
    }
}
