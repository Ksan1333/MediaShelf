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

    /// <summary>項目の最初の値（作者など）。</summary>
    public string? FirstFact(string field) => Facts.FirstOrDefault(f => f.Field == field)?.Value;
}

public sealed record ScanSummary(string RootId, int Works, int Added, int Missing, int Issues);
