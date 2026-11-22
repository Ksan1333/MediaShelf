namespace MediaShelf.Core.Model;

/// <summary>作品の種類。アニメ/保存動画の区別は Video の追加メタデータで持つ（DATA_MODEL v0.1）。</summary>
public enum MediaKind
{
    Mixed = 0,
    Video,
    Audio,
    Manga,
    Game,
    Image, // v0.54.0: 写真（Photo）はここにまとめた（D3。DB の photo は移行で image にする）
}

/// <summary>
/// 作品の単位。フォルダー＝1作品（音声作品・ゲーム・CG集）か、ファイル＝1作品か、
/// 同じフォルダーの中で名前の頭がそろったファイルの束＝1作品（ファンサイトの投稿など。v0.44.0。フォルダーの形式で決める）。
/// 束の SourcePath は「フォルダー\束の名前」（ファイルとしては無い名前。束の名前 = 番号を除いた名前）。
/// </summary>
public enum WorkUnit
{
    File,
    Folder,
    Group,
}

public enum AgeRating
{
    Unrated,
    General,
    R15,
    R18,
}

/// <summary>作品の色ラベル（2026-11-22 ユーザー希望「★評価・色ラベル」。None は付けていない）。</summary>
public enum ColorLabel
{
    None,
    Red,
    Orange,
    Yellow,
    Green,
    Blue,
    Purple,
    Gray,
}

/// <summary>作品・ファイルの所在。オフライン（ドライブ未接続）はルート単位で判定する。</summary>
public enum Availability
{
    Online,
    Missing,
}

public enum AssetRole
{
    Video,
    AudioTrack,
    BookArchive,
    BookPdf,
    Image,
    Cover,
    Subtitle,
    Metadata,
    Executable,
    Attachment,
}

/// <summary>サムネイルの作り方。走査時に作品ごとに決めて保存する。</summary>
public enum ThumbnailMode
{
    None,
    /// <summary>画像ファイルを縮小する（写真・表紙）。</summary>
    Image,
    /// <summary>ZIP 内の自然順で最初の画像。</summary>
    ZipFirstImage,
    /// <summary>Windows のサムネイル（動画・音声の埋め込みアート。PDF はアプリで 1 ページ目を描く。v1.8.0）。無ければ表示しない。</summary>
    Shell,
    /// <summary>ファイルのアイコン（ゲームの EXE）。実行はしない。</summary>
    Icon,
}

/// <summary>列挙値と DB 上の文字列（小文字）の変換。</summary>
public static class EnumText
{
    public static string ToText<T>(T value) where T : struct, Enum => value.ToString().ToLowerInvariant();

    public static T Parse<T>(string text) where T : struct, Enum =>
        Known<T>.Values.TryGetValue(text, out var value) ? value // v1.14.1: 起動時に 100 万回以上読むので、書いた形は表で引く
        : typeof(T) == typeof(MediaKind) && string.Equals(text, "photo", StringComparison.OrdinalIgnoreCase)
            ? (T)(object)MediaKind.Image // v0.54.0 より前の写真
            : Enum.Parse<T>(text, ignoreCase: true);

    private static class Known<T> where T : struct, Enum
    {
        public static readonly IReadOnlyDictionary<string, T> Values =
            Enum.GetValues<T>().DistinctBy(ToText).ToDictionary(ToText, v => v, StringComparer.Ordinal);
    }
}
