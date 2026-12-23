namespace MediaShelf.Collecting;

/// <summary>
/// コスプレイヤーの見分け（2026-12-23 ユーザー希望「コスプレイヤー情報も集めたい」）。作者と同じ登録に、このタグを付けて分ける。
/// </summary>
public static class Cosplay
{
    /// <summary>コミケの一覧から登録したときに付くジャンルのタグと同じ。</summary>
    public const string Tag = "コスプレ";

    /// <summary>名前かプロフィールに、コスプレをする人だと書いてあるか。</summary>
    public static bool IsIn(string? text) =>
        text?.Nfkc() is { } t && (t.Contains("コスプレ", StringComparison.Ordinal) || t.Contains("cosplay", StringComparison.OrdinalIgnoreCase));
}
