namespace MediaShelf.Core.Model;

/// <summary>
/// メディアの定義（v0.54.0。docs/design/media-definitions.md）。左の一覧の「ライブラリ」に出す分類 1 つ。
/// OpenAs は開き方（作品の MediaKind）。BuiltinKey は基本メディア（video / document / audio / game / image）で、名前を変えても分かる。
/// Folders は対象フォルダー（段階 1 では保存だけ。表示はまだ開き方で絞る）。Extensions は初期で ON の拡張子（段階 2 から使う）。
/// </summary>
public sealed record MediaDefinition(
    string Id,
    string Name,
    string Icon,
    MediaKind OpenAs,
    string? BuiltinKey,
    int SortOrder,
    bool Hidden,
    IReadOnlyList<string> Extensions,
    IReadOnlyList<MediaFolder> Folders)
{
    public bool IsBuiltin => BuiltinKey is not null;

    /// <summary>アイコンの字（Segoe Fluent Icons）。知らないキーは「画像」の字。</summary>
    public string Glyph => MediaIcons.GlyphOf(Icon);
}

/// <summary>メディアの対象フォルダー（ルートと、その中の相対パス。空はルート全体）。</summary>
public sealed record MediaFolder(string RootId, string RelativePath);

/// <summary>メディアのアイコン（D20: メディアらしい 16 個。Windows 11 の Segoe Fluent Icons で、追加の部品は要らない）。</summary>
public static class MediaIcons
{
    public sealed record Icon(string Key, string Glyph, string Label);

    public static IReadOnlyList<Icon> All { get; } =
    [
        new("film", "", "フィルム"),
        new("tv", "", "テレビ"),
        new("videocamera", "", "ビデオカメラ"),
        new("play", "", "再生ボタン"),
        new("book", "", "本"),
        new("note", "", "ノート"),
        new("document", "", "書類"),
        new("music", "", "音符"),
        new("headphone", "", "ヘッドホン"),
        new("microphone", "", "マイク"),
        new("gamepad", "", "ゲームパッド"),
        new("picture", "", "画像"),
        new("camera", "", "カメラ"),
        new("palette", "", "パレット"),
        new("cd", "", "CD"),
        new("folder", "", "フォルダー"),
    ];

    public static bool IsKnown(string key) => All.Any(i => i.Key == key);

    public static string GlyphOf(string key) => (All.FirstOrDefault(i => i.Key == key) ?? All[11]).Glyph;
}

/// <summary>基本メディアの初期値（設計 §4。D1・D2・D3・D5: 動画・ドキュメント・音声・ゲーム・画像。アニメは無い）。</summary>
public static class BuiltinMedia
{
    public const string Video = "video";
    public const string Document = "document";
    public const string Audio = "audio";
    public const string Game = "game";
    public const string Image = "image";

    public sealed record Default(string Key, string Name, string Icon, MediaKind OpenAs, bool Hidden, IReadOnlyList<string> Extensions);

    /// <summary>
    /// 並びは左の一覧の初期の並び。Hidden は v0.48.0 の既定（最初は動画・ドキュメント・音声だけ出す）。
    /// </summary>
    public static IReadOnlyList<Default> Defaults { get; } =
    [
        new(Video, "動画", "film", MediaKind.Video, false, ["mp4", "mkv", "webm", "avi", "mov", "wmv", "mpg", "mpeg", "ts", "m2ts", "flv", "m4v"]),
        new(Document, "ドキュメント", "book", MediaKind.Manga, false, ["zip", "cbz", "pdf"]),
        new(Audio, "音声", "music", MediaKind.Audio, false, ["mp3", "wav", "flac", "m4a", "ogg", "opus", "aac", "wma", "zip"]),
        new(Game, "ゲーム", "gamepad", MediaKind.Game, true, ["exe", "swf", "zip"]),
        new(Image, "画像", "picture", MediaKind.Image, true, ["jpg", "jpeg", "png", "gif", "webp", "bmp", "heic", "heif", "avif", "tif", "tiff"]),
    ];

    public static Default? Of(string? key) => Defaults.FirstOrDefault(d => d.Key == key);
}
