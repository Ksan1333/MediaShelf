using System.Text.Json;
using System.Text.Json.Serialization;

namespace MediaShelf.Recovery;

/// <summary>
/// 本体と、管理者で動く <c>MediaShelf.Recovery.Helper</c> のやり取り（ADR 0023）。電文は <c>PipeFrames</c>（長さ＋JSON）。
/// はじめに本体が <c>{"protocol"}</c> を送り、Helper が <c>{"hello"}</c> を返す。
/// 頼む <c>{"id","cmd","args"}</c> → 答え <c>{"id","ok"}</c> か <c>{"id","err"}</c>。進み具合は <c>{"event":"progress","data":{"id","done","total"}}</c>。
/// </summary>
public static class HelperProtocol
{
    /// <summary>形を変えたら上げる（本体と Helper はいっしょに入るので、ふつうは合う）。</summary>
    public const int Version = 4;

    public static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        Converters = { new JsonStringEnumConverter() },
    };
}

public sealed record HelperHello(int Protocol, string Version);

/// <summary>物理ディスク 1 つ。IsSolidState が null なら、ディスクが答えない（USB のアダプターに多い）。</summary>
public sealed record PhysicalDisk(int Number, string Model, string Bus, long Size, int SectorSize, bool? IsSolidState, bool IsSystem, IReadOnlyList<string> Mounts);

public sealed record OpenArgs(string Source);

/// <summary>開いた読み出し元。Id は、あとの頼みで使う番号。</summary>
public sealed record OpenedSource(int Id, long Length, PartitionTable Table, IReadOnlyList<OpenedPartition> Partitions, int SectorSize = 512);

/// <summary>パーティション 1 つ。Problem は、中を開けない理由（開ければ null）。IsManagement は、Windows の管理用で利用者のファイルが入らない領域。</summary>
public sealed record OpenedPartition(int Number, long Offset, long Length, string Name, FileSystemKind FileSystem, string Label, string? Problem, bool IsManagement = false);

/// <summary>Reference（MFT の番号）があれば、パスをたどらずにそれを開く（Path は使わない）。</summary>
public sealed record PathArgs(int Id, int Partition, string Path, ulong? Reference = null);

/// <summary>どこから読むか。</summary>
public enum SalvageKind
{
    /// <summary>残っているファイル（Reference は MFT の番号）。</summary>
    Live,
    /// <summary>消したファイル（Reference は MFT の番号）。</summary>
    Deleted,
    /// <summary>空いている場所で見つけたもの（Reference は、空いている場所を続けて並べた中の始まり。Length が大きさ）。</summary>
    CarvedFree,
    /// <summary>全部の場所で見つけたもの（Reference は、パーティションかディスクの始まりからの場所。Length が大きさ）。</summary>
    CarvedAll,
}

/// <summary>MFT を From から少し調べる。</summary>
public sealed record ScanArgs(int Id, int Partition, long From);

/// <summary>From から少し、形で探す。All なら、空いている場所だけでなく全部。Partition が 0 なら、ディスク全体（All だけ）。</summary>
public sealed record CarveArgs(int Id, int Partition, bool All, long From);

/// <summary>ファイルの中身を、場所を指定して読む。Count は <see cref="MaxCount"/> まで。</summary>
public sealed record ReadArgs(int Id, int Partition, ulong Reference, long Offset, int Count, SalvageKind Kind = SalvageKind.Live, long Length = 0)
{
    public const int MaxCount = 1 << 20;
}

/// <summary>読めた中身。Size はファイル全体の大きさ、Bad はディスクが読めず 0 で埋めたバイト数。</summary>
public sealed record ReadResult(long Size, DateTime CreatedUtc, DateTime ModifiedUtc, byte[] Data, int Bad);

/// <summary>ディスクの生の中身を、場所を指定して読む（複製に使う）。Count は <see cref="ReadArgs.MaxCount"/> まで。</summary>
public sealed record RawArgs(int Id, long Offset, int Count);

/// <summary>Data が null なら、その中に読めないセクターがある。</summary>
public sealed record RawResult(byte[]? Data);

public sealed record HashResult(long Size, string Sha256);

public sealed record DestinationArgs(string Source, string Folder);

/// <summary>書き出し先にできない理由（できれば null）。</summary>
public sealed record DestinationResult(string? Refused);

public sealed record IdArgs(long Id);
