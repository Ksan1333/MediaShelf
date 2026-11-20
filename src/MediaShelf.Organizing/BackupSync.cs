using System.IO;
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
        BackupFileIds? fileIds = null)
    {
        var counter = new ScanCounter(progress);
        // 2026-11-20 段階④: ファイル ID はバックアップ元だけ読む（バックアップ元で名前を変えた・移したものを見つけるため）。使えないドライブでは読まない
        var serial = fileIds?.Reader.VolumeSerial(sourceFolder);
        var reader = serial is null ? null : fileIds!.Reader;
        var history = serial is not null && fileIds!.History is { } previous && previous.VolumeSerial == serial ? previous : null;
        ScannedSide source, backup;
        if (readBothAtOnce)
        {
            var reading = Task.Run(() => Scan(backupFolder, true, counter, cancellationToken));
            try
            {
                source = Scan(sourceFolder, false, counter, cancellationToken, reader);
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
            source = Scan(sourceFolder, false, counter, cancellationToken, reader);
            backup = Scan(backupFolder, true, counter, cancellationToken);
        }
        return new BackupPlanner(sourceFolder, backupFolder, source, backup, sameFiles, cancellationToken) { History = history, SourceSerial = serial }.Run();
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
    /// </summary>
    internal static ScannedSide Scan(string root, bool collectPartials, ScanCounter counter, CancellationToken cancellationToken, IFileIdReader? fileIds = null)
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
        || IsPartial(entry);

    internal static string Join(string relative, string name) => relative.Length == 0 ? name : relative + "\\" + name;

    /// <summary>相対パスの親（いちばん上なら ""）。</summary>
    internal static string ParentOf(string relative) => relative.LastIndexOf('\\') is var cut and >= 0 ? relative[..cut] : "";

    /// <summary>relative が folder の中か（folder 自身は含めない）。</summary>
    public static bool IsInside(string relative, string folder) =>
        folder.Length == 0
            ? relative.Length > 0
            : relative.Length > folder.Length && relative[folder.Length] == '\\' && relative.StartsWith(folder, StringComparison.OrdinalIgnoreCase);

    private static string Combine(string folder, string relative) => relative.Length == 0 ? folder : Path.Combine(folder, relative);
}
