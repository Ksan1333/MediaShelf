using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.Input;
using MediaShelf.App.Services;
using MediaShelf.Core.Catalog;
using MediaShelf.Organizing;

namespace MediaShelf.App.ViewModels;

/// <summary>バックアップの画面の「完全バックアップ」の 1 行。</summary>
public sealed class MirrorRow(MirrorPair pair, string sourceText, string targetText, string stateText, BackupRun? lastRun = null,
    MirrorVerification? verification = null, int problems = 0)
{
    public MirrorPair Pair { get; } = pair;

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
            return new MirrorRow(p, source ?? Last(p.SourceLastMount, p.SourcePath), target ?? Last(p.TargetLastMount, p.TargetPath),
                sourceReason ?? targetReason ?? "接続中", runs.GetValueOrDefault(p.Id), verifications.GetValueOrDefault(p.Id), counts.GetValueOrDefault(p.Id));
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
                + $"バックアップ先の中のごみ箱フォルダー（{BackupSync.TrashFolderName}）へ移します（Windows のごみ箱は使いません）。"
                + "行うのはボタンを押したときだけで、毎回 先に一覧を見せます。",
                [$"バックアップ元: {source}", $"バックアップ先: {target}"], "足す"))
            return;
        var error = await Task.Run(() => _library.AddMirrorPair(source, target));
        StatusText = error is null ? "完全バックアップを足しました。「実行…」か「すべてバックアップ」で写します" : $"完全バックアップを足せませんでした: {error}";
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
        + "当たるものは、バックアップ元・バックアップ先のどちらでも比べず、写さず、ごみ箱フォルダーへも移しません（バックアップ先にもうあるものは、そのまま残ります）。";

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
    private Task BackupEverythingAsync() => RunMirrorsAsync(_library.GetMirrorPairs());

    /// <summary>空きを数えるときの余裕（MoveExecutor が 1 回のコピーの前に確かめるのと同じ）。</summary>
    private const long MirrorSpaceMargin = 16L << 20;

    /// <summary>
    /// 完全バックアップを行う: 比べる（裏で。読んだフォルダー・ファイルの数を出す。中止できる）→ 確認の画面（名前を変える・写す・置き換える・ごみ箱フォルダーへ）→
    /// 空きが足りなければ、ごみ箱フォルダーの古いものを消すかを聞く → 行う。
    /// </summary>
    public async Task RunMirrorsAsync(IReadOnlyList<MirrorPair> pairs)
    {
        if (pairs.Count == 0)
        {
            StatusText = "完全バックアップがありません。左の一覧の「バックアップ」の「＋ 完全バックアップを足す…」で足せます";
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
                batch = await Task.Run(() => _library.PlanMirrors(pairs, cancel, scan));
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
            var details = new List<string>();
            foreach (var preview in previews)
            {
                var place = $"{preview.SourceFolder ?? preview.Pair.SourcePath} → {preview.TargetFolder ?? preview.Pair.TargetPath}";
                if (preview.Plan is not { } plan)
                {
                    details.Add($"■ {place}: 行えません（{preview.Error}）");
                    continue;
                }
                details.Add($"■ {place}");
                // 2026-11-20 段階①: 移す・コピー・ごみ箱フォルダーの件数と大きさを出す（新しい方式で初めて本物を回す前に、ここで確かめる）。
                // 段階③: 移すもの（フォルダーごと・ファイル）と、移すのでコピーせずに済む大きさも出す。置き換えるものの大きさは比べたときに数えた値（画面のスレッドでは読まない）
                var caseOnly = plan.Renames.Count(r => r.CaseOnly);
                details.Add((plan.MoveCount > 0 ? $"　移す {plan.MoveCount:N0} 件（中のファイル {plan.RenameFiles:N0} 件・{MoveExecutor.FormatBytes(plan.SavedBytes)} はコピーしない）・" : "　")
                    + $"写す {plan.CopyFiles:N0} 件（{MoveExecutor.FormatBytes(plan.CopyBytes)}）・置き換える {plan.Different.Count:N0} 件（{MoveExecutor.FormatBytes(plan.DifferentBytes)}）・"
                    + $"ごみ箱フォルダーへ {plan.ExtraFiles:N0} 件（{MoveExecutor.FormatBytes(plan.ExtraBytes)}）・同じ {plan.SameFiles:N0} 件"
                    + (caseOnly > 0 ? $"・名前の大文字小文字をそろえる {caseOnly:N0} 件" : "")
                    + (plan.Folders.Count > 0 ? $"・作るフォルダー {plan.Folders.Count:N0} 件" : "")
                    + (plan.Partials.Count > 0 ? $"・前に止まったときの途中のコピーを消す {plan.Partials.Count:N0} 件" : ""));
                if (preview.FreeBytes is { } free && free < plan.CopyBytes + plan.DifferentBytes + MirrorSpaceMargin)
                    details.Add($"　× バックアップ先の空きが足りないかもしれません（空き {MoveExecutor.FormatBytes(free)}。行う前に、ごみ箱フォルダーの古いものを消すかを聞きます）");
                // 段階⑤: 別の組のバックアップ先から移すもの（まとめて比べたとき）は、移す元をバックアップ先の場所で出す
                AddLines(details, plan.Renames.Select(r => $"　→ {(r.FromFolder is { } other ? System.IO.Path.Combine(other, r.From) : r.From)}{(r.IsDirectory ? "\\" : "")} → {r.To}{(r.IsDirectory ? "\\" : "")}　… "
                    + MoveReason(r) + (r.FromFolder is null ? "" : "（別の組のバックアップ先から移す）")));
                AddLines(details, plan.CopyGroups().Select(c => $"　＋ {c.Path}"
                    + (!c.IsDirectory ? "" : c.Files == 0 ? "\\（空のフォルダーを作る）" : $"\\（フォルダーごと {c.Files:N0} 件・{MoveExecutor.FormatBytes(c.Bytes)}）")));
                AddLines(details, plan.Different.Select(d => $"　⇄ {d}　… 中身が違う → バックアップ元のものを写して照合してから、バックアップ先の古い方をごみ箱フォルダーへ移して置き換える"));
                AddLines(details, plan.Extras.Select(e => $"　－ {e.Path}{(e.IsDirectory ? $"\\（{e.Files:N0} 件）" : "")}　… バックアップ元にない → 最後にバックアップ先のごみ箱フォルダーへ"));
                AddLines(details, plan.Partials.Select(p => $"　～ {p}　… 前に止まったときの途中のコピー → 消す"));
                AddLines(details, plan.Unreadable.Select(u => $"　？ {u}　… 読めないので比べていません（消しません）"));
            }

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
                    _dialogs.Confirm("完全バックアップ", "写すもの・消すものはありません。", details, "閉じる");
                return;
            }
            if (BackupProgress is { } waitingView) waitingView.Current = "確認の画面で一覧を確かめてください";
            if (!_dialogs.Confirm("完全バックアップ",
                    "バックアップ先をバックアップ元と同じにします。名前が変わった・別のフォルダーへ移したものは、バックアップ先の中で移します（コピーし直しません）。足りないものはコピーして照合してから置きます。"
                    + "中身が違うものは、バックアップ元のものを写して照合してから置き換えます。置き換えた古い方とバックアップ元にないものは、最後にバックアップ先の中のごみ箱フォルダー"
                    + $"（{BackupSync.TrashFolderName}\\日時）へ元の相対パスのまま移します（Windows のごみ箱は使いません。そこから戻せます）。",
                    details, "行う"))
            {
                StatusText = "完全バックアップをやめました";
                return;
            }

            int copied = 0, replaced = 0, recycled = 0, failed = 0, renamed = 0;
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
                var result = await Task.Run(() => _library.RunMirrorGroup(group, progress, cancel));
                doneFiles += group.Files;
                doneBytes += group.Bytes;
                copied += result.Copied;
                replaced += result.Replaced;
                recycled += result.Recycled;
                renamed += result.Renamed;
                failed += result.Failed;
                copiedBytes += result.CopiedBytes;
                errors.AddRange(result.Errors);
                trashFolders.AddRange(result.TrashFolders);
                cancelled |= result.Cancelled;
            }
            StatusText = $"完全バックアップ{(cancelled ? "を中止しました" : "")}: 写した {copied:N0} 件・置き換えた {replaced:N0} 件・ごみ箱フォルダーへ {recycled:N0} 件"
                + (renamed > 0 ? $"・バックアップ先の中で移した {renamed:N0} 件" : "")
                + (failed > 0 ? $"・できなかった {failed:N0} 件（{errors.FirstOrDefault()}）" : "")
                + (ready.Sum(p => p.Plan!.Unreadable.Count) is > 0 and var unreadable ? $"・読めないので比べていない {unreadable:N0} 件" : "");
            // 実機で前の方式と比べられるよう、結果を 1 行残す（移した数・コピーせずに済んだ大きさ・写した大きさ・ごみ箱フォルダーへ移した数・かかった時間）
            MediaShelf.App.Collect.CrashLog.Write($"完全バックアップ{(cancelled ? " 中止" : "")} 移した {renamed:N0} 件（コピーせずに済んだ {MoveExecutor.FormatBytes(ready.Sum(p => p.Plan!.SavedBytes))}）"
                + $"・写した {copied:N0} 件・置き換えた {replaced:N0} 件（{MoveExecutor.FormatBytes(copiedBytes)}）・ごみ箱フォルダーへ {recycled:N0} 件・できなかった {failed:N0} 件・{watch.Elapsed:h\\:mm\\:ss}"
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
            $"{place} の空きは {MoveExecutor.FormatBytes(free)} で、写すもの（{MoveExecutor.FormatBytes(need)}）に {MoveExecutor.FormatBytes(shortage)} 足りません。"
            + $"バックアップ先のごみ箱フォルダー（{BackupSync.TrashFolderName}）にある前の回の分のうち、古い {picked.Count:N0} 回分（{span}・{picked.Sum(r => r.Run.Files):N0} 件・"
            + $"{MoveExecutor.FormatBytes(bytes)}）を完全に削除して空きを作れます（消したものは戻せません）。"
            + (bytes < shortage ? "全部消しても足りません。" : "")
            + "消さずに行うと、入りきらないものは写せません。",
            [delete, keep], delete, "決める");
        if (choice is null)
            return "完全バックアップをやめました";
        if (choice != delete)
            return null;
        var errors = await Task.Run(() => picked.Select(r => (r.Run.Name, Error: _library.DeleteMirrorTrash(r.Target, r.Run))).Where(r => r.Error is not null).ToList());
        if (errors.Count > 0 && !_dialogs.Confirm("ごみ箱フォルダーの一部を消せませんでした", "消せなかったものは残しました。このまま続けますか（入りきらないものは写せません）。",
                [.. errors.Select(e => $"{e.Name}: {e.Error}")], "続ける"))
            return "完全バックアップをやめました（ごみ箱フォルダーの一部を消せませんでした）";
        return null;
    }

    /// <summary>確認の画面の「→」の行の理由（2026-11-20 段階③: どの規則で移すと決めたか）。</summary>
    public static string MoveReason(BackupSyncRename rename) => rename switch
    {
        { CaseOnly: true } => "大文字小文字が違う → バックアップ先の名前をそろえる",
        { IsDirectory: true } => $"フォルダーの名前が変わった・移した（中のファイル {rename.Files:N0} 件・{MoveExecutor.FormatBytes(rename.Bytes)} が同じ）→ フォルダーごと移し、違うものだけを写す",
        { Rule: 2 } => "前回のバックアップと同じファイル（ファイル ID が同じ）で、名前を変えた・移したもの → バックアップ先の中で移す",
        { Rule: 4 } => "名前・大きさ・更新日時が同じ → バックアップ先の中で移す",
        { Rule: 5 } => "大きさ・更新日時・拡張子が同じで、先頭・中ほど・末尾も同じ → バックアップ先の中で移す",
        { Rule: 6 } => "大きさ・更新日時が同じものが 2 つ以上あり、場所と名前がいちばん近い組 → バックアップ先の中で移す",
        _ => "バックアップ先の中で移す",
    };
}
