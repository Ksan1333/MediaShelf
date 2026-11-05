using MediaShelf.Core.Model;

namespace MediaShelf.Core.Catalog;

/// <summary>走査で見つけた作品のファイル。パスはルートからの相対パス。</summary>
public sealed record CandidateAsset(string RelativePath, long SizeBytes, DateTime ModifiedUtc, AssetRole Role, int Ordinal);

/// <summary>作品判定の結果（候補）。Reason は判定根拠として表示する。</summary>
public sealed record WorkCandidate(
    string SourcePath,
    WorkUnit Unit,
    MediaKind Kind,
    string Title,
    string Reason,
    bool NeedsReview,
    IReadOnlyList<CandidateAsset> Assets)
{
    public long SizeBytes => Assets.Sum(a => a.SizeBytes);

    /// <summary>サムネイルの元（ルートからの相対パス）。</summary>
    public string? ThumbnailPath { get; init; }

    public ThumbnailMode ThumbnailMode { get; init; }

    /// <summary>パターン辞書で名前から読み取った値（自動検出値）。</summary>
    public IReadOnlyList<NameFact> Facts { get; init; } = [];
}

public static class ScanIssueCodes
{
    public const string DirectoryUnreadable = "dir_unreadable";
    public const string ReparsePointSkipped = "reparse_skipped";
    public const string ArchiveUnreadable = "zip_unreadable";
}

public sealed record ScanIssue(string RelativePath, string Code, string Message);

public sealed record RootRecord(
    string Id,
    string VolumeId,
    string RelativeRoot,
    string DisplayName,
    string? LastMountPath,
    DateTime? LastScanAt);

/// <summary>名前の履歴の 1 件（v0.25.0）。名前はファイル名・フォルダー名（拡張子を含む）。</summary>
public sealed record NameHistoryEntry(string OldName, string NewName, DateTime RenamedAtUtc);

public sealed record WorkSummary(
    string Id,
    string RootId,
    string SourcePath,
    WorkUnit Unit,
    MediaKind Kind,
    string Title,
    AgeRating AgeRating,
    bool NeedsReview,
    string? Reason,
    Availability Availability,
    long SizeBytes,
    DateTime UpdatedAt,
    string? ThumbnailPath = null,
    ThumbnailMode ThumbnailMode = ThumbnailMode.None)
{
    /// <summary>自動検出値と手動の値（読み取った順）。</summary>
    public IReadOnlyList<NameFact> Facts { get; init; } = [];

    /// <summary>走査で決めた作品の拡張子（v0.55.0。フォルダー・束の作品は中の主なファイルの拡張子。<see cref="WorkExtension"/>）。</summary>
    public string? MainExtension { get; init; }

    /// <summary>メディアの振り分けに使う拡張子（小文字・点なし）。ファイルの作品はファイル名から。</summary>
    public string? Extension => MainExtension ?? (Unit == WorkUnit.File ? MediaExtensions.OfPath(SourcePath) : null);

    /// <summary>項目の最初の値（作者など）。</summary>
    public string? FirstFact(string field) => Facts.FirstOrDefault(f => f.Field == field)?.Value;

    public bool IsFavorite { get; init; }

    /// <summary>最後に名前を変える前の名前（ファイル名・フォルダー名。名前を変えたことがなければ null）。</summary>
    public string? PreviousName { get; init; }

    /// <summary>ユーザーが付けたタグ（名前順）。名前から読み取ったタグ候補は Facts の tag にある。</summary>
    public IReadOnlyList<string> Tags { get; init; } = [];

    /// <summary>AI が足したタグが付いているか（v0.68.0。右クリックの「AI のタグを外す」を出すのに使う）。</summary>
    public bool HasAiTags { get; init; }

    /// <summary>名前から読み取ったタグ候補のうち、まだ付けていないもの。</summary>
    public IEnumerable<string> TagCandidates =>
        Facts.Where(f => f.Field == NameFields.Tag).Select(f => f.Value)
            .Where(c => !Tags.Any(t => TagNames.Key(t) == TagNames.Key(c)));

    /// <summary>ライブラリに登録した日時（並べ替えの「追加日」）。</summary>
    public DateTime CreatedAt { get; init; }

    /// <summary>作品のファイルの最新の更新日時（並べ替えの「更新日」）。ファイルの記録がなければ null。</summary>
    public DateTime? ModifiedAt { get; init; }

    /// <summary>作品に直接付けた年齢区分か（false なら AgeRating は使わず、フォルダーの既定を受け継ぐ）。</summary>
    public bool AgeRatingIsManual { get; init; }

    /// <summary>フォルダー設定を受け継いだ結果（§5.1）。一覧を読むときに LibraryService が付ける。</summary>
    public FolderPolicy Policy { get; init; } = FolderPolicy.Default;

    /// <summary>実際に使う年齢区分。作品に直接付けた値がフォルダーの既定より優先される（§5.9）。</summary>
    public AgeRating EffectiveAgeRating => AgeRatingIsManual ? AgeRating : Policy.AgeRating;

    /// <summary>保管フォルダーの作品（名前の変更・削除をしない）。</summary>
    public bool IsKept => Policy.Handling == FolderHandling.Keep;

    /// <summary>受信箱の「残す」で確認した日時（UTC）。null なら未確認。</summary>
    public DateTime? ReviewedAt { get; init; }

    /// <summary>移動の計画に積んだときの移動先プリセットの ID（§5.10 の 1〜9）。null なら計画にない。</summary>
    public string? PlannedPresetId { get; init; }

    /// <summary>ゲームを遊んだ時間の合計（v0.37.0。起動したプロセスが動いていた時間）。</summary>
    public TimeSpan PlayTime { get; init; }

    /// <summary>受信箱に出す作品:受信箱のフォルダーにあり、まだ確認しておらず、移動の計画にも積んでいない（§5.10）。</summary>
    public bool IsInInbox => Policy.Handling == FolderHandling.Inbox && ReviewedAt is null && PlannedPresetId is null;
}

/// <summary>BackupQueued は走査で新しく見つけ、バックアップへ写す予定に積んだファイルの数（v0.50.0）。</summary>
public sealed record ScanSummary(string RootId, int Works, int Added, int Missing, int Issues, int BackupQueued = 0);

/// <summary>続きから（§5.4〜5.6）。Page は 0 始まり、PositionMs は再生位置。UpdatedAt は最後に開いた日時（UTC）。</summary>
public sealed record WorkProgress(int? Page, long? PositionMs, DateTime UpdatedAt);

/// <summary>
/// 作品を最後に使った記録（v0.57.0。ホーム）。続きから（開いた・再生した位置）と、遊んだ時間（ゲームを起動して終わった日時）の新しいほう。
/// Page・PositionMs は続きからの位置（なければ null）。
/// </summary>
public sealed record WorkActivity(string WorkId, int? Page, long? PositionMs, DateTime LastUsed)
{
    /// <summary>途中まで見た・聴いた・読んだ（最初の位置ではない）。</summary>
    public bool IsInProgress => Page is > 0 || PositionMs is > 0;
}

/// <summary>
/// ゲームの起動の設定（§5.8）。ExePath と WorkingDirectory は作品フォルダーからの相対パス（作業フォルダーの既定は EXE の親）。
/// 引数は配列のまま持つ（シェルの文字列にしない）。
/// </summary>
public sealed record GameSettings(string ExePath, IReadOnlyList<string> Arguments, string? WorkingDirectory = null);

/// <summary>移動先プリセットの小分け（2026-10-29 ユーザー決定: プリセットごとに選ぶ）。F-A の「{作者・シリーズ}\作品」。</summary>
public enum SubfolderRule
{
    /// <summary>移動先のフォルダーの直下に入れる。</summary>
    None,
    /// <summary>「作者 (サークル)」のフォルダーを作って入れる。</summary>
    Author,
    /// <summary>シリーズ名（話数・巻数を除いた名前）のフォルダーを作って入れる。</summary>
    Series,
}

/// <summary>
/// 移動先プリセット（§5.10。受信箱の 1〜9 のキー）。フォルダー画面の右クリックで作る（2026-10-29 ユーザー決定）。
/// RelativePath は RootId のルートからの相対パス（ドライブ文字を持たない）。
/// </summary>
public sealed record MovePreset(string Id, int Key, string Name, string RootId, string RelativePath, SubfolderRule Subfolder);

/// <summary>
/// タグで整理する規則（v0.41.0。2026-10-30 ユーザー決定: タグ → フォルダーの規則。合う作品は移動の計画に積む）。
/// TagName のタグが付いた作品を、移動先プリセット PresetId のフォルダーへ移す計画に積む。タグ 1 つに規則は 1 つ。
/// </summary>
public sealed record TagMoveRule(string Id, string TagName, string PresetId);

/// <summary>「ライブラリから解除」した作品（ファイルは残っている。再走査でも取り込まない）。</summary>
public sealed record ExcludedWork(string RootId, string PathKey, string SourcePath, string Title, DateTime ExcludedAtUtc);

/// <summary>
/// バックアップ先（§5.12）。保管先のルート RootId に対応するバックアップのフォルダー。VolumeId はボリューム GUID、
/// RelativePath はマウント先からの相対パス（ドライブ文字を持たない）。LastMountPath は最後に見えたマウント先。
/// v0.63.0: SourcePath は登録の中の写す元のフォルダー（"" は登録の全体）。メディアの対象フォルダーごとに写し先を持つ。
/// </summary>
public sealed record BackupPair(string RootId, string VolumeId, string RelativePath, string? LastMountPath, string SourcePath = "");

/// <summary>
/// バックアップ側へ反映する操作 1 件（§5.12）。保管先で From → To に移した・名前を変えたので、バックアップ側でも同じにする。
/// パスはそれぞれのルートからの相対パス。State は pending（未接続などで待っている）か failed（理由は Error）。済んだものは消す。
/// </summary>
public sealed record BackupTask(string Id, long Seq, string Operation, string FromRootId, string FromPath, string ToRootId, string ToPath,
    string State, string? Error, DateTime CreatedAtUtc);

/// <summary>
/// バックアップ削除予定（§5.12）。保管先で削除したもののバックアップ側のコピー。DueAtUtc 以降にバックアップ側のごみ箱へ移す。
/// State は pending / failed / done / cancelled。
/// </summary>
public sealed record PendingBackupDeletion(string Id, string RootId, string RelativePath, DateTime DeletedAtUtc, DateTime DueAtUtc,
    string State, string? Error, DateTime? FinishedAtUtc);

/// <summary>タグの管理画面の 1 行。Aliases は統合して別名になった名前。</summary>
public sealed record TagInfo(string Id, string Name, int Count, IReadOnlyList<string> Aliases);
