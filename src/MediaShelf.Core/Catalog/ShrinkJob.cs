namespace MediaShelf.Core.Catalog;

public enum ShrinkState
{
    /// <summary>変換して、元を「変換前」に残している。</summary>
    Kept,

    /// <summary>元に戻した。</summary>
    Restored,

    /// <summary>元を完全に消した。</summary>
    Deleted,

    /// <summary>変換できない・しても小さくならない（候補に出さない）。</summary>
    Refused,
}

/// <summary>容量を減らす変換 1 件。場所はどれもボリュームからの相対パス。</summary>
public sealed record ShrinkJob(string Id, string? WorkId, string VolumeId, string SourcePath, string KeptPath, string MadePath, string Kind,
    long SizeBefore, long SizeAfter, DateTime MadeAtUtc, ShrinkState State, string? Detail = null);
