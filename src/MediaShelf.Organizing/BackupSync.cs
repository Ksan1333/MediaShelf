using MediaShelf.Core.Catalog;
using MediaShelf.Core.Platform;

namespace MediaShelf.Organizing;

/// <summary>
/// バックアップ先に写すファイル（バックアップ元のフォルダーからの相対パス）。2026-11-20 段階③から 1 件ずつ（足りないフォルダーの中のファイルも 1 件ずつ入る）。
/// 確認の画面のまとめ（<see cref="BackupSyncPlan.CopyGroups"/>）では、IsDirectory のものが足りないフォルダーごとの数と大きさ。
/// </summary>
public sealed record BackupSyncCopy(string Path, bool IsDirectory, int Files, long Bytes);

/// <summary>
/// バックアップ先にだけ残るもの（元では消した・移したもの。行う最後にごみ箱フォルダーへ移す）。Path はバックアップ先のフォルダーからの相対パス
/// （フォルダーごと移したあとの場所）。フォルダーは、バックアップ元にないいちばん上のフォルダーで、Files・Bytes は中に残るファイルの数と大きさ。
/// </summary>
public sealed record BackupSyncExtra(string Path, bool IsDirectory, int Files, long Bytes = 0);

/// <summary>
/// バックアップ先の中で移すもの（コピーし直さない。同じドライブの中の名前の付け替え）。From はバックアップ先の今の相対パス（前にフォルダーごと移すものがあれば、
/// 移したあとの場所）、To はバックアップ元と同じ相対パス。CaseOnly は大文字小文字だけの違い（名前をそろえるだけ。中身は名前どおりに比べ続ける）。
/// ファイルは Files 1・Bytes が大きさ、フォルダー（規則 3）は Files・Bytes が中で同じだったファイルの数と大きさ（コピーせずに済む分）。
/// </summary>
public sealed record BackupSyncRename(string From, string To, bool IsDirectory, int Files, long Bytes, bool CaseOnly = false)
{
    /// <summary>
    /// どの規則で決めたか（2026-11-20 段階③）。2: 前回のファイル ID、3: フォルダーの中身の半分以上が同じ、4: 名前・大きさ・日時が 1 対 1、
    /// 5: 大きさ・日時・拡張子が 1 対 1 で先頭・中ほど・末尾も同じ、6: 候補が 2 つ以上あり名前がいちばん近いもの。大文字小文字だけの違いは 0。
    /// </summary>
    public int Rule { get; init; }

    /// <summary>規則 6 で比べた候補の数。</summary>
    public int Candidates { get; init; }

    /// <summary>ファイルのとき、移す直前に確かめる置き場のファイルの更新日時（大きさは Bytes）。</summary>
    public DateTime WrittenUtc { get; init; }

    /// <summary>
    /// 別の組のバックアップ先から移すときの、そのバックアップ先のフォルダー（2026-11-20 段階⑤。「すべてバックアップ」でバックアップ先のドライブが同じ組を
    /// まとめて比べたとき。From はそのフォルダーからの相対パス）。null ならこの組の中で移す。
    /// </summary>
    public string? FromFolder { get; init; }
}

/// <summary>バックアップ先をバックアップ元と同じにする計画。Different は同じ場所にあるものの中身が違う（置き換える）ファイル。</summary>
public sealed record BackupSyncPlan(
    IReadOnlyList<BackupSyncCopy> Copies,
    IReadOnlyList<BackupSyncExtra> Extras,
    IReadOnlyList<string> Different,
    int SameFiles,
    IReadOnlyList<string> Unreadable,
    IReadOnlyList<BackupSyncRename>? Renames = null)
{
    /// <summary>
    /// バックアップ先の中で移すもの（行う順: 大文字小文字をそろえる → フォルダーごと移す → ファイルを移す）。コピーし直さない。
    /// </summary>
    public IReadOnlyList<BackupSyncRename> Renames { get; init; } = Renames ?? [];

    /// <summary>
    /// バックアップ先で見つけた途中のコピー（*.mediashelf-partial。バックアップ先のフォルダーからの相対パス）。比べる対象にはしない。
    /// 前の実行が止まった（中止・強制終了）ときに残るもので、残っていると同じ名前のコピーが毎回失敗するので、行う前に片付ける。
    /// </summary>
    public IReadOnlyList<string> Partials { get; init; } = [];

    /// <summary>バックアップ先に作るフォルダー（フォルダーごと移したあとも足りないもの。空のフォルダーも。親が先）。</summary>
    public IReadOnlyList<string> Folders { get; init; } = [];

    /// <summary>
    /// 移す先・作るフォルダーの場所にある、置き場のもの（バックアップ先の相対パス）。行うときは、ここにあるものだけを先にごみ箱フォルダーへずらしてよい
    /// （A と B の入れ替えなど。ずらしたものを、あとで別の場所へ移すこともある）。
    /// </summary>
    public IReadOnlyList<string> Occupants { get; init; } = [];

    /// <summary>置き換えるもの（Different）のバックアップ元の大きさの合計。</summary>
    public long DifferentBytes { get; init; }

    /// <summary>
    /// ファイル ID を使えたときの、バックアップ元のボリュームのシリアル番号（2026-11-20 段階④）。null ならファイル ID を使っていない（NTFS でないなど）。
    /// </summary>
    public uint? SourceSerial { get; init; }

    /// <summary>
    /// 行ったあとで記録するバックアップ元のファイル（相対パス・大きさ・更新日時・ファイル ID。段階④）。SourceSerial があるときだけ入る。
    /// できなかったもの・行わなかったものを除いて、次に比べるときの規則 2 に使う。
    /// </summary>
    public IReadOnlyList<MirrorFileRecord> SourceFiles { get; init; } = [];

    /// <summary>移すもの（大文字小文字だけの違いを除く）の数。</summary>
    public int MoveCount => Renames.Count(r => !r.CaseOnly);

    /// <summary>移すものの中のファイルの数（大文字小文字だけの違いは数えない）。</summary>
    public int RenameFiles => Renames.Where(r => !r.CaseOnly).Sum(r => r.Files);

    /// <summary>移すのでコピーせずに済む大きさ（2026-11-20 段階③。確認の画面に出す）。</summary>
    public long SavedBytes => Renames.Where(r => !r.CaseOnly).Sum(r => r.Bytes);

    public long CopyBytes => Copies.Sum(c => c.Bytes);

    public int CopyFiles => Copies.Sum(c => c.Files);

    public int ExtraFiles => Extras.Sum(e => e.Files);

    public long ExtraBytes => Extras.Sum(e => e.Bytes);

    public bool IsInSync => Copies.Count == 0 && Extras.Count == 0 && Renames.Count == 0 && Folders.Count == 0;

    /// <summary>
    /// 確認の画面に出す写すもののまとめ: 作るフォルダーの中のものは、いちばん上の作るフォルダーごとに 1 行（IsDirectory。中の数と大きさ）、ほかは 1 件ずつ。
    /// </summary>
    public IReadOnlyList<BackupSyncCopy> CopyGroups()
    {
        var created = Folders.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var groups = Folders.Where(f => !created.Contains(BackupSync.ParentOf(f)))
            .ToDictionary(f => f, _ => (Files: 0, Bytes: 0L), StringComparer.OrdinalIgnoreCase);
        var result = new List<BackupSyncCopy>();
        foreach (var copy in Copies)
        {
            string? top = null;
            for (var folder = BackupSync.ParentOf(copy.Path); folder.Length > 0; folder = BackupSync.ParentOf(folder))
                if (created.Contains(folder))
                    top = folder;
            if (top is null || !groups.TryGetValue(top, out var group))
                result.Add(copy);
            else
                groups[top] = (group.Files + copy.Files, group.Bytes + copy.Bytes);
        }
        result.AddRange(groups.Select(g => new BackupSyncCopy(g.Key, true, g.Value.Files, g.Value.Bytes)));
        result.Sort((a, b) => StringComparer.OrdinalIgnoreCase.Compare(a.Path, b.Path));
        return result;
    }
}

/// <summary>比べている間の進み具合: 読んだフォルダーの数とファイルの数（バックアップ元とバックアップ先の合計）。</summary>
public readonly record struct BackupScanProgress(int Folders, int Files);

/// <summary>
/// 比べるときにファイル ID を使う（2026-11-20 完全バックアップの改善の段階④）。Reader でバックアップ元のファイル ID を読み、History（前回の記録）と
/// 突き合わせる。History は、記録したときとバックアップ元のボリュームのシリアル番号が同じときだけ使う。
/// </summary>
public sealed record BackupFileIds(IFileIdReader Reader, MirrorFileHistory? History);

/// <summary>比べるときに読んだ 1 つのファイル（組のフォルダーからの相対パス・大きさ・更新日時。FileId は分かればファイル ID、分からなければ 0）。</summary>
internal readonly record struct ScannedFile(string Path, long Length, DateTime WrittenUtc, long FileId = 0)
{
    public string Name => System.IO.Path.GetFileName(Path);
}

/// <summary>片側（バックアップ元かバックアップ先）を読んだ結果。キーはどれも相対パス（大文字小文字は区別しない）。</summary>
internal sealed class ScannedSide
{
    public Dictionary<string, ScannedFile> Files { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>フォルダー（キー → 実際の大文字小文字の相対パス）。組のフォルダー自身は入れない。</summary>
    public Dictionary<string, string> Folders { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>読めなかったフォルダー（"" は組のフォルダー自身）。</summary>
    public List<string> Unreadable { get; } = [];

    /// <summary>途中のコピー（バックアップ先だけ集める）。</summary>
    public List<string> Partials { get; } = [];

    /// <summary>除外の型に当たるものを中に持つフォルダー（2026-11-20 段階⑤。組のフォルダー自身は入れない）。バックアップ先では、フォルダーごとごみ箱フォルダーへ移さない。</summary>
    public HashSet<string> HasExcluded { get; } = new(StringComparer.OrdinalIgnoreCase);
}

/// <summary>まとめて比べる 1 つの組（2026-11-20 完全バックアップの改善の段階⑤）。</summary>
public sealed record BackupGroupMember(string SourceFolder, string BackupFolder)
{
    /// <summary>両側を同時に読む（バックアップ元とバックアップ先が別のドライブのとき速い）。</summary>
    public bool ReadBothAtOnce { get; init; }

    /// <summary>ファイル ID と前回の記録（段階④。null なら使わない）。</summary>
    public BackupFileIds? FileIds { get; init; }

    /// <summary>除外の型（段階⑤）。</summary>
    public BackupExclusions Exclusions { get; init; } = BackupExclusions.None;
}

/// <summary>
/// まとめて比べた結果（2026-11-20 段階⑤）。Plans[i] と Refusals[i] は Members[i] の計画か、行わない理由（どちらか一方）。Plans[i] は組の中の相対パスで、
/// 別の組のバックアップ先から移すものは <see cref="BackupSyncRename.FromFolder"/> を持つ（確認の画面と記録に使う）。行うときは Combined を使う
/// （組が 2 つ以上なら、組の番号のフォルダー（<see cref="PrefixOf"/>）を頭に付けた相対パス。組をまたいで移すものも 1 つの計画になる）。
/// </summary>
public sealed record BackupGroupPlan(IReadOnlyList<BackupGroupMember> Members, IReadOnlyList<BackupSyncPlan?> Plans, IReadOnlyList<string?> Refusals,
    BackupSyncPlan? Combined)
{
    /// <summary>Combined の相対パスの頭に付けた、組の番号のフォルダー（組が 1 つなら ""）。</summary>
    public string PrefixOf(int index) => BackupSync.PrefixOf(Members.Count, index);
}

/// <summary>バックアップ元のフォルダーとバックアップ先を比べる（ファイルは変えない。走査と同じく UI スレッドの外で呼ぶ）。</summary>
public static class BackupSync
{
    /// <summary>
    /// バックアップ先のフォルダーのいちばん上に置く、MediaShelf のごみ箱フォルダー（2026-11-20 完全バックアップの改善の段階①）。
    /// バックアップ元にないもの・置き換えた古い方を、Windows のごみ箱の代わりにここへ移す（同じドライブの中の名前の付け替え）。どちら側でも比べない。
    /// </summary>
    public const string TrashFolderName = ".mediashelf-trash";

    /// <summary>規則 5 で読み比べる、先頭・中ほど・末尾のそれぞれの大きさ（2026-11-20 段階③）。</summary>
    public const int SampleBytes = 64 * 1024;

    /// <summary>更新日時の差をこの秒数までは同じとみなす（FAT・exFAT は 2 秒単位）。</summary>
    internal static readonly TimeSpan TimeTolerance = TimeSpan.FromSeconds(2);

    /// <summary>大きさと更新日時で同じと見てよいか（中身は読まない。中身まで確かめるのは ContentVerifier）。</summary>
    public static bool LooksSame((long Length, DateTime WrittenUtc) a, (long Length, DateTime WrittenUtc) b) =>
        a.Length == b.Length && (a.WrittenUtc - b.WrittenUtc).Duration() <= TimeTolerance;

    /// <summary>
    /// 比べる（2026-11-20 完全バックアップの改善の段階③で「両側の全ファイルの一覧を作る → 分ける → 突き合わせる」に作り直した）。
    /// 同じ場所の大きさ・更新日時が同じものは「同じ」（規則 1）。足りないもの・中身が違うものは、バックアップ先にだけあるもの（置き場）と突き合わせ、
    /// 同じ中身が置き場にあれば移す（規則 3〜6。<see cref="BackupPlanner"/>）。どれにも当たらなければ 1 ファイルずつ写す（規則 7）。
    /// sameFiles を渡すと、同じと見たファイル（相対パスと大きさ）をそこへ足す（中身の照合で読む分）。
    /// システムのファイル・フォルダー（ごみ箱・desktop.ini など）、リンク（ジャンクション）、途中のコピー（.mediashelf-partial）はどちら側も扱わない。
    /// いちばん上のごみ箱フォルダー（.mediashelf-trash）も比べない。バックアップ先で見つけた途中のコピーは Partials に入れる（片付けるため）。
    /// 読めないフォルダーの中は、どちら側も扱わない（バックアップ先の側を消さない）。
    /// progress には、読んだフォルダーの数とファイルの数を渡す。readBothAtOnce なら両側を同時に読む（別のドライブのとき速い）。
    /// </summary>
    public static BackupSyncPlan Plan(string sourceFolder, string backupFolder, CancellationToken cancellationToken = default,
        ICollection<(string Path, long Bytes)>? sameFiles = null, IProgress<BackupScanProgress>? progress = null, bool readBothAtOnce = false,
        BackupFileIds? fileIds = null, BackupExclusions? exclusions = null)
    {
        var member = new BackupGroupMember(sourceFolder, backupFolder)
        {
            ReadBothAtOnce = readBothAtOnce,
            FileIds = fileIds,
            Exclusions = exclusions ?? BackupExclusions.None,
        };
        var scan = ScanMember(member, new ScanCounter(progress), cancellationToken);
        var plan = new BackupPlanner(p => Combine(sourceFolder, p), p => Combine(backupFolder, p), scan.Source, scan.Backup, sameFiles, cancellationToken)
        {
            Records = scan.Records,
            SerialOf = _ => scan.Serial,
        }.Run();
        return plan with { SourceSerial = scan.Serial, SourceFiles = scan.Serial is null ? [] : plan.SourceFiles };
    }

    /// <summary>組が count 個のとき、まとめた計画で組 index の相対パスの頭に付けるフォルダー（組が 1 つなら付けない）。</summary>
    public static string PrefixOf(int count, int index) => count > 1 ? index.ToString(System.Globalization.CultureInfo.InvariantCulture) : "";

    /// <summary>行わない理由: バックアップ元のフォルダーが読めない。</summary>
    public const string SourceUnreadableReason = "バックアップ元のフォルダーが読めません";

    /// <summary>行わない理由: バックアップ元が空なのに、バックアップ先のものをごみ箱フォルダーへ移すことになる（つなぎ忘れ・中身を移した直後など）。</summary>
    public const string SourceEmptyReason = "バックアップ元のフォルダーが空です（バックアップ先を消しすぎないよう行いません）";

    /// <summary>
    /// まとめて比べる（2026-11-20 完全バックアップの改善の段階⑤。「すべてバックアップ」で、バックアップ先のドライブが同じ組）。組ごとに両側を読み、
    /// 組の番号のフォルダーを頭に付けて 1 つの一覧にしてから突き合わせるので、置き場（バックアップ先にだけあるもの）を組の間で共有する
    /// （ある組のバックアップ元から別の組のバックアップ元へ移したものも、コピーせずにバックアップ先の中で移す。フォルダーごとでも）。
    /// バックアップ元のフォルダーが読めない組と、バックアップ元が空なのにバックアップ先のものをごみ箱フォルダーへ移すことになる組は行わない
    /// （その組を外して突き合わせ直す。外した組のバックアップ先のものは、ほかの組へ移さない）。組が 1 つなら、相対パスに何も付けない。
    /// </summary>
    public static BackupGroupPlan PlanGroup(IReadOnlyList<BackupGroupMember> members, CancellationToken cancellationToken = default,
        IProgress<BackupScanProgress>? progress = null)
    {
        var counter = new ScanCounter(progress);
        var scans = members.Select(m => ScanMember(m, counter, cancellationToken)).ToList();
        var refusals = new string?[members.Count];
        for (var i = 0; i < members.Count; i++)
        {
            if (scans[i].Source.Unreadable.Contains(""))
                refusals[i] = SourceUnreadableReason;
        }
        while (true)
        {
            var included = Enumerable.Range(0, members.Count).Where(i => refusals[i] is null).ToList();
            if (included.Count == 0)
                return new BackupGroupPlan(members, new BackupSyncPlan?[members.Count], refusals, null);
            string Prefix(int i) => PrefixOf(members.Count, i);
            int MemberOf(string path) => members.Count == 1 ? 0
                : int.Parse(path.IndexOf('\\') is var cut and >= 0 ? path[..cut] : path, System.Globalization.CultureInfo.InvariantCulture);
            string Local(string path) => members.Count == 1 ? path : path.IndexOf('\\') is var cut and >= 0 ? path[(cut + 1)..] : "";
            var source = Merge(included.Select(i => (Prefix(i), scans[i].Source)));
            var backup = Merge(included.Select(i => (Prefix(i), scans[i].Backup)));
            var same = new List<(string Path, long Bytes)>();
            var combined = new BackupPlanner(p => Combine(members[MemberOf(p)].SourceFolder, Local(p)), p => Combine(members[MemberOf(p)].BackupFolder, Local(p)),
                source, backup, same, cancellationToken)
            {
                Records = [.. included.SelectMany(i => scans[i].Records.Select(r => (r.Serial, r.Record with { Path = Prefixed(Prefix(i), r.Record.Path) })))],
                SerialOf = p => scans[MemberOf(p)].Serial,
            }.Run();

            var plans = new BackupSyncPlan?[members.Count];
            foreach (var i in included)
            {
                var serial = scans[i].Serial;
                if (members.Count == 1)
                {
                    plans[i] = combined with { SourceSerial = serial, SourceFiles = serial is null ? [] : combined.SourceFiles };
                    continue;
                }
                bool Mine(string path) => MemberOf(path) == i;
                var renames = combined.Renames.Where(r => Mine(r.To)).Select(r => new BackupSyncRename(Local(r.From), Local(r.To), r.IsDirectory, r.Files, r.Bytes, r.CaseOnly)
                {
                    Rule = r.Rule,
                    Candidates = r.Candidates,
                    WrittenUtc = r.WrittenUtc,
                    FromFolder = Mine(r.From) ? null : members[MemberOf(r.From)].BackupFolder,
                }).ToList();
                var different = combined.Different.Where(Mine).Select(Local).ToList();
                plans[i] = new BackupSyncPlan(
                    [.. combined.Copies.Where(c => Mine(c.Path)).Select(c => c with { Path = Local(c.Path) })],
                    [.. combined.Extras.Where(e => Mine(e.Path)).Select(e => e with { Path = Local(e.Path) })],
                    different,
                    same.Count(s => Mine(s.Path)),
                    [.. scans[i].Source.Unreadable.Select(p => p.Length == 0 ? "（バックアップ元のフォルダー）" : p), .. scans[i].Backup.Unreadable.Select(p => "バックアップ先\\" + p)],
                    renames)
                {
                    Partials = [.. combined.Partials.Where(Mine).Select(Local)],
                    Folders = [.. combined.Folders.Where(Mine).Select(Local)],
                    Occupants = [.. combined.Occupants.Where(Mine).Select(Local)],
                    DifferentBytes = different.Sum(d => scans[i].Source.Files.TryGetValue(d, out var file) ? file.Length : 0),
                    SourceSerial = serial,
                    SourceFiles = serial is null ? [] : [.. combined.SourceFiles.Where(f => Mine(f.Path)).Select(f => f with { Path = Local(f.Path) })],
                };
            }
            // バックアップ元が空なのに、バックアップ先のものをごみ箱フォルダーへ移すことになる組は行わない（ほかの組へ移すだけなら消えないので行う）
            var empty = included.Where(i => plans[i] is { Copies.Count: 0, Different.Count: 0, SameFiles: 0, MoveCount: 0, Extras.Count: > 0 }).ToList();
            if (empty.Count == 0)
                return new BackupGroupPlan(members, plans, refusals, combined);
            foreach (var i in empty)
                refusals[i] = SourceEmptyReason;
        }
    }

    /// <summary>1 つの組の両側を読んだ結果と、ファイル ID を使えたときのボリュームのシリアル番号・使える前回の記録。</summary>
    private sealed record MemberScan(ScannedSide Source, ScannedSide Backup, uint? Serial, IReadOnlyList<(uint Serial, MirrorFileRecord Record)> Records);

    private static MemberScan ScanMember(BackupGroupMember member, ScanCounter counter, CancellationToken cancellationToken)
    {
        // 2026-11-20 段階④: ファイル ID はバックアップ元だけ読む（バックアップ元で名前を変えた・移したものを見つけるため）。使えないドライブでは読まない
        var serial = member.FileIds?.Reader.VolumeSerial(member.SourceFolder);
        var reader = serial is null ? null : member.FileIds!.Reader;
        var history = serial is not null && member.FileIds!.History is { } previous && previous.VolumeSerial == serial ? previous : null;
        var exclusions = member.Exclusions.IsEmpty ? null : member.Exclusions;
        ScannedSide source, backup;
        if (member.ReadBothAtOnce)
        {
            var reading = Task.Run(() => Scan(member.BackupFolder, true, counter, cancellationToken, null, exclusions));
            try
            {
                source = Scan(member.SourceFolder, false, counter, cancellationToken, reader, exclusions);
            }
            catch
            {
                // 片側が止まったら、もう片側も止まるまで待つ（裏で読み続けない）
                try
                {
                    reading.GetAwaiter().GetResult();
                }
                catch (Exception ex) when (ex is OperationCanceledException or IOException or UnauthorizedAccessException)
                {
                }
                throw;
            }
            backup = reading.GetAwaiter().GetResult();
        }
        else
        {
            source = Scan(member.SourceFolder, false, counter, cancellationToken, reader, exclusions);
            backup = Scan(member.BackupFolder, true, counter, cancellationToken, null, exclusions);
        }
        IReadOnlyList<(uint, MirrorFileRecord)> records = history is null ? []
            : [.. history.Files.Where(r => exclusions is null || !exclusions.Excludes(r.Path)).Select(r => (history.VolumeSerial, r))];
        return new MemberScan(source, backup, serial, records);
    }

    /// <summary>組ごとに読んだ片側を、組の番号のフォルダーを頭に付けて 1 つにする（番号のフォルダーは両側にあることにする）。頭が "" なら付けない。</summary>
    private static ScannedSide Merge(IEnumerable<(string Prefix, ScannedSide Side)> parts)
    {
        var merged = new ScannedSide();
        foreach (var (prefix, side) in parts)
        {
            if (prefix.Length > 0)
                merged.Folders[prefix] = prefix;
            foreach (var file in side.Files.Values)
            {
                var path = Prefixed(prefix, file.Path);
                merged.Files[path] = file with { Path = path };
            }
            foreach (var (key, actual) in side.Folders)
                merged.Folders[Prefixed(prefix, key)] = Prefixed(prefix, actual);
            merged.Unreadable.AddRange(side.Unreadable.Select(p => Prefixed(prefix, p)));
            merged.Partials.AddRange(side.Partials.Select(p => Prefixed(prefix, p)));
            foreach (var folder in side.HasExcluded)
                merged.HasExcluded.Add(Prefixed(prefix, folder));
        }
        return merged;
    }

    /// <summary>読んだフォルダーとファイルを数えて、進み具合に渡す（両側を同時に読むときも、数が減って見えないように 1 つずつ）。</summary>
    internal sealed class ScanCounter(IProgress<BackupScanProgress>? progress)
    {
        private readonly Lock _gate = new();
        private int _folders;
        private int _files;

        public void Read(int files)
        {
            lock (_gate)
            {
                _folders++;
                _files += files;
                progress?.Report(new BackupScanProgress(_folders, _files));
            }
        }
    }

    /// <summary>
    /// 片側の全ファイル・フォルダーを読む。扱わないもの（システムのもの・リンク・途中のコピー、いちばん上のごみ箱フォルダー）は入れない。
    /// collectPartials なら途中のコピーを Partials に集める（その中は読まない）。読めないフォルダーは Unreadable に入れて、その中は読まない。
    /// fileIds を渡すと、フォルダーごとにファイル ID もまとめて読む（読めなければそのフォルダーのファイルは 0）。
    /// exclusions に当たるもの（2026-11-20 段階⑤）は入れず、フォルダーなら中も読まない。それを中に持つフォルダーは HasExcluded に入れる。
    /// </summary>
    internal static ScannedSide Scan(string root, bool collectPartials, ScanCounter counter, CancellationToken cancellationToken, IFileIdReader? fileIds = null,
        BackupExclusions? exclusions = null)
    {
        var side = new ScannedSide();
        var stack = new Stack<string>([""]);
        while (stack.TryPop(out var relative))
        {
            cancellationToken.ThrowIfCancellationRequested();
            List<FileSystemInfo> entries;
            try
            {
                entries = [.. new DirectoryInfo(Combine(root, relative)).EnumerateFileSystemInfos()];
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                side.Unreadable.Add(relative);
                continue;
            }
            var files = 0;
            var ids = fileIds is null || !entries.Any(e => e is FileInfo) ? null : fileIds.ReadFolder(Combine(root, relative));
            foreach (var entry in entries)
            {
                if (entry is FileInfo)
                    files++;
                if (relative.Length == 0 && string.Equals(entry.Name, TrashFolderName, StringComparison.OrdinalIgnoreCase))
                    continue; // ごみ箱フォルダーはバックアップ先の中の MediaShelf の置き場なので、どちら側も比べない
                var path = Join(relative, entry.Name);
                if (IsIgnored(entry))
                {
                    if (collectPartials && IsPartial(entry) && !entry.Attributes.HasFlag(FileAttributes.ReparsePoint))
                        side.Partials.Add(path);
                    continue;
                }
                if (exclusions is not null && exclusions.Excludes(path))
                {
                    for (var up = relative; up.Length > 0 && side.HasExcluded.Add(up); up = ParentOf(up))
                    {
                    }
                    continue;
                }
                if (entry is DirectoryInfo)
                {
                    side.Folders[path] = path;
                    stack.Push(path);
                }
                else if (entry is FileInfo file)
                    side.Files[path] = new ScannedFile(path, file.Length, file.LastWriteTimeUtc, ids is not null && ids.TryGetValue(entry.Name, out var id) ? id : 0);
            }
            counter.Read(files);
        }
        side.Partials.Sort(StringComparer.OrdinalIgnoreCase);
        return side;
    }

    private static bool IsPartial(FileSystemInfo entry) => entry.Name.EndsWith(MoveExecutor.PartialSuffix, StringComparison.OrdinalIgnoreCase);

    private static bool IsIgnored(FileSystemInfo entry) =>
        entry.Attributes.HasFlag(FileAttributes.System)
        || entry.Attributes.HasFlag(FileAttributes.ReparsePoint)
        || Core.Platform.MemoBookFile.Is(entry.Name) // メモの控えは、ドライブごとのもの（写したファイルの分は、写すときに書く）
        || IsPartial(entry);

    internal static string Join(string relative, string name) => relative.Length == 0 ? name : relative + "\\" + name;

    /// <summary>まとめた計画の相対パス: 組の番号のフォルダー（"" なら付けない）＋組の中の相対パス（"" なら組のフォルダー自身）。</summary>
    public static string Prefixed(string prefix, string relative) => prefix.Length == 0 ? relative : relative.Length == 0 ? prefix : prefix + "\\" + relative;

    /// <summary>相対パスの親（いちばん上なら ""）。</summary>
    internal static string ParentOf(string relative) => relative.LastIndexOf('\\') is var cut and >= 0 ? relative[..cut] : "";

    /// <summary>relative が folder の中か（folder 自身は含めない）。</summary>
    public static bool IsInside(string relative, string folder) =>
        folder.Length == 0
            ? relative.Length > 0
            : relative.Length > folder.Length && relative[folder.Length] == '\\' && relative.StartsWith(folder, StringComparison.OrdinalIgnoreCase);

    private static string Combine(string folder, string relative) => relative.Length == 0 ? folder : Path.Combine(folder, relative);
}
