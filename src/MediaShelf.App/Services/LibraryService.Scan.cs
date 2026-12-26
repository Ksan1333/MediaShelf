using System.IO;
using System.Text.RegularExpressions;
using MediaShelf.Core.Catalog;
using MediaShelf.Core.Model;
using MediaShelf.Core.Platform;
using MediaShelf.Data;
using MediaShelf.Games;
using MediaShelf.Organizing;
using MediaShelf.Playback;
using MediaShelf.Reading;
using Microsoft.Data.Sqlite;
using MediaShelf.Scanning;
using MediaShelf.Scanning.Naming;

namespace MediaShelf.App.Services;

/// <summary>走査（読む範囲・ファイルを読む・結果を DB に反映する）と、DB が使用中のときのやり直し。</summary>
public sealed partial class LibraryService
{
    /// <summary>ルートを走査して DB に反映する。オフライン・見つからないルートは何もしない（作品は消さない）。</summary>
    public ScanSummary? ScanRoot(RootStatus root, IProgress<int>? progress = null, CancellationToken cancellationToken = default)
    {
        if (root.State != RootState.Online || root.CurrentPath is null)
            return null;

        // 2026-11-08 ユーザー指摘「名前を変更したときにすぐ反映されない。再走査しろと言われる」: 読み終えてから DB に書くまでの間に名前を変える・移す・消すと、
        // 古い一覧を書き戻して古い名前の作品が戻っていた。その間にファイルを変えたら読み直す。何度も重なったら、最後は読む間も変更を待ってもらう
        var scope = ScanScope(root);
        if (scope is { Starts.Count: 0 })
        {
            // 2026-11-22 ユーザー指摘「年齢区分でR18にしてるだけのフォルダが走査対象になってたり」: 読む場所のない登録（どのメディアの対象フォルダーでも
            // 新着の整理でもない。R18 にするためだけに裏で登録したフォルダーなど）はディスクを読まない。前に取り込んだ範囲の外の作品だけは外す
            RemoveOutsideScope(root, scope);
            return new ScanSummary(root.Root.Id, 0, 0, 0, 0);
        }
        var summary = Scan(root, scope?.Starts, scope, progress, cancellationToken);
        RemoveOutsideScope(root, scope);
        return summary;
    }

    /// <summary>
    /// 走査する範囲（ルート全体を読み、除外もなければ null）。2026-11-12 ユーザー指示「あくまでも走査するのは各メディアで登録したフォルダかつ有効なメディアのみとしてください」:
    /// 隠していないメディアの対象フォルダーと、新着の整理のフォルダー（扱いを受信箱にしたフォルダー・ルートのすぐ下の @tmp）だけを読む。
    /// 2026-11-14 ユーザー希望「メディアフォルダから除去フォルダを設定できるようにしたい。それを走査対象から外したい」: メディアの除外するフォルダーの中は読まない
    /// （ほかの隠していないメディアの対象で、そのメディアでは除外していないところと、新着の整理のフォルダーは読む）。
    /// どのメディアにも対象フォルダーがなければ（メディアを使う前の登録）、これまでどおりルート全体。
    /// </summary>
    public ScanRange? ScanScope(RootStatus root)
    {
        var media = store.GetMediaDefinitions().Where(m => !m.Hidden).ToList();
        if (!media.Any(m => m.Folders.Count > 0))
            return null;
        var rootId = root.Root.Id;
        var own = media
            .Select(m => (Folders: NormalizeFolders(m.Folders.Where(f => f.RootId == rootId).Select(f => f.RelativePath)),
                Excluded: NormalizeFolders(m.ExcludedFolders.Where(f => f.RootId == rootId).Select(f => f.RelativePath))))
            .Where(m => m.Folders.Count > 0)
            .ToList();
        var always = store.GetFolderSettings().Where(s => s.RootId == rootId && s.Handling == FolderHandling.Inbox).Select(s => s.RelativePath).ToList();
        // 2026-11-22: ルートのすぐ下の @tmp は、そのルートにメディアの対象フォルダーか新着の整理のフォルダーがあるときだけ読む
        // （R18 にするためだけに裏で登録したフォルダーは、中に @tmp があっても走査しない）
        if ((own.Count > 0 || always.Count > 0) && root.CurrentPath is { } path && Directory.Exists(Path.Combine(path, FolderPolicyResolver.TempFolderName)))
            always.Add(FolderPolicyResolver.TempFolderName);
        var inbox = NormalizeFolders(always);

        bool Contains(string relativePath)
        {
            var p = relativePath.Replace('/', '\\').Trim('\\');
            return inbox.Any(a => IsInScopeFolder(p, a))
                || own.Any(m => m.Folders.Any(f => IsInScopeFolder(p, f)) && !m.Excluded.Any(e => IsInScopeFolder(p, e)));
        }

        // 実際に読まないのは、どの範囲にも入らない除外のフォルダーだけ
        var skipped = NormalizeFolders(own.SelectMany(m => m.Excluded)).Where(e => !Contains(e)).ToList();
        var starts = NormalizeFolders(own.SelectMany(m => m.Folders).Concat(inbox)).Where(Contains).ToList();
        starts = Outermost(starts, skipped);
        if (skipped.Count == 0 && starts.Any(f => f.Length == 0))
            return null;
        var skipSet = new HashSet<string>(skipped, StringComparer.OrdinalIgnoreCase);
        return new ScanRange(starts, skipped, Contains, skipSet.Contains);
    }

    /// <summary>
    /// ルート全体を走査するときに実際に読むフォルダー（ルートからの相対。null ならルート全体、空なら何も読まない）。
    /// 走査中の表示に、ルートの名前ではなく読む場所を出すのに使う（2026-11-22。ディスクを見るので画面のスレッドでは呼ばない）。
    /// </summary>
    public IReadOnlyList<string>? ScanTargets(RootStatus root) =>
        root.State != RootState.Online || root.CurrentPath is null ? null : ScanScope(root)?.Starts;

    /// <summary>
    /// 新着の整理のフォルダー（ルートからの相対。今あるものだけ）: 扱いを新着の整理にしたフォルダー、ルートと隠していないメディアの対象フォルダーのすぐ下の @tmp、
    /// known（すでに新着の整理の作品がある、もっと深い @tmp など）。新着の整理の画面の再走査で読む（2026-11-21 ユーザー希望「新着の整理で走査できるようにしてほしい」）。
    /// ディスクを見るので画面のスレッドでは呼ばない。
    /// </summary>
    public IReadOnlyList<string> InboxFolders(RootStatus root, IEnumerable<string> known)
    {
        if (root.State != RootState.Online || root.CurrentPath is not { } path)
            return [];
        var rootId = root.Root.Id;
        var manual = store.GetFolderSettings().Where(s => s.RootId == rootId && s.Handling == FolderHandling.Inbox).Select(s => s.RelativePath).ToList();
        var mediaFolders = store.GetMediaDefinitions().Where(m => !m.Hidden).SelectMany(m => m.Folders).Where(f => f.RootId == rootId).Select(f => f.RelativePath).ToList();
        // 2026-11-22: ルートのすぐ下の @tmp は、メディアの対象フォルダーか新着の整理のフォルダーのあるルートだけ（ScanScope と同じ）
        if (mediaFolders.Count > 0 || manual.Count > 0)
            mediaFolders.Insert(0, "");
        var candidates = manual
            .Concat(mediaFolders.Select(f => f.Trim('\\', '/').Length == 0 ? FolderPolicyResolver.TempFolderName : Path.Combine(f.Trim('\\', '/'), FolderPolicyResolver.TempFolderName)))
            .Concat(known);
        return NormalizeFolders(candidates).Where(f => Directory.Exists(Path.Combine(path, f))).Select(f => NameOnDisk(path, f)).ToList();
    }

    /// <summary>フォルダーの相対パスを、ディスクにある名前の大文字・小文字にする（known は照合用の大文字のキーなので、そのまま読むと作品のパスが「@TMP」になる。2026-12-15）。</summary>
    private static string NameOnDisk(string rootPath, string relative)
    {
        var names = new List<string>();
        var current = new DirectoryInfo(rootPath);
        foreach (var part in relative.Split('\\', StringSplitOptions.RemoveEmptyEntries))
        {
            try
            {
                current = current.EnumerateDirectories(part).FirstOrDefault(d => d.Name.Equals(part, StringComparison.OrdinalIgnoreCase)) ?? new DirectoryInfo(Path.Combine(current.FullName, part));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                current = new DirectoryInfo(Path.Combine(current.FullName, part)); // 読めなければ渡された名前のまま
            }
            names.Add(current.Name);
        }
        return string.Join('\\', names);
    }

    /// <summary>
    /// 走査する範囲（2026-11-14）。Starts は読み始めるフォルダー（"" はルート全体）、Skipped は読まないフォルダー（除外するフォルダー）、
    /// Contains はパス（ルートからの相対）が範囲の中か、Skip は走査でそのフォルダーを飛ばすか。
    /// </summary>
    public sealed record ScanRange(IReadOnlyList<string> Starts, IReadOnlyList<string> Skipped, Func<string, bool> Contains, Func<string, bool> Skip);

    private static List<string> NormalizeFolders(IEnumerable<string> folders) =>
        folders.Select(f => f.Replace('/', '\\').Trim('\\')).Distinct(StringComparer.OrdinalIgnoreCase).ToList();

    /// <summary>
    /// 別のフォルダーの中にあるフォルダーは、外側を読めば足りる。ただし間に読まないフォルダー（skipped）があれば、外側からは届かないので残す。
    /// </summary>
    private static List<string> Outermost(List<string> folders, IReadOnlyList<string>? skipped = null) =>
        folders.Where(f => !folders.Any(o => o.Length < f.Length && IsInScopeFolder(f, o)
            && !(skipped ?? []).Any(e => e.Length > o.Length && IsInScopeFolder(e, o) && IsInScopeFolder(f, e)))).ToList();

    private static bool IsInScopeFolder(string path, string folder) =>
        folder.Length == 0 || path.Equals(folder, StringComparison.OrdinalIgnoreCase) || path.StartsWith(folder + "\\", StringComparison.OrdinalIgnoreCase);

    /// <summary>走査する範囲の外にある作品を、ライブラリから外す（ファイルはそのまま。タグ・お気に入り・続きからも消える）。外した数。</summary>
    private int RemoveOutsideScope(RootStatus root, ScanRange? scope)
    {
        if (scope is null)
            return 0;
        lock (_fileChangeGate)
            return store.RemoveWorksOutside(root.Root.Id, scope.Contains);
    }

    /// <summary>
    /// つながっているルートで、走査する範囲の外にある作品をライブラリから外す（ディスクは読まない）。外した数。
    /// 2026-11-12: 前の版でルート全体を走査して取り込んだ作品（メディアのフォルダーの外）を片づける。
    /// </summary>
    public int RemoveWorksOutsideScope() =>
        GetRoots().Where(r => r.State == RootState.Online).Sum(r => RemoveOutsideScope(r, ScanScope(r)));

    /// <summary>
    /// ルートの中のフォルダーだけを走査して DB に反映する（v1.15.0。2026-11-11 ユーザー指示「走査するときはそのメディアだけを対象にして。全部走査しないで」）。
    /// フォルダーの外の作品は変えない（見つからないにもしない）。ルート全体（"" を含む）ならふつうの走査。
    /// </summary>
    public ScanSummary? ScanFolders(RootStatus root, IReadOnlyCollection<string> folders, IProgress<int>? progress = null, CancellationToken cancellationToken = default)
    {
        if (root.State != RootState.Online || root.CurrentPath is null)
            return null;
        var normalized = NormalizeFolders(folders);
        if (normalized.Count == 0 || normalized.Any(f => f.Length == 0))
            return ScanRoot(root, progress, cancellationToken);
        // 2026-11-12: 走査する範囲（メディアの対象フォルダー・新着の整理）と重なるところだけを読む（2026-11-14: 除外するフォルダーの中は読まない）
        var allowed = ScanScope(root);
        // フォルダーの作品の中（曲のフォルダーなど）は、作品ごと読む。中だけを読むと、曲が 1 つずつ別の作品になる
        var targets = allowed?.Starts ?? [];
        normalized = NormalizeFolders(normalized.Select(f => store.FolderWorkAround(root.Root.Id, f) is { } work && !targets.Any(t => IsInScopeFolder(t, work)) ? work : f));
        var scope = allowed is null ? Outermost(normalized)
            : Outermost([.. normalized.Where(f => allowed.Contains(f) && allowed.Starts.Any(a => IsInScopeFolder(f, a))),
                .. allowed.Starts.Where(a => normalized.Any(f => IsInScopeFolder(a, f)))], allowed.Skipped);
        // 読み始めるフォルダー自身も作品かどうかを見る（全体を走査したときと同じ）。メディアの対象フォルダーは分類のフォルダーなので見ない
        var summary = Scan(root, scope, allowed, progress, cancellationToken, isWork: f => !targets.Contains(f, StringComparer.OrdinalIgnoreCase));
        RemoveOutsideScope(root, allowed);
        return summary;
    }

    /// <summary>フォルダーが、フォルダーの作品（かその中）か。</summary>
    public bool IsInsideFolderWork(string rootId, string relativePath) => store.FolderWorkAround(rootId, relativePath) is not null;

    /// <summary>
    /// 1 つの作品のフォルダーだけを読み直す（同じ所のほかの作品は読まない）。巻をまとめたあとに使う: 入っているフォルダーごと読むと、
    /// 1 シリーズまとめるたびに何百もの書庫を開き直して何分も待つ（2026-12-19 ユーザー指摘「zipまとめが完了:zipから動かなくなる」）。
    /// </summary>
    public ScanSummary? ScanWorkFolder(RootStatus root, string folder, CancellationToken cancellationToken = default)
    {
        if (root.State != RootState.Online || root.CurrentPath is null)
            return null;
        return NormalizeFolders([folder]) is [{ Length: > 0 } work]
            ? Scan(root, [work], ScanScope(root), null, cancellationToken, isWork: _ => true)
            : ScanRoot(root, null, cancellationToken);
    }

    /// <summary>新しくできた 1 つのファイルだけを作品にする（編集したもの）。入っているフォルダーは読まない: 何万件もあると、保存のたびに何分も待つ。</summary>
    private ScanSummary ScanFile(RootStatus root, string relativePath)
    {
        var id = root.Root.Id;
        var policies = GetFolderPolicies();
        var info = new FileInfo(Path.Combine(root.CurrentPath!, relativePath));
        var folder = Path.GetDirectoryName(relativePath) ?? "";
        var top = new ScannedDirectory(folder, Path.GetFileName(folder));
        top.Files.Add(new ScannedFile(relativePath, info.Name, info.Length, info.LastWriteTimeUtc, FileClassifier.Classify(relativePath)));
        var found = WorkDetector.Detect(top, CreateNameParser(), path => policies.Resolve(id, path).IsMusic, FormatTemplates(id, policies),
            path => policies.Resolve(id, path) is { Grouping: { } grouping, GroupingFrom: { } from } ? new GroupingAt(grouping, from) : null,
            ScanFormats.From(store.GetMediaDefinitions()));
        return ApplyScanRead(root, new(DateTime.UtcNow, [], found, [], [relativePath], [relativePath]));
    }

    /// <param name="isWork">starts のうち、分類のフォルダーと決まっていないもの（そのフォルダー自身が作品かどうかも見る）。</param>
    private ScanSummary Scan(RootStatus root, IReadOnlyList<string>? starts, ScanRange? range, IProgress<int>? progress, CancellationToken cancellationToken,
        Func<string, bool>? isWork = null)
    {
        // ルート全体を読むときは、これまでどおり「ルートを走査した」として書く（最後に走査した日時を変える）
        var scope = starts is [""] ? null : starts;
        var skip = range?.Skip;
        for (var attempt = 0; attempt < ScanRereads; attempt++)
        {
            var seen = Volatile.Read(ref _fileChanges);
            var read = ReadForScan(root, scope, skip, progress, cancellationToken, isWork);
            lock (_fileChangeGate)
            {
                if (seen == Volatile.Read(ref _fileChanges))
                    return ApplyScanRead(root, read);
            }
        }
        lock (_fileChangeGate)
            return ApplyScanRead(root, ReadForScan(root, scope, skip, progress, cancellationToken, isWork));
    }

    /// <summary>走査で読み直してよい回数（超えたら読む間も名前の変更・移動・削除を待ってもらう）。</summary>
    private const int ScanRereads = 3;

    /// <summary>作品のファイルを変える操作と、走査の DB への書き込みを重ねない。</summary>
    private readonly Lock _fileChangeGate = new();

    /// <summary>作品のファイルを変えた回数（走査の読み始めと比べる）。</summary>
    private long _fileChanges;

    /// <summary>MediaShelf 自身がファイルを変えている間（ファイルの変更の自動反映が、自分の変更で走査し直さないように）。</summary>
    public OwnFileChanges OwnChanges { get; } = new();

    /// <summary>作品のファイルを変える操作を行う。走査の書き込みの間は待つので、DB が使用中で失敗しない。</summary>
    private T ChangingFiles<T>(Func<T> change)
    {
        using var own = OwnChanges.Begin();
        Interlocked.Increment(ref _waitingChanges);
        try
        {
            _fileChangeGate.Enter();
        }
        finally
        {
            Interlocked.Decrement(ref _waitingChanges);
        }
        try
        {
            _changeDepth++;
            return Core.Jobs.JobPause.Without(change); // 鍵を持ったまま休むと、削除や移動まで待たせる
        }
        finally
        {
            Interlocked.Increment(ref _fileChanges);
            _changeDepth--;
            _fileChangeGate.Exit();
        }
    }

    /// <summary>鍵を待っている操作の数と、今の操作の重なり（鍵の中でだけ変える）。</summary>
    private int _waitingChanges, _changeDepth;

    /// <summary>
    /// 長い操作（別のドライブへ写す・何百件もごみ箱へ移す）の区切りで呼ぶ: 待っているほかの操作（削除・名前の変更など）があれば、先に通す。
    /// 前は、大きな動画を移し終えるまで、ほかの作品を 1 つ消すのも待たせていた。
    /// </summary>
    private void LetOthersGo()
    {
        if (Volatile.Read(ref _waitingChanges) == 0 || !_fileChangeGate.IsHeldByCurrentThread || _changeDepth != 1)
            return;
        Interlocked.Increment(ref _fileChanges); // この間に走査が書き込むなら、読み直してから
        _changeDepth--;
        _fileChangeGate.Exit();
        try
        {
            SpinWait.SpinUntil(() => Volatile.Read(ref _waitingChanges) == 0, 200);
        }
        finally
        {
            _fileChangeGate.Enter();
            _changeDepth++;
        }
    }

    /// <summary>写した大きさを知らせながら、区切りごとにほかの操作を通す。</summary>
    private IProgress<CopyProgress> LettingOthersGo(IProgress<long>? progress) => new ProgressRelay<CopyProgress>(p =>
    {
        if (p.Phase == CopyPhase.Copy)
            progress?.Report(p.Done);
        LetOthersGo();
    });

    /// <summary>
    /// ファイルを変えたあとの DB の更新。ここで失敗するとファイルと DB が食い違うので、DB が使用中（AI のタグの保存など）なら空くまで待ってやりなおす。
    /// SQLite は 1 回で 30 秒ほど待つ。使用中で書けなかったたびに crash.log へ残す（2026-11-22。開いたままの DB のつなぎも）。
    /// </summary>
    private void RetryWhileBusy(Action update, [System.Runtime.CompilerServices.CallerMemberName] string caller = "")
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                update();
                return;
            }
            catch (SqliteException ex) when (IsDatabaseBusy(ex))
            {
                LogDatabaseFailure($"{caller}（{attempt} 回目）", ex);
                if (attempt >= 3)
                    throw;
            }
        }
    }

    /// <summary>SQLITE_BUSY（5）・SQLITE_LOCKED（6）。</summary>
    public static bool IsDatabaseBusy(SqliteException ex) => ex.SqliteErrorCode is 5 or 6;

    /// <summary>
    /// DB に書けなかったことを crash.log に残す（2026-11-22）。使用中なら、このアプリで開いたままの DB のつなぎ（開いた処理・スレッド・開いている秒数）も添える。
    /// 2026-11-21 22:17〜22:46 に、AI のタグ付けと重複のごみ箱を同時に使っていた間、DB が 13 分以上ずっと使用中だったが、何が使っていたかは残っていなかった。
    /// </summary>
    internal void LogDatabaseFailure(string what, SqliteException ex) =>
        MediaShelf.App.Collect.CrashLog.Write($"DB に書けなかった: {what}・{ex.Message}" + (IsDatabaseBusy(ex) ? $"・{DescribeDatabaseUse()}" : ""));

    /// <summary>このアプリの中で minAge（既定 1 秒）より長く開いている DB のつなぎ（長い順に 8 つまで）。</summary>
    public string DescribeDatabaseUse(TimeSpan? minAge = null)
    {
        var open = store.DescribeOpenConnections(minAge ?? TimeSpan.FromSeconds(1));
        return open.Count == 0
            ? "このアプリで開いたままの DB のつなぎはなし（ほかのプロセスが使っているかも）"
            : $"このアプリで開いている DB のつなぎ: {string.Join("、", open.Take(8))}" + (open.Count > 8 ? $" ほか {open.Count - 8} 件" : "");
    }

    /// <summary>読んだファイルの数に、前のフォルダーの分を足してその場で知らせる。</summary>
    private sealed class OffsetProgress(IProgress<int> inner, int offset) : IProgress<int>
    {
        public void Report(int value) => inner.Report(offset + value);
    }

    private sealed record ScanRead(DateTime Started, IReadOnlyList<ScanIssue> Issues, IReadOnlyList<WorkCandidate> Candidates, List<string> Unreadable,
        List<string> Present, IReadOnlyList<string>? Scope);

    /// <summary>走査の前半: フォルダーを読んで作品を見つける（DB は変えない）。scope があればルートの中のそのフォルダーだけ。</summary>
    /// <summary>
    /// 走査でディスクを読む間に借りるもの（読む場所を受け取る。裏の作業の列）。走査は待たず、同じディスクを読む裏の作業のほうが待つ
    /// （フォルダーを開いた・移したあとの読み直しを、何時間もかかる作業のあとまで待たせない）。
    /// </summary>
    public Func<string, IDisposable>? ScanTurn { get; set; }

    private ScanRead ReadForScan(RootStatus root, IReadOnlyList<string>? scope, Func<string, bool>? skip, IProgress<int>? progress, CancellationToken cancellationToken,
        Func<string, bool>? isWork)
    {
        using var turn = ScanTurn?.Invoke(root.CurrentPath!);
        var started = DateTime.UtcNow;
        // 音楽フォルダー（受け継ぐ）の中の音声は、1 曲ずつの作品にする
        var policies = GetFolderPolicies();
        var parser = CreateNameParser();
        var templates = FormatTemplates(root.Root.Id, policies);
        var formats = ScanFormats.From(store.GetMediaDefinitions());
        var issues = new List<ScanIssue>();
        var candidates = new List<WorkCandidate>();
        var present = new List<string>();
        var counted = 0;
        foreach (var folder in scope ?? [""])
        {
            // 読んだファイルの数は、前のフォルダーの分に足して知らせる
            var offset = counted;
            var folderProgress = progress is null ? null : new OffsetProgress(progress, offset); // その場で知らせる（Progress<T> のように後回しにしない）
            var tree = walker.Walk(Path.Combine(root.CurrentPath!, folder), folderProgress, cancellationToken, folder, skip);
            cancellationToken.ThrowIfCancellationRequested();
            counted = offset + tree.FileCount;
            issues.AddRange(tree.Issues);
            // 読み始めたフォルダー自身は作品にしない（ルートと同じ。メディアの対象フォルダーは分類のフォルダー）。作品のフォルダーを読むときは、親から見た形にする
            var top = tree.Root;
            if (folder.Length > 0 && isWork?.Invoke(folder) == true)
            {
                var parent = Path.GetDirectoryName(folder) ?? "";
                top = new ScannedDirectory(parent, Path.GetFileName(parent));
                top.Directories.Add(tree.Root);
            }
            candidates.AddRange(WorkDetector.Detect(top, parser, path => policies.Resolve(root.Root.Id, path).IsMusic, templates,
                path => policies.Resolve(root.Root.Id, path) is { Grouping: { } grouping, GroupingFrom: { } from } ? new GroupingAt(grouping, from) : null,
                formats));
            present.AddRange(PresentPaths(tree.Root));
        }
        var unreadable = issues
            .Where(i => i.Code == ScanIssueCodes.DirectoryUnreadable)
            .Select(i => i.RelativePath)
            .ToList();
        return new ScanRead(started, issues, candidates, unreadable, present, scope);
    }

    /// <summary>走査の後半: 読んだ結果を DB に書く。</summary>
    private ScanSummary ApplyScanRead(RootStatus root, ScanRead read)
    {
        var summary = store.ApplyScan(root.Root.Id, WithSeriesNames(read.Candidates), read.Issues, read.Started, read.Unreadable, read.Present, read.Scope);
        return summary;
    }

    /// <summary>走査で見つけたファイル・フォルダーのパス（作品にならなくなったが、まだあるものを見分ける。v0.56.0）。</summary>
    private static List<string> PresentPaths(ScannedDirectory root)
    {
        var paths = new List<string>();
        var stack = new Stack<ScannedDirectory>([root]);
        while (stack.TryPop(out var dir))
        {
            if (dir.RelativePath.Length > 0)
                paths.Add(dir.RelativePath);
            paths.AddRange(dir.Files.Select(f => f.RelativePath));
            foreach (var sub in dir.Directories)
                stack.Push(sub);
        }
        return paths;
    }
}
