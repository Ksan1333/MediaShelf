using MediaShelf.Core.Catalog;
using MediaShelf.Core.Model;

namespace MediaShelf.App.Services;

/// <summary>
/// 初期設定の手伝いの入力（§5.14。v0.42.0）。Folders はライブラリのフォルダーの直下に作る媒体のフォルダー（F-A）。
/// Inbox なら @inbox を作って受信箱にする。DefaultAge はルートの年齢区分の既定（Unrated なら決めない）。BackupPath は任意。
/// </summary>
public sealed record SetupRequest(string LibraryPath, IReadOnlyList<string> Folders, bool Inbox, AgeRating DefaultAge, string? BackupPath);

/// <summary>初期設定の検査の結果。Create は作るフォルダー、Existing はすでにあるので使うだけのフォルダー。</summary>
public sealed record SetupPlan(string? Error, string? LibraryPath, IReadOnlyList<string> Create, IReadOnlyList<string> Existing)
{
    public bool IsValid => Error is null;

    public static SetupPlan Invalid(string error) => new(error, null, [], []);
}

/// <summary>初期設定の結果。BackupError はルートの登録はできたがバックアップ先を登録できなかった理由。</summary>
public sealed record SetupResult(string? Error, RootRecord? Root, int CreatedFolders, string? BackupError);

/// <summary>推奨構成 F-A の媒体のフォルダー（仕様 §2.4。番号は 10 刻み）。</summary>
public static class LibrarySetup
{
    public const string InboxFolder = "@inbox";

    public static readonly IReadOnlyList<(string Folder, string Label)> Recommended =
    [
        ("10_video", "動画"),
        ("20_anime", "アニメ"),
        ("30_manga", "マンガ"),
        ("40_voice", "音声"),
        ("50_game", "ゲーム"),
        ("60_picture", "画像"),
        ("70_youtube", "保存した動画"),
        ("90_other", "その他"),
    ];
}
