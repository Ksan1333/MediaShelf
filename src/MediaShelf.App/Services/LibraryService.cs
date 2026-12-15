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

public enum RootState
{
    Online,
    /// <summary>ボリュームが接続されていない。データは消さない。</summary>
    Offline,
    /// <summary>ボリュームはあるがフォルダーが見つからない。</summary>
    Missing,
}

public sealed record RootStatus(RootRecord Root, RootState State, string? CurrentPath);

public sealed record AddRootResult(RootRecord? Root, string? Error);

/// <summary>中の登録を上の登録にまとめ直した記録（v0.62.0）。Prefix は上の登録から見た中の登録の場所。</summary>
public sealed record RootMerge(string ChildRootId, string Prefix);

/// <summary>
/// フォルダーを足したときの登録の結果（v0.62.0）。Root は足したフォルダーを含む登録、RelativePath はその中の場所、
/// IsNew は新しく登録したか（走査が要る）、Merged はまとめ直した中の登録。
/// </summary>
public sealed record RegisterFolderResult(RootRecord? Root, string RelativePath, bool IsNew, IReadOnlyList<RootMerge> Merged, string? Error)
{
    public static RegisterFolderResult Fail(string error) => new(null, "", false, [], error);
}

/// <summary>完全バックアップの計画（v1.2.0）。行えないときは Error。</summary>
public sealed record MirrorPreview(MirrorPair Pair, string? SourceFolder, string? TargetFolder, string? Error, BackupSyncPlan? Plan, long? FreeBytes);

/// <summary>
/// 完全バックアップの結果。Copied は写したファイルの数、Replaced は置き換えた数、Recycled はバックアップ先のごみ箱フォルダーへ移した数
/// （2026-11-20 段階①から。前は Windows のごみ箱へ移した数）。
/// </summary>
public sealed record MirrorResult(int Copied, int Replaced, int Recycled, int Failed, IReadOnlyList<string> Errors, bool Cancelled = false, int Renamed = 0)
{
    /// <summary>写した大きさ（置き換えた分も。名前を変えただけのものは数えない）。</summary>
    public long CopiedBytes { get; init; }

    /// <summary>ごみ箱フォルダーへ移したもののうち、終わったあと Windows のごみ箱へ入れたファイルの数（2026-11-23）。</summary>
    public int RecycledToBin { get; init; }

    /// <summary>Windows のごみ箱へ入れずにごみ箱フォルダーに残したものがあれば、その理由（2026-11-23）。</summary>
    public string? TrashNote { get; init; }

    /// <summary>かかった時間。</summary>
    public TimeSpan Elapsed { get; init; }

    /// <summary>この回にものを移したごみ箱フォルダーの中の日時のフォルダー（移さなければ null）。</summary>
    public string? TrashFolder { get; init; }

    /// <summary>まとめて行ったとき（2026-11-20 段階⑤）の、組ごとのその回のごみ箱フォルダー（移した組の分だけ）。</summary>
    public IReadOnlyList<string> TrashFolders { get; init; } = [];
}

/// <summary>
/// まとめて行う単位（2026-11-20 完全バックアップの改善の段階⑤）。バックアップ先のボリュームが同じ組の計画を 1 つにしたもの。Members は組ごとの比べた結果
/// （計画は組の中の相対パス）、Prefixes は Plan の相対パスの頭に付けた組の番号のフォルダー（Members と同じ順。組が 1 つなら ""）。
/// </summary>
public sealed record MirrorGroup(IReadOnlyList<MirrorPreview> Members, IReadOnlyList<string> Prefixes, BackupSyncPlan Plan)
{
    /// <summary>行うものの数（進み具合の分母。RunMirrorGroup と同じ数え方）。</summary>
    public int Files => Plan.Renames.Count + Plan.ExtraFiles + Plan.Different.Count + Plan.CopyFiles;

    /// <summary>写す大きさ（足りないもの＋置き換えるもの）。</summary>
    public long Bytes => Plan.CopyBytes + Plan.DifferentBytes;
}

/// <summary>まとめて比べた結果（2026-11-20 段階⑤）。Previews は渡した組ごと（同じ順。確認の画面に出す）、Groups は行う単位（行えない組は入らない）。</summary>
public sealed record MirrorBatch(IReadOnlyList<MirrorPreview> Previews, IReadOnlyList<MirrorGroup> Groups);

/// <summary>
/// 中身の照合の計画。Files は読み比べるファイル（続きからなら残りだけ）。NotCompared は揃っていないので比べないものの数、Unreadable は一覧を読めなかったフォルダー。
/// </summary>
public sealed record MirrorVerifyPreview(MirrorPair Pair, string? SourceFolder, string? TargetFolder, string? Error, IReadOnlyList<(string Path, long Bytes)> Files,
    bool Resuming, int NotCompared, IReadOnlyList<string> Unreadable)
{
    public long TotalBytes => Files.Sum(f => f.Bytes);
}

/// <summary>中身の照合の結果。Problems は今回見つけた数、TotalProblems はこの組に残っている数。Stopped は途中で続けられなくなった理由。</summary>
public sealed record MirrorVerifyResult(int Checked, int Problems, int TotalProblems, int Changed, bool Cancelled = false, string? Stopped = null);

/// <summary>再生する 1 つのファイル。Title は作品の中での名前（フォルダーの作品では「mp3 / 01 はじまり」など）。</summary>
public sealed record PlaylistItem(string Path, string Title)
{
    /// <summary>入っているフォルダー（「SEあり / mp3」。直下なら空）。曲の一覧の見出しに使う。</summary>
    public string Group => Title.LastIndexOf(" / ", StringComparison.Ordinal) is var i and >= 0 ? Title[..i] : "";

    /// <summary>フォルダーを除いた曲名。</summary>
    public string Name => Title.LastIndexOf(" / ", StringComparison.Ordinal) is var i and >= 0 ? Title[(i + 3)..] : Title;
}

/// <summary>
/// 作品の中の 1 つのファイル（作品の中身の画面で使う）。RelativePath は作品の中でのパス（区切りは \）。
/// ZIP の中のものは ZipEntry に中での名前が入り、FullPath は ZIP のパス。
/// </summary>
public sealed record ContentEntry(string RelativePath, long SizeBytes, string FullPath, string? ZipEntry = null)
{
    /// <summary>再生に渡す場所（ZIP の中は展開せずに読む mediashelf-zip://）。</summary>
    public string MediaPath => ZipEntry is null ? FullPath : ZipMedia.Url(FullPath, ZipEntry);

    public FileCategory Category => FileClassifier.Classify(RelativePath);
}

/// <summary>
/// ZIP のゲームの展開の結果。Folder は展開してできたゲームの作品（見つからなければ null。ZIP の作品はそのまま）。
/// ZipRecycled は元の ZIP をごみ箱へ移したか。移せなかったとき（保管フォルダーなど）は KeptReason に理由があり、ZIP は解除だけしている。
/// </summary>
public sealed record ExtractResult(string? Error, WorkSummary? Folder, bool ZipRecycled = false, string? KeptReason = null);

/// <summary>ルート登録・走査・作品一覧・作品のファイル操作をまとめる。UI に依存しない（非GUIテスト可能）。</summary>
public sealed partial class LibraryService(CatalogStore store, IVolumeCatalog volumes, DirectoryWalker walker,
    IRecycleBin? recycleBin = null, OperationJournal? journal = null)
{
    /// <summary>作品の一覧の印（前に印を付けたあと DB に書き込みがあれば null。2026-11-19 起動のキャッシュ）。</summary>
    public string? GetWorksToken() => store.GetWorksToken();

    /// <summary>作品の一覧を DB から読む前に呼ぶ: 印を受け取る（このあと書き込みがあれば消える）。</summary>
    public string? BeginWorksSnapshot() => store.BeginWorksSnapshot();

    /// <summary>ルートの登録を外す（v0.59.0。ファイルには触れない。CatalogStore.RemoveRoot）。</summary>
    public void RemoveRoot(string rootId) => store.RemoveRoot(rootId);

    public AddRootResult AddRoot(string folderPath)
    {
        var fullPath = Path.TrimEndingDirectorySeparator(Path.GetFullPath(folderPath));
        if (!Directory.Exists(fullPath))
            return new AddRootResult(null, "フォルダーが見つかりません");
        if (!volumes.TryLocate(fullPath, out var volume, out var relative))
            return new AddRootResult(null, "このドライブは登録できません（ネットワークドライブ等は未対応）");

        // ルートの重複・入れ子は作品の二重登録になるので拒否する
        var key = CatalogStore.PathKey(relative);
        foreach (var existing in store.GetRoots().Where(r => r.VolumeId == volume.VolumeId))
        {
            var existingKey = CatalogStore.PathKey(existing.RelativeRoot);
            if (IsSameOrUnder(key, existingKey) || IsSameOrUnder(existingKey, key))
                return new AddRootResult(null, $"登録済みのルート「{existing.DisplayName}」と重なっています");
        }

        var name = relative.Length == 0 ? volume.MountPath : Path.GetFileName(fullPath);
        return new AddRootResult(store.AddRoot(volume, relative, name), null);
    }

    /// <summary>
    /// フォルダーを足したときの登録（v0.62.0。2026-11-04 ユーザー決定: 「登録したフォルダー」は画面に出さず、メディア・受信箱・R18 で
    /// 足したフォルダーを裏で登録する）。
    /// - 登録したフォルダーの中なら、その登録を返す（新しく登録しない）。
    /// - 中に登録したフォルダーがあれば、足したフォルダーを登録し、中の登録をまとめ直す（作品・タグ・お気に入りは同じ作品のまま）。
    /// addToBuiltinMedia が false なら基本メディアの対象フォルダーに入れない（メディアの対象として足すとき）。
    /// </summary>
    public RegisterFolderResult RegisterFolder(string folderPath, bool addToBuiltinMedia)
    {
        var fullPath = Path.TrimEndingDirectorySeparator(Path.GetFullPath(folderPath));
        if (!Directory.Exists(fullPath))
            return RegisterFolderResult.Fail("フォルダーが見つかりません");
        if (!volumes.TryLocate(fullPath, out var volume, out var relative))
            return RegisterFolderResult.Fail("このドライブのフォルダーは足せません（ネットワークドライブ等は未対応）");
        var key = CatalogStore.PathKey(relative);
        var sameVolume = store.GetRoots().Where(r => r.VolumeId == volume.VolumeId).ToList();
        if (sameVolume.FirstOrDefault(r => IsSameOrUnder(key, CatalogStore.PathKey(r.RelativeRoot))) is { } containing)
        {
            var inside = Path.GetRelativePath(Path.Combine(volume.MountPath, containing.RelativeRoot), fullPath);
            return new RegisterFolderResult(containing, inside == "." ? "" : inside, false, [], null);
        }
        var children = sameVolume.Where(r => IsSameOrUnder(CatalogStore.PathKey(r.RelativeRoot), key)).ToList();
        var name = relative.Length == 0 ? volume.MountPath : Path.GetFileName(fullPath);
        var root = store.AddRoot(volume, relative, name, addToBuiltinMedia);
        var merged = new List<RootMerge>();
        foreach (var child in children)
        {
            var prefix = Path.GetRelativePath(Path.Combine(volume.MountPath, relative), Path.Combine(volume.MountPath, child.RelativeRoot));
            prefix = prefix == "." ? "" : prefix;
            store.MergeRootInto(child.Id, root.Id, prefix);
            merged.Add(new RootMerge(child.Id, prefix));
        }
        return new RegisterFolderResult(root, "", true, merged, null);
    }

    /// <summary>各ルートの現在の場所を、ボリューム GUID から求める（ドライブ文字の変更に追従する）。</summary>
    public IReadOnlyList<RootStatus> GetRoots()
    {
        var mounted = volumes.GetMountedVolumes().ToDictionary(v => v.VolumeId, StringComparer.OrdinalIgnoreCase);
        var result = new List<RootStatus>();
        foreach (var root in store.GetRoots())
        {
            if (!mounted.TryGetValue(root.VolumeId, out var volume))
            {
                result.Add(new RootStatus(root, RootState.Offline, null));
                continue;
            }
            if (!string.Equals(volume.MountPath, root.LastMountPath, StringComparison.OrdinalIgnoreCase))
                store.UpdateVolumeMount(volume);

            var path = Path.Combine(volume.MountPath, root.RelativeRoot);
            result.Add(new RootStatus(root, Directory.Exists(path) ? RootState.Online : RootState.Missing, path));
        }
        return result;
    }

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
        var scope = allowed is null ? Outermost(normalized)
            : Outermost([.. normalized.Where(f => allowed.Contains(f) && allowed.Starts.Any(a => IsInScopeFolder(f, a))),
                .. allowed.Starts.Where(a => normalized.Any(f => IsInScopeFolder(a, f)))], allowed.Skipped);
        var summary = Scan(root, scope, allowed, progress, cancellationToken);
        RemoveOutsideScope(root, allowed);
        return summary;
    }

    private ScanSummary Scan(RootStatus root, IReadOnlyList<string>? starts, ScanRange? range, IProgress<int>? progress, CancellationToken cancellationToken)
    {
        // ルート全体を読むときは、これまでどおり「ルートを走査した」として書く（最後に走査した日時を変える）
        var scope = starts is [""] ? null : starts;
        var skip = range?.Skip;
        for (var attempt = 0; attempt < ScanRereads; attempt++)
        {
            var seen = Volatile.Read(ref _fileChanges);
            var read = ReadForScan(root, scope, skip, progress, cancellationToken);
            lock (_fileChangeGate)
            {
                if (seen == Volatile.Read(ref _fileChanges))
                    return ApplyScanRead(root, read);
            }
        }
        lock (_fileChangeGate)
            return ApplyScanRead(root, ReadForScan(root, scope, skip, progress, cancellationToken));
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
        lock (_fileChangeGate)
        {
            try
            {
                return change();
            }
            finally
            {
                Interlocked.Increment(ref _fileChanges);
            }
        }
    }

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
    private ScanRead ReadForScan(RootStatus root, IReadOnlyList<string>? scope, Func<string, bool>? skip, IProgress<int>? progress, CancellationToken cancellationToken)
    {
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
            // 読み始めたフォルダー自身は作品にしない（ルートと同じ。メディアの対象フォルダーは分類のフォルダー）
            candidates.AddRange(WorkDetector.Detect(tree.Root, parser, path => policies.Resolve(root.Root.Id, path).IsMusic, templates,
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
        var summary = store.ApplyScan(root.Root.Id, read.Candidates, read.Issues, read.Started, read.Unreadable, read.Present, read.Scope);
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

    /// <summary>
    /// AI が読み取ったタグを付ける（v0.51.0。v0.68.0 から「AI:」なし・信頼率つき）。作品ごとに覚え、手で外したものは付け直さない。付けた数を返す。
    /// ratings は AI が決めた年齢区分（2026-11-21）。
    /// </summary>
    public int ApplyAiTags(IReadOnlyDictionary<string, IReadOnlyList<(string Name, double Score)>> tagsByWork,
        IReadOnlyDictionary<string, AgeRating>? ratings = null) => store.ApplyAiTags(tagsByWork, ratings);

    /// <summary>作品の AI のタグの信頼率（タグのキー → 0〜1。前の版で付けた分は null）。v0.68.0</summary>
    public IReadOnlyDictionary<string, double?> GetAiTagScores(string workId) => store.GetAiTagScores(workId);

    // ---- メディアの定義（v0.54.0） ----

    public IReadOnlyList<MediaDefinition> GetMediaDefinitions() => store.GetMediaDefinitions();

    public void UpdateMediaDefinition(string id, string name, string icon, bool hidden) => store.UpdateMediaDefinition(id, name, icon, hidden);

    public void SetMediaOrder(IReadOnlyList<string> ids) => store.SetMediaOrder(ids);

    public MediaDefinition AddMediaDefinition(string name, string icon, MediaKind openAs, IReadOnlyList<string> extensions,
        IReadOnlyList<MediaFolder> folders, FolderGrouping? grouping, bool readAiPrompt = false, IReadOnlyList<MediaFolder>? excludedFolders = null) =>
        store.AddMediaDefinition(name, icon, openAs, extensions, folders, grouping, readAiPrompt, excludedFolders);

    /// <summary>excludedFolders（除外するフォルダー）が null なら今のまま。</summary>
    public void SaveMediaDefinition(string id, string name, string icon, MediaKind openAs, IReadOnlyList<string> extensions,
        IReadOnlyList<MediaFolder> folders, FolderGrouping? grouping, bool readAiPrompt = false, IReadOnlyList<MediaFolder>? excludedFolders = null) =>
        store.SaveMediaDefinition(id, name, icon, openAs, extensions, folders, grouping, readAiPrompt, excludedFolders);

    public bool DeleteMediaDefinition(string id) => store.DeleteMediaDefinition(id);

    /// <summary>メディアの「巻を 1 つの zip にまとめる」（2026-12-01。ADR 0015）。</summary>
    public void SetMediaMergeVolumes(string id, bool on) => store.SetMediaMergeVolumes(id, on);

    /// <summary>
    /// zip を入れたメディアに rar・7z、cbz を入れたメディアに cbr・cb7 を足す（2026-11-28。ADR 0009。起動のときに一度だけ。
    /// <see cref="MediaExtensions.WithArchiveFormats"/>）。対象フォルダーには触れない。足したメディアの数を返す。
    /// </summary>
    public int AddArchiveFormatsToMedia()
    {
        var count = 0;
        foreach (var media in store.GetMediaDefinitions())
        {
            var extensions = MediaExtensions.WithArchiveFormats(media.Extensions);
            if (ReferenceEquals(extensions, media.Extensions))
                continue;
            store.SetMediaExtensions(media.Id, extensions);
            count++;
        }
        return count;
    }

    /// <summary>AI が足したタグと、AI が決めた年齢区分をまとめて外す（ids が null ならすべての作品）。覚えも消すので、もう一度付ければ付く。</summary>
    public int RemoveAiTags(IReadOnlyCollection<string>? ids = null) => store.RemoveAiTags(ids);

    /// <summary>AI で読んで年齢区分を決めた作品（2026-11-21。AI で読み直さない。「AI のタグと年齢区分を外す」で消える）。</summary>
    public IReadOnlySet<string> GetAiRatedWorkIds() => store.GetAiRatedWorkIds();

    /// <summary>AI のタグを付けた作品（付けた覚えのある作品。手で外しても残る。「AI のタグを外す」で消える）。v0.54.0</summary>
    public IReadOnlySet<string> GetAiTaggedWorkIds() => store.GetAiTaggedWorkIds();

    // ---- ライブラリの外のファイルの AI の結果（2026-11-22 ユーザー希望「登録してないフォルダもAI分析できるようにしてくれ」）----
    // DB にはボリューム GUID ＋ マウント先からの相対パスで残す（ドライブ文字が変わっても使える。ルートと同じ）。ここではフルパスで受け渡す。
    // ドライブに問い合わせるので、どれも裏のスレッドで呼ぶ。

    /// <summary>フルパスの、結果を引く場所を求める関数（同じフォルダーのファイルは 1 回だけ問い合わせる。ボリュームが分からなければ "" とフルパス）。</summary>
    private Func<string, (string VolumeId, string Path)> FileAiPlaces()
    {
        var folders = new Dictionary<string, (string VolumeId, string Path)>(StringComparer.OrdinalIgnoreCase);
        return fullPath =>
        {
            var full = Path.TrimEndingDirectorySeparator(fullPath);
            if (Path.GetDirectoryName(full) is not { } folder)
                return FileAiPlace(full);
            if (!folders.TryGetValue(folder, out var place))
                folders[folder] = place = FileAiPlace(folder);
            var name = Path.GetFileName(full);
            return (place.VolumeId, place.Path.Length == 0 ? name : place.Path.TrimEnd('\\') + "\\" + name);
        };
    }

    private (string VolumeId, string Path) FileAiPlace(string fullPath) =>
        volumes.TryLocate(fullPath, out var volume, out var relative) ? (volume.VolumeId, relative) : ("", Path.TrimEndingDirectorySeparator(fullPath));

    /// <summary>AI で読んだ結果を残す（FullPath・大きさ・更新日時は読んだファイルの値）。</summary>
    public void SaveFileAiResults(IReadOnlyCollection<(string FullPath, long SizeBytes, DateTime ModifiedUtc, AgeRating Rating,
        IReadOnlyList<(string Name, double Score)> Tags)> results)
    {
        var place = FileAiPlaces();
        store.SaveFileAiResults([.. results.Select(r =>
        {
            var (volume, path) = place(r.FullPath);
            return new FileAiResult(volume, path, r.SizeBytes, r.ModifiedUtc, r.Rating, r.Tags);
        })]);
    }

    /// <summary>フォルダーの直下のファイルの結果（フルパス → 結果）。</summary>
    public IReadOnlyDictionary<string, FileAiResult> GetFileAiResultsIn(string folderFullPath)
    {
        var (volume, folder) = FileAiPlace(folderFullPath);
        var results = new Dictionary<string, FileAiResult>(StringComparer.OrdinalIgnoreCase);
        foreach (var result in store.GetFileAiResultsIn(volume, folder))
            results[Path.Combine(folderFullPath, Path.GetFileName(result.Path))] = result;
        return results;
    }

    /// <summary>ファイルの結果（渡したフルパス → 結果。結果のないファイルは入れない）。</summary>
    public IReadOnlyDictionary<string, FileAiResult> GetFileAiResults(IEnumerable<string> fullPaths)
    {
        var place = FileAiPlaces();
        var byPlace = new Dictionary<(string, string), string>();
        foreach (var fullPath in fullPaths)
        {
            var (volume, path) = place(fullPath);
            byPlace[(volume, CatalogStore.PathKey(path))] = fullPath;
        }
        var results = new Dictionary<string, FileAiResult>(StringComparer.OrdinalIgnoreCase);
        foreach (var result in store.GetFileAiResults([.. byPlace.Keys.Select(k => (k.Item1, k.Item2))]))
        {
            if (byPlace.TryGetValue((result.VolumeId, CatalogStore.PathKey(result.Path)), out var fullPath))
                results[fullPath] = result;
        }
        return results;
    }

    /// <summary>ファイルの結果を消す（消した数）。</summary>
    public int RemoveFileAiResults(IEnumerable<string> fullPaths)
    {
        var place = FileAiPlaces();
        return store.RemoveFileAiResults([.. fullPaths.Select(p => place(p))]);
    }

    /// <summary>フォルダーの中（下のフォルダーも）の結果を消す（消した数）。</summary>
    public int RemoveFileAiResultsUnder(string folderFullPath)
    {
        var (volume, folder) = FileAiPlace(folderFullPath);
        return store.RemoveFileAiResultsUnder(volume, folder);
    }

    /// <summary>すべての結果を消す（消した数）。</summary>
    public int RemoveAllFileAiResults() => store.RemoveAllFileAiResults();

    /// <summary>結果が 1 つでもあるか。</summary>
    public bool HasFileAiResults() => store.HasFileAiResults();

    /// <summary>
    /// 結果のあるファイルが入っているフォルダー（今つながっているドライブの上のフルパス。上のフォルダーもすべて。末尾の \ はドライブのいちばん上だけ）。
    /// フォルダー画面のフォルダー（一覧のカード・左のツリー）の右クリックに「AI のタグと年齢区分を外す」を出すかに使う。
    /// </summary>
    public IReadOnlySet<string> GetFileAiFolders()
    {
        var folders = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var paths = store.GetFileAiPaths();
        if (paths.Count == 0)
            return folders;
        var mounts = volumes.GetMountedVolumes().ToDictionary(v => v.VolumeId, v => v.MountPath, StringComparer.OrdinalIgnoreCase);
        foreach (var (volume, path) in paths)
        {
            var full = volume.Length == 0 ? path : mounts.TryGetValue(volume, out var mount) ? Path.Combine(mount, path) : null;
            for (var folder = full is null ? null : Path.GetDirectoryName(full); folder is not null && folders.Add(folder); folder = Path.GetDirectoryName(folder))
            {
            }
        }
        return folders;
    }

    /// <summary>
    /// フォルダー（ルートからの相対パス。"" はルート全体）の中（下も）で、ライブラリの作品に入っているファイル（ルートからの相対パス。2026-11-22）。
    /// </summary>
    public IReadOnlySet<string> GetWorkFilePathsUnder(string rootId, string folder) => store.GetWorkFilePathsUnder(rootId, folder);

    /// <summary>
    /// 走査でライブラリに入った作品（1 つのファイルの作品）に、ライブラリの外だったときに AI で読んだ結果があれば、作品へ移して結果を消す
    /// （タグと年齢区分。読み直さない。大きさと更新日時が読んだときと同じファイルだけ。2026-11-22）。移した作品の ID を返す。
    /// </summary>
    public IReadOnlySet<string> CarryFileAiResultsToWorks(IReadOnlyCollection<WorkSummary> works)
    {
        var carried = new HashSet<string>(StringComparer.Ordinal);
        var roots = store.GetRoots().ToDictionary(r => r.Id);
        var places = new Dictionary<(string Volume, string Key), WorkSummary>();
        foreach (var work in works)
        {
            if (work.Unit == WorkUnit.File && roots.TryGetValue(work.RootId, out var root))
                places[(root.VolumeId, CatalogStore.PathKey(Path.Combine(root.RelativeRoot, work.SourcePath)))] = work;
        }
        if (places.Count == 0)
            return carried;
        var found = store.GetFileAiResults([.. places.Keys.Select(k => (k.Volume, k.Key))]);
        var tags = new Dictionary<string, IReadOnlyList<(string Name, double Score)>>(StringComparer.Ordinal);
        var ratings = new Dictionary<string, AgeRating>(StringComparer.Ordinal);
        var used = new List<(string VolumeId, string Path)>();
        foreach (var result in found)
        {
            if (!places.TryGetValue((result.VolumeId, CatalogStore.PathKey(result.Path)), out var work))
                continue;
            used.Add((result.VolumeId, result.Path)); // 移せない（ファイルが変わった）結果も、作品になったので消す（作品として読み直す）
            // 走査が残す更新日時はミリ秒までなので、1 秒の違いまでは同じファイルとみなす
            if (result.SizeBytes != work.SizeBytes || work.ModifiedAt is not { } modified
                || Math.Abs((modified.ToUniversalTime() - result.ModifiedUtc).TotalSeconds) >= 1)
                continue;
            tags[work.Id] = result.Tags;
            ratings[work.Id] = result.Rating;
            carried.Add(work.Id);
        }
        if (tags.Count > 0)
            store.ApplyAiTags(tags, ratings);
        store.RemoveFileAiResults(used);
        return carried;
    }

    /// <summary>作品の一覧。フォルダー設定（扱い・既定の年齢区分）を受け継いだ結果を付ける。</summary>
    /// <summary>作品の一覧。ids を渡すとその作品だけを読む。</summary>
    public IReadOnlyList<WorkSummary> ListWorks(IReadOnlyCollection<string>? ids = null, bool includeMissing = true) =>
        WithPolicies(store.ListWorks(ids, includeMissing));

    /// <summary>
    /// ルートの中のフォルダー（"" はルート全体）にある、見つからないではない作品（2026-11-17。走査したフォルダーだけを一覧に入れ替えるのに使う）。
    /// </summary>
    public IReadOnlyList<WorkSummary> ListWorksIn(string rootId, IReadOnlyCollection<string> folders) =>
        store.ListPresentWorkIds(rootId, folders) is { Count: > 0 } ids ? ListWorks(ids, includeMissing: false) : [];

    /// <summary>作品の ID だけ（ListWorks() と同じ作品。見つからない作品も含む）。2026-11-17</summary>
    public HashSet<string> ListWorkIds() => store.ListWorkIds();

    /// <summary>
    /// 確かめるまで新着の整理に出す、集めるで保存した音声作品のフォルダー（2026-11-29。ADR 0013）。画面が collect.db から読んで渡し、
    /// <see cref="WithPolicies"/> が作品に <see cref="WorkSummary.AwaitsReview"/> を付ける。
    /// </summary>
    public SavedForReview ReviewSaves { get; set; } = SavedForReview.Empty;

    /// <summary>作品に今のフォルダーの設定を付ける（DB から読んだ一覧・起動のキャッシュから戻した一覧）。集めるで保存した音声作品の印も付ける。</summary>
    public IReadOnlyList<WorkSummary> WithPolicies(IEnumerable<WorkSummary> works)
    {
        var policies = GetFolderPolicies();
        var cache = new Dictionary<(string, string), FolderPolicy>();
        var review = ReviewSaves;
        return works.Select(w => w with
        {
            Policy = policies.Resolve(w.RootId, w.SourcePath, cache),
            AwaitsReview = w.Kind == MediaKind.Audio && review.Covers(w.RootId, w.SourcePath),
        }).ToList();
    }

    // ---- アプリ内で開く（P2） ----

    /// <summary>作品の本体のフルパス（ドライブが接続されていなければ null）。</summary>
    public string? FullPathOf(WorkSummary work, IReadOnlyList<RootStatus> roots) =>
        RootPathOf(work, roots) is { } rootPath ? Path.Combine(rootPath, work.SourcePath) : null;

    /// <summary>
    /// マンガをページの並びとして開く。ZIP / CBZ はその中の画像、PDF は PDFium で描画したページ、フォルダーは中の画像ファイル（自然順）。
    /// アプリ内で読めない作品（PDF など）は null と理由を返す。開いたものは呼び出し側が Dispose する。
    /// </summary>
    public (IPageSource? Source, string? Error) OpenBook(WorkSummary work, IReadOnlyList<RootStatus> roots)
    {
        if (RootPathOf(work, roots) is not { } rootPath)
            return (null, "ドライブが接続されていません");
        try
        {
            if (work.Unit == WorkUnit.File)
            {
                var path = Path.Combine(rootPath, work.SourcePath);
                return FileClassifier.Classify(work.SourcePath) switch
                {
                    // ZIP・RAR・7z（2026-11-28。ADR 0009）
                    FileCategory.Archive => (BookArchive.Open(path), null),
                    FileCategory.Pdf => (PdfPageSource.Open(path), null),
                    _ => (null, "この形式はまだアプリ内で開けません"),
                };
            }
            // ファンサイトの投稿は、画像・ZIP の中・動画を並びのまま 1 つのページの並びにする（2026-11-13。PostPageSource）
            if (IsPost(work) && PostPageFiles(work) is { Count: > 0 } postFiles
                && postFiles.Any(p => FileClassifier.Classify(p) is FileCategory.Archive or FileCategory.Video))
                return (PostPageSource.Open(postFiles.Select(p => Path.Combine(rootPath, p)).ToList()), null);
            var images = AssetPaths(work)
                .Where(p => FileClassifier.Classify(p) == FileCategory.Image)
                .Order(NaturalStringComparer.Instance)
                .ToList();
            return images.Count == 0
                ? (null, "フォルダーの中に画像がありません")
                : (new FilePageSource(images.Select(p => Path.Combine(rootPath, p)).ToList()), null);
        }
        catch (ReadingException ex)
        {
            return (null, ex.Message);
        }
    }

    /// <summary>
    /// 動画・音声を再生する順の一覧。ファイルの作品はそのファイル 1 つ。フォルダーの作品は:
    /// 音声の作品 = 中の音声をパスの自然順。動画の作品 = 中の動画を浅い階層から自然順に、続けて音声
    /// （ブラウザで開く形式の作品の「直下の動画 → data の動画 → data の音声」。2026-10-29 ユーザー決定）。
    /// 同じ曲の別形式（mp3/ と wav/、曲.mp3 と 曲.wav）は 1 つにまとめて mp3 を流す（§5.6、2026-10-29 ユーザー決定）。
    /// 音声で同じ曲の別版のフォルダー（SEあり / SEなし）があれば、最初のフォルダーだけを流す（PlaylistOrder.FirstVariant）。
    /// </summary>
    public (IReadOnlyList<PlaylistItem>? Items, string? Error) OpenPlaylist(WorkSummary work, IReadOnlyList<RootStatus> roots)
    {
        if (RootPathOf(work, roots) is not { } rootPath)
            return (null, "ドライブが接続されていません");
        if (work.Unit == WorkUnit.File)
        {
            var path = Path.Combine(rootPath, work.SourcePath);
            if (!File.Exists(path))
                return (null, "ファイルが見つかりません。再走査してください");
            if (FileClassifier.Classify(path) == FileCategory.Archive && !ArchiveFormats.IsZip(path))
                return (null, $"{ArchiveFormats.Label(path)} の中の音声はアプリでは再生できません（既定のアプリで開いてください）");
            return FileClassifier.Classify(path) == FileCategory.Archive
                ? ZipPlaylist(path, store.GetPreferredVariant(work.Id))
                : ([new PlaylistItem(path, Path.GetFileName(work.SourcePath))], null);
        }
        var assets = AssetPaths(work).ToList();
        var audio = PlaylistOrder.PreferMp3(assets.Where(p => FileClassifier.Classify(p) == FileCategory.Audio))
            .Order(NaturalStringComparer.Instance);
        var paths = work.Kind == MediaKind.Audio
            ? audio
            : assets.Where(p => FileClassifier.Classify(p) == FileCategory.Video)
                .OrderBy(p => p.Count(c => c == Path.DirectorySeparatorChar))
                .ThenBy(p => p, NaturalStringComparer.Instance)
                .Concat(audio);
        var container = ContainerOf(work);
        var folder = container.Length == 0 ? "" : container + Path.DirectorySeparatorChar;
        var relative = paths.Select(p => p.StartsWith(folder, StringComparison.OrdinalIgnoreCase) ? p[folder.Length..] : p).ToList();
        var keep = work.Kind == MediaKind.Audio ? PlaylistOrder.FirstVariant(relative, store.GetPreferredVariant(work.Id)) : Enumerable.Range(0, relative.Count).ToList();
        var absolute = paths.ToList();
        var items = keep
            .Select(i => new PlaylistItem(Path.Combine(rootPath, absolute[i]),
                // 日本語のフォントでは「\」が「¥」に見えるので、区切りは「 / 」で見せる
                relative[i].Replace(Path.DirectorySeparatorChar.ToString(), " / ", StringComparison.Ordinal)))
            .ToList();
        return items.Count == 0
            ? (null, work.Kind == MediaKind.Audio ? "フォルダーの中に音声がありません" : "フォルダーの中に動画がありません")
            : (items, null);
    }

    /// <summary>
    /// 音声の ZIP の曲（中央ディレクトリだけを読む。展開しない）。並べ方と mp3 の優先はフォルダーの作品と同じ。
    /// 全部の曲が 1 つのフォルダー（「作品名/」）に入っていれば、曲名からそのフォルダーを省く。空のファイルは飛ばす。
    /// </summary>
    private static (IReadOnlyList<PlaylistItem>? Items, string? Error) ZipPlaylist(string zipPath, string? preferred)
    {
        List<string> entries;
        try
        {
            using var archive = ZipNames.OpenRead(zipPath);
            entries = archive.Entries
                .Where(e => !ZipNames.IsDirectory(e) && e.Length > 0 && FileClassifier.Classify(e.Name) == FileCategory.Audio)
                .Select(e => e.FullName)
                .ToList();
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
        {
            return (null, "ZIP を読めません（壊れているか、ほかのアプリが使っています）");
        }

        // 区切りを \ にそろえて、フォルダーの作品と同じ規則で並べる
        var byPath = entries.DistinctBy(e => e.Replace('/', '\\'), StringComparer.OrdinalIgnoreCase).ToDictionary(e => e.Replace('/', '\\'), e => e, StringComparer.OrdinalIgnoreCase);
        var paths = PlaylistOrder.PreferMp3(byPath.Keys).Order(NaturalStringComparer.Instance).ToList();
        if (paths.Count == 0)
            return (null, "ZIP の中に音声がありません");
        var top = paths[0].IndexOf('\\') is var slash and > 0 ? paths[0][..(slash + 1)] : null;
        var common = top is not null && paths.All(p => p.StartsWith(top, StringComparison.OrdinalIgnoreCase)) ? top.Length : 0;
        var relative = paths.Select(p => p[common..]).ToList();
        return (PlaylistOrder.FirstVariant(relative, preferred).Select(i => new PlaylistItem(ZipMedia.Url(zipPath, byPath[paths[i]]),
            relative[i].Replace("\\", " / ", StringComparison.Ordinal))).ToList(), null);
    }

    /// <summary>
    /// 作品の中身の一覧（DLsite のようなフォルダーの画面用）。フォルダーの作品は走査で記録したファイル、
    /// 書庫（ZIP・RAR・7z）は中の目録（展開しない。全部が 1 つのフォルダーに入っていればそのフォルダーを省く）、ファイルの作品はそのファイル。
    /// </summary>
    public (IReadOnlyList<ContentEntry>? Entries, string? Error) ListContents(WorkSummary work, IReadOnlyList<RootStatus> roots)
    {
        if (RootPathOf(work, roots) is not { } rootPath)
            return (null, "ドライブが接続されていません");
        var path = Path.Combine(rootPath, work.SourcePath);
        if (work.Unit == WorkUnit.File && FileClassifier.Classify(path) == FileCategory.Archive)
            return ArchiveContents(path);
        if (work.Unit == WorkUnit.File)
            return File.Exists(path)
                ? ([new ContentEntry(Path.GetFileName(path), new FileInfo(path).Length, path)], null)
                : (null, "ファイルが見つかりません。再走査してください");

        var container = ContainerOf(work);
        var folder = container.Length == 0 ? "" : container + Path.DirectorySeparatorChar;
        var entries = AssetPaths(work)
            .Where(p => p.StartsWith(folder, StringComparison.OrdinalIgnoreCase))
            .Select(p => (Relative: p[folder.Length..], Full: Path.Combine(rootPath, p)))
            .Select(p => new ContentEntry(p.Relative, File.Exists(p.Full) ? new FileInfo(p.Full).Length : 0, p.Full))
            .ToList();
        return entries.Count == 0 ? (null, "フォルダーの中にファイルがありません") : (entries, null);
    }

    /// <summary>書庫（ZIP・RAR・7z）の中の目録（2026-11-28 から RAR・7z も。ADR 0009）。</summary>
    private static (IReadOnlyList<ContentEntry>? Entries, string? Error) ArchiveContents(string archivePath)
    {
        var label = ArchiveFormats.Label(archivePath);
        try
        {
            using var archive = ArchiveReader.Open(archivePath);
            var files = archive.Items
                .Select(e => (Relative: e.FullName.Replace('/', '\\'), e.FullName, e.Length))
                .DistinctBy(e => e.Relative, StringComparer.OrdinalIgnoreCase)
                .ToList();
            if (files.Count == 0)
                return (null, $"{label} の中にファイルがありません");
            var top = files[0].Relative.IndexOf('\\') is var slash and > 0 ? files[0].Relative[..(slash + 1)] : null;
            var common = top is not null && files.All(f => f.Relative.StartsWith(top, StringComparison.OrdinalIgnoreCase)) ? top.Length : 0;
            return (files.Select(f => new ContentEntry(f.Relative[common..], f.Length, archivePath, f.FullName)).ToList(), null);
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
        {
            return (null, $"{label} を読めません（壊れているか、ほかのアプリが使っています）");
        }
    }

    /// <summary>中身の画面のプレビュー用に、ファイル（書庫の中なら展開せずにその項目）を読む。maxBytes より大きければ null。</summary>
    public static byte[]? ReadContent(ContentEntry entry, long maxBytes)
    {
        if (entry.SizeBytes > maxBytes)
            return null;
        try
        {
            if (entry.ZipEntry is null)
                return File.ReadAllBytes(entry.FullPath);
            using var archive = ArchiveReader.Open(entry.FullPath);
            if (archive.Items.FirstOrDefault(i => i.FullName == entry.ZipEntry) is not { } item || item.Length > maxBytes || item.Encrypted)
                return null;
            using var stream = archive.OpenItem(item);
            using var buffer = new MemoryStream((int)item.Length);
            stream.CopyTo(buffer);
            return buffer.ToArray();
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or NotSupportedException)
        {
            return null;
        }
    }

    /// <summary>
    /// ブラウザで開く形式の作品の HTML（作品名、なければ index、なければ直下の最初の HTML）のフルパス。
    /// ユーザーが「ブラウザで開く」を選んだときだけ使う（走査・再生では開かない）。
    /// </summary>
    public string? BrowserPageOf(WorkSummary work, IReadOnlyList<RootStatus> roots)
    {
        if (work.Unit != WorkUnit.Folder || RootPathOf(work, roots) is not { } rootPath)
            return null;
        var name = Path.GetFileName(work.SourcePath);
        return AssetPaths(work)
            .Where(p => WorkDetector.IsBrowserPage(p) && string.Equals(Path.GetDirectoryName(p), work.SourcePath, StringComparison.OrdinalIgnoreCase))
            .OrderBy(p => Path.GetFileNameWithoutExtension(p) switch
            {
                var stem when stem.Equals(name, StringComparison.OrdinalIgnoreCase) => 0,
                var stem when stem.Equals("index", StringComparison.OrdinalIgnoreCase) => 1,
                _ => 2,
            })
            .ThenBy(p => p, NaturalStringComparer.Instance)
            .Select(p => Path.Combine(rootPath, p))
            .FirstOrDefault();
    }

    // ---- ゲーム（P2-4。§5.8） ----

    /// <summary>ゲームの作品フォルダーの中の主 EXE の候補（作品フォルダーからの相対パス。インストーラー等は除く）。</summary>
    public IReadOnlyList<string> GameCandidatesOf(WorkSummary work)
    {
        if (work.Unit != WorkUnit.Folder)
            return [];
        var folder = work.SourcePath.Length == 0 ? "" : work.SourcePath + Path.DirectorySeparatorChar;
        return GameCandidates.From(AssetPaths(work)
            .Where(p => p.StartsWith(folder, StringComparison.OrdinalIgnoreCase))
            .Select(p => p[folder.Length..]));
    }

    public GameSettings? GetGameSettings(WorkSummary work) => store.GetGameSettings(work.Id);

    public void SaveGameSettings(WorkSummary work, GameSettings settings) => store.SaveGameSettings(work.Id, settings);

    public void AddPlayTime(WorkSummary work, TimeSpan played) => store.AddPlayTime(work.Id, played);

    public WorkProgress? GetProgress(WorkSummary work) => store.GetProgress(work.Id);

    /// <summary>最後に使った作品（v0.57.0。ホームの「続きから」「最近使った」）。</summary>
    public IReadOnlyList<WorkActivity> ListActivity(int limit = 200) => store.ListActivity(limit);

    public void SaveProgress(WorkSummary work, int? page, long? positionMs) => store.SaveProgress(work.Id, page, positionMs);

    // ---- ZIP のゲームの展開（v0.38.0。§5.8・2026-10-30 ユーザー決定: ZIP の隣に展開し、展開後はフォルダーのゲームとして扱う） ----

    /// <summary>書庫のままのゲーム（「未展開」と出すもの。ZIP・RAR・7z）。</summary>
    public static bool IsArchiveGame(WorkSummary work) =>
        work.Kind == MediaKind.Game && work.Unit == WorkUnit.File && FileClassifier.Classify(work.SourcePath) == FileCategory.Archive;

    /// <summary>ZIP のままのゲーム（アプリで展開できるもの）。RAR・7z のゲームはアプリでは展開せず、既定のアプリで開く（2026-11-28。ADR 0009）。</summary>
    public static bool IsZipGame(WorkSummary work) => IsArchiveGame(work) && ArchiveFormats.IsZip(work.SourcePath);

    /// <summary>展開の計画を作って確かめる（ファイルは変えない）。</summary>
    public ExtractPlan PlanExtract(WorkSummary work, IReadOnlyList<RootStatus> roots)
    {
        if (!IsZipGame(work))
            return new ExtractPlan(work.SourcePath, "", [], [], null, "ZIP のゲームではありません");
        if (FullPathOf(work, roots) is not { } zip)
            return new ExtractPlan(work.SourcePath, "", [], [], null, "ドライブが接続されていません");
        long? free = null;
        try
        {
            free = new DriveInfo(Path.GetPathRoot(zip)!).AvailableFreeSpace;
        }
        catch (Exception ex) when (ex is IOException or ArgumentException or UnauthorizedAccessException)
        {
            // 空きを調べられないドライブは、書き込みの失敗で止める
        }
        return ZipExtractor.Plan(zip, free);
    }

    /// <summary>
    /// 展開して、ルートを再走査する。展開したフォルダーがゲームとして見つかれば、お気に入り・タグ・手で付けた年齢区分を引き継ぎ、
    /// 元の ZIP はごみ箱へ移す（v0.39.0）。移せなければ（保管フォルダーなど）ZIP の作品をライブラリから解除する（ファイルは残す）。
    /// </summary>
    public ExtractResult ExtractZipGame(WorkSummary work, ExtractPlan plan, IReadOnlyList<RootStatus> roots,
        IProgress<long>? progress = null, CancellationToken cancellationToken = default)
    {
        if (ZipExtractor.Execute(plan, journal, progress, cancellationToken) is { } error)
            return new ExtractResult(error, null);
        var root = roots.FirstOrDefault(r => r.Root.Id == work.RootId);
        if (root?.CurrentPath is null || ScanRoot(root) is null)
            return new ExtractResult(null, null);
        var key = CatalogStore.PathKey(Path.GetRelativePath(root.CurrentPath, plan.Destination));
        // 2026-11-17: 展開したフォルダーの作品だけを読む（前はライブラリ全体を読んでいた）
        var folder = WorksUnderFolder(work.RootId, Path.GetRelativePath(root.CurrentPath, plan.Destination))
            .FirstOrDefault(w => w.Kind == MediaKind.Game && CatalogStore.PathKey(w.SourcePath) == key);
        if (folder is null)
            return new ExtractResult(null, null);
        if (work.IsFavorite)
            store.SetFavorite([folder.Id], true);
        if (work.Tags.Count > 0)
            store.SetWorkTags(folder.Id, folder.Tags.Union(work.Tags, StringComparer.OrdinalIgnoreCase).ToList());
        if (work.AgeRatingIsManual && !folder.AgeRatingIsManual)
            store.SetAgeRatingManually(folder.Id, work.AgeRating);
        // 元の ZIP はごみ箱へ（2026-10-30 ユーザー決定: 展開した後は削除してよい）。保管フォルダーなどで消せなければ解除だけにする
        var deletePlan = PlanDelete(work, roots);
        var deleteError = deletePlan.IsValid ? Delete(work, deletePlan) : deletePlan.Error;
        if (deleteError is not null)
            store.ExcludeWorks([work.Id]);
        return new ExtractResult(null, ListWorks([folder.Id]).FirstOrDefault() ?? folder, deleteError is null, deleteError);
    }

    // ---- お気に入り・タグ（§5.3） ----

    /// <summary>★評価（2026-11-22。0 で外す）。</summary>
    public void SetRating(IReadOnlyCollection<WorkSummary> works, int rating) => store.SetRating(works.Select(w => w.Id).ToList(), rating);

    /// <summary>色ラベル（2026-11-22。None で外す）。</summary>
    public void SetColorLabel(IReadOnlyCollection<WorkSummary> works, ColorLabel label) => store.SetColorLabel(works.Select(w => w.Id).ToList(), label);

    public void SetFavorite(IReadOnlyCollection<WorkSummary> works, bool favorite) =>
        store.SetFavorite(works.Select(w => w.Id).ToList(), favorite);

    /// <summary>受信箱の「残す」: 確認した日時を記録する（null で受信箱に戻す）。ファイルは変えない。</summary>
    public void SetReviewed(IReadOnlyCollection<WorkSummary> works, DateTime? reviewedAt) =>
        store.SetReviewed(works.Select(w => w.Id).ToList(), reviewedAt);

    /// <summary>作品のタグを置き換える。使えない名前があれば、何も変えずに理由を返す。</summary>
    public string? SetWorkTags(WorkSummary work, IReadOnlyList<string> names)
    {
        foreach (var name in names)
        {
            if (TagNames.Validate(name) is { } error)
                return $"「{name}」: {error}";
        }
        store.SetWorkTags(work.Id, names);
        return null;
    }

    /// <summary>
    /// 複数の作品のタグをまとめて変える（§5.3 一括編集）。各作品のタグ = all ＋（その作品のタグのうち keepPartial にあるもの）。
    /// 使えない名前があれば、何も変えずに理由を返す。
    /// </summary>
    public string? SetTagsForWorks(IReadOnlyCollection<WorkSummary> works, IReadOnlyList<string> all, IReadOnlyList<string> keepPartial)
    {
        foreach (var name in all)
        {
            if (TagNames.Validate(name) is { } error)
                return $"「{name}」: {error}";
        }
        var keep = keepPartial.Select(TagNames.Key).ToHashSet(StringComparer.Ordinal);
        store.SetWorkTags(works.ToDictionary(
            w => w.Id,
            w => (IReadOnlyList<string>)all.Concat(w.Tags.Where(t => keep.Contains(TagNames.Key(t)))).ToList()));
        return null;
    }

    public IReadOnlyList<(string Name, int Count)> GetTags() => store.GetTags();

    public IReadOnlyList<TagInfo> GetTagInfos() => store.GetTagInfos();

    /// <summary>タグの付け方ごとの数（タグ別に出すタグを選ぶ）。</summary>
    public TagOriginCounts GetTagOriginCounts() => store.GetTagOriginCounts();

    /// <summary>フォルダー名・ファイル名から自動で付けたタグを、作品からすべて外す（2026-11-24。CatalogStore.RemoveAutoTags）。</summary>
    public int RemoveAutoTags() => store.RemoveAutoTags();

    /// <summary>
    /// タグの一覧の件数を、DB で数えずに手元の作品から数える（起動のキャッシュから出すとき。2026-11-12）。
    /// 並びは DB で数えたときと同じ（件数の多い順、同じなら名前の順）。
    /// </summary>
    public IReadOnlyList<TagInfo> GetTagInfos(IReadOnlyDictionary<string, int> countsByKey) =>
        WithCounts(store.GetTagInfos(withCounts: false), countsByKey);

    /// <summary>タグの一覧（件数なし。名前の順）。件数は WithCounts で手元の作品から付ける。</summary>
    public IReadOnlyList<TagInfo> GetTagInfosWithoutCounts() => store.GetTagInfos(withCounts: false);

    /// <summary>タグに件数を付けて、件数の多い順（同じなら名前の順）に並べる。</summary>
    public static IReadOnlyList<TagInfo> WithCounts(IEnumerable<TagInfo> tags, IReadOnlyDictionary<string, int> countsByKey) =>
        [.. tags.Select(t => t with { Count = countsByKey.GetValueOrDefault(TagNames.Key(t.Name)) })
            .OrderByDescending(t => t.Count).ThenBy(t => t.Name, StringComparer.Ordinal)];

    /// <summary>タグの名前を変える。ほかのタグ（とその別名）と同じ名前になるときは、統合を使うよう理由を返す。</summary>
    public string? RenameTag(TagInfo tag, string newName)
    {
        if (TagNames.Validate(newName) is { } error)
            return error;
        var key = TagNames.Key(newName);
        if (store.GetTagInfos(withCounts: false).FirstOrDefault(t => t.Id != tag.Id
                && (TagNames.Key(t.Name) == key || t.Aliases.Any(a => TagNames.Key(a) == key))) is { } other)
            return $"「{other.Name}」と同じ名前になります。まとめるときは「統合」を使ってください";
        store.RenameTag(tag.Id, newName);
        return null;
    }

    /// <summary>タグ source を、名前 targetName の既存のタグに統合する。統合先がなければ理由を返す。</summary>
    public string? MergeTag(TagInfo source, string targetName)
    {
        var key = TagNames.Key(targetName);
        var target = store.GetTagInfos(withCounts: false).FirstOrDefault(t => TagNames.Key(t.Name) == key);
        if (target is null)
            return "統合先には、今あるタグの名前を入力してください";
        if (target.Id == source.Id)
            return "同じタグには統合できません";
        store.MergeTag(source.Id, target.Id);
        return null;
    }

    public void DeleteTag(TagInfo tag) => store.DeleteTag(tag.Id);

    public void RemoveTagAliases(TagInfo tag) => store.RemoveTagAliases(tag.Id);

    // ---- フォルダー設定・年齢区分（§5.1 / §5.9） ----

    public FolderPolicyResolver GetFolderPolicies() => new(store.GetFolderSettings());

    /// <summary>形式・音楽フォルダーを付けたあと、まだ走査し終えていないルートの ID（v0.52.0）。</summary>
    public IReadOnlyList<string> GetRootsNeedingRescan() => store.GetRootsScannedBeforeFormatChange();

    /// <summary>フォルダーに設定を付ける（null の項目は親から受け継ぐ）。</summary>
    public void SetFolderSetting(FolderSetting setting) => store.SetFolderSetting(setting);

    /// <summary>作品に年齢区分を直接付ける。null ならフォルダーの既定に戻す。</summary>
    public void SetWorkAgeRating(WorkSummary work, AgeRating? rating) => store.SetAgeRatingManually(work.Id, rating);

    /// <summary>複数の作品の年齢区分をまとめて変える（null はフォルダーの既定に戻す）。</summary>
    public void SetWorkAgeRatings(IReadOnlyCollection<WorkSummary> works, AgeRating? rating) =>
        store.SetAgeRatingManually(works.Select(w => w.Id).ToList(), rating);

    /// <summary>保管フォルダーの作品なら、変更できない理由。DB の今の設定で判定する（一覧を読んだ後に変わっても見逃さない）。</summary>
    public string? KeptReason(WorkSummary work)
    {
        var policy = GetFolderPolicies().Resolve(work.RootId, work.SourcePath);
        if (policy.Handling != FolderHandling.Keep)
            return null;
        var from = string.IsNullOrEmpty(policy.HandlingFrom) ? "ルート" : $"「{policy.HandlingFrom}」";
        return $"保管フォルダーの作品は変更しません（{from}が保管に設定されています）";
    }

    /// <summary>
    /// 名前に品番（ABC-123 など）がある作品のタイトルを、今の読み取りの規則で読み直す（v1.14.1。それまでは品番をタイトルから外していた）。
    /// ディスクは走査せず DB のパスから読む。手で決めたタイトル・ZIP の中から読んだタイトル（ZIP は除く）・束は変えない。置き換えた数を返す。
    /// </summary>
    public int RefreshProductCodeTitles()
    {
        var parser = CreateNameParser();
        var titles = store.ListWorks(null)
            .Where(w => w.Unit is WorkUnit.File or WorkUnit.Folder
                && !(w.Unit == WorkUnit.File && FileClassifier.Classify(w.SourcePath) == FileCategory.Archive)
                && NameParser.HasProductCode(Path.GetFileName(w.SourcePath)))
            .Select(w => (w.Id, Title: parser.Parse(w.SourcePath, w.Unit).Title))
            .ToList();
        return store.UpdateTitlesUnlessLocked(titles);
    }

    /// <summary>DB のパターン設定（無効にした組み込み・ユーザー定義）からパーサーを作る。</summary>
    private NameParser CreateNameParser()
    {
        var (disabled, user) = store.GetNamingPatterns();
        return new NameParser(disabled, user.Select(p => new UserPattern(p.Id, p.Name, p.Regex, p.Enabled)));
    }

    public void SetPatternEnabled(string patternId, bool enabled) => store.SetBuiltinPatternEnabled(patternId, enabled);

    /// <summary>ユーザー定義パターンを登録する。正規表現が不正ならエラー文を返す。</summary>
    public string? AddUserPattern(string name, string regex)
    {
        if (string.IsNullOrWhiteSpace(name))
            return "名前を入力してください";
        if (!NameParser.TryCompile(regex, out _, out var error))
            return "正規表現が不正です: " + error;
        store.AddUserPattern(name.Trim(), regex);
        return null;
    }

    /// <summary>作品を開くときのフルパス。ルートがオンラインでなければ null。</summary>
    public static string? ResolveWorkPath(WorkSummary work, IReadOnlyList<RootStatus> roots)
    {
        var root = roots.FirstOrDefault(r => r.Root.Id == work.RootId);
        // ファイルの束（v0.44.0）は束の名前のファイルが無いので、束のあるフォルダー
        return root is { State: RootState.Online, CurrentPath: { } path } ? Path.Combine(path, ContainerOf(work)) : null;
    }

    /// <summary>
    /// フルパスのファイル・フォルダーにあたる作品（ほかのアプリから開くとき。v1.13.0）。ライブラリの外なら null。
    /// 作品そのもの → それを含むフォルダーの作品（深いものを優先）→ 同じフォルダーで名前の頭がそろった束の作品、の順に探す。
    /// </summary>
    public static WorkSummary? FindWorkByPath(string path, IEnumerable<WorkSummary> works, IReadOnlyList<RootStatus> roots)
    {
        var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        var list = works as IReadOnlyCollection<WorkSummary> ?? works.ToList();
        foreach (var root in roots)
        {
            if (RelativeToRoot(full, root) is not { } relative)
                continue;
            WorkSummary? best = null;
            var bestScore = -1;
            foreach (var work in list)
            {
                if (work.RootId != root.Root.Id)
                    continue;
                var score = MatchScore(work, relative);
                if (score > bestScore)
                    (best, bestScore) = (work, score);
            }
            if (best is not null)
                return best;
        }
        return null;
    }

    /// <summary>
    /// いくつものフルパスにあたる作品をまとめて探す（2026-12-16。キーは渡したパス）。作品そのものか、同じフォルダーで名前の頭がそろった束の作品だけで、
    /// 中にそのファイルのあるフォルダーの作品は入れない。作品は何十万件もあるので、1 つずつ <see cref="FindWorkByPath"/> で探さず、一覧を 1 回だけなめる。
    /// </summary>
    public static Dictionary<string, WorkSummary> FindWorksByPath(IReadOnlyCollection<string> paths, IEnumerable<WorkSummary> works, IReadOnlyList<RootStatus> roots)
    {
        var exact = new Dictionary<string, WorkSummary>(StringComparer.OrdinalIgnoreCase);
        var groups = new Dictionary<string, WorkSummary>(StringComparer.OrdinalIgnoreCase);
        var wanted = new Dictionary<string, (Dictionary<string, string> Paths, ILookup<string, (string Name, string Path)> Folders)>(StringComparer.Ordinal);
        foreach (var root in roots)
        {
            var inside = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var path in paths)
                if (RelativeToRoot(Path.TrimEndingDirectorySeparator(Path.GetFullPath(path)), root) is { Length: > 0 } relative)
                    inside[relative] = path;
            if (inside.Count > 0)
                wanted[root.Root.Id] = (inside, inside.ToLookup(p => Path.GetDirectoryName(p.Key) ?? "", p => (Path.GetFileName(p.Key), p.Value), StringComparer.OrdinalIgnoreCase));
        }
        if (wanted.Count == 0)
            return exact;
        foreach (var work in works)
        {
            if (!wanted.TryGetValue(work.RootId, out var root))
                continue;
            if (root.Paths.TryGetValue(work.SourcePath, out var path))
                exact[path] = work;
            else if (work.Unit == WorkUnit.Group)
            {
                var name = Path.GetFileName(work.SourcePath);
                foreach (var file in root.Folders[Path.GetDirectoryName(work.SourcePath) ?? ""])
                    if (file.Name.StartsWith(name, StringComparison.OrdinalIgnoreCase)
                        && (!groups.TryGetValue(file.Path, out var other) || other.SourcePath.Length < work.SourcePath.Length))
                        groups[file.Path] = work;
            }
        }
        foreach (var (path, work) in groups)
            exact.TryAdd(path, work);
        return exact;
    }

    /// <summary>パスがどれかの（接続している）ルートの中にあるか。</summary>
    public static bool IsInRoots(string path, IReadOnlyList<RootStatus> roots)
    {
        var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        return roots.Any(r => RelativeToRoot(full, r) is not null);
    }

    /// <summary>
    /// フォルダー（フルパス）の直下にある、1 ファイルの作品（キーはファイルのフルパス）。
    /// エクスプローラーから開いたファイルと同じフォルダーのファイルを並べるとき、ライブラリにあるものはその作品として開く（2026-11-21）。
    /// </summary>
    public static Dictionary<string, WorkSummary> FileWorksInFolder(string folder, IEnumerable<WorkSummary> works, IReadOnlyList<RootStatus> roots)
    {
        var result = new Dictionary<string, WorkSummary>(StringComparer.OrdinalIgnoreCase);
        var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder));
        var list = works as IReadOnlyCollection<WorkSummary> ?? works.ToList();
        foreach (var root in roots)
        {
            if (root is not { State: RootState.Online, CurrentPath: { } rootPath })
                continue;
            var relative = string.Equals(full, Path.TrimEndingDirectorySeparator(Path.GetFullPath(rootPath)), StringComparison.OrdinalIgnoreCase)
                ? "" : RelativeToRoot(full, root);
            if (relative is null)
                continue;
            foreach (var work in list)
            {
                if (work.RootId == root.Root.Id && work.Unit == WorkUnit.File
                    && string.Equals(Path.GetDirectoryName(work.SourcePath) ?? "", relative, StringComparison.OrdinalIgnoreCase))
                    result.TryAdd(Path.Combine(full, Path.GetFileName(work.SourcePath)), work);
            }
        }
        return result;
    }

    /// <summary>フルパスの、ルートからの相対パス（ルートの中になければ・ルートが接続していなければ null）。</summary>
    private static string? RelativeToRoot(string full, RootStatus root)
    {
        if (root is not { State: RootState.Online, CurrentPath: { } rootPath })
            return null;
        var prefix = Path.GetFullPath(rootPath);
        if (!Path.EndsInDirectorySeparator(prefix))
            prefix += Path.DirectorySeparatorChar;
        return full.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) ? full[prefix.Length..] : null;
    }

    /// <summary>作品が relative（ルートからのパス）にあたるか。あたらなければ -1、あたれば近いほど大きい値。</summary>
    private static int MatchScore(WorkSummary work, string relative)
    {
        if (string.Equals(work.SourcePath, relative, StringComparison.OrdinalIgnoreCase))
            return int.MaxValue;
        switch (work.Unit)
        {
            case WorkUnit.Folder:
                return work.SourcePath.Length > 0 && relative.StartsWith(work.SourcePath + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
                    ? work.SourcePath.Length : -1;
            case WorkUnit.Group:
                var folder = Path.GetDirectoryName(work.SourcePath) ?? "";
                return string.Equals(Path.GetDirectoryName(relative) ?? "", folder, StringComparison.OrdinalIgnoreCase)
                    && Path.GetFileName(relative).StartsWith(Path.GetFileName(work.SourcePath), StringComparison.OrdinalIgnoreCase)
                    ? work.SourcePath.Length : -1;
            default:
                return -1;
        }
    }

    // ---- 入れる先へ移す（§5.10 / §5.11。v0.79.0 の受信箱の「入れる先」。v0.81.0 で移動先プリセット・移動の計画を消した） ----

    /// <summary>移せない理由（保管フォルダーの作品・ゲーム）。移せるなら null。</summary>
    public string? MoveBlockReason(WorkSummary work) =>
        KeptReason(work) ?? (work.Kind == MediaKind.Game ? "ゲームはアプリで移しません（§5.8）" : null);

    /// <summary>
    /// 入れる先へ移すときの移し方を作って検査する（§5.11 ①②。ファイルは変えない）。newFolder は「新しいフォルダーを作って入れる」の名前
    /// （入れる先の中に作る。名前に使えない文字は止める）。
    /// </summary>
    public MovePreview PreviewMoveTo(WorkSummary work, string rootId, string relativePath, IReadOnlyList<RootStatus> roots, string? newFolder = null)
    {
        if (MoveBlockReason(work) is { } blocked)
            return MovePreview.Invalid(blocked);
        var root = roots.FirstOrDefault(r => r.Root.Id == rootId);
        var folder = root is { State: RootState.Online, CurrentPath: { } path } ? Path.Combine(path, relativePath) : null;
        return MovePlanner.Plan(RootPathOf(work, roots), work.SourcePath, work.Unit, AssetPaths(work), folder, newFolder,
            new HashSet<string>(StringComparer.OrdinalIgnoreCase));
    }

    /// <summary>移す処理の部品（テストで空き容量・同じドライブかを差し替える）。</summary>
    public IMoveEnvironment MoveEnvironment { get; init; } = FileSystemMoveEnvironment.Instance;

    /// <summary>テスト用: 別ドライブへのコピーで 1 ファイルを書き終えるたびに呼ぶ。</summary>
    public Action<string>? AfterFileCopied { get; init; }

    /// <summary>
    /// 完全バックアップでバックアップ元のファイル ID を読む部品（2026-11-20 段階④。null なら読まない。アプリでは NTFS のファイル ID、テストでは差し替える）。
    /// </summary>
    public IFileIdReader? FileIds { get; init; }

    /// <summary>
    /// 作品を入れる先のフォルダー（ルートと相対パス。newFolder があればその中に作るフォルダー）へすぐ移す（§5.11 ③〜⑥）。
    /// 直前に検査し（保管・ゲーム・衝突・ドライブ）、ジャーナルに残して移し、成功したら DB を移動先のルート・パスに付け替える
    /// （作品 ID・タグ・手動の値は保つ）。上書きはしない。busy は再生中・表示中の作品（延期する）。結果の Error が null なら成功。
    /// </summary>
    public MoveResult MoveWorkTo(WorkSummary work, string rootId, string relativePath, IReadOnlyList<RootStatus> roots,
        bool busy = false, IProgress<long>? progress = null, CancellationToken cancellationToken = default, string? newFolder = null) =>
        ChangingFiles(() => MoveWorkToCore(work, rootId, relativePath, roots, busy, progress, newFolder, cancellationToken));

    private MoveResult MoveWorkToCore(WorkSummary work, string rootId, string relativePath, IReadOnlyList<RootStatus> roots,
        bool busy, IProgress<long>? progress, string? newFolder, CancellationToken cancellationToken)
    {
        if (journal is null)
            return new MoveResult("ファイル操作の記録先が設定されていません");
        if (busy)
            return new MoveResult("再生中・表示中のため延期しました（閉じてからもう一度実行してください）");
        var preview = PreviewMoveTo(work, rootId, relativePath, roots, newFolder);
        if (!preview.IsValid)
            return new MoveResult(preview.Error);
        var executor = new MoveExecutor(journal, MoveEnvironment) { AfterFileCopied = AfterFileCopied };
        var result = executor.Execute(preview.Moves, progress, cancellationToken);
        if (!result.Succeeded)
            return result;

        var sourceRoot = RootPathOf(work, roots)!;
        var targetRoot = roots.First(r => r.Root.Id == rootId).CurrentPath!;
        var moves = preview.Moves.Select(m => (Path.GetRelativePath(sourceRoot, m.From), Path.GetRelativePath(targetRoot, m.To))).ToList();
        // ファイルの束は束の名前のファイルが無いので、移した先のフォルダーと束の名前から作る
        var newSource = work.Unit == WorkUnit.Group
            ? Path.Combine(Path.GetDirectoryName(moves[0].Item2) ?? "", Path.GetFileName(work.SourcePath))
            : moves[0].Item2;
        var parsed = CreateNameParser().Parse(newSource, work.Unit);
        var title = work.Unit == WorkUnit.Group ? FolderFormats.TitleOf(Path.GetFileName(newSource)) : parsed.Title;
        try
        {
            RetryWhileBusy(() => store.RelocateWork(work.Id, WithGroupPath(work, moves, newSource), title, parsed.Facts, rootId));
        }
        catch (Exception ex) when (ex is SqliteException or InvalidOperationException)
        {
            return new MoveResult(null, $"移動しましたが、DB の更新に失敗しました（再走査で反映されます）: {ex.Message}");
        }
        return result;
    }

    /// <summary>
    /// 新着の整理で移すとき、フォルダーの作品は中身だけを移すか（2026-11-22 ユーザー指摘「整理で移動したとき、フォルダごと移動してる節がある。
    /// 中身のファイルだけを移動してほしい」・同日の回答「新着の整理の移動だけ・本はそのまま」）。画像だけのフォルダー（1 冊の本）はフォルダーのまま。
    /// </summary>
    public static bool MovesContents(WorkSummary work, IReadOnlyList<RootStatus> roots) =>
        work.Unit == WorkUnit.Folder && work.Policy.Handling == FolderHandling.Inbox
        && RootPathOf(work, roots) is { } root && !MovePlanner.IsImageBook(Path.Combine(root, work.SourcePath));

    /// <summary>
    /// フォルダーの作品の中身（直下のファイル・フォルダー）だけを入れる先へ移す。空になった元のフォルダーは消し、作品は DB から外す
    /// （中身は呼ぶ側が入れる先を走査して作品にする。結果の ContentsMovedTo）。上書きはしない。
    /// </summary>
    public MoveResult MoveFolderContentsTo(WorkSummary work, string rootId, string relativePath, IReadOnlyList<RootStatus> roots,
        bool busy = false, IProgress<long>? progress = null, CancellationToken cancellationToken = default, string? newFolder = null) =>
        ChangingFiles(() =>
        {
            if (journal is null)
                return new MoveResult("ファイル操作の記録先が設定されていません");
            if (busy)
                return new MoveResult("再生中・表示中のため延期しました（閉じてからもう一度実行してください）");
            if (MoveBlockReason(work) is { } blocked)
                return new MoveResult(blocked);
            var root = roots.FirstOrDefault(r => r.Root.Id == rootId);
            var folder = root is { State: RootState.Online, CurrentPath: { } path } ? Path.Combine(path, relativePath) : null;
            var preview = MovePlanner.PlanContents(RootPathOf(work, roots), work.SourcePath, folder, newFolder, new HashSet<string>(StringComparer.OrdinalIgnoreCase));
            if (!preview.IsValid)
                return new MoveResult(preview.Error);
            var result = new MoveExecutor(journal, MoveEnvironment) { AfterFileCopied = AfterFileCopied }.Execute(preview.Moves, progress, cancellationToken);
            if (!result.Succeeded)
                return result;
            var source = Path.Combine(RootPathOf(work, roots)!, work.SourcePath);
            string? leftover = result.Leftover;
            try
            {
                if (Directory.Exists(source) && !Directory.EnumerateFileSystemEntries(source).Any())
                    Directory.Delete(source);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                leftover ??= $"空になった元のフォルダー「{Path.GetFileName(source)}」を消せませんでした: {ex.Message}";
            }
            try
            {
                RetryWhileBusy(() => store.RemoveWork(work.Id));
            }
            catch (Exception ex) when (ex is SqliteException or InvalidOperationException)
            {
                leftover ??= $"中身は移しましたが、DB の更新に失敗しました（再走査で反映されます）: {ex.Message}";
            }
            var target = newFolder is null ? relativePath : Path.Combine(relativePath, newFolder);
            return new MoveResult(null, leftover) { ContentsMovedTo = target };
        });

    /// <summary>中断した操作（ジャーナルが途中で終わっているもの）。</summary>
    /// 途中で止まったバックアップへのコピーは自動で片付けて出さない（2026-11-23 ユーザー指摘「バックアップで途中で止まった操作が高頻度で出る」）。
    public IReadOnlyList<InterruptedOperation> FindInterrupted() => journal is null ? [] : JournalRecovery.FindAndAutoResolve(journal);

    /// <summary>中断した操作の途中のコピーを消して片付ける。</summary>
    public string? CleanUpInterrupted(InterruptedOperation operation) =>
        journal is null ? "ファイル操作の記録先が設定されていません" : JournalRecovery.CleanUp(operation, journal);

    /// <summary>中断した操作を確かめたことにする（ファイルには触れない）。</summary>
    public void ResolveInterrupted(InterruptedOperation operation)
    {
        if (journal is not null)
            JournalRecovery.Resolve(operation, journal);
    }

    /// <summary>今の時刻（テストで期限を進める）。</summary>
    public Func<DateTime> UtcNow { get; init; } = () => DateTime.UtcNow;

    // ---- 完全バックアップ（v1.2.0。2026-11-06 ユーザー決定: どのフォルダーでも・押したときだけ・要らないものはすぐごみ箱へ・中身が違うものは置き換える） ----

    public IReadOnlyList<MirrorPair> GetMirrorPairs() => store.GetMirrorPairs();

    public IReadOnlyDictionary<string, BackupRun> GetMirrorRuns() => store.GetMirrorRuns();

    /// <summary>比べた結果、変えるものがなかった（比べたので、実行した記録を残す。2026-11-20 段階④から、同じだったファイルのファイル ID も残す）。</summary>
    public void RecordMirrorChecked(IEnumerable<MirrorPreview> previews)
    {
        foreach (var preview in previews)
        {
            var unreadable = preview.Plan?.Unreadable.Count ?? 0;
            store.RecordMirrorRun(preview.Pair.Id, unreadable > 0 ? BackupRun.Partial : BackupRun.Done, UtcNow(), RunDetail(0, unreadable));
            if (preview.Plan is { } plan)
                RememberMirrorFiles(preview.Pair.Id, plan, _ => false);
        }
    }

    /// <summary>
    /// 行ったあとで、バックアップ先と同じになったバックアップ元のファイル（相対パス・大きさ・更新日時・ファイル ID）を記録する（2026-11-20 段階④。
    /// 次に比べるとき、同じ ID が別の場所にあれば移す）。notDone はできなかった・行わなかったもの。ファイル ID を使えなかったときは前の記録を消す。
    /// 記録は手がかりなので、書けなくてもバックアップの結果は変えない。
    /// </summary>
    private void RememberMirrorFiles(string pairId, BackupSyncPlan plan, Func<string, bool> notDone)
    {
        if (FileIds is null)
            return;
        var history = plan.SourceSerial is { } serial ? new MirrorFileHistory(serial, [.. plan.SourceFiles.Where(f => !notDone(f.Path))]) : null;
        try
        {
            RetryWhileBusy(() => store.ReplaceMirrorFiles(pairId, history));
        }
        catch (Exception ex) when (ex is SqliteException or InvalidOperationException)
        {
            // 次は規則 3〜6 だけで突き合わせる
        }
    }

    /// <summary>前回の記録（読めなければ null。規則 2 を使わずに比べる）。</summary>
    private MirrorFileHistory? ReadMirrorFiles(string pairId)
    {
        try
        {
            return store.GetMirrorFiles(pairId);
        }
        catch (SqliteException)
        {
            return null;
        }
    }

    /// <summary>一部できなかったときの内訳（なければ null）。読めないフォルダーの中は比べていないので、できたとは言わない。</summary>
    private static string? RunDetail(int failed, int unreadable)
    {
        var parts = new List<string>();
        if (failed > 0)
            parts.Add($"できなかった {failed:N0} 件");
        if (unreadable > 0)
            parts.Add($"読めない {unreadable:N0} 件");
        return parts.Count == 0 ? null : string.Join("・", parts);
    }

    // ---- 中身の照合（2026-11-10 ユーザー希望「壊れたファイルに気づかないは直してください」。どちらが壊れたかは分からないので、直さずに知らせる） ----

    public IReadOnlyDictionary<string, MirrorVerification> GetMirrorVerifications() => store.GetMirrorVerifications();

    public IReadOnlyList<MirrorVerifyProblem> GetMirrorVerifyProblems() => store.GetMirrorVerifyProblems();

    /// <summary>「確認した」: 一覧から外す（ファイルには触れない）。</summary>
    public void DismissMirrorVerifyProblem(MirrorVerifyProblem problem) => store.RemoveMirrorVerifyProblem(problem.PairId, problem.Path);

    /// <summary>照合の計画（ファイルは読まない）。前回が途中なら、restart でなければ続きだけを返す。</summary>
    public MirrorVerifyPreview PlanMirrorVerify(MirrorPair pair, bool restart = false, CancellationToken cancellationToken = default)
    {
        MirrorVerifyPreview Fail(string? source, string? target, string? reason) => new(pair, source, target, reason, [], false, 0, []);
        var (source, sourceReason) = MirrorFolderOf(pair.SourceVolumeId, pair.SourcePath, "バックアップ元");
        if (source is null)
            return Fail(null, null, sourceReason);
        var (target, targetReason) = MirrorFolderOf(pair.TargetVolumeId, pair.TargetPath, "バックアップ先");
        if (target is null)
            return Fail(source, null, targetReason);
        var same = new List<(string Path, long Bytes)>();
        var plan = BackupSync.Plan(source, target, cancellationToken, same, exclusions: new BackupExclusions(pair.Excludes)); // 2026-11-20 段階⑤: 除外したものは照合もしない
        if (plan.Unreadable.Contains("（バックアップ元のフォルダー）"))
            return Fail(source, target, "バックアップ元のフォルダーが読めません");
        // 続きから行えるよう、毎回同じ順に並べる
        same.Sort((a, b) => string.CompareOrdinal(a.Path, b.Path));
        var cursor = restart ? null : store.GetMirrorVerifications().GetValueOrDefault(pair.Id)?.Cursor;
        var files = cursor is null ? same : same.Where(f => string.CompareOrdinal(f.Path, cursor) > 0).ToList();
        return new MirrorVerifyPreview(pair, source, target, null, files, cursor is not null, plan.CopyFiles + plan.ExtraFiles + plan.Different.Count + plan.RenameFiles, plan.Unreadable);
    }

    /// <summary>
    /// 両方のファイルを読み比べる（ファイルは変えない。UI スレッドの外で呼ぶ）。見つけた問題はすぐ記録し、済んだ場所も数秒ごとに記録するので、
    /// 中止してもアプリが落ちても続きから行える。ドライブが外れたら、残りを問題にせずに止める。
    /// </summary>
    public MirrorVerifyResult RunMirrorVerify(MirrorVerifyPreview preview, IProgress<BackupCopyProgress>? progress = null, CancellationToken cancellationToken = default)
    {
        var id = preview.Pair.Id;
        if (preview.SourceFolder is not { } source || preview.TargetFolder is not { } target)
            return new MirrorVerifyResult(0, 0, 0, 0, Stopped: preview.Error ?? "行えません");
        if (!preview.Resuming)
            store.BeginMirrorVerify(id);
        var meter = new CopyMeter(progress, preview.Files.Count, preview.TotalBytes);
        var watch = System.Diagnostics.Stopwatch.StartNew();
        int done = 0, problems = 0, changed = 0;
        string? last = null;
        MirrorVerifyResult Finish(string state, string? detail, bool cancelled = false, string? stopped = null)
        {
            if (last is not null)
                store.AdvanceMirrorVerify(id, last);
            store.FinishMirrorVerify(id, state, UtcNow(), detail);
            return new MirrorVerifyResult(done, problems, store.GetMirrorVerifyProblems().Count(p => p.PairId == id), changed, cancelled, stopped);
        }
        foreach (var (path, bytes) in preview.Files)
        {
            if (cancellationToken.IsCancellationRequested)
                return Finish(BackupRun.Cancelled, null, cancelled: true);
            (VerifyOutcome Outcome, string? Detail) result;
            try
            {
                result = ContentVerifier.Compare(Path.Combine(source, path), Path.Combine(target, path), meter.Bytes(path), cancellationToken);
            }
            catch (OperationCanceledException)
            {
                return Finish(BackupRun.Cancelled, null, cancelled: true);
            }
            if (result.Outcome != VerifyOutcome.Same && (!Directory.Exists(source) || !Directory.Exists(target)))
            {
                var missing = Directory.Exists(source) ? "バックアップ先" : "バックアップ元";
                return Finish(BackupRun.Cancelled, $"{missing}のドライブが見つからなくなりました", stopped: $"{missing}のドライブが見つからなくなりました");
            }
            if (result.Outcome == VerifyOutcome.Changed)
                changed++;
            else if (KindOf(result.Outcome) is { } kind)
            {
                problems++;
                store.AddMirrorVerifyProblem(id, path, kind, result.Detail, UtcNow());
            }
            done++;
            last = path;
            meter.Finish(1, bytes);
            if (watch.Elapsed.TotalSeconds >= 5)
            {
                store.AdvanceMirrorVerify(id, path);
                watch.Restart();
            }
        }
        var skipped = new List<string>();
        if (preview.NotCompared > 0)
            skipped.Add($"揃っていない {preview.NotCompared:N0} 件");
        if (preview.Unreadable.Count > 0)
            skipped.Add($"読めないフォルダー {preview.Unreadable.Count:N0} 件");
        if (changed > 0)
            skipped.Add($"照合中に変わった {changed:N0} 件");
        return Finish(skipped.Count > 0 ? BackupRun.Partial : BackupRun.Done, skipped.Count > 0 ? string.Join("・", skipped) : null);
    }

    private static string? KindOf(VerifyOutcome outcome) => outcome switch
    {
        VerifyOutcome.Different => MirrorVerifyProblem.Different,
        VerifyOutcome.SourceUnreadable => MirrorVerifyProblem.SourceUnreadable,
        VerifyOutcome.TargetUnreadable => MirrorVerifyProblem.TargetUnreadable,
        _ => null,
    };

    public void RemoveMirrorPair(string id) => store.RemoveMirrorPair(id);

    /// <summary>
    /// 完全バックアップの組を足す。失敗したら理由を返す。バックアップ先はライブラリのルート・ほかの完全バックアップと
    /// 重ならないこと（バックアップ先の中身を消すので、ほかの仕組みが扱う場所は選ばせない）。バックアップ先にドライブのいちばん上は選べない。
    /// </summary>
    public string? AddMirrorPair(string sourceFolder, string targetFolder)
    {
        var source = Path.TrimEndingDirectorySeparator(Path.GetFullPath(sourceFolder));
        var target = Path.TrimEndingDirectorySeparator(Path.GetFullPath(targetFolder));
        if (!Directory.Exists(source))
            return "バックアップ元のフォルダーが見つかりません";
        if (!Directory.Exists(target))
            return "バックアップ先のフォルダーが見つかりません";
        if (!volumes.TryLocate(source, out var sourceVolume, out var sourceRelative))
            return "バックアップ元のドライブは選べません（ネットワークドライブ等は未対応）";
        if (!volumes.TryLocate(target, out var targetVolume, out var targetRelative))
            return "バックアップ先のドライブは選べません（ネットワークドライブ等は未対応）";
        var sourceKey = CatalogStore.PathKey(sourceRelative);
        var targetKey = CatalogStore.PathKey(targetRelative);
        if (targetKey.Length == 0)
            return "バックアップ先にドライブのいちばん上は選べません（中にフォルダーを作って選んでください）";
        bool Overlaps(string volumeA, string keyA, string volumeB, string keyB) =>
            string.Equals(volumeA, volumeB, StringComparison.OrdinalIgnoreCase) && (IsSameOrUnder(keyA, keyB) || IsSameOrUnder(keyB, keyA));
        if (Overlaps(sourceVolume.VolumeId, sourceKey, targetVolume.VolumeId, targetKey))
            return "バックアップ元とバックアップ先が同じか、片方がもう片方の中にあります";
        foreach (var root in store.GetRoots())
        {
            if (Overlaps(targetVolume.VolumeId, targetKey, root.VolumeId, CatalogStore.PathKey(root.RelativeRoot)))
                return $"バックアップ先がライブラリのフォルダー「{root.DisplayName}」と重なっています（バックアップ先はライブラリの外にしてください）";
        }
        foreach (var mirror in store.GetMirrorPairs())
        {
            if (Overlaps(targetVolume.VolumeId, targetKey, mirror.TargetVolumeId, CatalogStore.PathKey(mirror.TargetPath)))
                return "バックアップ先が、ほかの完全バックアップのバックアップ先と重なっています";
            if (Overlaps(targetVolume.VolumeId, targetKey, mirror.SourceVolumeId, CatalogStore.PathKey(mirror.SourcePath)))
                return "バックアップ先が、ほかの完全バックアップのバックアップ元と重なっています";
            if (Overlaps(sourceVolume.VolumeId, sourceKey, mirror.TargetVolumeId, CatalogStore.PathKey(mirror.TargetPath)))
                return "バックアップ元が、ほかの完全バックアップのバックアップ先と重なっています";
        }
        store.AddMirrorPair(sourceVolume, sourceRelative, targetVolume, targetRelative);
        return null;
    }

    /// <summary>ボリューム＋相対パスの今の場所。未接続・見つからないときは null と理由（what は「バックアップ元」「バックアップ先」）。</summary>
    public (string? Path, string? Reason) MirrorFolderOf(string volumeId, string relativePath, string what)
    {
        var volume = volumes.GetMountedVolumes().FirstOrDefault(v => string.Equals(v.VolumeId, volumeId, StringComparison.OrdinalIgnoreCase));
        if (volume is null)
            return (null, $"{what}のドライブが接続されていません");
        var path = relativePath.Length == 0 ? volume.MountPath : Path.Combine(volume.MountPath, relativePath);
        return Directory.Exists(path) ? (Path.TrimEndingDirectorySeparator(path), null) : (null, $"{what}のフォルダーが見つかりません");
    }

    /// <summary>
    /// 完全バックアップの計画（UI スレッドの外で呼ぶ）。バックアップの中身は変えない。比べる前に、バックアップ先の中で前に止まった（中止・強制終了）
    /// コピーの途中のもの（*.mediashelf-partial）だけを、ジャーナルと照らして片付ける（2026-11-20 段階①）。progress には読んだフォルダー・ファイルの数を渡す。
    /// </summary>
    public MirrorPreview PlanMirror(MirrorPair pair, CancellationToken cancellationToken = default, IProgress<BackupScanProgress>? progress = null) =>
        PlanMirrors([pair], cancellationToken, progress).Previews[0];

    /// <summary>
    /// 完全バックアップをまとめて比べる（2026-11-20 完全バックアップの改善の段階⑤。「すべてバックアップ」。UI スレッドの外で呼ぶ。バックアップの中身は変えない）。
    /// バックアップ先のボリュームが同じ組は、置き場（バックアップ先にだけあるもの）を共有して 1 つの計画にする（ある組のバックアップ元から別の組のバックアップ元へ
    /// 移したものも、コピーせずにバックアップ先の中で移す）。比べる前に、それぞれのバックアップ先の中で前に止まったコピーの途中のものを、ジャーナルと照らして片付ける。
    /// バックアップ元とバックアップ先が別のドライブなら両側を同時に読み（段階③）、前回の記録とファイル ID で移したものを見つける（段階④）。組ごとの除外の型も使う（段階⑤）。
    /// バックアップ元のフォルダーが読めない組・バックアップ元が空なのにバックアップ先のものをごみ箱フォルダーへ移すことになる組は、理由を付けて行わない。
    /// progress には読んだフォルダー・ファイルの数（全部の組の合計）を渡す。
    /// </summary>
    public MirrorBatch PlanMirrors(IReadOnlyList<MirrorPair> pairs, CancellationToken cancellationToken = default, IProgress<BackupScanProgress>? progress = null)
    {
        var previews = new MirrorPreview[pairs.Count];
        var ready = new List<(int Index, MirrorPair Pair, string Source, string Target)>();
        for (var i = 0; i < pairs.Count; i++)
        {
            var pair = pairs[i];
            var (source, sourceReason) = MirrorFolderOf(pair.SourceVolumeId, pair.SourcePath, "バックアップ元");
            if (source is null)
            {
                previews[i] = new MirrorPreview(pair, null, null, sourceReason, null, null);
                continue;
            }
            var (target, targetReason) = MirrorFolderOf(pair.TargetVolumeId, pair.TargetPath, "バックアップ先");
            if (target is null)
            {
                previews[i] = new MirrorPreview(pair, source, null, targetReason, null, null);
                continue;
            }
            CleanUpInterruptedCopies(target);
            ready.Add((i, pair, source, target));
        }
        var groups = new List<MirrorGroup>();
        int folders = 0, files = 0;
        foreach (var same in ready.GroupBy(r => r.Pair.TargetVolumeId, StringComparer.OrdinalIgnoreCase))
        {
            var list = same.ToList();
            var members = list.Select(r => new BackupGroupMember(r.Source, r.Target)
            {
                ReadBothAtOnce = r.Pair.SourceVolumeId != r.Pair.TargetVolumeId,
                FileIds = FileIds is null ? null : new BackupFileIds(FileIds, ReadMirrorFiles(r.Pair.Id)),
                Exclusions = new BackupExclusions(r.Pair.Excludes),
            }).ToList();
            var last = default(BackupScanProgress);
            var relay = progress is null ? null : new ProgressRelay<BackupScanProgress>(p =>
            {
                last = p;
                progress.Report(new BackupScanProgress(folders + p.Folders, files + p.Files));
            });
            var result = BackupSync.PlanGroup(members, cancellationToken, relay);
            folders += last.Folders;
            files += last.Files;
            var groupPreviews = new List<MirrorPreview>();
            var prefixes = new List<string>();
            for (var k = 0; k < list.Count; k++)
            {
                var (index, pair, source, target) = list[k];
                previews[index] = result.Plans[k] is { } plan
                    ? new MirrorPreview(pair, source, target, null, plan, MoveEnvironment.FreeSpace(target))
                    : new MirrorPreview(pair, source, target, result.Refusals[k], null, null);
                if (result.Plans[k] is not null)
                {
                    groupPreviews.Add(previews[index]);
                    prefixes.Add(result.PrefixOf(k));
                }
            }
            if (result.Combined is { } combined && groupPreviews.Count > 0)
                groups.Add(new MirrorGroup(groupPreviews, prefixes, combined));
        }
        return new MirrorBatch(previews, groups);
    }

    /// <summary>受け取った値をそのまま渡す（同じスレッドで。Progress&lt;T&gt; のように UI スレッドへ送らない）。</summary>
    private sealed class ProgressRelay<T>(Action<T> report) : IProgress<T>
    {
        public void Report(T value) => report(value);
    }

    /// <summary>完全バックアップの組の除外の型を入れ替える（2026-11-20 段階⑤。前後の空白・空の行・同じ型を除いて残す）。</summary>
    public void SetMirrorExcludes(string pairId, IReadOnlyList<string> patterns) =>
        store.SetMirrorExcludes(pairId, new BackupExclusions(patterns).Patterns);

    /// <summary>
    /// バックアップ先の中へのコピーで途中で止まった（中止・強制終了）操作の、途中のコピー（*.mediashelf-partial）をジャーナルと照らして消す
    /// （2026-11-20 段階①。前は残ったままになり、次の実行で同じもののコピーが「前回の途中のコピーがあります」で毎回失敗した）。
    /// 元が残っているものだけ消し（JournalRecovery.CleanUp と同じ）、片付けた操作はジャーナルに resolved を書く（「途中で止まった操作」から外れる）。
    /// ジャーナルに残っていない途中のコピーは、比べたときに Partials に入り、行う最初に消す。
    /// </summary>
    private void CleanUpInterruptedCopies(string target)
    {
        if (journal is null)
            return;
        var prefix = Path.TrimEndingDirectorySeparator(target) + Path.DirectorySeparatorChar;
        IReadOnlyList<InterruptedOperation> open;
        try
        {
            open = JournalRecovery.Find(journal);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Text.Json.JsonException)
        {
            return; // ジャーナルが読めなければ、比べたときに見つけた分だけ片付ける
        }
        foreach (var operation in open)
        {
            if (operation.CanCleanUp && operation.Last.Moves.Any(m => m.To.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)))
                JournalRecovery.CleanUp(operation, journal);
        }
    }

    /// <summary>
    /// 計画どおりにバックアップ先をバックアップ元と同じにする（2026-11-20 完全バックアップの改善の段階①で順番と古いものの置き場を、段階③で移し方を変えた）。順に:
    /// ⓪ 前に止まったときの途中のコピーを消す → ① 大文字小文字をそろえる・フォルダーごと移す（規則 3）→ ② 足りないフォルダーを作る →
    /// ③ ファイルを置き場から移す（規則 4〜6。移す直前に置き場のファイルの大きさと日時をもう一度確かめ、変わっていれば移さずに写す）→
    /// ④ 中身が違うものは、バックアップ元のものを一時の名前で写して照合してから、バックアップ先の古い方をごみ箱フォルダーへ移して付け替える →
    /// ⑤ 足りないものを 1 ファイルずつコピー＋照合（段階②）→ ⑥ 最後に、バックアップ先にだけ残ったものをごみ箱フォルダーへ移す。
    /// 移す先・作るフォルダーの場所に置き場のもの（計画の Occupants）があれば、先にごみ箱フォルダーへずらす（A と B の入れ替えでは、ずらしたものをあとで移す）。
    /// ごみ箱フォルダーはバックアップ先の中の .mediashelf-trash\&lt;日時&gt;（同じドライブの中の名前の付け替え。Windows のごみ箱は使わないので、確認の画面も出ない）。
    /// 余りを最後にしたので、途中で止めてもバックアップ先から先に消えるものはない。
    /// </summary>
    public MirrorResult RunMirror(MirrorPreview preview, IProgress<BackupCopyProgress>? progress = null, CancellationToken cancellationToken = default)
    {
        if (preview.Plan is not { } plan || preview.SourceFolder is null || preview.TargetFolder is null)
            return new MirrorResult(0, 0, 0, 0, [preview.Error ?? "行えません"]);
        if (plan.Renames.Any(r => r.FromFolder is not null))
            return new MirrorResult(0, 0, 0, 0, ["ほかの組とまとめて比べた計画です（まとめて行ってください）"]);
        return RunMirrorGroup(new MirrorGroup([preview], [""], plan), progress, cancellationToken);
    }

    /// <summary>
    /// まとめて比べた組を、1 つの計画として行う（2026-11-20 段階⑤。「すべてバックアップ」でバックアップ先のドライブが同じ組）。順番は <see cref="RunMirror"/> と同じで、
    /// 組をまたいで移すもの（ある組のバックアップ先から別の組のバックアップ先へ。同じドライブの中の名前の付け替え）も ③ までに移す。
    /// ごみ箱フォルダーは組ごと（それぞれのバックアップ先の中）。実行の記録・前回の記録（段階④）も組ごとに残す。結果は全部の組の合計。
    /// </summary>
    public MirrorResult RunMirrorGroup(MirrorGroup group, IProgress<BackupCopyProgress>? progress = null, CancellationToken cancellationToken = default)
    {
        var members = group.Members;
        if (journal is null || members.Count == 0 || members.Count != group.Prefixes.Count
            || members.Any(m => m.Plan is null || m.SourceFolder is null || m.TargetFolder is null))
            return new MirrorResult(0, 0, 0, 0, [members.FirstOrDefault(m => m.Error is not null)?.Error ?? "行えません"]);
        var plan = group.Plan;
        // まとめた計画の相対パス → 組の番号と組の中の相対パス（組が 1 つなら頭に何も付かない）
        var memberAt = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < group.Prefixes.Count; i++)
            memberAt[group.Prefixes[i]] = i;
        var single = members.Count == 1 && group.Prefixes[0].Length == 0;
        (int Member, string Local) Locate(string relative)
        {
            if (single)
                return (0, relative);
            var cut = relative.IndexOf('\\');
            return memberAt.TryGetValue(cut >= 0 ? relative[..cut] : relative, out var index) ? (index, cut >= 0 ? relative[(cut + 1)..] : "") : (-1, relative);
        }
        bool Safe(string relative) => IsSafeRelative(relative) && Locate(relative) is { Member: >= 0, Local.Length: > 0 };
        // 進み具合に出す場所: 組が 2 つ以上なら、組のバックアップ先のフォルダーの名前から（頭の組の番号は出さない）
        string Shown(string relative)
        {
            if (single)
                return relative;
            var (m, local) = Locate(relative);
            return m < 0 ? relative : Path.Combine(Path.GetFileName(Path.TrimEndingDirectorySeparator(members[m].TargetFolder!)), local);
        }
        // Source・Target・TrashIn は Safe な相対パスにだけ使う
        string Source(string relative) => Locate(relative) is var (m, local) && m >= 0 ? Path.Combine(members[m].SourceFolder!, local) : relative;
        string Target(string relative) => Locate(relative) is var (m, local) && m >= 0 ? Path.Combine(members[m].TargetFolder!, local) : relative;
        var executor = new MoveExecutor(journal, MoveEnvironment) { AfterFileCopied = AfterFileCopied };
        var startedAt = UtcNow().ToLocalTime();
        var trashes = members.Select(m => new BackupTrash(m.TargetFolder!, startedAt, journal)).ToList();
        (string? Error, string? TrashPath) TrashIn(string relative) => Locate(relative) is var (m, local) && m >= 0 ? trashes[m].MoveIn(local) : ("パスが正しくありません", null);
        var watch = System.Diagnostics.Stopwatch.StartNew();
        int copied = 0, replaced = 0, recycled = 0, failed = 0, renamed = 0;
        long copiedBytes = 0;
        var errors = new List<string>();
        var failedBy = new int[members.Count];
        var failedPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase); // できなかったもの（フォルダーなら中も）。記録に入れない
        void Fail(string path, string? error)
        {
            failed++;
            var trimmed = path.TrimEnd('\\');
            var (member, _) = Locate(trimmed);
            failedBy[Math.Max(member, 0)]++;
            // 組が 2 つ以上なら、どの組か分かるようにバックアップ先の場所で出す
            errors.Add($"{(single || member < 0 ? path : Target(trimmed) + path[trimmed.Length..])}: {error}");
            failedPaths.Add(trimmed);
        }
        bool NotDone(string path)
        {
            for (var up = path; up.Length > 0; up = Path.GetDirectoryName(up) ?? "")
            {
                if (failedPaths.Contains(up))
                    return true;
            }
            return false;
        }
        var binned = 0;
        string? trashNote = null;
        MirrorResult Result(bool cancelled = false)
        {
            for (var m = 0; m < members.Count; m++)
            {
                trashes[m].RemoveRunFolderIfEmpty(); // 場所を空けるためにずらしたものを、すべて移し終えたとき
                // 2026-11-23 ユーザー希望「バックアップで削除したとき、.mediatrash に入れずゴミ箱に入れて」: この回にごみ箱フォルダーへ移したもの
                // （バックアップ元にないもの・置き換えた古い方）を、終わったら Windows のごみ箱へ入れる。入らないもの（ごみ箱が使えない・上限より大きい）は残す
                if (trashes[m].RunFolder is { } run)
                {
                    var (count, note) = RecycleTrashRun(run);
                    binned += count;
                    trashNote ??= note;
                    trashes[m].RemoveRunFolderIfEmpty();
                }
                var member = members[m];
                var prefix = group.Prefixes[m];
                if (!cancelled)
                    RememberMirrorFiles(member.Pair.Id, member.Plan!, p => NotDone(BackupSync.Prefixed(prefix, p))); // 中止したときは前の記録のまま（次も手がかりに使える）
                var detail = RunDetail(failedBy[m], member.Plan!.Unreadable.Count);
                store.RecordMirrorRun(member.Pair.Id, cancelled ? BackupRun.Cancelled : detail is not null ? BackupRun.Partial : BackupRun.Done, UtcNow(), detail);
            }
            var trashFolders = trashes.Select(t => t.RunFolder).OfType<string>().ToList();
            return new(copied, replaced, recycled, failed, errors, cancelled, renamed)
            {
                CopiedBytes = copiedBytes,
                Elapsed = watch.Elapsed,
                RecycledToBin = binned,
                TrashNote = trashNote,
                TrashFolder = trashFolders.FirstOrDefault(),
                TrashFolders = trashFolders,
            };
        }

        // ⓪ 前に止まった（中止・強制終了）ときの途中のコピーのうち、ジャーナルで片付けられなかったものを先に消す
        // （MediaShelf だけが作る名前で、バックアップ先はバックアップ元から写し直せるので、中身は確かめない）
        foreach (var partial in plan.Partials)
        {
            if (cancellationToken.IsCancellationRequested)
                return Result(cancelled: true);
            if (Safe(partial) && partial.EndsWith(MoveExecutor.PartialSuffix, StringComparison.OrdinalIgnoreCase)
                && DeletePartial(Target(partial)) is { } error)
                Fail(partial, $"前に止まったときの途中のコピーを消せませんでした: {error}");
        }

        // v1.3.0: 進み具合はファイルの数と大きさ（移すもの・ごみ箱フォルダーへ移すものは大きさ 0）。2026-11-20 から、写したあとの確定と照合の読み直しも数える。
        // 中止したら、いまのものを片付けて止める
        var differentBytes = plan.Different.Select(d => (Path: d, Bytes: Safe(d) ? SizeOfFile(Source(d)) : 0)).ToList();
        var meter = new CopyMeter(progress, plan.Renames.Count + plan.ExtraFiles + plan.Different.Count + plan.CopyFiles,
            plan.CopyBytes + differentBytes.Sum(d => d.Bytes), checksCopies: true);

        // 移す先・作るフォルダーの場所にある置き場のものは、先にごみ箱フォルダーへずらす（計画で決めたものだけ。ほかのものがあれば上書きしない）
        var occupants = plan.Occupants.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var shifted = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase); // ずらしたもの → ごみ箱フォルダーの中の場所
        string Current(string relative)
        {
            for (var up = relative; up.Length > 0; up = Path.GetDirectoryName(up) ?? "")
            {
                if (shifted.TryGetValue(up, out var moved))
                    return moved + relative[up.Length..];
            }
            return Target(relative);
        }
        string? MakeRoom(string relative)
        {
            var full = Target(relative);
            if (!File.Exists(full) && !Directory.Exists(full))
                return null;
            if (!occupants.Contains(relative))
                return "移す先にもう同じ名前のものがあります（上書きしません）";
            var (error, trashPath) = TrashIn(relative);
            if (trashPath is not null)
                shifted[relative] = trashPath;
            return error;
        }

        // フォルダーごと移せなかった先（使用中など）。この回はその中を行わない（古いフォルダーはそのまま残す。次に比べ直したときに行う）
        var skipped = new List<string>();
        bool Skipped(string relative) => skipped.Any(s => string.Equals(relative, s, StringComparison.OrdinalIgnoreCase) || BackupSync.IsInside(relative, s));

        // ① 大文字小文字をそろえる・フォルダーごと移す（規則 3。中は、このあと差分だけを行う）
        foreach (var rename in plan.Renames.Where(r => r.CaseOnly || r.IsDirectory))
        {
            if (cancellationToken.IsCancellationRequested)
                return Result(cancelled: true);
            meter.Start(Shown(rename.To));
            var error = !Safe(rename.From) || !Safe(rename.To) ? "パスが正しくありません"
                : rename.CaseOnly ? RenameInBackup(Target(rename.From), Target(rename.To), rename.IsDirectory)
                : MakeRoom(rename.To) ?? RenameInBackup(Current(rename.From), Target(rename.To), isDirectory: true);
            if (error is null)
                renamed++;
            else if (rename.CaseOnly)
                Fail(rename.To, error);
            else
            {
                Fail(rename.To + "\\", $"フォルダーごと移せませんでした（中は次に行います）: {error}");
                skipped.Add(rename.To);
            }
            meter.Finish(1, 0);
        }

        // ② 足りないフォルダーを作る（空のフォルダーも。その場所にあるファイルは先にずらす）
        foreach (var folder in plan.Folders)
        {
            if (cancellationToken.IsCancellationRequested)
                return Result(cancelled: true);
            if (Skipped(folder))
                continue;
            var full = Target(folder);
            string? error = null;
            if (!Safe(folder))
                error = "パスが正しくありません";
            else if (!Directory.Exists(full) && (error = File.Exists(full) ? MakeRoom(folder) : null) is null)
            {
                try
                {
                    Directory.CreateDirectory(full);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    error = ex.Message;
                }
            }
            if (error is not null)
                Fail(folder + "\\", $"フォルダーを作れません: {error}");
        }

        // ③ ファイルを置き場から移す（規則 4〜6）。移す直前に置き場のファイルの大きさと日時をもう一度確かめ、変わっていた・移せなかったものは ④ で写す
        // （置き場のファイルが残っていれば、すぐにごみ箱フォルダーへ移す。バックアップ元にないものなので。その場所へあとで写すものがあっても重ならない）
        var fallbacks = new List<string>();
        foreach (var rename in plan.Renames.Where(r => !r.CaseOnly && !r.IsDirectory))
        {
            if (cancellationToken.IsCancellationRequested)
                return Result(cancelled: true);
            meter.Start(Shown(rename.To));
            if (!Safe(rename.From) || !Safe(rename.To))
                Fail(rename.To, "パスが正しくありません");
            else if (!Skipped(rename.To))
            {
                var from = Current(rename.From);
                var info = new FileInfo(from);
                var error = !info.Exists || !BackupSync.LooksSame((info.Length, info.LastWriteTimeUtc), (rename.Bytes, rename.WrittenUtc))
                    ? "置き場のファイルが変わっていました"
                    : MakeRoom(rename.To) ?? RenameInBackup(from, Target(rename.To), isDirectory: false);
                if (error is null)
                    renamed++;
                else
                {
                    fallbacks.Add(rename.To);
                    if (info.Exists && string.Equals(from, Target(rename.From), StringComparison.OrdinalIgnoreCase))
                    {
                        var (trashError, trashPath) = TrashIn(rename.From);
                        if (trashError is not null)
                            Fail(rename.From, trashError);
                        else if (trashPath is not null)
                            recycled++;
                    }
                }
            }
            meter.Finish(1, 0);
        }

        // ④ 中身が違うもの（と、移せなかったもの）: 新しい方を一時の名前で写して照合 → 古い方をごみ箱フォルダーへ → 付け替える（古い方は照合が済むまで動かさない）
        foreach (var (path, bytes, planned) in differentBytes.Select(d => (d.Path, d.Bytes, true)).Concat(fallbacks.Select(f => (Path: f, Bytes: 0L, false))))
        {
            if (cancellationToken.IsCancellationRequested)
                return Result(cancelled: true);
            if (!Safe(path) || Skipped(path))
            {
                if (!Safe(path))
                    Fail(path, "パスが正しくありません");
                if (planned)
                    meter.Finish(1, bytes);
                continue;
            }
            var to = Target(path);
            string? trashed = null;
            var result = executor.Replace(new PlannedMove(Source(path), to), () =>
            {
                if (!planned && (File.Exists(to) || Directory.Exists(to)) && !occupants.Contains(path))
                    return "移す先にもう同じ名前のものがあります（上書きしません）";
                var (error, trashPath) = TrashIn(path);
                trashed = trashPath;
                return error;
            }, meter.Steps(Shown(path), bytes), cancellationToken);
            if (result.Succeeded)
            {
                if (planned)
                    replaced++;
                else
                    copied++;
                copiedBytes += planned ? bytes : SizeOfFile(to);
            }
            else
            {
                // 古い方を退けたあとに確定できなかった: 古い方を元の場所へ戻す（どちらの版もない状態にしない）
                var error = result.Error;
                if (trashed is not null && !File.Exists(to) && !Directory.Exists(to))
                    error += BackupTrash.MoveBack(trashed, to) is { } back ? $"（古い方はごみ箱フォルダーの「{trashed}」にあります: {back}）" : "（古い方は元の場所に戻しました）";
                if (!cancellationToken.IsCancellationRequested)
                    Fail(path, error);
            }
            if (planned)
                meter.Finish(1, bytes);
        }

        // ⑤ 足りないもの（2026-11-20 段階②）: 1 件ずつ「一時の名前で写す → 照合 → 確定」。確定したファイルは次に比べたとき「同じ」になるので、止まっても続きから行える
        var fileCopies = new List<string>();
        foreach (var copy in plan.Copies)
        {
            if (!Safe(copy.Path))
                Fail(copy.Path, "パスが正しくありません");
            else if (!Skipped(copy.Path))
                fileCopies.Add(copy.Path);
        }
        var copies = executor.CopyFiles([.. fileCopies.Select(p => new PlannedMove(Source(p), Target(p)))],
            meter.Files([.. fileCopies.Select(Shown)], plan.CopyFiles, plan.CopyBytes), cancellationToken);
        for (var i = 0; i < fileCopies.Count; i++)
        {
            var outcome = copies.Outcomes[i];
            if (outcome.Copied)
            {
                copied++;
                copiedBytes += outcome.Bytes;
            }
            else if (outcome.Error is { } error)
                Fail(fileCopies[i], error);
        }
        meter.Finish(plan.CopyFiles, plan.CopyBytes);
        if (copies.Cancelled)
            return Result(cancelled: true);

        // ⑥ 最後に、バックアップ先にだけ残ったものをごみ箱フォルダーへ（同じドライブの中の名前の付け替え。場所を空けるときにずらしたものは済んでいる）
        foreach (var extra in plan.Extras)
        {
            if (cancellationToken.IsCancellationRequested)
                return Result(cancelled: true);
            meter.Start(Shown(extra.Path));
            if (!Safe(extra.Path))
                Fail(extra.Path, "パスが正しくありません");
            else if (shifted.ContainsKey(extra.Path))
                recycled += Math.Max(1, extra.Files);
            else if (!Skipped(extra.Path))
            {
                var (error, trashPath) = TrashIn(extra.Path);
                if (error is not null)
                    Fail(extra.Path, error);
                else if (trashPath is not null)
                    recycled += Math.Max(1, extra.Files);
            }
            meter.Finish(extra.Files, 0);
        }
        return Result(cancellationToken.IsCancellationRequested);
    }

    /// <summary>バックアップ先のごみ箱フォルダーの中の回（古い順）。</summary>
    public IReadOnlyList<BackupTrashRun> GetMirrorTrash(string target) => BackupTrash.List(target);

    /// <summary>
    /// 完全バックアップの 1 回分のごみ箱フォルダー（.mediashelf-trash\&lt;日時&gt;）の中のファイルを、Windows のごみ箱へ入れる（2026-11-23）。
    /// ファイルごとに入れる（ごみ箱で名前が見え、1 つずつ戻せる）。ごみ箱が使えない・上限より大きいものはそのまま残す。
    /// 入れた数と、残したものがあればその理由を返す（失敗ではないので、できなかったものには数えない）。
    /// </summary>
    private (int Count, string? Note) RecycleTrashRun(string run)
    {
        if (recycleBin is null || !Directory.Exists(run))
            return (0, null);
        var files = new List<string>();
        var kept = 0;
        string? reason = null;
        try
        {
            foreach (var file in new DirectoryInfo(run).EnumerateFiles("*", SearchOption.AllDirectories))
            {
                if (recycleBin.CheckFits(file.FullName, file.Length) is { } why)
                {
                    kept++;
                    reason ??= why;
                }
                else
                    files.Add(file.FullName);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return (0, $"入れるものを読めませんでした: {ex.Message}");
        }
        if (files.Count > 0 && recycleBin.MoveToRecycleBin(files) is { } error)
            return (files.Count(f => !File.Exists(f)), error);
        return (files.Count, kept > 0 ? reason : null);
    }

    /// <summary>
    /// バックアップ先のごみ箱フォルダーの 1 回分を完全に削除する（空きが足りないとき、聞いてから。戻せない）。消せなければ理由。
    /// そのバックアップ先のごみ箱フォルダーのすぐ下のフォルダーのほかは消さない。
    /// </summary>
    public string? DeleteMirrorTrash(string target, BackupTrashRun run)
    {
        var trashFolder = Path.TrimEndingDirectorySeparator(Path.GetFullPath(BackupTrash.FolderOf(target)));
        var parent = Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(Path.GetFullPath(run.FullPath)));
        if (!string.Equals(parent, trashFolder, StringComparison.OrdinalIgnoreCase))
            return "ごみ箱フォルダーの中ではありません";
        return BackupTrash.Delete(run, journal);
    }

    /// <summary>途中のコピー（ファイルかフォルダー）を消す。消せなければ理由。</summary>
    private static string? DeletePartial(string full)
    {
        try
        {
            if (Directory.Exists(full))
                Directory.Delete(full, recursive: true);
            else if (File.Exists(full))
                File.Delete(full);
            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return ex.Message;
        }
    }

    /// <summary>バックアップ先の中で名前を変える（同じドライブの中なので、コピーし直さない）。失敗したら理由を返す。</summary>
    private static string? RenameInBackup(string from, string to, bool isDirectory)
    {
        try
        {
            if (isDirectory ? !Directory.Exists(from) : !File.Exists(from))
                return "バックアップ先に古い名前のものが見つかりません";
            if (!string.Equals(from, to, StringComparison.OrdinalIgnoreCase) && (File.Exists(to) || Directory.Exists(to)))
                return "バックアップ先に新しい名前のものがもうあります";
            if (Path.GetDirectoryName(to) is { } parent)
                Directory.CreateDirectory(parent);
            if (isDirectory)
                Directory.Move(from, to);
            else
                File.Move(from, to);
            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return ex.Message;
        }
    }

    private static long SizeOfFile(string path)
    {
        try
        {
            return File.Exists(path) ? new FileInfo(path).Length : 0;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return 0;
        }
    }

    /// <summary>
    /// ライブラリの外のファイル・フォルダー（エクスプローラーから開いたもの。v1.14.0）をごみ箱へ移す。失敗したら理由を返す。
    /// ごみ箱が使えないドライブでは消さない。
    /// </summary>
    public string? RecycleLoose(string full)
    {
        using var own = OwnChanges.Begin();
        if (!File.Exists(full) && !Directory.Exists(full))
            return "見つかりません";
        if (recycleBin is null)
            return "ごみ箱が使えません";
        if (recycleBin.CheckAvailable(full) is { } unavailable)
            return unavailable;
        var error = recycleBin.MoveToRecycleBin([full]);
        if (error is null && (File.Exists(full) || Directory.Exists(full)))
            error = "ごみ箱へ移せませんでした";
        return error;
    }

    /// <summary>ライブラリの外のファイル・フォルダーの名前を変える（v1.14.0）。newName はフォルダーなら名前、ファイルなら拡張子を除いた名前。</summary>
    public static (string? Error, string? NewPath) PlanLooseRename(string full, string newName)
    {
        var isFolder = Directory.Exists(full);
        var name = newName.Trim();
        if (name.Length == 0)
            return ("名前を入力してください", null);
        if (name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
            return ("名前に使えない文字があります（\\ / : * ? \" < > |）", null);
        if (name.EndsWith(".", StringComparison.Ordinal))
            return ("名前の最後に「.」は使えません", null);
        var target = Path.Combine(Path.GetDirectoryName(full) ?? "", isFolder ? name : name + Path.GetExtension(full));
        if (string.Equals(target, full, StringComparison.Ordinal))
            return ("", null);
        if (!string.Equals(target, full, StringComparison.OrdinalIgnoreCase) && (File.Exists(target) || Directory.Exists(target)))
            return ($"同じ名前の{(Directory.Exists(target) ? "フォルダー" : "ファイル")}があります", null);
        return (null, target);
    }

    /// <summary>PlanLooseRename で決めた名前に変える。失敗したら理由を返す。</summary>
    public static string? RenameLoose(string full, string target)
    {
        try
        {
            if (Directory.Exists(full))
                Directory.Move(full, target);
            else
                File.Move(full, target);
            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return ex.Message;
        }
    }


    /// <summary>ルートからの相対パスとして安全か（空・絶対パス・「..」はバックアップ先の外やルートそのものを指すので扱わない）。</summary>
    private static bool IsSafeRelative(string path) =>
        path.Length > 0 && !Path.IsPathRooted(path) && !path.Split('\\', '/').Any(part => part is ".." or "." or "");

    // ---- 作品のファイル操作（右クリックの「名前の変更」「削除」） ----

    /// <summary>
    /// ライブラリの中のフォルダーの名前の変更を確かめる（2026-11-13 ユーザー希望「フォルダの名前を変えれるようにしたい」）。
    /// 変えられないときは理由、変えられるときは新しいフルパス。relativePath はルートからの相対パス。
    /// </summary>
    public (string? Error, string? Target) PlanFolderRename(string rootId, string relativePath, string newName, IReadOnlyList<RootStatus> roots)
    {
        var (error, full) = CheckFolderRename(rootId, relativePath, roots);
        return full is null ? (error, null) : PlanLooseRename(full, newName);
    }

    /// <summary>
    /// フォルダーの名前を変えられるか（新しい名前によらない確かめ）。変えられるならフォルダーのフルパス、変えられないなら理由。
    /// 中の作品を DB から読むので、名前の欄に 1 文字打つたびには呼ばない（2026-11-17。前はそのたびにライブラリ全体を読んでいた）。
    /// </summary>
    public (string? Error, string? FullPath) CheckFolderRename(string rootId, string relativePath, IReadOnlyList<RootStatus> roots)
    {
        if (relativePath.Length == 0)
            return ("登録したフォルダーそのものの名前は、ここでは変えません", null);
        if (roots.FirstOrDefault(r => r.Root.Id == rootId) is not { State: RootState.Online, CurrentPath: { } rootPath })
            return ("ドライブが接続されていません", null);
        var policy = GetFolderPolicies().Resolve(rootId, relativePath);
        if (policy.Handling == FolderHandling.Keep)
            return ($"保管フォルダーの名前は変更しません（{(string.IsNullOrEmpty(policy.HandlingFrom) ? "ルート" : $"「{policy.HandlingFrom}」")}が保管に設定されています）", null);
        if (KeptWorkUnder(rootId, relativePath) is { } kept)
            return ($"中に保管フォルダーの作品があるので変更しません（「{kept.Title}」）", null);
        var full = Path.Combine(rootPath, relativePath);
        if (!Directory.Exists(full))
            return ("フォルダーが見つかりません", null);
        return (null, full);
    }

    /// <summary>
    /// PlanFolderRename で確かめた名前にフォルダーの名前を変え、中の作品（ID・タグ・お気に入りなどは保つ）とフォルダーの設定を新しいパスに付け替える。
    /// 失敗したら理由を返す。
    /// </summary>
    public string? RenameFolder(string rootId, string relativePath, string newName, IReadOnlyList<RootStatus> roots) => ChangingFiles(() =>
    {
        var (error, target) = PlanFolderRename(rootId, relativePath, newName, roots);
        if (target is null)
            return string.IsNullOrEmpty(error) ? null : error;
        if (journal is null)
            return "ファイル操作の記録先が設定されていません";
        var rootPath = roots.First(r => r.Root.Id == rootId).CurrentPath!;
        var full = Path.Combine(rootPath, relativePath);
        var toRelative = Path.GetRelativePath(rootPath, target);
        var works = WorksUnderFolder(rootId, relativePath).ToList();
        var id = Guid.NewGuid().ToString("D");
        var moves = new List<PlannedMove> { new(full, target) };
        journal.Append(new JournalEntry(id, UtcNow(), "folder-rename", "planned", moves));
        if (RenameLoose(full, target) is { } moveError)
        {
            journal.Append(new JournalEntry(id, UtcNow(), "folder-rename", "failed", moves, moveError));
            return moveError;
        }
        journal.Append(new JournalEntry(id, UtcNow(), "folder-rename", "done", moves));
        try
        {
            RelocateFolderWorks(rootId, relativePath, toRelative, works, CreateNameParser());
        }
        catch (Exception ex) when (ex is SqliteException or InvalidOperationException)
        {
            return $"名前は変更しましたが、DB の更新に失敗しました（再走査で反映されます）: {ex.Message}";
        }
        return null;
    });

    /// <summary>
    /// 移したフォルダー（ルートからの相対パス）の中の作品（ID・タグ・お気に入りなどは保つ）とフォルダーの設定を、新しい場所に付け替える。
    /// 作品の題名と名前から読んだ値は、新しい場所の名前で読み直す。
    /// </summary>
    private void RelocateFolderWorks(string rootId, string fromRelative, string toRelative, IReadOnlyList<WorkSummary> works, NameParser parser)
    {
        RetryWhileBusy(() => store.RelocateFolderSettings(rootId, fromRelative, toRelative));
        foreach (var work in works)
        {
            var newSource = string.Equals(work.SourcePath, fromRelative, StringComparison.OrdinalIgnoreCase)
                ? toRelative : toRelative + work.SourcePath[fromRelative.Length..];
            var parsed = parser.Parse(newSource, work.Unit);
            var title = work.Unit == WorkUnit.Group ? FolderFormats.TitleOf(Path.GetFileName(newSource)) : parsed.Title;
            RetryWhileBusy(() => store.RelocateWork(work.Id, [(fromRelative, toRelative)], title, parsed.Facts));
        }
    }

    /// <summary>
    /// ライブラリの外の処理（集めるで前の形に保存した DLsite の作品を新しい形へ移すなど）でフォルダーを移し、移したフォルダーの中の作品
    /// （ID・タグ・お気に入り・続きの位置などは保つ）とフォルダーの設定を新しい場所に付け替える（2026-11-29 ADR 0011。
    /// 走査で入れ直すと、前の作品は見つからないになり、新しい場所は別の作品になる）。
    /// move が移す処理で、movedOf がその結果から移したフォルダーのフルパスの組（移す前・移した先）を読む。MediaShelf 自身の変更として囲むので、
    /// ライブラリの見張りは拾わない。同じルートの中で移したものだけを付け替え（Relinked はルートからの相対パス）、ほかは Others に返す（走査で入れ直す）。
    /// </summary>
    public (T Result, IReadOnlyList<(string RootId, string From, string To)> Relinked, IReadOnlyList<(string From, string To)> Others)
        MoveFoldersAndRelink<T>(Func<T> move, Func<T, IEnumerable<(string From, string To)>> movedOf, IReadOnlyList<RootStatus> roots) =>
        ChangingFiles<(T, IReadOnlyList<(string, string, string)>, IReadOnlyList<(string, string)>)>(() =>
        {
            var result = move();
            var relinked = new List<(string RootId, string From, string To)>();
            var others = new List<(string From, string To)>();
            var parser = CreateNameParser();
            foreach (var (from, to) in movedOf(result))
            {
                if (InSameRoot(roots, from, to) is not { } place)
                {
                    others.Add((from, to));
                    continue;
                }
                try
                {
                    RelocateFolderWorks(place.RootId, place.From, place.To, WorksUnderFolder(place.RootId, place.From), parser);
                    relinked.Add(place);
                }
                catch (Exception ex) when (ex is SqliteException or InvalidOperationException)
                {
                    others.Add((from, to)); // 付け替えられなければ、走査で入れ直す
                }
            }
            return (result, relinked, others);
        });

    /// <summary>2 つのフルパスがどちらも同じつながったルートの中なら、そのルート（入れ子のルートは深いほう）とルートからの相対パス。</summary>
    private static (string RootId, string From, string To)? InSameRoot(IReadOnlyList<RootStatus> roots, string from, string to)
    {
        string fromFull, toFull;
        try
        {
            (fromFull, toFull) = (Path.GetFullPath(from).TrimEnd('\\', '/'), Path.GetFullPath(to).TrimEnd('\\', '/'));
        }
        catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return null;
        }
        foreach (var root in roots.Where(r => r.State == RootState.Online && r.CurrentPath is { Length: > 0 })
                     .Select(r => (r.Root.Id, Path: Path.GetFullPath(r.CurrentPath!).TrimEnd('\\', '/')))
                     .OrderByDescending(r => r.Path.Length))
        {
            if (!fromFull.StartsWith(root.Path + "\\", StringComparison.OrdinalIgnoreCase))
                continue;
            return toFull.StartsWith(root.Path + "\\", StringComparison.OrdinalIgnoreCase)
                ? (root.Id, fromFull[(root.Path.Length + 1)..], toFull[(root.Path.Length + 1)..])
                : null;
        }
        return null;
    }

    /// <summary>
    /// フォルダーの中身を、同じルートの別のフォルダーへまとめる（2026-11-13 アーティストの統合: 「作者^前の名前」の中身を「作者^新しい名前」へ）。
    /// 中のファイル・フォルダーを 1 つずつ移し、中の作品（ID・タグ・お気に入りなどは保つ）とフォルダーの設定を付け替える。
    /// 移す先に同じ名前があるものは移さずに残す（Skipped）。全部移せたら空になった元のフォルダーを消す。
    /// </summary>
    public (string? Error, int Moved, IReadOnlyList<string> Skipped) MergeFolderInto(string rootId, string fromRelative, string intoRelative,
        IReadOnlyList<RootStatus> roots) => ChangingFiles<(string?, int, IReadOnlyList<string>)>(() =>
    {
        if (fromRelative.Length == 0 || intoRelative.Length == 0 || string.Equals(fromRelative, intoRelative, StringComparison.OrdinalIgnoreCase))
            return ("まとめる先が正しくありません", 0, []);
        if (roots.FirstOrDefault(r => r.Root.Id == rootId) is not { State: RootState.Online, CurrentPath: { } rootPath })
            return ("ドライブが接続されていません", 0, []);
        if (journal is null)
            return ("ファイル操作の記録先が設定されていません", 0, []);
        foreach (var path in new[] { fromRelative, intoRelative })
        {
            if (GetFolderPolicies().Resolve(rootId, path).Handling == FolderHandling.Keep)
                return ($"保管フォルダー（{path}）は変更しません", 0, []);
        }
        if (KeptWorkUnder(rootId, fromRelative) is { } kept)
            return ($"中に保管フォルダーの作品があるので変更しません（「{kept.Title}」）", 0, []);
        var from = Path.Combine(rootPath, fromRelative);
        var into = Path.Combine(rootPath, intoRelative);
        if (!Directory.Exists(from))
            return ("フォルダーが見つかりません", 0, []);
        var works = WorksUnderFolder(rootId, fromRelative).ToList();
        var moved = new List<(string From, string To)>();
        var skipped = new List<string>();
        Directory.CreateDirectory(into);
        foreach (var entry in Directory.EnumerateFileSystemEntries(from).ToList())
        {
            var name = Path.GetFileName(entry);
            var target = Path.Combine(into, name);
            if (File.Exists(target) || Directory.Exists(target))
            {
                skipped.Add(name);
                continue;
            }
            var id = Guid.NewGuid().ToString("D");
            var moves = new List<PlannedMove> { new(entry, target) };
            journal.Append(new JournalEntry(id, UtcNow(), "folder-merge", "planned", moves));
            if (RenameLoose(entry, target) is { } error)
            {
                journal.Append(new JournalEntry(id, UtcNow(), "folder-merge", "failed", moves, error));
                skipped.Add($"{name}（{error}）");
                continue;
            }
            journal.Append(new JournalEntry(id, UtcNow(), "folder-merge", "done", moves));
            moved.Add((Path.Combine(fromRelative, name), Path.Combine(intoRelative, name)));
        }
        try
        {
            var parser = CreateNameParser();
            foreach (var (fromPath, toPath) in moved)
                RetryWhileBusy(() => store.RelocateFolderSettings(rootId, fromPath, toPath));
            foreach (var work in works)
            {
                if (moved.FirstOrDefault(m => string.Equals(work.SourcePath, m.From, StringComparison.OrdinalIgnoreCase)
                        || work.SourcePath.StartsWith(m.From + "\\", StringComparison.OrdinalIgnoreCase)) is not { From: not null } move)
                    continue;
                var newSource = move.To + work.SourcePath[move.From.Length..];
                var parsed = parser.Parse(newSource, work.Unit);
                var title = work.Unit == WorkUnit.Group ? FolderFormats.TitleOf(Path.GetFileName(newSource)) : parsed.Title;
                RetryWhileBusy(() => store.RelocateWork(work.Id, [(move.From, move.To)], title, parsed.Facts));
            }
        }
        catch (Exception ex) when (ex is SqliteException or InvalidOperationException)
        {
            return ($"移しましたが、DB の更新に失敗しました（再走査で反映されます）: {ex.Message}", moved.Count, skipped);
        }
        if (skipped.Count == 0)
        {
            try
            {
                if (!Directory.EnumerateFileSystemEntries(from).Any())
                    Directory.Delete(from);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
            }
        }
        return (null, moved.Count, skipped);
    });

    /// <summary>
    /// フォルダーの中（下の階層も。見つからない作品も）の作品。
    /// 2026-11-17: そのフォルダーの作品だけを読む（前はライブラリ全体を、見つからない作品とそのタグ（約 200 万件）まで読んでから選んでいた）。
    /// </summary>
    private IReadOnlyList<WorkSummary> WorksUnderFolder(string rootId, string relativePath) =>
        store.ListWorkIdsIn(rootId, [relativePath], includeMissing: true) is { Count: > 0 } ids ? ListWorks(ids) : [];

    /// <summary>
    /// フォルダーの中（下の階層も）にある、保管フォルダーの作品（なければ null）。
    /// 作品の場所とフォルダーの設定だけで決め、作品（タグなど）を読むのは見つけた 1 件だけ（前は作品ごとにフォルダーの設定を DB から読み直していた）。
    /// </summary>
    private WorkSummary? KeptWorkUnder(string rootId, string relativePath)
    {
        var policies = GetFolderPolicies();
        var cache = new Dictionary<(string, string), FolderPolicy>();
        foreach (var (id, path) in store.ListWorkPathsIn(rootId, [relativePath], includeMissing: true))
        {
            if (policies.Resolve(rootId, path, cache).Handling == FolderHandling.Keep)
                return ListWorks([id]).FirstOrDefault();
        }
        return null;
    }

    /// <summary>名前の変更を計画する（ファイルはまだ変えない）。プレビューと検証に使う。</summary>
    public RenamePlan PlanRename(WorkSummary work, IReadOnlyList<RootStatus> roots, string newName) =>
        KeptReason(work) is { } kept ? RenamePlan.Invalid(kept)
        : RootPathOf(work, roots) is { } rootPath
            ? WorkFileOperations.PlanRename(rootPath, work.SourcePath, work.Unit, AssetPaths(work), newName)
            : RenamePlan.Invalid("ドライブが接続されていません");

    /// <summary>計画どおりに名前を変え、DB に反映する（作品 ID・手動の値は保つ）。失敗したら理由を返す。</summary>
    public string? Rename(WorkSummary work, RenamePlan plan) => ChangingFiles(() => RenameCore(work, plan));

    private string? RenameCore(WorkSummary work, RenamePlan plan)
    {
        if (journal is null)
            return "ファイル操作の記録先が設定されていません";
        if (KeptReason(work) is { } kept)
            return kept;
        if (WorkFileOperations.ExecuteRename(plan, journal) is { } error)
            return error;
        var parsed = CreateNameParser().Parse(plan.ToSourcePath, work.Unit);
        var title = work.Unit == WorkUnit.Group ? FolderFormats.TitleOf(Path.GetFileName(plan.ToSourcePath)) : parsed.Title;
        try
        {
            var moves = plan.Moves.Select(m => (m.From, m.To)).ToList();
            RetryWhileBusy(() => store.RelocateWork(work.Id, WithGroupPath(work, moves, plan.ToSourcePath), title, parsed.Facts));
            RetryWhileBusy(() => store.AddNameHistory(work.Id, Path.GetFileName(work.SourcePath), Path.GetFileName(plan.ToSourcePath)));
        }
        catch (Exception ex) when (ex is SqliteException or InvalidOperationException)
        {
            return $"名前は変更しましたが、DB の更新に失敗しました（再走査で反映されます）: {ex.Message}";
        }
        return null;
    }

    /// <summary>一括命名（§5.16）: 新しい名前（拡張子を除く）を計画して変える。名前の変更と同じ手順。失敗したら理由を返す。</summary>
    public string? ApplyName(WorkSummary work, IReadOnlyList<RootStatus> roots, string newName)
    {
        var plan = PlanRename(work, roots, newName);
        return plan.IsValid ? Rename(work, plan) : plan.Error;
    }

    /// <summary>名前の履歴（新しい順）。</summary>
    public IReadOnlyList<NameHistoryEntry> GetNameHistory(WorkSummary work) => store.GetNameHistory(work.Id);

    /// <summary>覚えている訳（v0.26.0。ローカル AI で訳した結果）。</summary>
    public IReadOnlyDictionary<string, string> GetTranslations() => store.GetTranslations();

    /// <summary>既定で流す別版のフォルダー（v0.28.0）。</summary>
    public string? GetPreferredVariant(WorkSummary work) => store.GetPreferredVariant(work.Id);

    public void SetPreferredVariant(WorkSummary work, string? variant) => store.SetPreferredVariant(work.Id, variant);

    public IReadOnlyList<int> GetBookmarks(WorkSummary work) => store.GetBookmarks(work.Id);

    public void SetBookmark(WorkSummary work, int page, bool on) => store.SetBookmark(work.Id, page, on);

    public void SetTranslation(string source, string translated, string engine) => store.SetTranslation(source, translated, engine);

    public int ClearTranslations() => store.ClearTranslations();

    /// <summary>ごみ箱へ移す計画。ごみ箱が使えないドライブでは理由を返す。</summary>
    public DeletePlan PlanDelete(WorkSummary work, IReadOnlyList<RootStatus> roots)
    {
        if (recycleBin is null)
            return DeletePlan.Invalid("ごみ箱が使えません");
        if (KeptReason(work) is { } kept)
            return DeletePlan.Invalid(kept);
        return RootPathOf(work, roots) is { } rootPath
            ? WorkFileOperations.PlanDelete(rootPath, work.SourcePath, work.Unit, AssetPaths(work), recycleBin)
            : DeletePlan.Invalid("ドライブが接続されていません");
    }

    /// <summary>ごみ箱へ移し、作品を一覧から除く。失敗したら理由を返す。</summary>
    public string? Delete(WorkSummary work, DeletePlan plan) => ChangingFiles(() => DeleteCore(work, plan));

    private string? DeleteCore(WorkSummary work, DeletePlan plan)
    {
        if (recycleBin is null || journal is null)
            return "ごみ箱が使えません";
        if (KeptReason(work) is { } kept)
            return kept;
        if (WorkFileOperations.ExecuteDelete(plan, recycleBin, journal) is { } error)
            return error;
        try
        {
            RetryWhileBusy(() => store.RemoveWork(work.Id));
        }
        catch (SqliteException ex)
        {
            return $"ごみ箱へ移しましたが、DB の更新に失敗しました（再走査で「見つからない」になります）: {ex.Message}";
        }
        return null;
    }

    /// <summary>
    /// ごみ箱へ移し、作品を「見つからない」にして一覧から外す（2026-11-20 ユーザー指摘「削除の取り消しができない」）。
    /// 取り消せるよう、作品の記録（タグ・お気に入り・続きの位置など）は DB に残す。取り消さないと決まったら <see cref="ForgetRecycled"/> で消す。
    /// 失敗したら理由を返す。
    /// </summary>
    public string? Recycle(WorkSummary work, DeletePlan plan) => ChangingFiles(() =>
    {
        if (recycleBin is null || journal is null)
            return "ごみ箱が使えません";
        if (KeptReason(work) is { } kept)
            return kept;
        if (WorkFileOperations.ExecuteDelete(plan, recycleBin, journal) is { } error)
            return error;
        try
        {
            RetryWhileBusy(() => store.SetWorksMissing([work.Id], missing: true));
        }
        catch (SqliteException ex)
        {
            return $"ごみ箱へ移しましたが、DB の更新に失敗しました（再走査で「見つからない」になります）: {ex.Message}";
        }
        return null;
    });

    /// <summary>
    /// <see cref="Recycle"/> を取り消す: ごみ箱から元の場所へ戻し、作品を見えるようにする（タグ・お気に入りなどは消す前のまま）。
    /// deletedAfterUtc はごみ箱へ移す前の時刻。戻せなかったものがあれば理由を返す（少しでも戻せたら作品は見えるようにする）。
    /// </summary>
    public string? Unrecycle(WorkSummary work, DeletePlan plan, DateTime deletedAfterUtc) => ChangingFiles(() =>
    {
        if (recycleBin is null)
            return "ごみ箱が使えません";
        var paths = plan.Paths.Select(p => Path.Combine(plan.RootPath, p)).ToList();
        var error = recycleBin.Restore(paths, deletedAfterUtc);
        if (paths.Any(p => File.Exists(p) || Directory.Exists(p)))
        {
            try
            {
                RetryWhileBusy(() => store.SetWorksMissing([work.Id], missing: false));
            }
            catch (SqliteException ex)
            {
                return $"ごみ箱から戻しましたが、DB の更新に失敗しました（再走査すると一覧に戻ります）: {ex.Message}";
            }
        }
        return error;
    });

    /// <summary>ごみ箱へ移したまま取り消せなくなった作品（履歴からあふれた・アプリを閉じた）を DB から消す（まだ見つからないものだけ。前の版の削除と同じ結果）。</summary>
    public void ForgetRecycled(IReadOnlyCollection<string> workIds)
    {
        try
        {
            RetryWhileBusy(() => store.RemoveMissingWorks(workIds));
        }
        catch (SqliteException)
        {
            // 消せなくても「見つからない」のまま一覧には出ない（次に消すときにまた消す）
        }
    }

    /// <summary>ライブラリの外のファイル・フォルダー（フォルダー画面のファイルなど）をごみ箱から元の場所へ戻す（2026-11-20）。失敗したら理由を返す。</summary>
    public string? RestoreLoose(IReadOnlyList<string> fullPaths, DateTime deletedAfterUtc) =>
        recycleBin is null ? "ごみ箱が使えません" : OwnChanges.Run(() => recycleBin.Restore(fullPaths, deletedAfterUtc));

    /// <summary>
    /// エクスプローラーから落としたファイル・フォルダーを入れる（2026-11-22 ユーザー希望「エクスプローラーからファイルをドラッグアンドドロップして入れることができるようにしてほしい(MediaShelfに)」）。
    /// from（フルパス）を to（フルパス。まだないこと）へ写すか移す。整理で移すのと同じ部品（<see cref="MoveExecutor"/>）で、同じドライブへ移すときは名前の付け替え、
    /// 別のドライブへは先の隣に一時の名前で写して照合してから先の名前にする（移すときは、そのあと元を消す）。先のフォルダーがなければ作る。上書きはしない。
    /// ジャーナルに残すので、強制終了などで止まったものは整理の画面の「中断した操作」で片付けられる。
    /// inLibrary は from か to が登録したフォルダーの中にあるとき（走査の書き込みと重ねない）。結果の Error が null なら成功。
    /// </summary>
    public MoveResult ImportItem(string from, string to, bool move, bool inLibrary, IProgress<CopyProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        MoveResult Run()
        {
            if (journal is null)
                return new MoveResult("ファイル操作の記録先が設定されていません");
            var executor = new MoveExecutor(journal, MoveEnvironment) { AfterFileCopied = AfterFileCopied };
            PlannedMove[] moves = [new(from, to)];
            return move ? executor.ExecuteInPhases(moves, progress, cancellationToken) : executor.Copy(moves, progress, cancellationToken);
        }
        return inLibrary ? ChangingFiles(Run) : Run();
    }

    /// <summary>
    /// ファイル（フォルダー画面のファイル）を folder の中へ移す（2026-11-20 ユーザー指摘「フォルダなのにファイルを一覧のフォルダに移動できない」）。
    /// 名前は変えない。移す先に同じ名前のものがあれば移さない（上書きしない）。移した先のパスか、移せなかった理由を返す。
    /// </summary>
    public static (string? Error, string? Target) MoveLoose(string full, string folder)
    {
        var target = Path.Combine(folder, Path.GetFileName(full));
        if (string.Equals(Path.GetFullPath(target), Path.GetFullPath(full), StringComparison.OrdinalIgnoreCase))
            return ("移す先が同じフォルダーです", null);
        if (!File.Exists(full) && !Directory.Exists(full))
            return ("見つかりません", null);
        if (!Directory.Exists(folder))
            return ("移す先のフォルダーが見つかりません", null);
        if (File.Exists(target) || Directory.Exists(target))
            return ("移す先に同じ名前のものがあります（上書きしません）", null);
        try
        {
            if (Directory.Exists(full))
                Directory.Move(full, target);
            else
                File.Move(full, target);
            return (null, target);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return (ex.Message, null);
        }
    }

    /// <summary>
    /// 作品のファイルを登録したフォルダーの外へ移す（フォルダー画面でライブラリの外のフォルダーへドラッグした）。作品は「見つからない」にして一覧から外す
    /// （記録は残すので、戻せば同じ作品として戻る）。保管フォルダーの作品・ゲームは移さない。移した先のパスか理由を返す。
    /// </summary>
    public (string? Error, string? Target) MoveOutOfLibrary(WorkSummary work, string full, string folder) => ChangingFiles<(string? Error, string? Target)>(() =>
    {
        if (MoveBlockReason(work) is { } blocked)
            return (blocked, null);
        var moved = MoveLoose(full, folder);
        if (moved.Target is null)
            return moved;
        try
        {
            RetryWhileBusy(() => store.SetWorksMissing([work.Id], missing: true));
        }
        catch (SqliteException ex)
        {
            return ($"移しましたが、DB の更新に失敗しました（再走査で「見つからない」になります）: {ex.Message}", moved.Target);
        }
        return moved;
    });

    /// <summary><see cref="MoveOutOfLibrary"/> を取り消す: 元の場所へ戻し、作品を見えるようにする。失敗したら理由を返す。</summary>
    public string? MoveBackIntoLibrary(WorkSummary work, string movedTo, string original) => ChangingFiles(() =>
    {
        var (error, _) = MoveLoose(movedTo, Path.GetDirectoryName(original)!);
        if (error is not null)
            return error;
        try
        {
            RetryWhileBusy(() => store.SetWorksMissing([work.Id], missing: false));
        }
        catch (SqliteException ex)
        {
            return $"戻しましたが、DB の更新に失敗しました（再走査すると一覧に戻ります）: {ex.Message}";
        }
        return null;
    });

    // ---- ライブラリから解除（§5.13。ファイルは残す） ----

    /// <summary>作品をライブラリから外し、再走査でも取り込まない。ファイルは変えない（保管フォルダーの作品も外せる）。</summary>
    public void ExcludeWorks(IReadOnlyCollection<WorkSummary> works) => store.ExcludeWorks(works.Select(w => w.Id).ToList());

    public IReadOnlyList<ExcludedWork> GetExcludedWorks() => store.GetExcludedWorks();

    /// <summary>解除を取り消す。次の走査でまた取り込まれる。</summary>
    public void RestoreExcludedWork(ExcludedWork excluded) => store.RestoreExcludedWork(excluded.RootId, excluded.PathKey);

    // ---- 作者・サークルの入力 ----

    private IEnumerable<string> AssetPaths(WorkSummary work) => store.GetWorkAssets(work.Id).Select(a => a.RelativePath);

    /// <summary>ファンサイトの形式で束ねた投稿（名前の番号で束ねたファイル・投稿のフォルダー）か。</summary>
    public static bool IsPost(WorkSummary work) =>
        work.Unit != WorkUnit.File && work.Reason is WorkDetector.PostGroupReason or WorkDetector.PostFolderReason;

    /// <summary>投稿のビューアのページにするファイル（画像・動画・ZIP。名前の自然順）。</summary>
    private List<string> PostPageFiles(WorkSummary work) =>
        AssetPaths(work)
            .Where(p => FileClassifier.Classify(p) is FileCategory.Image or FileCategory.Video or FileCategory.Archive)
            .Order(NaturalStringComparer.Instance)
            .ToList();

    /// <summary>投稿に、ビューアで見るもの（画像・ZIP）があるか（動画の多い投稿も、画像があればビューアで開く）。</summary>
    public bool PostHasPictures(WorkSummary work) =>
        IsPost(work) && AssetPaths(work).Any(p => FileClassifier.Classify(p) is FileCategory.Image or FileCategory.Archive);

    /// <summary>
    /// 作品のファイルの名前（v1.15.0。ファンサイトの投稿の行）。ファイルの作品はその名前、束はファイル名、フォルダーはフォルダーの中のパス。
    /// </summary>
    public IReadOnlyList<string> GetWorkFileNames(WorkSummary work)
    {
        if (work.Unit == WorkUnit.File)
            return [Path.GetFileName(work.SourcePath)];
        var assets = store.GetWorkAssets(work.Id).OrderBy(a => a.Ordinal).ThenBy(a => a.RelativePath, StringComparer.OrdinalIgnoreCase);
        return work.Unit == WorkUnit.Folder
            ? assets.Select(a => Path.GetRelativePath(work.SourcePath, a.RelativePath)).ToList()
            : assets.Select(a => Path.GetFileName(a.RelativePath)).ToList();
    }

    /// <summary>
    /// DB の付け替え用の移動の一覧。ファイルの束（v0.44.0）は作品のパス（束の名前）がファイルとしては無いので、その付け替えを先頭に足す。
    /// </summary>
    private static IReadOnlyList<(string From, string To)> WithGroupPath(WorkSummary work, IReadOnlyList<(string From, string To)> moves, string newSource) =>
        work.Unit == WorkUnit.Group ? [(work.SourcePath, newSource), .. moves] : moves;

    /// <summary>
    /// 作品の中身のファイルの入れ物（ルートからの相対パス）。フォルダーの作品はそのフォルダー、ファイルの束は束のあるフォルダー。
    /// 中身の名前はここからの相対で見せる。
    /// </summary>
    private static string ContainerOf(WorkSummary work) =>
        work.Unit == WorkUnit.Group ? Path.GetDirectoryName(work.SourcePath) ?? "" : work.SourcePath;

    // ---- フォルダーの形式（v0.44.0。2026-10-30 ユーザー決定: フォルダーに「形式」を選ぶ。自分で名前の型を書いて作れる） ----

    /// <summary>選べる形式（用意した形式 → 自分で作った形式）。</summary>
    public IReadOnlyList<FolderFormat> GetFolderFormats() => [.. FolderFormats.BuiltIn, .. store.GetFolderFormats()];

    /// <summary>形式を作る。名前と名前の型（1 行に 1 つ）を確かめ、使えなければ理由を返す。</summary>
    public (FolderFormat? Format, string? Error) AddFolderFormat(string name, IReadOnlyList<string> templates)
    {
        name = name.Trim();
        var lines = templates.Select(t => t.Trim()).Where(t => t.Length > 0).Distinct().ToList();
        if (name.Length == 0)
            return (null, "形式の名前を入力してください");
        if (GetFolderFormats().Any(f => string.Equals(f.Name, name, StringComparison.CurrentCultureIgnoreCase)))
            return (null, $"「{name}」という形式はもうあります");
        if (lines.Count == 0)
            return (null, "名前の型を入力してください");
        if (lines.Select(FolderFormats.Validate).FirstOrDefault(e => e is not null) is { } error)
            return (null, error);
        return (store.AddFolderFormat(name, lines), null);
    }

    /// <summary>自分で作った形式を消す（付けていたフォルダーは形式なしに戻る。次の走査でふだんの判定になる）。</summary>
    public void DeleteFolderFormat(FolderFormat format)
    {
        if (!format.IsBuiltIn)
            store.DeleteFolderFormat(format.Id);
    }

    /// <summary>走査で使う、フォルダーごとの形式の名前の型（形式がない・消えた形式なら null）。</summary>
    private Func<string, IReadOnlyList<Regex>?> FormatTemplates(string rootId, FolderPolicyResolver policies)
    {
        var compiled = GetFolderFormats().ToDictionary(f => f.Id,
            f => (IReadOnlyList<Regex>)f.Templates.Select(FolderFormats.Compile).OfType<Regex>().ToList());
        return path => policies.Resolve(rootId, path).FormatId is { } id && compiled.TryGetValue(id, out var templates) && templates.Count > 0
            ? templates
            : null;
    }

    private static string? RootPathOf(WorkSummary work, IReadOnlyList<RootStatus> roots) =>
        roots.FirstOrDefault(r => r.Root.Id == work.RootId) is { State: RootState.Online, CurrentPath: { } path } ? path : null;

    private static bool IsSameOrUnder(string key, string parentKey) =>
        parentKey.Length == 0 || key == parentKey || key.StartsWith(parentKey + "\\", StringComparison.Ordinal);
}

/// <summary>
/// バックアップの進み具合（v1.3.0。2026-11-06 ユーザー希望「バックアップの進捗が分かるようにしたい」）。
/// ファイルの数と大きさ。Current はいま扱っているもの（バックアップ元・バックアップ先からの相対パス。なければ null）。
/// </summary>
public sealed record BackupCopyProgress(int DoneFiles, int TotalFiles, long DoneBytes, long TotalBytes, string? Current)
{
    /// <summary>写したあと読み直して照合した大きさ（2026-11-20 段階①。完全バックアップのコピーだけ。DoneBytes は写した大きさ）。</summary>
    public long CheckedBytes { get; init; }

    /// <summary>写したものを照合で読み直すか（完全バックアップ）。そのときは、進み具合をコピーと照合の 2 回分で数える。中身の照合（読み比べるだけ）は false。</summary>
    public bool ChecksCopies { get; init; }

    /// <summary>いまの段階（null は写している・名前を変えている・ごみ箱フォルダーへ移しているなど。「照合しています」「書き込みを確定しています（…）」）。</summary>
    public string? Phase { get; init; }

    /// <summary>済んだ仕事の量（バイト。写すのと照合の読み直しの両方）。進み具合の割合と残り時間に使う。</summary>
    public long DoneWork => ChecksCopies ? DoneBytes + CheckedBytes : DoneBytes;

    /// <summary>全体の仕事の量（バイト）。</summary>
    public long TotalWork => ChecksCopies ? TotalBytes * 2 : TotalBytes;
}

/// <summary>写すたびに、済んだ数と大きさを足して報告する（UI スレッドの外で使う）。checksCopies は写したものを照合で読み直すか（完全バックアップ）。</summary>
internal sealed class CopyMeter(IProgress<BackupCopyProgress>? progress, int totalFiles, long totalBytes, bool checksCopies = false)
{
    private int _files;
    private long _bytes;
    private long _checked;

    private BackupCopyProgress Make(int files, long bytes, long checkedBytes, string? current, string? phase = null) =>
        new(files, totalFiles, bytes, totalBytes, current) { CheckedBytes = checkedBytes, ChecksCopies = checksCopies, Phase = phase };

    /// <summary>1 つ始めた（大きさの報告のないもの: ごみ箱フォルダーへ移すなど）。</summary>
    public void Start(string path) => progress?.Report(Make(_files, _bytes, _checked, path));

    /// <summary>1 つの読み比べの中の進み具合（ContentVerifier の大きさの報告を、全体の大きさに直す）。</summary>
    public IProgress<long>? Bytes(string path)
    {
        if (progress is null)
            return null;
        Start(path);
        var before = _bytes;
        var checkedBefore = _checked;
        var files = _files;
        return new InlineProgress<long>(done => progress.Report(Make(files, before + done, checkedBefore, path)));
    }

    /// <summary>
    /// 1 つのコピーの中の進み具合（MoveExecutor の写す・確定させる・照合するの報告を、全体の大きさに直す）。bytes はこのコピーの大きさ
    /// （計画で数えた大きさ。システムのファイルなど計画で数えないものの分は、全体の大きさを超えないように切る）。
    /// </summary>
    public IProgress<CopyProgress>? Steps(string path, long bytes)
    {
        if (progress is null)
            return null;
        Start(path);
        var before = _bytes;
        var checkedBefore = _checked;
        var files = _files;
        return new InlineProgress<CopyProgress>(p => progress.Report(p.Phase switch
        {
            CopyPhase.Copy => Make(files, before + Math.Min(p.Done, bytes), checkedBefore, path),
            CopyPhase.Flush => Make(files, before + bytes, checkedBefore, path,
                $"書き込みを確定しています（{MoveExecutor.FormatBytes(p.Done)} / {MoveExecutor.FormatBytes(p.Total)}）"),
            _ => Make(files, before + bytes, checkedBefore + Math.Min(p.Done, bytes), path, "照合しています"),
        }));
    }

    /// <summary>
    /// 1 ファイルずつのコピー（MoveExecutor.CopyFiles。2026-11-20 段階②）の進み具合を、全体の数と大きさに直す。paths は渡した一覧の相対パス（いま扱っているものに出す）、
    /// files・bytes はこのコピーの数と大きさ（計画で数えたもの。超えないように切る）。終わったら Finish(files, bytes) を呼ぶ。
    /// </summary>
    public IProgress<FilesCopyProgress>? Files(IReadOnlyList<string> paths, int files, long bytes)
    {
        if (progress is null)
            return null;
        var filesBefore = _files;
        var before = _bytes;
        var checkedBefore = _checked;
        return new InlineProgress<FilesCopyProgress>(p => progress.Report(Make(
            filesBefore + Math.Min(p.Done, files),
            before + Math.Min(p.Copied, bytes),
            checkedBefore + Math.Min(p.Verified, bytes),
            p.Index >= 0 && p.Index < paths.Count ? paths[p.Index] : null,
            p.Phase switch
            {
                CopyPhase.Flush => $"書き込みを確定しています（{MoveExecutor.FormatBytes(p.Flushed)} / {MoveExecutor.FormatBytes(p.Batch)}）",
                CopyPhase.Verify => "照合しています",
                _ => null,
            })));
    }

    /// <summary>1 つ済んだ（失敗しても数える）。</summary>
    public void Finish(int files, long bytes)
    {
        _files += files;
        _bytes += bytes;
        if (checksCopies)
            _checked += bytes;
        progress?.Report(Make(_files, _bytes, _checked, null));
    }

    private sealed class InlineProgress<T>(Action<T> report) : IProgress<T>
    {
        public void Report(T value) => report(value);
    }
}
