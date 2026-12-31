using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using MediaShelf.Core.Model;

namespace MediaShelf.Core.Catalog;

/// <summary>
/// ファイルのメモ: 作品の作者・タグなど、ファイルの名前や場所からは読み直せないもの。MediaShelf のデータが消えても、ここから読み戻せる（ADR 0026）。
/// </summary>
public sealed record FileMemo
{
    public IReadOnlyList<string> Authors { get; init; } = [];

    public IReadOnlyList<string> Tags { get; init; } = [];

    /// <summary>年齢区分（決まっていなければ null）。</summary>
    public AgeRating? Age { get; init; }

    public bool Favorite { get; init; }

    /// <summary>★（0 は付けていない）。</summary>
    public int Rating { get; init; }

    /// <summary>保存したページ（作品のページ・投稿）。</summary>
    public string? Page { get; init; }

    /// <summary>作者のページ（保存したサイトのもの）。</summary>
    public IReadOnlyList<string> AuthorPages { get; init; } = [];

    /// <summary>
    /// フォルダーの作品のメモの控えで、中のファイルに書いたもの。Windows は、エクスプローラーでフォルダーを写すとき、中のファイルのメモは写すが、フォルダーのメモは写さない。
    /// </summary>
    public bool ForFolder { get; init; }

    /// <summary>メモに残すものがない（作者もタグも付いていない作品には書かない）。</summary>
    [JsonIgnore]
    public bool IsEmpty => Authors.Count == 0 && Tags.Count == 0 && Age is null && !Favorite && Rating == 0;

    /// <summary>人が開いても読めるように、字をそのまま（\u で書かずに）、改行して書く。</summary>
    private static readonly JsonSerializerOptions Options = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingDefault,
        Converters = { new JsonStringEnumConverter() },
    };

    public string ToText() => JsonSerializer.Serialize(this, Options);

    /// <summary>メモを読む。MediaShelf のメモでなければ null。</summary>
    public static FileMemo? FromText(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return null;
        try
        {
            return JsonSerializer.Deserialize<FileMemo>(text, Options) is { Authors: not null, Tags: not null, AuthorPages: not null } memo ? memo : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>ライブラリの側の中身（作者・タグ・年齢区分・お気に入り・★）を縮めたもの。変わったら書き直す。</summary>
    [JsonIgnore]
    public string Stamp => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes((this with { Page = null, AuthorPages = [], ForFolder = false }).ToText())), 0, 8);
}
