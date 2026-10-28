namespace MediaShelf.Core.Model;

/// <summary>作品の種類。アニメ/保存動画の区別は Video の追加メタデータで持つ（DATA_MODEL v0.1）。</summary>
public enum MediaKind
{
    Mixed = 0,
    Video,
    Audio,
    Manga,
    Game,
    Image,
    Photo,
}

/// <summary>作品の単位。フォルダー＝1作品（音声作品・ゲーム・CG集）か、ファイル＝1作品か。</summary>
public enum WorkUnit
{
    File,
    Folder,
}

public enum AgeRating
{
    Unrated,
    General,
    R15,
    R18,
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

/// <summary>列挙値と DB 上の文字列（小文字）の変換。</summary>
public static class EnumText
{
    public static string ToText<T>(T value) where T : struct, Enum => value.ToString().ToLowerInvariant();

    public static T Parse<T>(string text) where T : struct, Enum => Enum.Parse<T>(text, ignoreCase: true);
}
