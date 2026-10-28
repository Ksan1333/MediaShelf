namespace MediaShelf.Core.Catalog;

/// <summary>
/// 名前から読み取った値（自動検出値、§5.2）。Pattern は読み取ったパターン（"P5" 等、ユーザー定義は "U:名前"）。
/// 手動で編集した値は Pattern = <see cref="NameFields.ManualPattern"/>。
/// </summary>
public sealed record NameFact(string Field, string Value, string Pattern);

/// <summary>自動検出値の項目名。DB にもこの文字列で保存する。</summary>
public static class NameFields
{
    public const string Author = "author";
    public const string Circle = "circle";
    /// <summary>投稿日・発行日。"yyyy-MM-dd" または "yyyy-MM"。</summary>
    public const string Date = "date";
    /// <summary>撮影日時 "yyyy-MM-ddTHH:mm:ss"。</summary>
    public const string ShotAt = "shot_at";
    /// <summary>連写のまとまり（同じ秒の撮影）。</summary>
    public const string Burst = "burst";
    /// <summary>外部 ID "種類:値"（rj / youtube / niconico / product / id / ユーザー定義）。照会はしない。</summary>
    public const string ExternalId = "external_id";
    public const string Version = "version";
    /// <summary>"trial"（体験版）または "full"（製品版）。</summary>
    public const string Edition = "edition";
    public const string Episode = "episode";
    public const string Volume = "volume";
    public const string Resolution = "resolution";
    /// <summary>タグ候補 "軸:値"。</summary>
    public const string Tag = "tag";
    /// <summary>重複候補の元の名前（" (1)" 等を除いたもの）。</summary>
    public const string DuplicateOf = "duplicate_of";

    public const string ManualPattern = "manual";

    /// <summary>手動編集の保護（field_locks）に使う名前。</summary>
    public static string LockName(string field) => "fact:" + field;
}
