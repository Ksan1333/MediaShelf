using System.IO;
using MediaShelf.Core.Catalog;
using MediaShelf.Core.Jobs;
using MediaShelf.Core.Model;
using MediaShelf.Core.Platform;
using MediaShelf.Data;
using MediaShelf.Organizing;
using Microsoft.Data.Sqlite;

namespace MediaShelf.App.Services;

/// <summary>変換すると小さくなりそうなファイル。見込みは、型ごとに減る大きさ（0 なら、その型では出さない）。</summary>
/// <param name="FitSaving">画面の大きさまで縮めたときの見込み（縮めないものは Saving と同じ）。</param>
public sealed record ShrinkCandidate(string Path, long Size, VideoInfo? Video, long Saving, long SmallerSaving, long FitSaving = 0, long FitSmallerSaving = 0)
{
    public bool IsPicture => Video is null;

    /// <param name="fit">画面の大きさまで縮める（画像には効かない）。</param>
    public long SavingOf(ShrinkKind kind, bool fit = false) => kind switch
    {
        ShrinkKind.Picture => IsPicture ? Saving : 0,
        ShrinkKind.SmallerVideo => fit ? FitSmallerSaving : SmallerSaving,
        _ => IsPicture ? 0 : fit ? FitSaving : Saving,
    };
}

/// <param name="Broken">見張りで、壊れた疑いか読めないと分かっているファイル。</param>
/// <param name="Protected">保管フォルダー・ゲームの中・鍵付き・作品に入っていないファイル。</param>
/// <param name="Refused">前に試して、変換できなかったファイル。</param>
public sealed record ShrinkSurvey(IReadOnlyList<ShrinkCandidate> Candidates, int Broken, int Protected, int Refused, string? Problem = null);

/// <param name="Part">今のファイルの進み（0〜1。「作る」の生成を待っている間は null）。</param>
public sealed record ShrinkProgress(int Done, int Total, double? Part, string Path);

public sealed record ShrinkRun(IReadOnlyList<ShrinkJob> Done, IReadOnlyList<(string Path, string Problem)> Failed, bool Cancelled);

/// <summary>「変換前」に残している元のファイル。FullPath は、ドライブがつながっていなければ null。</summary>
/// <param name="MadeFullPath">変換したファイルの今の場所（ドライブがつながっていなければ null）。</param>
public sealed record KeptOriginal(ShrinkJob Job, string? FullPath, string? MadeFullPath = null);

/// <summary>「試しに変換」の結果。前と後の絵（PNG）と、全部を変換したときの大きさの見込み。</summary>
/// <param name="Refused">何度やっても変換できないもの（もう候補に出さない）。</param>
public sealed record ShrinkTrial(byte[] Before, byte[] After, long ExpectedSize, string? Problem = null, bool Refused = false);

/// <summary>容量を減らす変換（docs/design/features/shrink.md）。元のファイルは「変換前」に残し、持ち主が確かめてから消す。</summary>
public sealed partial class LibraryService
{
    private const long ShrinkMargin = 64L << 20;

    /// <summary>変換するもの（テスト・見本では偽物に替える）。ffmpeg がなくても、画像は変換できる。</summary>
    public Func<IShrinker> ShrinkerFactory { get; set; } = () => new ToolShrinker(FfmpegOf(store.DataDirectory));

    private static bool IsShrinkPicture(string path) => Path.GetExtension(path).ToLowerInvariant() is ".png" or ".bmp";

    /// <summary>小さくできそうなファイルを探す（UI スレッドの外で呼ぶ。読むだけ）。</summary>
    /// <param name="folders">調べるフォルダー（空なら、登録したフォルダーすべて）。</param>
    /// <param name="fit">画面の大きさ。縮めたときの見込みも出す（切り替えても調べ直さずに済むように）。</param>
    public ShrinkSurvey FindShrinkable(IReadOnlyCollection<string> folders, Action<int, int>? progress = null, JobReads? reads = null, CancellationToken cancel = default, ShrinkFit? fit = null)
    {
        var roots = LibraryRootsOnline();
        var mirrors = MirrorTargetFolders().ToHashSet(StringComparer.OrdinalIgnoreCase);
        var found = new Dictionary<string, FileInfo>(StringComparer.OrdinalIgnoreCase);
        IEnumerable<string> starts = folders.Count == 0 ? roots.Select(r => r.Path) : folders.Where(Directory.Exists);
        foreach (var folder in starts.Where(f => !IsInsideAny(f, mirrors)).ToList())
            WalkFiles(folder, f => !mirrors.Contains(f), file =>
            {
                if (IsShrinkPicture(file.Name) || FileClassifier.Classify(file.Name) == FileCategory.Video)
                    found[file.FullName] = file;
            }, _ => { }, [], reads, cancel);

        var watched = store.GetWatchedFiles();
        var refused = store.GetShrinkJobs().Where(j => j.State == ShrinkState.Refused && !IsOldRefusal(j)).Select(j => (j.VolumeId, Key: CatalogStore.PathKey(j.SourcePath), j.SizeBefore, j.Kind)).ToHashSet();
        bool IsRefused(FileInfo file, ShrinkKind kind) => refused.Count > 0 && volumes.TryLocate(file.FullName, out var volume, out var relative)
            && refused.Contains((volume.VolumeId, CatalogStore.PathKey(relative), file.Length, kind.ToString()));
        var policies = GetFolderPolicies();
        var cache = new Dictionary<(string, string), FolderPolicy>();
        var locked = LockedWorks();
        var worksOf = ReadDuplicateWorkLinks(found.Keys).WorksOf;
        var all = ListWorks().ToDictionary(w => w.Id, StringComparer.Ordinal);
        var probes = _index.Value.GetVideoProbes();
        var reader = VideoReaderFactory();
        var (broken, guarded, refusals, seen) = (0, 0, 0, 0);
        var candidates = new List<ShrinkCandidate>();
        foreach (var file in found.Values)
        {
            cancel.ThrowIfCancellationRequested();
            progress?.Invoke(seen++, found.Count);
            var stamp = FileWatcher.StampOf(file.LastWriteTimeUtc);
            if (IsUnderFolder(file.FullName, store.DataDirectory) // 「作る」の絵などは、記録が場所と名前を覚えている
                || LibraryPlace(roots, file.FullName) is not { } place || policies.Resolve(place.RootId, place.RelativePath, cache).Handling == FolderHandling.Keep
                || !worksOf.TryGetValue(file.FullName, out var works)
                || works.Any(w => all.GetValueOrDefault(w.Id) is { } work && (work.Kind == MediaKind.Game || locked(work)))) // ゲームの中の画像・動画は、形式を変えると動かなくなる
            {
                guarded++;
                continue;
            }
            // まだ見張りで調べていないものも出す（変換する前に、その 1 件を確かめる）
            if (watched.GetValueOrDefault(file.FullName.ToUpperInvariant()) is { State: not WatchState.Ok } known && known.Size == file.Length && known.ModifiedAt == stamp)
            {
                broken++;
                continue;
            }
            if (IsShrinkPicture(file.Name))
            {
                if (IsRefused(file, ShrinkKind.Picture))
                    refusals++;
                else
                    candidates.Add(new(file.FullName, file.Length, null, (long)(file.Length * (file.Extension.Equals(".bmp", StringComparison.OrdinalIgnoreCase) ? 0.6 : 0.25)), 0));
                continue;
            }
            var key = CatalogStore.PathKey(file.FullName);
            if (!probes.TryGetValue(key, out var probe) || probe.Size != file.Length || probe.ModifiedAt != stamp)
            {
                if (reader is null)
                    continue;
                VideoInfo? info = null;
                void Probe() => info = reader.Probe(file.FullName, cancel);
                if (reads is null)
                    Probe();
                else
                    reads.Read(file.FullName, Probe);
                if (info is null && !CanOpen(file.FullName))
                    continue;
                probe = new VideoProbe(key, file.Length, stamp, info?.Seconds ?? 0, info?.Width ?? 0, info?.Height ?? 0, info?.BitRate ?? 0, info?.Codec ?? "");
                _index.Value.SaveVideoProbe(probe);
            }
            if (probe.Seconds <= 0)
                continue;
            var video = new VideoInfo(probe.Seconds, probe.Width, probe.Height, probe.BitRate, probe.Codec);
            long Saving(ShrinkKind kind, ShrinkFit? box) => VideoShrinker.ExpectedSaving(video, file.Length, kind, box) is > 0 and var saving ? IsRefused(file, kind) ? -1 : saving : 0;
            var (normal, smaller) = (Saving(ShrinkKind.Video, null), Saving(ShrinkKind.SmallerVideo, null));
            var (fitNormal, fitSmaller) = fit is { } screen ? (Saving(ShrinkKind.Video, screen), Saving(ShrinkKind.SmallerVideo, screen)) : (normal, smaller);
            if (normal < 0 || smaller < 0 || fitNormal < 0 || fitSmaller < 0)
                refusals++;
            if (normal > 0 || smaller > 0 || fitNormal > 0 || fitSmaller > 0)
                candidates.Add(new(file.FullName, file.Length, video, Math.Max(0, normal), Math.Max(0, smaller), Math.Max(0, fitNormal), Math.Max(0, fitSmaller)));
        }
        return new([.. candidates.OrderByDescending(c => Math.Max(c.Saving, c.SmallerSaving))], broken, guarded, refusals,
            reader is null && found.Keys.Any(p => !IsShrinkPicture(p)) ? "ffmpeg が見つからないので、動画は調べていません（「集める」の道具を使います）" : null);
    }

    /// <summary>完全バックアップの先で、空きが足りなくなりそうな所（新しいファイルが写る間、古い方も残るため）。</summary>
    public IReadOnlyList<string> FindShortBackups(IReadOnlyCollection<ShrinkCandidate> files, ShrinkKind kind, bool fit = false)
    {
        var need = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        foreach (var pair in GetMirrorPairs())
            if (MirrorFolderOf(pair.SourceVolumeId, pair.SourcePath, "").Path is { } source && MirrorFolderOf(pair.TargetVolumeId, pair.TargetPath, "").Path is { } target)
            {
                var drive = Path.GetPathRoot(target) ?? target;
                need[drive] = need.GetValueOrDefault(drive) + files.Where(f => IsUnderFolder(f.Path, source)).Sum(f => f.Size - f.SavingOf(kind, fit));
            }
        return [.. need.Where(n => n.Value > 0 && MoveEnvironment.FreeSpace(n.Key) is { } free && free < n.Value).Select(n => n.Key)];
    }

    /// <summary>選んだファイルを順に変換する（UI スレッドの外で呼ぶ）。できなかったものは、元のまま残る。</summary>
    /// <param name="gpuBusy">「作る」が生成している（動画「おすすめ」は、終わるまで次を始めない）。</param>
    /// <param name="fit">動画を縮める先（null なら縦横を変えない）。</param>
    public ShrinkRun Shrink(IReadOnlyList<string> paths, ShrinkKind kind, Func<bool> gpuBusy, Action<ShrinkProgress>? progress = null, JobTurns? turns = null, CancellationToken cancel = default, ShrinkFit? fit = null)
    {
        var shrinker = ShrinkerFactory();
        var (done, failed) = (new List<ShrinkJob>(), new List<(string, string)>());
        try
        {
            for (var i = 0; i < paths.Count; i++)
            {
                var (path, count) = (paths[i], i);
                while (kind == ShrinkKind.Video && gpuBusy())
                {
                    progress?.Invoke(new(count, paths.Count, null, path));
                    cancel.WaitHandle.WaitOne(GpuCheck);
                    cancel.ThrowIfCancellationRequested();
                }
                cancel.ThrowIfCancellationRequested();
                progress?.Invoke(new(count, paths.Count, 0, path));
                (ShrinkJob? Job, string? Problem) result = default;
                void Work()
                {
                    try
                    {
                        result = ShrinkOne(shrinker, path, kind, fit, new ProgressRelay<double>(part => progress?.Invoke(new(count, paths.Count, part, path))), cancel);
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or System.ComponentModel.Win32Exception or SqliteException)
                    {
                        result = (null, ex.Message);
                    }
                }
                if (turns is null)
                    Work();
                else
                    turns.Run(kind switch
                    {
                        ShrinkKind.Picture => [.. JobDisks.For(path), JobResource.HeavyCpu],
                        ShrinkKind.Video => [JobResource.Gpu],
                        _ => [JobResource.HeavyCpu],
                    }, Work);
                if (result.Job is { } job)
                    done.Add(job);
                if (result.Problem is { } problem)
                    failed.Add((path, problem));
            }
            return new(done, failed, false);
        }
        catch (OperationCanceledException)
        {
            return new(done, failed, true);
        }
    }

    /// <summary>
    /// 壊れた元から変換すると、壊れたことが分からなくなるので、変換できない理由を返す（null は変換してよい）。
    /// 見張りでまだ調べていない・そのあと変わったファイルは、ここで読んで確かめ、見張りの記録に残す。
    /// </summary>
    private string? SourceProblem(string path, long size, string stamp, CancellationToken cancel)
    {
        var known = store.GetWatchedFile(path);
        if (known is null || known.Size != size || known.ModifiedAt != stamp)
        {
            var full = store.GetFullHash(path) is { } hash && hash.Size == size && hash.ModifiedAt == stamp ? hash.Full : null;
            known = FileWatcher.Check(path, known, full, p => OpenChecker(p, cancel), UtcNow(), null, cancel);
            if (known is null)
                return "今は読めません（ほかのアプリが使っているか、変わっている途中です）";
            RetryWhileBusy(() => store.SaveWatchedFiles([known]));
        }
        return known.State switch
        {
            WatchState.Ok => null,
            WatchState.Broken => "壊れた疑いがあるので変換しません（「ファイルの見張り」で確かめられます）",
            _ => "元のファイルが読めないので変換しません" + (known.Detail is { } detail ? $"（{detail}）" : ""),
        };
    }

    /// <summary>4.4.0 が断った、記録の入った画像（今は記録ごと移せる）。</summary>
    private static bool IsOldRefusal(ShrinkJob job) => job.Detail is "画像に文字の記録（AI の作り方など）が入っているので変換しません" or "画像に撮影の情報が入っているので変換しません";

    /// <summary>何度やっても変換できないものは、覚えて候補に出さない。覚えたら true。</summary>
    private bool Refuse(string path, ShrinkKind kind, long size, string problem)
    {
        if (problem.StartsWith("変換できませんでした", StringComparison.Ordinal) || !volumes.TryLocate(path, out var volume, out var relative))
            return false;
        RetryWhileBusy(() => store.SaveShrinkJob(new(Guid.NewGuid().ToString("N"), null, volume.VolumeId, relative, "", "", kind.ToString(), size, 0, UtcNow(), ShrinkState.Refused, problem)));
        return true;
    }

    private (ShrinkJob? Job, string? Problem) ShrinkOne(IShrinker shrinker, string path, ShrinkKind kind, ShrinkFit? fit, IProgress<double> progress, CancellationToken cancel)
    {
        if (journal is null)
            return (null, "ファイル操作の記録先が設定されていません");
        var file = new FileInfo(path);
        if (!file.Exists)
            return (null, "ファイルが見つかりません");
        var (size, stamp) = (file.Length, FileWatcher.StampOf(file.LastWriteTimeUtc));
        if (LibraryPlace(LibraryRootsOnline(), path) is not { } place || GetFolderPolicies().Resolve(place.RootId, place.RelativePath).Handling == FolderHandling.Keep)
            return (null, "保管フォルダーのファイルは変換しません");
        if (IsUnderFolder(path, store.DataDirectory))
            return (null, "MediaShelf のデータのフォルダーの中は変換しません");
        if (!volumes.TryLocate(path, out var volume, out var relative))
            return (null, "ドライブが見つかりません");
        if (MoveEnvironment.FreeSpace(path) is { } free && free < size + ShrinkMargin)
            return (null, $"ドライブの空きが足りません（{MoveExecutor.FormatBytes(size)} 要ります）");
        if (SourceProblem(path, size, stamp, cancel) is { } broken)
            return (null, broken);
        var id = Guid.NewGuid().ToString("N");
        var kept = KeptOriginals.Prepare(volume.MountPath);
        var result = shrinker.Convert(path, Path.Combine(WorkingFolder(kept), id), kind, null, progress, cancel, fit);
        if (result.Path is not { } made)
        {
            var problem = result.Problem ?? "変換できませんでした";
            Refuse(path, kind, size, problem);
            return (null, problem);
        }
        try
        {
            file.Refresh();
            Memos?.Carry(path, made);
            File.SetCreationTimeUtc(made, file.CreationTimeUtc);
            File.SetLastWriteTimeUtc(made, file.LastWriteTimeUtc);
            return ChangingFiles<(ShrinkJob?, string?)>(() =>
            {
                file.Refresh();
                if (!file.Exists || file.Length != size || FileWatcher.StampOf(file.LastWriteTimeUtc) != stamp)
                    return (null, "変換している間に、元のファイルが変わりました");
                var target = Path.ChangeExtension(path, Path.GetExtension(made));
                if (!string.Equals(target, path, StringComparison.OrdinalIgnoreCase) && File.Exists(target))
                    return (null, $"「{Path.GetFileName(target)}」がもうあります");
                var original = FreeName(Path.Combine(kept, relative));
                var workId = store.ReadFileWorks([place]).Links.FirstOrDefault()?.WorkId;
                var job = new ShrinkJob(id, workId, volume.VolumeId, relative, Path.GetRelativePath(volume.MountPath, original), Path.GetRelativePath(volume.MountPath, target),
                    kind.ToString(), size, result.Size, UtcNow(), ShrinkState.Kept);
                RetryWhileBusy(() => store.SaveShrinkJob(job)); // 途中で落ちても、元の場所が分かるように先に書く
                if (Swap("shrink", path, original, made, target) is { } error)
                {
                    if (!File.Exists(original))
                        store.DeleteShrinkJob(id);
                    return (null, error);
                }
                CarryShrunk(path, original, target);
                return (job, null);
            });
        }
        finally
        {
            TryDelete(made); // 入れ替えが済んでいるのに、片付けの失敗で「変換できませんでした」にしない
        }
    }

    /// <summary>今のファイル（from）を away へ、新しいファイル（made）を to へ、名前の付け替えで入れ替える。だめなら元の形に戻す。</summary>
    private string? Swap(string operation, string from, string away, string made, string to)
    {
        IReadOnlyList<PlannedMove> moves = [new(from, away), new(made, to)];
        var id = Guid.NewGuid().ToString("N");
        journal!.Append(new JournalEntry(id, UtcNow(), operation, "planned", moves));
        string? error = null;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(away)!);
            if (File.Exists(from))
                File.Move(from, away);
            try
            {
                File.Move(made, to);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                error = ex.Message;
                if (File.Exists(away))
                    File.Move(away, from);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            error ??= ex.Message;
        }
        journal.Append(new JournalEntry(id, UtcNow(), operation, error is null ? "done" : "failed", moves, error));
        return error;
    }

    /// <summary>
    /// 入れ替えたあと: from にあった作品のファイルが to になったので、作品の ID・タグ・文字起こしを引き継ぐ。前の中身の指紋は、それを移した先（away）へ。
    /// </summary>
    private void CarryShrunk(string from, string away, string to)
    {
        var roots = LibraryRootsOnline();
        var file = new FileInfo(to);
        RetryWhileBusy(() => store.RelocateContentHashes([(from, away)]));
        if (LibraryPlace(roots, from) is { } old && LibraryPlace(roots, to) is { } now)
        {
            if (!string.Equals(old.RelativePath, now.RelativePath, StringComparison.Ordinal))
            {
                var parser = CreateNameParser();
                foreach (var work in ListWorks([.. store.ReadFileWorks([old]).Links.Select(l => l.WorkId)]))
                {
                    var source = string.Equals(work.SourcePath, old.RelativePath, StringComparison.OrdinalIgnoreCase) ? now.RelativePath : work.SourcePath;
                    var parsed = ReadName(parser, source, work.Unit, work.Kind, work.SourcePath);
                    var title = work.Unit == WorkUnit.Group ? FolderFormats.TitleOf(Path.GetFileName(source)) : parsed.Title;
                    RetryWhileBusy(() => store.RelocateWork(work.Id, [(old.RelativePath, now.RelativePath)], title, parsed.Facts));
                }
            }
            RetryWhileBusy(() => store.UpdateAssetContent(now.RootId, now.RelativePath, file.Length, file.LastWriteTimeUtc));
        }
        if (!string.Equals(from, to, StringComparison.OrdinalIgnoreCase))
        {
            CarryTexts(store, [new(from, to)]);
            CarryOutside(store, volumes, [new(from, to)]);
        }
        if (File.Exists(Path.Combine(store.DataDirectory, IndexStore.FileName)))
            _index.Value.RestampTranscript(CatalogStore.PathKey(to), file.Length, FileWatcher.StampOf(file.LastWriteTimeUtc));
    }

    /// <summary>変換の途中のファイルを置く所（前に途中で終わったものは消す）。</summary>
    private static string WorkingFolder(string kept)
    {
        var folder = Directory.CreateDirectory(Path.Combine(kept, ".途中")).FullName;
        foreach (var left in Directory.EnumerateFiles(folder).Where(f => DateTime.UtcNow - File.GetLastAccessTimeUtc(f) > TimeSpan.FromDays(2)
            && DateTime.UtcNow - File.GetCreationTimeUtc(f) > TimeSpan.FromDays(2)).ToList())
            TryDelete(left);
        return folder;
    }

    private static string FreeName(string path)
    {
        var free = path;
        for (var i = 2; File.Exists(free); i++)
            free = Path.Combine(Path.GetDirectoryName(path)!, $"{Path.GetFileNameWithoutExtension(path)} ({i}){Path.GetExtension(path)}");
        return free;
    }

    private static bool TryDelete(string path)
    {
        try
        {
            File.SetAttributes(path, FileAttributes.Normal); // 読み取り専用でも消せるように
            File.Delete(path);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    // ---- 残している元のファイル ----

    /// <summary>「変換前」に残しているもの（新しい順）と、これまでに空けた大きさ。</summary>
    public (IReadOnlyList<KeptOriginal> Kept, long Freed) GetKeptOriginals()
    {
        var jobs = store.GetShrinkJobs();
        var kept = new List<KeptOriginal>();
        foreach (var job in jobs.Where(j => j.State == ShrinkState.Kept))
        {
            var full = OnVolume(job, job.KeptPath);
            if (full is not null && !File.Exists(full))
            {
                store.DeleteShrinkJob(job.Id); // 移す前に落ちたか、持ち主が自分で消した・戻した
                continue;
            }
            kept.Add(new(job, full, full is null ? null : FindMade(job) ?? OnVolume(job, job.MadePath)));
        }
        return (kept, jobs.Where(j => j.State == ShrinkState.Deleted).Sum(j => j.SizeBefore - j.SizeAfter));
    }

    private string? OnVolume(ShrinkJob job, string path) =>
        volumes.GetMountedVolumes().FirstOrDefault(v => string.Equals(v.VolumeId, job.VolumeId, StringComparison.OrdinalIgnoreCase)) is { } volume ? Path.Combine(volume.MountPath, path) : null;

    /// <summary>元を残しているフォルダー（<see cref="KeptOriginals"/>）。</summary>
    private static string KeptFolderOf(ShrinkJob job, string original) => original[..^job.KeptPath.Length] + job.KeptPath[..job.KeptPath.IndexOf('\\')];

    /// <summary>変換したファイルの今の場所（名前を変えた・移したものも、作品から探す）。なければ null。</summary>
    private string? FindMade(ShrinkJob job)
    {
        if (OnVolume(job, job.MadePath) is { } made && File.Exists(made))
            return made;
        if (job.WorkId is null || ListWorks([job.WorkId]).FirstOrDefault() is not { } work
            || LibraryRootsOnline().FirstOrDefault(r => r.RootId == work.RootId).Path is not { } root)
            return null;
        return store.GetWorkAssets(work.Id).Select(a => Path.Combine(root, a.RelativePath)).FirstOrDefault(p =>
            (work.Unit == WorkUnit.File || string.Equals(Path.GetFileName(p), Path.GetFileName(job.MadePath), StringComparison.OrdinalIgnoreCase))
            && new FileInfo(p) is { Exists: true } file && file.Length == job.SizeAfter);
    }

    /// <summary>元のファイルに戻し、変換したものを消す（UI スレッドの外で呼ぶ）。</summary>
    public (IReadOnlyList<string> WorkIds, IReadOnlyList<(string Name, string Problem)> Failed) RestoreOriginals(IReadOnlyCollection<string> jobIds)
    {
        var (works, failed) = (new List<string>(), new List<(string, string)>());
        foreach (var job in store.GetShrinkJobs().Where(j => j.State == ShrinkState.Kept && jobIds.Contains(j.Id)))
        {
            string? problem;
            try
            {
                problem = ChangingFiles(() => RestoreOriginal(job));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SqliteException)
            {
                problem = ex.Message;
            }
            if (problem is not null)
                failed.Add((Path.GetFileName(job.SourcePath), problem));
            else if (job.WorkId is { } work)
                works.Add(work);
        }
        return (works, failed);
    }

    private string? RestoreOriginal(ShrinkJob job)
    {
        if (journal is null || OnVolume(job, job.KeptPath) is not { } original)
            return "ドライブがつながっていません";
        if (!File.Exists(original))
            return "元のファイルが見つかりません";
        var expected = OnVolume(job, job.MadePath)!;
        var made = FindMade(job) ?? expected;
        var hasMade = File.Exists(made);
        if (hasMade && new FileInfo(made).Length != job.SizeAfter)
            return "変換したあとで中身が変わっているので、戻しませんでした";
        // 変換のあとで名前を変えた・移したものは、今の場所と名前に戻す
        var source = OnVolume(job, job.SourcePath)!;
        var to = string.Equals(made, expected, StringComparison.OrdinalIgnoreCase) ? source : Path.ChangeExtension(made, Path.GetExtension(source));
        if (!string.Equals(to, made, StringComparison.OrdinalIgnoreCase) && File.Exists(to))
            return $"「{Path.GetFileName(to)}」がもうあります";
        if (!volumes.TryLocate(to, out var there, out _) || !string.Equals(there.VolumeId, job.VolumeId, StringComparison.OrdinalIgnoreCase))
            return $"変換したファイルを別のドライブへ移しているので、戻せません。元のファイルは {original} にあります";
        Directory.CreateDirectory(Path.GetDirectoryName(to)!);
        var kept = KeptFolderOf(job, original);
        var away = Path.Combine(WorkingFolder(kept), job.Id + Path.GetExtension(made));
        if (Swap("shrink-restore", made, away, original, to) is { } error)
            return error;
        RetryWhileBusy(() => store.SaveShrinkJob(job with { State = ShrinkState.Restored }));
        CarryShrunk(made, away, to);
        RetryWhileBusy(() =>
        {
            store.RelocateContentHashes([(original, to)]); // 前に正常と確かめた指紋も戻す
            store.ForgetContentHashes([away.ToUpperInvariant()]);
        });
        if (hasMade)
            TryDelete(away);
        RemoveEmptyFolders(Path.GetDirectoryName(original), kept);
        return null;
    }

    /// <summary>元のファイルを完全に消す（持ち主が一覧で確かめたあと、UI スレッドの外で呼ぶ）。変換したものが見つからないときは消さない。</summary>
    public (long Freed, IReadOnlyList<(string Name, string Problem)> Failed) DeleteOriginals(IReadOnlyCollection<string> jobIds)
    {
        var (freed, failed) = (0L, new List<(string, string)>());
        foreach (var job in store.GetShrinkJobs().Where(j => j.State == ShrinkState.Kept && jobIds.Contains(j.Id)))
        {
            if (ChangingFiles(() => DeleteOriginal(job)) is { } problem)
                failed.Add((Path.GetFileName(job.SourcePath), problem));
            else
                freed += job.SizeBefore - job.SizeAfter;
        }
        return (freed, failed);
    }

    private string? DeleteOriginal(ShrinkJob job)
    {
        if (journal is null || OnVolume(job, job.KeptPath) is not { } original)
            return "ドライブがつながっていません";
        if (FindMade(job) is not { } made || new FileInfo(made).Length == 0)
            return "変換したファイルが見つからないので、元を残しました";
        var id = Guid.NewGuid().ToString("N");
        IReadOnlyList<PlannedMove> moves = [new(original, "")];
        journal.Append(new JournalEntry(id, UtcNow(), "shrink-delete", "planned", moves));
        var deleted = TryDelete(original);
        journal.Append(new JournalEntry(id, UtcNow(), "shrink-delete", deleted ? "done" : "failed", moves));
        if (!deleted)
            return "消せませんでした（使用中か、権限がありません）";
        RetryWhileBusy(() =>
        {
            store.SaveShrinkJob(job with { State = ShrinkState.Deleted });
            store.ForgetContentHashes([original.ToUpperInvariant()]);
        });
        RemoveEmptyFolders(Path.GetDirectoryName(original), KeptFolderOf(job, original));
        return null;
    }

    private static void RemoveEmptyFolders(string? folder, string top)
    {
        try
        {
            for (; folder is not null && IsUnderFolder(folder, top) && !Directory.EnumerateFileSystemEntries(folder).Any(); folder = Path.GetDirectoryName(folder))
                Directory.Delete(folder);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // 空のフォルダーが残るだけ
        }
    }

    /// <summary>10 秒だけ変換して、前と後の絵を比べられるようにする（画像は全部を変換する）。ファイルは残さない。</summary>
    /// <param name="start">始まりの秒。</param>
    /// <param name="fit">動画を縮める先（null なら縦横を変えない）。</param>
    public ShrinkTrial TryShrink(ShrinkCandidate file, ShrinkKind kind, double start, CancellationToken cancel = default, ShrinkFit? fit = null)
    {
        const double Length = 10;
        var folder = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "MediaShelf", "shrink", Guid.NewGuid().ToString("N"))).FullName;
        try
        {
            var shrinker = ShrinkerFactory();
            var seconds = file.Video is { } v ? Math.Min(Length, v.Seconds) : 0;
            var result = shrinker.Convert(file.Path, Path.Combine(folder, "after"), kind, file.IsPicture ? null : (start, seconds), null, cancel, fit);
            if (result.Path is not { } made)
            {
                var problem = result.Problem ?? "変換できませんでした";
                return new([], [], 0, problem, file.IsPicture && Refuse(file.Path, kind, file.Size, problem)); // 動画は一部だけなので、決めない
            }
            var (before, after) = (shrinker.Frame(file.Path, file.IsPicture ? 0 : start + (seconds / 2), cancel), shrinker.Frame(made, seconds / 2, cancel));
            return before is null || after is null ? new([], [], 0, "見比べる絵を取り出せませんでした")
                : new(before, after, file.Video is { } video ? (long)(result.Size * video.Seconds / seconds) : result.Size);
        }
        finally
        {
            try
            {
                Directory.Delete(folder, recursive: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // 一時フォルダーに残るだけ
            }
        }
    }
}
