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
    public const int Version = 1;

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
public sealed record OpenedSource(int Id, long Length, PartitionTable Table, IReadOnlyList<OpenedPartition> Partitions);

/// <summary>パーティション 1 つ。Problem は、中を開けない理由（開ければ null）。</summary>
public sealed record OpenedPartition(int Number, long Offset, long Length, string Name, FileSystemKind FileSystem, string Label, string? Problem);

public sealed record PathArgs(int Id, int Partition, string Path);

public sealed record HashResult(long Size, string Sha256);

public sealed record DestinationArgs(string Source, string Folder);

/// <summary>書き出し先にできない理由（できれば null）。</summary>
public sealed record DestinationResult(string? Refused);

public sealed record IdArgs(long Id);
