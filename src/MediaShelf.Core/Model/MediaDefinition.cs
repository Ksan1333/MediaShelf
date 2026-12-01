namespace MediaShelf.Core.Model;

/// <summary>
/// メディアの定義（v0.54.0。docs/design/media-definitions.md）。左の一覧の「ライブラリ」に出す分類 1 つ。
/// OpenAs は開き方（作品の MediaKind）。BuiltinKey は基本メディア（video / document / audio / game / image）で、名前を変えても分かる。
/// Folders は対象フォルダー（0 個なら何も出さない。D13）、Extensions は表示する拡張子（v0.55.0）。Grouping はこのメディアで選んだまとめ方（対象フォルダーの設定に書く。D16）。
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

    /// <summary>このメディアで選んだまとめ方（v0.55.0。null はおまかせ）。実際に効くのは対象フォルダーの設定（D16）。</summary>
    public Catalog.FolderGrouping? Grouping { get; init; }

    /// <summary>
    /// 除外するフォルダー（2026-11-14 ユーザー希望「メディアフォルダから除去フォルダを設定できるようにしたい。それを走査対象から外したい」）。
    /// 対象フォルダーの中のフォルダーで、このメディアには出さず、ほかのメディアの対象でもなければ走査しない。
    /// </summary>
    public IReadOnlyList<MediaFolder> ExcludedFolders { get; init; } = [];

    /// <summary>AI 生成画像のプロンプトを読む（v0.56.0。D11。開き方が画像のメディアで使う。初期は外す）。</summary>
    public bool ReadAiPrompt { get; init; }

    /// <summary>
    /// 巻を 1 つの zip にまとめる（2026-12-01 ユーザー希望「メディアがドキュメントの場合に、設定で巻をまとめるか否か選べると👍」。ADR 0015）。
    /// 開き方が本のメディアで使う。走査のたびに、対象フォルダーとその中のすべてのフォルダー（除外するフォルダー・@tmp・保管のフォルダーは除く）で、同じシリーズの巻の書庫をまとめる。初期は外す。
    /// </summary>
    public bool MergeVolumes { get; init; }

    /// <summary>アイコンが絵文字（D20）か。絵文字は字そのものを Segoe UI Emoji で描く（白黒）。</summary>
    public bool IsEmojiIcon => MediaIcons.IsEmoji(Icon);

    /// <summary>アイコンの字（Segoe Fluent Icons。絵文字ならその字）。知らないキーは「画像」の字。</summary>
    public string Glyph => MediaIcons.GlyphOf(Icon);
}

/// <summary>メディアの対象フォルダー（ルートと、その中の相対パス。空はルート全体）。</summary>
public sealed record MediaFolder(string RootId, string RelativePath)
{
    /// <summary>other の中のフォルダー（同じルートで、other 自身は含まない）か。除外するフォルダーは対象フォルダーの中だけ。</summary>
    public bool IsInside(MediaFolder other)
    {
        if (RootId != other.RootId)
            return false;
        var path = RelativePath.Replace('/', '\\').Trim('\\');
        var parent = other.RelativePath.Replace('/', '\\').Trim('\\');
        return path.Length > parent.Length && (parent.Length == 0 || path.StartsWith(parent + "\\", StringComparison.OrdinalIgnoreCase));
    }
}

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

    public static string GlyphOf(string key) => All.FirstOrDefault(i => i.Key == key)?.Glyph ?? (IsEmoji(key) ? key : All[11].Glyph);

    /// <summary>
    /// 絵文字のアイコン（D20。Win＋. の絵文字パネルか直接入力で 1 文字）。書記素 1 つで、英数字・記号の ASCII ではないもの。
    /// 色つきの絵文字は WPF だけでは描けないので白黒で出す（部品は足さない）。
    /// </summary>
    public static bool IsEmoji(string? text) =>
        !string.IsNullOrWhiteSpace(text) && !IsKnown(text) && text.Length <= 16 && text.Any(c => c > 0x7F)
        && new System.Globalization.StringInfo(text).LengthInTextElements == 1 && !char.IsLetterOrDigit(text, 0);

    /// <summary>選んだアイコンが使えるか（16 個のどれか、絵文字 1 文字）。</summary>
    public static bool IsValid(string? icon) => icon is not null && (IsKnown(icon) || IsEmoji(icon));
}

/// <summary>基本メディアの初期値（設計 §4。D1・D2・D3・D5: 動画・ドキュメント・音声・ゲーム・画像。アニメは無い）。</summary>
public static class BuiltinMedia
{
    public const string Video = "video";
    public const string Document = "document";
    public const string Audio = "audio";
    public const string Game = "game";
    public const string Image = "image";

    /// <summary>
    /// ファンサイト（v1.15.0。2026-11-11 ユーザー希望「ファンサイトの取り扱いを本格化」「メディアとしてファンサイトというジャンル」）。
    /// 対象フォルダーの中はファイル名の番号で投稿ごとに束ね（フォルダーの形式 <see cref="Catalog.FolderFormats.FanPosts"/> を自動で付ける）、
    /// 一覧は 1 投稿 1 行。投稿には画像・動画・ZIP などが混ざるので、種類は問わない。ルートを足しても対象フォルダーに入れない（自分で選ぶ）。
    /// </summary>
    public const string Fan = "fan";

    /// <summary>ファンサイトの初期の拡張子（画像・動画・音声・書庫（ZIP・RAR・7z。RAR・7z は 2026-11-28 から）・PDF）。</summary>
    public static readonly IReadOnlyList<string> FanExtensions =
        ["jpg", "jpeg", "png", "gif", "webp", "bmp", "avif", "mp4", "mkv", "webm", "mov", "m4v", "mp3", "wav", "m4a", "zip", "rar", "7z", "pdf"];

    /// <summary>Optional は D11 の新しい形式（候補に出すが初期はチェックを外す。v0.56.0）。</summary>
    public sealed record Default(string Key, string Name, string Icon, MediaKind OpenAs, bool Hidden, IReadOnlyList<string> Extensions,
        IReadOnlyList<string>? Optional = null);

    /// <summary>
    /// 並びは左の一覧の初期の並び（2026-11-04 ユーザー指定: 画像・動画・ドキュメント・音声・ゲーム。v0.55.0）。
    /// Hidden は v0.48.0 の既定（最初は動画・ドキュメント・音声だけ出す）。
    /// </summary>
    public static IReadOnlyList<Default> Defaults { get; } =
    [
        new(Image, "画像", "picture", MediaKind.Image, true, ["jpg", "jpeg", "png", "gif", "webp", "bmp", "heic", "heif", "avif", "tif", "tiff"],
            ["psd", "clip"]),
        new(Video, "動画", "film", MediaKind.Video, false, ["mp4", "mkv", "webm", "avi", "mov", "wmv", "mpg", "mpeg", "ts", "m2ts", "flv", "m4v"]),
        // RAR・7z（と CBR・CB7）は 2026-11-28 から ZIP と同じ書庫（初期でチェック。ADR 0009）。アプリで読むのはマンガだけで、音声・ゲームは既定のアプリで開く
        new(Document, "ドキュメント", "book", MediaKind.Manga, false, ["zip", "cbz", "rar", "cbr", "7z", "cb7", "pdf"], ["epub"]),
        new(Audio, "音声", "music", MediaKind.Audio, false, ["mp3", "wav", "flac", "m4a", "ogg", "opus", "aac", "wma", "zip", "rar", "7z"]),
        new(Game, "ゲーム", "gamepad", MediaKind.Game, true, ["exe", "swf", "zip", "rar", "7z"], ["html"]),
        new(Fan, "ファンサイト", "palette", MediaKind.Image, false, FanExtensions),
    ];

    /// <summary>開き方ごとの拡張子の候補に使う基本メディア（ファンサイトは種類を問わないので入れない）。</summary>
    public static IEnumerable<Default> ByOpenAs(MediaKind openAs) => Defaults.Where(d => d.OpenAs == openAs && d.Key != Fan);

    public static Default? Of(string? key) => Defaults.FirstOrDefault(d => d.Key == key);
}
