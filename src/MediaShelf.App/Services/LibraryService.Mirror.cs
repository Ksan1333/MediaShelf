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

/// <summary>完全バックアップ（組・計画・実行・片付け）と、中身の照合。</summary>
public sealed partial class LibraryService
{
    // ---- 完全バックアップ（v1.2.0。2026-11-06 ユーザー決定: どのフォルダーでも・押したときだけ・要らないものはすぐごみ箱へ・中身が違うものは置き換える） ----

    public IReadOnlyList<MirrorPair> GetMirrorPairs() => store.GetMirrorPairs();

    public void SetMirrorPlace(string pairId, string place) => store.SetMirrorPlace(pairId, place);

    /// <summary>実行した記録を残す（見本用）。</summary>
    internal void RecordMirrorRun(string pairId, string state, DateTime atUtc) => store.RecordMirrorRun(pairId, state, atUtc);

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
    /// <param name="reads">裏の作業の列に乗せるとき: 1 ファイルごとに、両方のディスクの順番をもらう。</param>
    public MirrorVerifyResult RunMirrorVerify(MirrorVerifyPreview preview, IProgress<BackupCopyProgress>? progress = null, CancellationToken cancellationToken = default,
        JobReads? reads = null)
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
            (VerifyOutcome Outcome, string? Detail) result = default;
            void Compare() => result = ContentVerifier.Compare(Path.Combine(source, path), Path.Combine(target, path), meter.Bytes(path, bytes), cancellationToken);
            try
            {
                if (reads is null)
                    Compare();
                else
                    reads.Read([source, target], Compare);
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
                if (kind == MirrorVerifyProblem.Different)
                {
                    try
                    {
                        kind = WhichIsBroken(Path.Combine(source, path), Path.Combine(target, path), reads, cancellationToken);
                    }
                    catch (OperationCanceledException)
                    {
                        // 中止しても、違っていたことは残す（次に照合するときは、このファイルから続ける）
                        store.AddMirrorVerifyProblem(id, path, kind, result.Detail, UtcNow());
                        return Finish(BackupRun.Cancelled, null, cancelled: true);
                    }
                }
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

    /// <summary>組のバックアップ元・バックアップ先の今の場所（つながっているものだけ。ドライブに問い合わせるので UI スレッドの外で呼ぶ）。</summary>
    public IReadOnlyList<string> MirrorFolders(IEnumerable<MirrorPair> pairs) =>
        [.. pairs.SelectMany(p => new[] { MirrorFolderOf(p.SourceVolumeId, p.SourcePath, "バックアップ元").Path, MirrorFolderOf(p.TargetVolumeId, p.TargetPath, "バックアップ先").Path })
            .OfType<string>()];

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
    /// <param name="reads">裏の作業の列に乗せるとき: 写すもの（1 件か、まとめた分）ごとに、両方のディスクの順番をもらう。名前の付け替えは短いのでもらわない。</param>
    public MirrorResult RunMirrorGroup(MirrorGroup group, IProgress<BackupCopyProgress>? progress = null, CancellationToken cancellationToken = default, JobReads? reads = null)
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
        List<string> folders = [.. members.SelectMany(m => new[] { m.SourceFolder!, m.TargetFolder! })];
        Action<Action>? turn = reads is null ? null : copy => reads.Read(folders, copy);
        var executor = new MoveExecutor(journal, MoveEnvironment) { AfterFileCopied = AfterFileCopied, Turn = turn };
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
            MoveResult? replacing = null;
            void Replace() => replacing = executor.Replace(new PlannedMove(Source(path), to), () =>
            {
                if (!planned && (File.Exists(to) || Directory.Exists(to)) && !occupants.Contains(path))
                    return "移す先にもう同じ名前のものがあります（上書きしません）";
                var (error, trashPath) = TrashIn(path);
                trashed = trashPath;
                return error;
            }, meter.Steps(Shown(path), bytes), cancellationToken);
            try
            {
                if (turn is null)
                    Replace();
                else
                    turn(Replace);
            }
            catch (OperationCanceledException)
            {
                // 順番を待っている間に止めたら、何もしていない。置き換えたあとの間（半分の速さ）に止めたら、その分は下で数える
                if (replacing is null)
                    return Result(cancelled: true);
            }
            var result = replacing!;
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
}
