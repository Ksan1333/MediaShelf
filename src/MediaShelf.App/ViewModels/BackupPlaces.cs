using MediaShelf.Core.Catalog;

namespace MediaShelf.App.ViewModels;

/// <summary>1 つの組を、「3-2-1」（コピー 3 つ・ディスク 2 台・1 つは別の場所）の目で見たもの。</summary>
/// <param name="Source">バックアップ元（同じ元の組は同じ文字）。</param>
/// <param name="SourceDisk">バックアップ元の物理ディスク（分からなければボリューム）。</param>
/// <param name="CopiedAtUtc">最後にそろえた時。まだ写していなければ null。</param>
public sealed record BackupCopy(string Source, string Name, string SourceDisk, string TargetDisk, bool IsAway, DateTime? CopiedAtUtc);

/// <summary>バックアップ元 1 つの札。</summary>
/// <param name="Copies">元を含むコピーの数。</param>
/// <param name="AwayDays">別の場所のコピーが何日前のままか（なければ null）。</param>
public sealed record BackupPlaceCard(string Name, int Copies, int Disks, int Away, int? AwayDays, int Limit)
{
    public bool HasCopies => Copies >= 3;

    public bool HasDisks => Disks >= 2;

    public bool IsOld => AwayDays > Limit;

    public bool HasAway => Away > 0 && !IsOld;

    public string CopiesText => $"コピー {Copies}（元を含む）";

    public string DisksText => $"ディスク {Disks} 台";

    public string AwayText => Away == 0 ? "別の場所 なし" : $"別の場所 {Away}・{DaysText(AwayDays ?? 0)}";

    public string Note =>
        IsOld ? $"別の場所のコピーが {AwayDays:N0} 日前のままです。持ち帰ってつなぐと、そろえるかを、左の一覧の下の「知らせ」で聞きます。"
        : Away == 0 ? "コピーを 1 つ、別の場所（実家・職場など）に置くと、火事や盗難でもなくなりません。持ち出す組の「…」の「置き場所」で決めます。"
        : !HasCopies ? "別のディスクにもう 1 つ写すと、どれか 1 つが壊れても 2 つ残ります。"
        : "3 つのコピーがあり、1 つは別の場所にあります。";

    internal static string DaysText(int days) => days == 0 ? "今日そろえた" : $"{days:N0} 日前のまま";
}

public static class BackupPlaces
{
    /// <summary>別の場所のコピーを古いと知らせるまでの日数の初めの値。</summary>
    public const int DefaultLimit = 30;

    /// <summary>バックアップ元ごとに数える。まだ写していない組は数えない。</summary>
    public static IReadOnlyList<BackupPlaceCard> Count(IEnumerable<BackupCopy> copies, DateTime nowUtc, int limit) =>
    [
        .. copies.GroupBy(c => c.Source, StringComparer.OrdinalIgnoreCase).Select(g =>
        {
            var made = g.Where(c => c.CopiedAtUtc is not null).ToList();
            return new BackupPlaceCard(g.First().Name, made.Count + 1, made.Select(c => c.TargetDisk).Append(g.First().SourceDisk).Distinct(StringComparer.OrdinalIgnoreCase).Count(),
                made.Count(c => c.IsAway), AwayDays(made, nowUtc), limit);
        }),
    ];

    /// <summary>別の場所のコピーのうち、新しいほうが何日前のものか。</summary>
    private static int? AwayDays(IEnumerable<BackupCopy> copies, DateTime nowUtc) =>
        copies.Where(c => c.IsAway).Max(c => c.CopiedAtUtc) is { } at ? Math.Max(0, (int)(nowUtc - at).TotalDays) : null;

    /// <summary>そろえた時（中止した回は、そろっていない）。</summary>
    public static DateTime? CopiedAt(BackupRun? run) => run is { State: not BackupRun.Cancelled } ? run.AtUtc : null;

    /// <summary>バックアップ元ごとの、別の場所の新しいコピーのうち、いちばん古いもの（ホームのカード用。別の場所の組がなければ null）。</summary>
    public static DateTime? OldestAway(IEnumerable<MirrorPair> pairs, IReadOnlyDictionary<string, BackupRun> runs) =>
        pairs.Where(p => p.IsAway).GroupBy(p => (p.SourceVolumeId, p.SourcePath.ToUpperInvariant()))
            .Select(g => g.Max(p => CopiedAt(runs.GetValueOrDefault(p.Id)))).Where(at => at is not null).Min();
}
