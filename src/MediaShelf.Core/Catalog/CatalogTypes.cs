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

/// <summary>外で調べた、作品の題名と作者。Site は売り場で調べたものだけ（null なら、日付・年齢区分・表紙は変えない）。</summary>
public sealed record FoundInfo(string WorkId, string Title, IReadOnlyList<string> Authors, FoundSiteInfo? Site = null);

/// <param name="Date">発売日（yyyy-MM-dd）。</param>
/// <param name="ThumbnailPath">サムネイルの元（保存した表紙なら、絶対パス）。</param>
public sealed record FoundSiteInfo(string? Date, AgeRating? Age, string? ThumbnailPath, ThumbnailMode ThumbnailMode)
{
    /// <summary>作者と別に覚えるサークル（本だけ）。</summary>
    public IReadOnlyList<string> Circles { get; init; } = [];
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

    /// <summary>AI が足したタグが付いているか（v0.68.0。右クリックの「AI のタグと年齢区分を外す」を出すのに使う）。</summary>
    public bool HasAiTags { get; init; }

    /// <summary>名前から読み取ったタグ候補のうち、まだ付けていないもの。</summary>
    public IEnumerable<string> TagCandidates =>
        Facts.Where(f => f.Field == NameFields.Tag).Select(f => f.Value)
            .Where(c => !Tags.Any(t => TagNames.Key(t) == TagNames.Key(c)));

    /// <summary>ライブラリに登録した日時（並べ替えの「追加日」）。</summary>
    public DateTime CreatedAt { get; init; }

    /// <summary>作品のファイルの最新の更新日時（並べ替えの「更新日」）。ファイルの記録がなければ null。</summary>
    public DateTime? ModifiedAt { get; init; }

    /// <summary>作品に直接付けた年齢区分か（false なら AgeRating は使わず、AI が決めた区分かフォルダーの既定を使う）。</summary>
    public bool AgeRatingIsManual { get; init; }

    /// <summary>
    /// AI が画像から決めた年齢区分（2026-11-21。一般・R15・R18。まだ AI で読んでいなければ null）。
    /// 手で決めた区分には負け、フォルダーの既定には勝つ（同日のユーザー決定「AI を優先する」）。
    /// </summary>
    public AgeRating? AiAgeRating { get; init; }

    /// <summary>売り場（DLsite）が付けた年齢区分。手で決めた区分には負け、AI とフォルダーの既定には勝つ。調べていなければ null。</summary>
    public AgeRating? SiteAgeRating { get; init; }

    /// <summary>★評価（2026-11-22。0 は付けていない、1〜5）。</summary>
    public int Rating { get; init; }

    /// <summary>色ラベル（2026-11-22。None は付けていない）。</summary>
    public ColorLabel ColorLabel { get; init; }

    /// <summary>フォルダー設定を受け継いだ結果（§5.1）。一覧を読むときに LibraryService が付ける。</summary>
    public FolderPolicy Policy { get; init; } = FolderPolicy.Default;

    /// <summary>実際に使う年齢区分。作品に直接付けた値 → 売り場の区分 → AI が決めた値 → フォルダーの既定の順に使う（§5.9）。</summary>
    public AgeRating EffectiveAgeRating => AgeRatingIsManual ? AgeRating : SiteAgeRating ?? AiAgeRating ?? Policy.AgeRating;

    /// <summary>保管フォルダーの作品（名前の変更・削除をしない）。</summary>
    public bool IsKept => Policy.Handling == FolderHandling.Keep;

    /// <summary>受信箱の「残す」（前の版）・集めるで保存した音声作品の「確認済みにする」（2026-11-29）で確認した日時（UTC）。null なら未確認。</summary>
    public DateTime? ReviewedAt { get; init; }

    /// <summary>
    /// 集めるで保存した音声作品で、確かめるまで新着の整理に出す（2026-11-29 ユーザー回答「音声に関しては1で」。ADR 0013）。
    /// DB には持たず、一覧を読むときに LibraryService が保存の記録（collect.db）から付ける。
    /// </summary>
    public bool AwaitsReview { get; init; }

    /// <summary>ゲームを遊んだ時間の合計（v0.37.0。起動したプロセスが動いていた時間）。</summary>
    public TimeSpan PlayTime { get; init; }

    /// <summary>
    /// 受信箱に出す作品: 受信箱のフォルダーにあるか、集めるで保存した音声作品（<see cref="AwaitsReview"/>）で、まだ確認していない
    /// （§5.10。前の版で「残す」にした作品・「確認済みにする」にした作品は出さない）。
    /// </summary>
    public bool IsInInbox => (Policy.Handling == FolderHandling.Inbox || AwaitsReview) && ReviewedAt is null;
}

public sealed record ScanSummary(string RootId, int Works, int Added, int Missing, int Issues);

/// <summary>
/// ライブラリに入っていないファイルを AI で読んだ結果（2026-11-22 ユーザー希望「登録してないフォルダもAI分析できるようにしてくれ」）。
/// 作品がないのでファイルの場所で覚える: VolumeId はボリューム GUID、Path はマウント先からの相対パス（ボリュームの分からない場所は VolumeId が "" で
/// Path がフルパス）。大きさと更新日時は読んだときの値（変わったファイルの結果は使わない）。Tags は付けるタグの名前（訳したあと）と信頼率。
/// </summary>
public sealed record FileAiResult(string VolumeId, string Path, long SizeBytes, DateTime ModifiedUtc, AgeRating Rating,
    IReadOnlyList<(string Name, double Score)> Tags)
{
    /// <summary>読んだときと同じファイルか（大きさと更新日時が同じ）。</summary>
    public bool Matches(long sizeBytes, DateTime modifiedUtc) => SizeBytes == sizeBytes && ModifiedUtc.Ticks == modifiedUtc.ToUniversalTime().Ticks;
}

/// <summary>続きから（§5.4〜5.6）。Page は 0 始まり、PositionMs は再生位置。UpdatedAt は最後に開いた日時（UTC）。</summary>
public sealed record WorkProgress(int? Page, long? PositionMs, DateTime UpdatedAt);

/// <summary>
/// ゲームの起動の設定（§5.8）。ExePath と WorkingDirectory は作品フォルダーからの相対パス（作業フォルダーの既定は EXE の親）。
/// 引数は配列のまま持つ（シェルの文字列にしない）。
/// </summary>
public sealed record GameSettings(string ExePath, IReadOnlyList<string> Arguments, string? WorkingDirectory = null);

/// <summary>「ライブラリから解除」した作品（ファイルは残っている。再走査でも取り込まない）。</summary>
public sealed record ExcludedWork(string RootId, string PathKey, string SourcePath, string Title, DateTime ExcludedAtUtc);

/// <summary>
/// 完全バックアップの組（v1.2.0。2026-11-06 ユーザー希望「指定したフォルダを指定したフォルダへ完全バックアップ（要らないファイルは削除）」）。
/// ライブラリに登録していないフォルダーでもよい。バックアップ先をバックアップ元と同じにする（バックアップ元にないものはごみ箱へ、中身が違うものは置き換える）。
/// どちらもボリューム GUID ＋マウント先からの相対パスで覚える（ドライブ文字を持たない）。LastMount は最後に見えたマウント先。
/// </summary>
public sealed record MirrorPair(string Id, string SourceVolumeId, string SourcePath, string? SourceLastMount,
    string TargetVolumeId, string TargetPath, string? TargetLastMount)
{
    /// <summary>
    /// 除外の型（2026-11-20 完全バックアップの改善の段階⑤。組のフォルダーからの相対パスの型。1 つに 1 行）。当たるものは両側とも比べない・写さない・
    /// バックアップ先から消さない（型の書き方は MediaShelf.Organizing.BackupExclusions）。
    /// </summary>
    public IReadOnlyList<string> Excludes { get; init; } = [];

    /// <summary>名前を付けない「別の場所」。</summary>
    public const string Away = "別の場所";

    /// <summary>バックアップ先を置いている所（家なら空。ほかは家の外で、ふだんはつながっていない）。</summary>
    public string Place { get; init; } = "";

    public bool IsAway => Place.Length > 0;
}

/// <summary>
/// バックアップを最後に実行した記録。State は done・partial（一部できなかった）・cancelled（中止）。
/// MirrorPair とは別に持つ（実行のたびに変わるので）。Detail は一部できなかったときの内訳。
/// </summary>
public sealed record BackupRun(DateTime AtUtc, string State, string? Detail = null)
{
    public const string Done = "done";
    public const string Partial = "partial";
    public const string Cancelled = "cancelled";
}

/// <summary>
/// 前回の完全バックアップで、バックアップ先と同じだったバックアップ元のファイル（2026-11-20 完全バックアップの改善の段階④。DB の mirror_files の 1 行）。
/// Path はバックアップ元のフォルダーからの相対パス。FileId は NTFS のファイル ID（名前を変えても・同じドライブの中で移しても変わらない）。
/// </summary>
public sealed record MirrorFileRecord(string Path, long Length, DateTime WrittenUtc, long FileId);

/// <summary>前回の完全バックアップの記録。VolumeSerial は記録したときのバックアップ元のボリュームのシリアル番号（変わっていたら使わない）。</summary>
public sealed record MirrorFileHistory(uint VolumeSerial, IReadOnlyList<MirrorFileRecord> Files);

/// <summary>重複を探すときに読んだ結果（v1.12.0。content_hashes の 1 行。Key はパスを大文字にしたもの）。</summary>
public sealed record StoredContentHash(string Key, long Size, string ModifiedAt, string? Quick, string? Full);

/// <summary>壊れたファイルの見張りで分かった、1 ファイルの様子。</summary>
public enum WatchState
{
    Ok,
    /// <summary>大きさと更新日時が同じなのに、中身が前と違う。</summary>
    Broken,
    /// <summary>読み出せない・開けない。</summary>
    Unreadable,
}

/// <summary>
/// 見張りの記録（content_hashes の 1 行。Schema v43）。Full は最後に正しかったときの全体の SHA-256（読めたことがなければ null）、
/// OkAtUtc は最後に正しかった日時、CopyPath は同じ指紋のコピー（バックアップ先）の場所。
/// </summary>
public sealed record WatchedFile(string Path, long Size, string ModifiedAt, string? Full, WatchState State, DateTime CheckedAtUtc,
    DateTime? OkAtUtc = null, string? Detail = null, string? CopyPath = null)
{
    public string Key => Path.ToUpperInvariant();
}

/// <summary>
/// 重複を探すときに作った画像のベクトル（2026-11-24。Schema v39）。Key はパスを大文字にしたもの、Size・ModifiedAt は作ったときのファイル
/// （content_hashes と同じ文字列）、Model は作ったモデル、Width・Height は画像のピクセル、Vector は長さ 1 にそろえたベクトル。
/// </summary>
public sealed record StoredImageVector(string Key, long Size, string ModifiedAt, string Model, int Width, int Height, float[] Vector);

/// <summary>
/// 中身の照合の記録。AtUtc・State・Detail は最後に止めた・終えたときのもの（State は BackupRun と同じ。partial は照合していないものがある）。
/// Cursor があれば途中で、次はそのパスの次から行う（"" は始めたばかり）。
/// </summary>
public sealed record MirrorVerification(DateTime? AtUtc, string? State, string? Detail, string? Cursor)
{
    public bool IsPaused => Cursor is not null;
}

/// <summary>
/// 中身の照合で見つけた問題。大きさも更新日時も同じなのに中身が違う、または読めないファイル。Path はバックアップ元・バックアップ先からの相対パス。
/// どちらが正しいかは分からないので、アプリは直さない。
/// </summary>
public sealed record MirrorVerifyProblem(string PairId, string Path, string Kind, string? Detail, DateTime FoundAtUtc)
{
    public const string Different = "different";
    public const string SourceUnreadable = "source";
    public const string TargetUnreadable = "target";

    /// <summary>中身が違い、見張りの記録と合わないのが元・先のどちらか分かったもの。</summary>
    public const string SourceBroken = "source-broken";
    public const string TargetBroken = "target-broken";
}

/// <summary>タグの管理画面の 1 行。Aliases は統合して別名になった名前。</summary>
public sealed record TagInfo(string Id, string Name, int Count, IReadOnlyList<string> Aliases);

/// <summary>
/// タグの付け方ごとの数（タグの名前のキー → 作品の数）。Auto は走査のときに名前・フォルダーから自動で付けた数、Ai は AI が足した数。
/// 作品に付いている数からこの 2 つを引いて残るのが、自分で付けた数（2026-11-12 ユーザー希望「タグ別では AI タグと自分で設定したタグのみを表示」）。
/// </summary>
public sealed record TagOriginCounts(IReadOnlyDictionary<string, int> Auto, IReadOnlyDictionary<string, int> Ai)
{
    /// <summary>AI が足した作品があるタグ（タグ別の「AI タグ」。2026-11-13）。</summary>
    public bool IsAi(string key) => Ai.ContainsKey(key);

    /// <summary>走査のときに名前・フォルダーから自動で付けた作品があるタグ（タグ別の「フォルダータグ」。2026-11-13）。</summary>
    public bool IsAuto(string key) => Auto.ContainsKey(key);

    /// <summary>自分で付けた作品があるタグ（付いている数が自動・AI の数より多い）か、統合した別名だけのタグ（タグ別の「自分で付けたタグ」。2026-11-13）。</summary>
    public bool IsManual(string key, int count, bool hasAliases) =>
        count - Auto.GetValueOrDefault(key) - Ai.GetValueOrDefault(key) > 0 || (count == 0 && hasAliases);
}

/// <summary>
/// 作品を消すと一緒に消えて戻らない、手で付けた情報（2026-11-20 重複画面の段階①。ごみ箱から戻しても、戻したファイルは次の走査で新しい作品になる）。
/// 名前から読み取った情報・自動タグ・AI のタグの記録は、走査や AI でもう一度作れるので入れない。
/// お気に入りは仕様書の表にはないが、作品と一緒に消えて戻らないので入れる。
/// </summary>
[Flags]
public enum ManualWorkInfo
{
    None = 0,

    /// <summary>手で付けたタグ（自動タグ・AI が足したタグは除く）。</summary>
    Tags = 1,

    /// <summary>手で直した項目（題名・年齢区分など。field_locks）。</summary>
    EditedFields = 2,

    /// <summary>続きから（ページ・再生位置・最後に開いた日時）。</summary>
    Progress = 4,

    /// <summary>マンガのしおり。</summary>
    Bookmarks = 8,

    /// <summary>ゲームを遊んだ時間。</summary>
    PlayTime = 16,

    /// <summary>再生の別版の選択。</summary>
    PlaySettings = 32,

    /// <summary>ゲームの起動の設定。</summary>
    GameSettings = 64,

    /// <summary>お気に入り。</summary>
    Favorite = 128,
}

/// <summary>ファイルが入っている作品（作品のファイルの数・手で付けた情報。2026-11-20 重複画面の段階①）。</summary>
public sealed record LinkedWork(string Id, string Title, int FileCount, ManualWorkInfo Manual);

/// <summary>登録の中のファイル（ルート＋相対パス）と、それが入っている作品（2026-11-20 重複画面の段階①）。</summary>
public sealed record FileWorkLink(string RootId, string RelativePath, string WorkId);
