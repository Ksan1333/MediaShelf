namespace MediaShelf.Data;

/// <summary>DB を移している間の段階（<see cref="CatalogDatabase.Migrate"/>。2026-11-22）。</summary>
public enum MigrationStage
{
    /// <summary>ほかの MediaShelf が同じ DB を移し終えるのを待っている。</summary>
    Waiting,

    /// <summary>移す前の DB の複製を取っている（Done / Total はバイト。Total が 0 なら複製を取る準備）。ここまでは中止できる。</summary>
    BackingUp,

    /// <summary>複製を取り終え、スキーマを移している（Done / Total は移す段の数）。ここからは中止できない。</summary>
    Upgrading,
}

/// <summary>
/// DB を移している間の進み具合。既にある DB の版を上げるときと、ほかの MediaShelf を待つときだけ知らせる
/// （新しい DB を作るときは知らせない）。
/// </summary>
public sealed record MigrationProgress(MigrationStage Stage, long Done = 0, long Total = 0)
{
    /// <summary>上げる前の版（待っている間は 0）。</summary>
    public int FromVersion { get; init; }

    /// <summary>上げたあとの版。</summary>
    public int ToVersion { get; init; }

    /// <summary>複製の置き場（複製を取っている間）。</summary>
    public string? BackupDirectory { get; init; }
}
