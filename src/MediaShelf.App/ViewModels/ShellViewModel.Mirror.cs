using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.Input;
using MediaShelf.App.Services;
using MediaShelf.Core.Catalog;
using MediaShelf.Organizing;

namespace MediaShelf.App.ViewModels;

/// <summary>バックアップの画面の「完全バックアップ」の 1 行。</summary>
public sealed class MirrorRow(MirrorPair pair, string sourceText, string targetText, string stateText, BackupRun? lastRun = null,
    MirrorVerification? verification = null, int problems = 0, string sourceDisk = "", string targetDisk = "")
{
    public MirrorPair Pair { get; } = pair;

    /// <summary>「3-2-1」の数え方で見たこの組。</summary>
    public BackupCopy Copy => new($"{Pair.SourceVolumeId}|{Pair.SourcePath}", NameOf(SourceText), sourceDisk, targetDisk, Pair.IsAway, BackupPlaces.CopiedAt(LastRun));

    public bool IsAway => Pair.IsAway;

    public string PlaceText => Pair.IsAway ? Pair.Place : "家";

    public BackupRun? LastRun { get; } = lastRun;

    public MirrorVerification? Verification { get; } = verification;

    public int Problems { get; } = problems;

    public string LastRunText { get; } = ShellViewModel.DescribeRun(lastRun, DateTime.UtcNow);

    public string VerifyText { get; } = ShellViewModel.DescribeVerify(verification, problems, DateTime.UtcNow);

    /// <summary>照合が途中（最初からやり直す項目を出す）。</summary>
    public bool CanRestartVerify => Verification?.IsPaused == true;

    public string VerifyMenuText => CanRestartVerify ? "中身の照合を続ける…" : "中身を照合…";

    public string SourceText { get; } = sourceText;

    public string TargetText { get; } = targetText;

    public string StateText { get; } = stateText;

    public bool IsConnected => StateText == "接続中";

    /// <summary>1 行目: フォルダーの名前だけ（「架空のセーブ → セーブの写し」）。</summary>
    public string Title => $"{NameOf(SourceText)}  →  {NameOf(TargetText)}";

    /// <summary>除外の型がある（2026-11-20 段階⑤。あるときだけ行に出す）。</summary>
    public bool HasExcludes => Pair.Excludes.Count > 0;

    public string ExcludesText => HasExcludes ? $"除外 {Pair.Excludes.Count:N0} 件: {string.Join("　", Pair.Excludes)}" : "";

    private static string NameOf(string path) => System.IO.Path.GetFileName(System.IO.Path.TrimEndingDirectorySeparator(path)) is { Length: > 0 } name ? name : path;
}

// 完全バックアップ（v1.2.0。2026-11-06 ユーザー希望「指定したフォルダを指定したフォルダへ完全バックアップ（要らないファイルがあったら削除する）」。
// 決定: どのフォルダーでも・押したときだけ（毎回確認の画面）・要らないものはすぐごみ箱へ・中身が違うものはバックアップ元で置き換える）。
public sealed partial class ShellViewModel
{
    /// <summary>バックアップの画面: 完全バックアップの組。</summary>
    public ObservableCollection<MirrorRow> Mirrors { get; } = [];

    public bool HasNoMirrors => Mirrors.Count == 0;

    private (IReadOnlyList<MirrorRow> Rows, IReadOnlyList<MirrorVerifyProblem> Problems) ReadMirrors()
    {
        var runs = _library.GetMirrorRuns();
        var verifications = _library.GetMirrorVerifications();
        var problems = _library.GetMirrorVerifyProblems();
        var counts = problems.GroupBy(p => p.PairId).ToDictionary(g => g.Key, g => g.Count());
        var rows = _library.GetMirrorPairs().Select(p =>
        {
            var (source, sourceReason) = _library.MirrorFolderOf(p.SourceVolumeId, p.SourcePath, "バックアップ元");
            var (target, targetReason) = _library.MirrorFolderOf(p.TargetVolumeId, p.TargetPath, "バックアップ先");
            string Last(string? mount, string path) => mount is null ? path : path.Length == 0 ? mount : System.IO.Path.Combine(mount, path);
            // つながっていないディスクは、ボリュームで 1 台と数える
            string Disk(string volume, string? folder) => folder is null ? volume : string.Join("+", JobDisks.For(folder).Select(d => d.Key));
            return new MirrorRow(p, source ?? Last(p.SourceLastMount, p.SourcePath), target ?? Last(p.TargetLastMount, p.TargetPath),
                sourceReason ?? targetReason ?? "接続中", runs.GetValueOrDefault(p.Id), verifications.GetValueOrDefault(p.Id), counts.GetValueOrDefault(p.Id),
                Disk(p.SourceVolumeId, source), Disk(p.TargetVolumeId, target));
        }).ToList();
        return (rows, problems);
    }

    private void FillMirrors((IReadOnlyList<MirrorRow> Rows, IReadOnlyList<MirrorVerifyProblem> Problems) data)
    {
        Mirrors.Clear();
        foreach (var row in data.Rows)
            Mirrors.Add(row);
        MirrorProblems.Clear();
        var pairs = data.Rows.ToDictionary(r => r.Pair.Id);
        foreach (var problem in data.Problems.Take(ProblemListLimit))
        {
            if (pairs.TryGetValue(problem.PairId, out var row))
                MirrorProblems.Add(new MirrorProblemRow(problem, row.Title, System.IO.Path.Combine(row.SourceText, problem.Path), System.IO.Path.Combine(row.TargetText, problem.Path)));
        }
        MirrorProblemCount = data.Problems.Count;
        OnPropertyChanged(nameof(MirrorProblemCount));
        OnPropertyChanged(nameof(HasNoMirrors));
        RefreshBackupPlaces();
        RaiseBackupState();
    }

    /// <summary>「＋ 完全バックアップを足す…」: バックアップ元 → バックアップ先を選び、何をするかを確かめてから登録する（まだ写さない）。</summary>
    [RelayCommand]
    private async Task AddMirrorAsync()
    {
        if (_dialogs.PickFolder("完全バックアップ: バックアップ元のフォルダーを選ぶ") is not { } source)
            return;
        if (_dialogs.PickFolder("完全バックアップ: バックアップ先のフォルダーを選ぶ（中身はバックアップ元と同じにされます）") is not { } target)
            return;
        if (!_dialogs.Confirm("完全バックアップを足す",
                "バックアップ先をバックアップ元とまったく同じにします。行うたびに、中身が違うものはバックアップ元のもので置き換え、バックアップ元にないものと置き換えた古い方は、"
                + $"Windows のごみ箱へ移します（ごみ箱が使えない・ごみ箱の上限より大きいものは、バックアップ先の中のごみ箱フォルダー（{BackupSync.TrashFolderName}）に残します）。"
                + "行うのはボタンを押したときだけで、毎回 先に一覧を見せます。",
                [$"バックアップ元: {source}", $"バックアップ先: {target}"], "足す"))
            return;
        var error = await Task.Run(() => _library.AddMirrorPair(source, target));
        StatusText = error is null ? "完全バックアップを足しました。「実行…」か「すべてバックアップ」でコピーします" : $"完全バックアップを足せませんでした: {error}";
        // v1.2.1: 状態欄だけでは気づかないので、足せなかった理由は画面に出す
        if (error is not null)
            _dialogs.Confirm("完全バックアップを足せません", error, [$"バックアップ元: {source}", $"バックアップ先: {target}"], "閉じる");
        await LoadBackupsAsync();
    }

    /// <summary>行の「外す」: 組を外す（どちらのフォルダーにも触れない）。</summary>
    [RelayCommand]
    private async Task RemoveMirrorAsync(MirrorRow? row)
    {
        if (row is null)
            return;
        if (!_dialogs.Confirm("完全バックアップを外す", "この組を外します。バックアップ元・バックアップ先のファイルはそのまま残ります。",
                [$"{row.SourceText}  →  {row.TargetText}"], "外す"))
            return;
        await Task.Run(() => _library.RemoveMirrorPair(row.Pair.Id));
        StatusText = "完全バックアップを外しました";
        await LoadBackupsAsync();
    }

    /// <summary>行の「行う…」。</summary>
    [RelayCommand]
    private Task RunMirrorAsync(MirrorRow? row) => row is null ? Task.CompletedTask : RunMirrorsAsync([row.Pair]);

    /// <summary>除外の設定の説明（2026-11-20 段階⑤）。</summary>
    public const string MirrorExcludesHelp =
        "比べないものの型を、1 行に 1 つ、バックアップ元のフォルダーからの相対パスで書きます。\n"
        + "* は名前の中の何文字でも、** はフォルダーをいくつでも、? は 1 文字に当たります。"
        + "「\\」を含まない型はどのフォルダーの中の名前にも（例 Thumbs.db）、「\\」を含む型は組のフォルダーからの場所に当たります。"
        + "「\\」で始めると組のフォルダーのすぐ下だけ、末尾を「\\」にするとそのフォルダーとその中です（例 Cache\\）。\n"
        + "当たるものは、バックアップ元・バックアップ先のどちらでも比べず、コピーせず、ごみ箱フォルダーへも移動しません（バックアップ先にもうあるものは、そのまま残ります）。";

    /// <summary>行の「除外…」: 組の除外の型を決める（2026-11-20 段階⑤）。次に行う・照合するときから使う。</summary>
    [RelayCommand]
    private async Task EditMirrorExcludesAsync(MirrorRow? row)
    {
        if (row is null)
            return;
        var text = _dialogs.PromptLines("除外の設定", $"{MirrorExcludesHelp}\n組: {row.SourceText}  →  {row.TargetText}",
            string.Join(Environment.NewLine, row.Pair.Excludes), "保存", BackupExclusions.Examples, BackupExclusions.Validate);
        if (text is null)
            return;
        var patterns = BackupExclusions.Parse(text);
        await Task.Run(() => _library.SetMirrorExcludes(row.Pair.Id, patterns));
        StatusText = patterns.Count == 0
            ? "完全バックアップの除外をなくしました（次に行うときから、全部を比べます）"
            : $"完全バックアップの除外を {patterns.Count:N0} 件にしました（次に行う・照合するときから使います）";
        await LoadBackupsAsync();
    }

    /// <summary>ホームとバックアップの画面の「すべてバックアップ」: 完全バックアップをすべて行う（一覧を確かめてから）。</summary>
    [RelayCommand]
    private Task BackupEverythingAsync() => RunMirrorsAsync(_library.GetMirrorPairs(), skipAway: true);

    /// <summary>別の場所に置いてあって、今つながっていない組は飛ばす（全部がそうなら、つながっていないことを知らせるために残す）。</summary>
    private IReadOnlyList<MirrorPair> Reachable(IReadOnlyList<MirrorPair> pairs) =>
        pairs.Where(p => !p.IsAway || _library.MirrorFolderOf(p.TargetVolumeId, p.TargetPath, "").Path is not null).ToList() is { Count: > 0 } found ? found : pairs;

    /// <summary>空きを数えるときの余裕（MoveExecutor が 1 回のコピーの前に確かめるのと同じ）。</summary>
    private const long MirrorSpaceMargin = 16L << 20;

    /// <summary>
    /// 完全バックアップを行う: 比べる（裏で。読んだフォルダー・ファイルの数を出す。中止できる）→ 確認の画面（名前を変える・写す・置き換える・ごみ箱フォルダーへ）→
    /// 空きが足りなければ、ごみ箱フォルダーの古いものを消すかを聞く → 行う。
    /// </summary>
    public async Task RunMirrorsAsync(IReadOnlyList<MirrorPair> pairs, bool skipAway = false)
    {
        if (pairs.Count == 0)
        {
            StatusText = "完全バックアップがありません。お手入れの「バックアップ」の「＋ 完全バックアップを足す…」で足せます";
            return;
        }
        if (_backupRunning)
        {
            StatusText = "バックアップの実行中です。終わってからもう一度押してください";
            return;
        }
        _backupRunning = true;
        try
        {
            const string comparing = "バックアップ元とバックアップ先を比べています…";
            var cancel = BeginBackupProgress("完全バックアップ", comparing);
            StatusText = "";
            // 2026-11-20 段階①: 比べている間も、読んだフォルダー・ファイルの数を出す（数十万件だと数分かかり、止まって見えた）。組が 2 つ以上なら数を足していく
            var scanning = true;
            var scan = new ThrottledProgress<BackupScanProgress>(p =>
            {
                if (scanning && BackupProgress is { IsCancelling: false } view && _backupActivity is { } activity)
                {
                    view.Current = $"{comparing}（フォルダー {p.Folders:N0}・ファイル {p.Files:N0}）";
                    activity.Text = $"完全バックアップ: {view.Current}";
                }
            });
            // 2026-11-20 段階⑤: バックアップ先のドライブが同じ組はまとめて比べる（置き場を共有し、組の間で移したものもコピーせずに移す）
            MirrorBatch batch;
            try
            {
                batch = await RunBackupJobAsync("完全バックアップの前に比べる", reads =>
                {
                    MirrorBatch? found = null;
                    if (skipAway)
                        pairs = Reachable(pairs);
                    reads.Read(_library.MirrorFolders(pairs), () => found = _library.PlanMirrors(pairs, cancel, scan));
                    return found!;
                });
            }
            catch (OperationCanceledException)
            {
                StatusText = "完全バックアップを中止しました（比べている途中で止めました。何も変えていません）";
                return;
            }
            finally
            {
                scanning = false;
            }
            var previews = batch.Previews;
            var ready = previews.Where(p => p.Plan is not null).ToList();
            UiActivity.Mark("Mirror.Confirm"); // 2026-11-20 フリーズ対策の見張り（置き換えるものの大きさを画面のスレッドで読む。#3）
            // 2026-11-20 ユーザー指摘「確認画面がわかりにくい。移すとか写す（違い何？）とかを分かりやすく描いてほしい。上の文章もわかりにくい」:
            // 組ごとに、すること（コピーする・バックアップ先の中で移動する・置き換える・ごみ箱フォルダーへ移動する・そのまま…）を 1 行ずつ、件数・大きさ・説明つきで出す
            var confirmPairs = previews.Select(preview => preview.Plan is { } plan
                ? MirrorConfirmPairOf(preview.SourceFolder ?? preview.Pair.SourcePath, preview.TargetFolder ?? preview.Pair.TargetPath, plan, preview.FreeBytes)
                : new MirrorConfirmPair(preview.SourceFolder ?? preview.Pair.SourcePath, preview.TargetFolder ?? preview.Pair.TargetPath, preview.Error ?? "", [], [], []))
                .ToList();

            if (ready.All(p => p.Plan!.IsInSync && p.Plan.Different.Count == 0 && p.Plan.Partials.Count == 0))
            {
                // 比べて変えるものがなかったときも実行として残す（このあと読み直さずに戻るので、ここで画面の日時を新しくする）
                await Task.Run(() => _library.RecordMirrorChecked(ready));
                if (IsBackupPage || IsSettingsPage)
                    await LoadBackupsAsync();
                // 読めないものがあれば、その中は比べていないので「同じ」とは言わない
                var unreadableCount = ready.Sum(p => p.Plan!.Unreadable.Count);
                StatusText = ready.Count == 0
                    ? "完全バックアップを行えませんでした（" + string.Join("・", previews.Select(p => p.Error).Distinct()) + "）"
                    : unreadableCount > 0
                    ? $"完全バックアップ: 読めないものが {unreadableCount:N0} 件あり、その中は比べていません（ほかは同じです）"
                    : ready.Count < previews.Count
                    ? "完全バックアップ: 行えた分は同じでした（" + string.Join("・", previews.Where(p => p.Plan is null).Select(p => p.Error).Distinct()) + "）"
                    : "完全バックアップ: バックアップ先はバックアップ元と同じです";
                if (ready.Count < previews.Count || unreadableCount > 0)
                    _dialogs.ConfirmMirror(new MirrorConfirmation("完全バックアップ", "コピーするもの・移動するものはありません。", confirmPairs, "閉じる", CanCancel: false));
                return;
            }
            if (BackupProgress is { } waitingView) waitingView.Current = "確認の画面で一覧を確かめてください";
            if (!_dialogs.ConfirmMirror(new MirrorConfirmation("完全バックアップ",
                    "バックアップ先を、バックアップ元とまったく同じ中身にします。下の内容でよければ「行う」を押してください。",
                    confirmPairs, "行う")))
            {
                StatusText = "完全バックアップをやめました";
                return;
            }

            int copied = 0, replaced = 0, recycled = 0, binned = 0, failed = 0, renamed = 0;
            string? trashNote = null;
            long copiedBytes = 0;
            var errors = new List<string>();
            var trashFolders = new List<string>();
            var cancelled = false;
            // 段階⑤: 行う単位は、バックアップ先のドライブが同じ組をまとめたもの（大きさ・件数は RunMirrorGroup と同じ数え方。比べたときに数えてある）
            var groups = batch.Groups;
            // 2026-11-20 段階①: 空きが足りなければ、写す前にごみ箱フォルダーの古いものを消すかを聞く（同じドライブの中へ移すだけなので、ごみ箱フォルダーへ移しても空きは増えない）
            foreach (var group in groups)
            {
                if (await MakeRoomInMirrorTrashAsync(group) is { } stop)
                {
                    StatusText = stop;
                    return;
                }
            }
            var watch = System.Diagnostics.Stopwatch.StartNew();
            var totalFiles = groups.Sum(g => g.Files);
            var totalBytes = groups.Sum(g => g.Bytes);
            int doneFiles = 0;
            long doneBytes = 0;
            var reporter = BackupProgressReporter("完全バックアップ");
            foreach (var group in groups)
            {
                if (cancel.IsCancellationRequested)
                {
                    cancelled = true;
                    break;
                }
                var progress = Offset(reporter, doneFiles, doneBytes, totalFiles, totalBytes);
                MirrorResult result;
                try
                {
                    result = await RunBackupJobAsync("完全バックアップ", reads =>
                        BackgroundIo.Run(() => _library.RunMirrorGroup(group, progress, cancel, reads))); // 2026-11-23: ビューア・動画の読み込みを先に通す
                }
                catch (OperationCanceledException)
                {
                    cancelled = true; // 始まる前に止めた
                    break;
                }
                doneFiles += group.Files;
                doneBytes += group.Bytes;
                copied += result.Copied;
                replaced += result.Replaced;
                recycled += result.Recycled;
                binned += result.RecycledToBin;
                trashNote ??= result.TrashNote;
                renamed += result.Renamed;
                failed += result.Failed;
                copiedBytes += result.CopiedBytes;
                errors.AddRange(result.Errors);
                trashFolders.AddRange(result.TrashFolders);
                cancelled |= result.Cancelled;
            }
            // 2026-11-23: 消したもの・置き換えた古い方は、終わったあと Windows のごみ箱へ（入らないものだけごみ箱フォルダーに残る）
            // 2026-11-23: 状態欄には要点だけ（前は 1 行に全部を詰めて切れていた）。理由・できなかったものは「くわしく」で見る
            var unreadable = ready.Sum(p => p.Plan!.Unreadable.Count);
            var details = new List<string>
            {
                $"コピーした {copied:N0} 件（{MoveExecutor.FormatBytes(copiedBytes)}）",
                $"置き換えた {replaced:N0} 件",
                $"Windows のごみ箱へ入れた {binned:N0} 件",
            };
            if (trashFolders.Count > 0)
                details.Add($"ごみ箱フォルダー（{BackupSync.TrashFolderName}）に残した {recycled - binned:N0} 件（Windows のごみ箱へ入れられません: {trashNote}）: {string.Join("、", trashFolders)}");
            if (renamed > 0)
                details.Add($"バックアップ先の中で移動した {renamed:N0} 件");
            if (unreadable > 0)
                details.Add($"読めないので比べていない {unreadable:N0} 件");
            if (failed > 0)
                details.AddRange([$"できなかった {failed:N0} 件:", .. errors.Take(200).Select(e => "　" + e)]);
            details.Add($"かかった時間 {(int)watch.Elapsed.TotalHours}:{watch.Elapsed:mm\\:ss}");
            SetStatus($"完全バックアップ{(cancelled ? "を中止しました" : "")}: コピー {copied:N0} 件・置き換え {replaced:N0} 件"
                + (trashFolders.Count == 0 ? $"・ごみ箱へ {binned:N0} 件" : $"・ごみ箱へ {binned:N0} 件・ごみ箱フォルダーに残した {recycled - binned:N0} 件")
                + (failed > 0 ? $"・できなかった {failed:N0} 件" : ""), details);
            // 実機で前の方式と比べられるよう、結果を 1 行残す（移動した数・コピーせずに済んだ大きさ・コピーした大きさ・ごみ箱フォルダーへ移した数・かかった時間）
            MediaShelf.App.Collect.CrashLog.Write($"完全バックアップ{(cancelled ? " 中止" : "")} 移動した {renamed:N0} 件（コピーせずに済んだ {MoveExecutor.FormatBytes(ready.Sum(p => p.Plan!.SavedBytes))}）"
                + $"・コピーした {copied:N0} 件・置き換えた {replaced:N0} 件（{MoveExecutor.FormatBytes(copiedBytes)}）・ごみ箱フォルダーへ {recycled:N0} 件（Windows のごみ箱へ {binned:N0} 件）・できなかった {failed:N0} 件・{(int)watch.Elapsed.TotalHours}:{watch.Elapsed:mm\\:ss}"
                + (trashFolders.Count > 0 ? $"・ごみ箱フォルダー {string.Join("、", trashFolders)}" : ""));
        }
        finally
        {
            EndBackupProgress();
            _backupRunning = false;
        }
        if (IsBackupPage || IsSettingsPage)
            await LoadBackupsAsync();
    }

    /// <summary>
    /// バックアップ先の空きが写すもの（まとめた単位の全部の組の分）に足りなければ、ごみ箱フォルダーの前の回の分を古い順に消すかを聞く（2026-11-20 段階①）。
    /// 段階⑤: 組が 2 つ以上なら（バックアップ先は同じドライブ）、それぞれのバックアップ先のごみ箱フォルダーの回を、日時の古い順に選ぶ。
    /// 消す・消さずに行うなら null、やめるならそのときの状態欄の文。ごみ箱フォルダーが空なら聞かない（写せないものは今までどおり失敗として数える）。
    /// </summary>
    private async Task<string?> MakeRoomInMirrorTrashAsync(MirrorGroup group)
    {
        var need = group.Bytes;
        var targets = group.Members.Select(m => m.TargetFolder).OfType<string>().Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (group.Members[0].FreeBytes is not { } free || targets.Count == 0 || free >= need + MirrorSpaceMargin)
            return null;
        var shortage = need + MirrorSpaceMargin - free;
        var runs = await Task.Run(() => targets.SelectMany(t => _library.GetMirrorTrash(t).Select(r => (Target: t, Run: r)))
            .OrderBy(r => r.Run.Name, StringComparer.Ordinal).ToList());
        if (runs.Count == 0)
            return null;
        var picked = runs.Take(BackupTrash.OldestFor([.. runs.Select(r => r.Run)], shortage).Count).ToList();
        var bytes = picked.Sum(r => r.Run.Bytes);
        var span = picked.Count == 1 ? picked[0].Run.Name : $"{picked[0].Run.Name} 〜 {picked[^1].Run.Name}";
        var place = targets.Count == 1 ? targets[0] : $"バックアップ先のドライブ（{targets[0]} など {targets.Count:N0} 組）";
        // 選ぶ項目は短く（選ぶ画面は折り返さない）、何を消すかは説明に書く
        var delete = $"古い {picked.Count:N0} 回分（{MoveExecutor.FormatBytes(bytes)}）を消してから行う";
        const string keep = "消さずに行う";
        var choice = _dialogs.Choose("バックアップ先の空きが足りません",
            $"{place} の空きは {MoveExecutor.FormatBytes(free)} で、コピーするもの（{MoveExecutor.FormatBytes(need)}）に {MoveExecutor.FormatBytes(shortage)} 足りません。"
            + $"バックアップ先のごみ箱フォルダー（{BackupSync.TrashFolderName}）にある前の回の分のうち、古い {picked.Count:N0} 回分（{span}・{picked.Sum(r => r.Run.Files):N0} 件・"
            + $"{MoveExecutor.FormatBytes(bytes)}）を完全に削除して空きを作れます（消したものは戻せません）。"
            + (bytes < shortage ? "全部消しても足りません。" : "")
            + "消さずに行うと、入りきらないものはコピーできません。",
            [delete, keep], delete, "決める");
        if (choice is null)
            return "完全バックアップをやめました";
        if (choice != delete)
            return null;
        var errors = await Task.Run(() => picked.Select(r => (r.Run.Name, Error: _library.DeleteMirrorTrash(r.Target, r.Run))).Where(r => r.Error is not null).ToList());
        if (errors.Count > 0 && !_dialogs.Confirm("ごみ箱フォルダーの一部を消せませんでした", "消せなかったものは残しました。このまま続けますか（入りきらないものはコピーできません）。",
                [.. errors.Select(e => $"{e.Name}: {e.Error}")], "続ける"))
            return "完全バックアップをやめました（ごみ箱フォルダーの一部を消せませんでした）";
        return null;
    }

    /// <summary>
    /// 確認の画面の 1 組（2026-11-20 ユーザー指摘「移すとか写す（違い何？）とかを分かりやすく描いてほしい」）。どちらも「うつす」と読むので、
    /// 「コピーする」（バックアップ元から）と「バックアップ先の中で移動する」（コピーしない）に言い分け、することごとに件数・大きさ・説明の行にする。
    /// 件数が 0 の行は出さない。置き換えるものの大きさは比べたときに数えた値（画面のスレッドでは読まない）。
    /// </summary>
    public static MirrorConfirmPair MirrorConfirmPairOf(string source, string target, BackupSyncPlan plan, long? freeBytes)
    {
        var rows = new List<MirrorConfirmRow>();
        if (plan.CopyFiles > 0)
            rows.Add(new(MirrorAction.Copy, "コピーする", $"{plan.CopyFiles:N0} 件", MoveExecutor.FormatBytes(plan.CopyBytes),
                "バックアップ先にないファイルを、バックアップ元からコピーします。コピーしたあと、中身が同じか読み比べます。"));
        if (plan.MoveCount > 0)
            rows.Add(new(MirrorAction.Move, "バックアップ先の中で移動する", $"{plan.MoveCount:N0} 件", MoveExecutor.FormatBytes(plan.SavedBytes),
                $"名前を変えた・別のフォルダーへ移したもの{(plan.RenameFiles != plan.MoveCount ? $"（中のファイル {plan.RenameFiles:N0} 件）" : "")}です。"
                + "バックアップ先でも同じ場所へ動かすだけで、コピーはしません。"));
        var caseOnly = plan.Renames.Count(r => r.CaseOnly);
        if (caseOnly > 0)
            rows.Add(new(MirrorAction.Move, "名前の大文字・小文字をそろえる", $"{caseOnly:N0} 件", null,
                "大文字・小文字だけが違う名前を、バックアップ元に合わせます。コピーはしません。"));
        if (plan.Different.Count > 0)
            rows.Add(new(MirrorAction.Replace, "置き換える", $"{plan.Different.Count:N0} 件", MoveExecutor.FormatBytes(plan.DifferentBytes),
                "中身が違うファイルです。バックアップ元のものをコピーして読み比べてから入れ替え、古い方はごみ箱フォルダーへ移動します。"));
        if (plan.ExtraFiles > 0)
            rows.Add(new(MirrorAction.Trash, "ごみ箱フォルダーへ移動する", $"{plan.ExtraFiles:N0} 件", MoveExecutor.FormatBytes(plan.ExtraBytes),
                $"バックアップ元にないものです。Windows のごみ箱へ移すので、あとから戻せます（ごみ箱に入らないものは、バックアップ先の中のごみ箱フォルダー（{BackupSync.TrashFolderName}）に残します）。"));
        if (plan.Folders.Count > 0)
            rows.Add(new(MirrorAction.Folder, "フォルダーを作る", $"{plan.Folders.Count:N0} 件", null, "バックアップ先にないフォルダーを作ります。"));
        if (plan.Partials.Count > 0)
            rows.Add(new(MirrorAction.Cleanup, "途中のコピーを消す", $"{plan.Partials.Count:N0} 件", null,
                "前に止まったときに残った、途中までのコピーを消します。"));
        if (plan.Unreadable.Count > 0)
            rows.Add(new(MirrorAction.Unreadable, "読めないもの", $"{plan.Unreadable.Count:N0} 件", null,
                "読めなかったので比べていません。バックアップ先のものはそのまま残します。"));
        if (plan.SameFiles > 0)
            rows.Add(new(MirrorAction.Same, "そのまま", $"{plan.SameFiles:N0} 件", null, "バックアップ元と同じなので、何もしません。"));
        List<string> warnings = freeBytes is { } free && free < plan.CopyBytes + plan.DifferentBytes + MirrorSpaceMargin
            ? [$"バックアップ先の空きが足りないかもしれません（空き {MoveExecutor.FormatBytes(free)}）。行う前に、ごみ箱フォルダーの古いものを消すかを聞きます。"]
            : [];
        // 1 件ずつの一覧（「1 件ずつ見る」で開く）。行と同じ言葉で始める。段階⑤: 別の組のバックアップ先から移動するものは、元をバックアップ先の場所で出す
        var details = new List<string>();
        AddLines(details, plan.CopyGroups().Select(c => $"コピー　{c.Path}"
            + (!c.IsDirectory ? "" : c.Files == 0 ? "\\（空のフォルダーを作る）" : $"\\（フォルダーごと {c.Files:N0} 件・{MoveExecutor.FormatBytes(c.Bytes)}）")));
        AddLines(details, plan.Renames.Select(r => $"移動　{(r.FromFolder is { } other ? System.IO.Path.Combine(other, r.From) : r.From)}{(r.IsDirectory ? "\\" : "")} → {r.To}{(r.IsDirectory ? "\\" : "")}　… "
            + MoveReason(r) + (r.FromFolder is null ? "" : "（別の組のバックアップ先から移動する）")));
        AddLines(details, plan.Different.Select(d => $"置き換え　{d}　… 中身が違う"));
        AddLines(details, plan.Extras.Select(e => $"ごみ箱フォルダーへ　{e.Path}{(e.IsDirectory ? $"\\（{e.Files:N0} 件）" : "")}　… バックアップ元にない"));
        AddLines(details, plan.Partials.Select(p => $"途中のコピーを消す　{p}"));
        AddLines(details, plan.Unreadable.Select(u => $"読めない　{u}　… 比べていません（消しません）"));
        return new MirrorConfirmPair(source, target, null, rows, warnings, details);
    }

    /// <summary>確認の画面の「移動」の行の理由（2026-11-20 段階③: どの規則で移動すると決めたか）。</summary>
    public static string MoveReason(BackupSyncRename rename) => rename switch
    {
        { CaseOnly: true } => "大文字・小文字が違う → バックアップ先の名前をそろえる",
        { IsDirectory: true } => $"フォルダーの名前が変わった・移した（中のファイル {rename.Files:N0} 件・{MoveExecutor.FormatBytes(rename.Bytes)} が同じ）→ フォルダーごと移動し、違うものだけをコピー",
        { Rule: 2 } => "前回のバックアップと同じファイル（ファイル ID が同じ）で、名前を変えた・移したもの",
        { Rule: 4 } => "名前・大きさ・更新日時が同じ",
        { Rule: 5 } => "大きさ・更新日時・拡張子が同じで、先頭・中ほど・末尾も同じ",
        { Rule: 6 } => "大きさ・更新日時が同じものが 2 つ以上あり、場所と名前がいちばん近い組",
        _ => "名前を変えた・移したもの",
    };
}
