using MediaShelf.Core.Model;

namespace MediaShelf.Core.Catalog;

/// <summary>フォルダーの扱い（§5.1）。保管は閲覧とタグだけで、アプリから名前の変更・削除・移動をしない。</summary>
public enum FolderHandling
{
    /// <summary>整理対象（新しく登録したルートの既定。ユーザー決定 2026-10-29）。</summary>
    Organize,
    /// <summary>保管。</summary>
    Keep,
    /// <summary>受信箱（§5.10）。整理対象と同じく名前の変更・削除ができ、まだ確認していない作品を受信箱の画面に出す（ユーザー決定 2026-10-29: フォルダー設定で指定）。</summary>
    Inbox,
}

/// <summary>
/// フォルダーに直接付けた設定。RelativePath はルートからの相対パス（"" はルート自身）。
/// null の項目は親フォルダーから受け継ぐ。
/// </summary>
public sealed record FolderSetting(string RootId, string RelativePath, FolderHandling? Handling, AgeRating? AgeRating);

/// <summary>受け継ぎを解決した結果。*From は値を決めたフォルダー（ルートからの相対パス。既定値なら null）。</summary>
public sealed record FolderPolicy(FolderHandling Handling, AgeRating AgeRating, string? HandlingFrom, string? AgeRatingFrom)
{
    public static readonly FolderPolicy Default = new(FolderHandling.Organize, AgeRating.Unrated, null, null);
}

/// <summary>
/// フォルダー設定の受け継ぎ（§5.1）。パスに近いフォルダーの設定ほど優先し、
/// 項目ごとに、値を持つ最も近いフォルダーを使う。どこにもなければ既定値（整理対象・未分類）。
/// </summary>
public sealed class FolderPolicyResolver
{
    private readonly Dictionary<(string RootId, string Key), FolderSetting> _settings = [];

    public FolderPolicyResolver(IEnumerable<FolderSetting> settings)
    {
        foreach (var setting in settings)
            _settings[(setting.RootId, Key(setting.RelativePath))] = setting;
    }

    public static FolderPolicyResolver Empty { get; } = new([]);

    /// <summary>フォルダーに直接付けた設定（なければ null）。</summary>
    public FolderSetting? Own(string rootId, string relativePath) =>
        _settings.GetValueOrDefault((rootId, Key(relativePath)));

    /// <summary>
    /// relativePath（作品ならその場所、フォルダーならそのフォルダー自身）に効く設定を求める。
    /// 自分自身 → 親 → … → ルートの順に探す。
    /// </summary>
    public FolderPolicy Resolve(string rootId, string relativePath)
    {
        FolderHandling? handling = null;
        AgeRating? age = null;
        string? handlingFrom = null, ageFrom = null;
        var key = Key(relativePath);
        while (true)
        {
            if (_settings.TryGetValue((rootId, key), out var setting))
            {
                if (handling is null && setting.Handling is { } h)
                    (handling, handlingFrom) = (h, setting.RelativePath);
                if (age is null && setting.AgeRating is { } a)
                    (age, ageFrom) = (a, setting.RelativePath);
                if (handling is not null && age is not null)
                    break;
            }
            if (key.Length == 0)
                break;
            var slash = key.LastIndexOf('\\');
            key = slash < 0 ? "" : key[..slash];
        }
        return new FolderPolicy(handling ?? FolderHandling.Organize, age ?? AgeRating.Unrated, handlingFrom, ageFrom);
    }

    /// <summary>照合用のキー（Windows のパスは大文字小文字を区別しない）。CatalogStore.PathKey と同じ規則。</summary>
    public static string Key(string relativePath) => relativePath.Replace('/', '\\').Trim('\\').ToUpperInvariant();
}
