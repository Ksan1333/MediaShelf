using System.Text.Json;

namespace MediaShelf.Collecting;

/// <summary>投稿に付いている画像・動画 1 つ。</summary>
/// <param name="Url">いちばん大きいファイルの URL。</param>
/// <param name="Extension">拡張子（「.jpg」など）。</param>
/// <param name="IsVideo">動画か（音の出ない GIF の動画も）。</param>
/// <param name="IsReduced">元の大きさより小さい（yt-dlp なら、もっと大きいものを取れることがある）。</param>
public sealed record PostFile(string Url, string Extension, bool IsVideo = false, bool IsReduced = false);

/// <summary>
/// X・Misskey の投稿 1 つ。まとめて集めたときに読んだものを覚えておき（<see cref="Store.RecordPosts"/>）、保存するときは投稿のページを開き直さない。
/// </summary>
/// <param name="Id">作品の ID（<see cref="Sources"/>）。</param>
/// <param name="Account">投稿した人の識別子（<see cref="CreatorAccounts"/>）。</param>
/// <param name="Name">投稿した人の表示名。</param>
/// <param name="Text">投稿の文。</param>
/// <param name="Thumb">小さい絵の URL。</param>
public sealed record SitePost(string Source, string Id, string Url, string Account, string Name, string Text, DateTimeOffset At,
    IReadOnlyList<PostFile> Files, string? Thumb = null)
{
    const int TitleLength = 150;

    /// <summary>一覧に出す題名「@ユーザー名 投稿の文」。</summary>
    public string Title
    {
        get
        {
            var text = string.Join(' ', Text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
            return $"@{Account} {(text.Length > TitleLength ? text.Cut(TitleLength) : text)}".TrimEnd();
        }
    }

    /// <summary>ファイル名「yyyymmdd-投稿ID_番号.拡張子」（1 つだけなら番号なし。日付は世界時。X の動画を yt-dlp で保存したときの名前とそろえる）。</summary>
    public string FileName(int index) => $"{At.UtcDateTime:yyyyMMdd}-{FileKey(Id)}{(Files.Count > 1 ? $"_{index + 1}" : "")}{Files[index].Extension}";

    /// <summary>ID のうち、ファイル名に使う部分（Misskey の「ノート@サーバー」は、ノートだけ）。</summary>
    public static string FileKey(string id) => id.Split('@')[0];

    public string ToJson() => JsonSerializer.Serialize(this);

    /// <summary>覚えておいたものを読む。前の版の形などで読めなければ null（保存のときに読み直す）。</summary>
    public static SitePost? FromJson(string json)
    {
        try { return JsonSerializer.Deserialize<SitePost>(json) is { Files: not null, Id: not null } post ? post : null; }
        catch (JsonException) { return null; }
    }
}
