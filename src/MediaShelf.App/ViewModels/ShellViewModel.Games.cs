using System.Collections.Concurrent;
using System.IO;
using CommunityToolkit.Mvvm.Input;
using MediaShelf.App.Services;
using MediaShelf.Core.Catalog;
using MediaShelf.Core.Model;
using MediaShelf.Games;

namespace MediaShelf.App.ViewModels;

// ゲームの起動（P2-4。§5.8）。ユーザーが「起動」を押したときだけ実行する。走査・一覧の表示では実行しない。
// 主 EXE は作品ごとに保存する。候補が 1 つなら自動で決め、複数なら選んでもらう（インストーラー等は候補にしない）。
// Flash（SWF）は同梱の Ruffle で起動する（ADR 0005。2026-10-29 ユーザー希望）。
// 遊んだ時間（v0.37.0）: 起動したプロセスが終わったら、動いていた時間を足す。MediaShelf を閉じたときは、その時点までを足す。
public sealed partial class ShellViewModel
{
    private readonly IGameLauncher? _games;
    private readonly string? _flashPlayer;

    /// <summary>起動中のゲーム（作品 ID → 起動した日時）。同じ作品を重ねて起動しない（時間を二重に数えない）。</summary>
    private readonly ConcurrentDictionary<string, DateTime> _runningGames = new();

    private Task _playTimeSave = Task.CompletedTask;

    /// <summary>遊んだ時間の保存と一覧への反映が済むまで待つ（テスト用）。</summary>
    public Task WhenPlayTimeSaved() => _playTimeSave;

    /// <summary>右クリックの「起動の設定…」（v0.37.0）。EXE・作業フォルダー・引数を保存するだけで、起動はしない。</summary>
    [RelayCommand]
    private async Task EditGameSettingsAsync(WorkRow? row)
    {
        if (!TryResolvePath(ref row, out var folder))
            return;
        var work = row.Work;
        var (candidates, saved) = await Task.Run(() => (_library.GameCandidatesOf(work), _library.GetGameSettings(work)));
        if (candidates.Count == 0)
        {
            StatusText = $"「{row.Title}」に起動できる EXE がありません（インストーラー等は起動の候補にしません）";
            return;
        }
        var current = saved is not null && candidates.Contains(saved.ExePath, StringComparer.OrdinalIgnoreCase)
            ? saved
            : new GameSettings(saved?.ExePath is { } exe && candidates.Contains(exe, StringComparer.OrdinalIgnoreCase) ? exe
                : GameCandidates.Automatic(candidates) ?? candidates[0], saved?.Arguments ?? [], saved?.WorkingDirectory);
        if (_dialogs.EditGameSettings($"「{row.Title}」の起動の設定", candidates, current,
                settings => GameCandidates.Check(folder, settings, candidates)) is not { } edited)
            return;
        if (GameCandidates.Check(folder, edited, candidates) is { } error)
        {
            StatusText = error;
            return;
        }
        _library.SaveGameSettings(work, edited);
        StatusText = $"「{row.Title}」の起動の設定を保存しました（{edited.ExePath}"
            + (edited.Arguments.Count > 0 ? $"、引数 {edited.Arguments.Count} 個" : "") + "）";
    }

    /// <summary>
    /// 右クリックの「展開する…」（v0.38.0。ZIP のままのゲームを開いたときも）。計画を確かめ、展開先・ファイルの数と大きさを見せて
    /// 確認してから、ZIP の隣に展開する。展開したフォルダーは再走査でゲームの作品になり、元の ZIP はごみ箱へ移す（v0.39.0。消せなければ解除）。起動はしない。
    /// </summary>
    [RelayCommand]
    private async Task ExtractZipGameAsync(WorkRow? row)
    {
        row ??= SelectedWork;
        if (row is null || !LibraryService.IsZipGame(row.Work))
            return;
        if (IsScanning)
        {
            StatusText = "走査中は展開できません。終わってからもう一度選んでください";
            return;
        }
        var work = row.Work;
        var plan = await Task.Run(() => _library.PlanExtract(work, _roots));
        if (plan.Error is { } error)
        {
            StatusText = $"「{row.Title}」を展開できません: {error}";
            return;
        }
        var details = new List<string>
        {
            "展開先: " + row.LocationLabel + " › " + Path.GetFileName(plan.Destination),
            $"ファイル {plan.Files.Count:N0} 個・{WorkRow.FormatSize(plan.TotalBytes)}",
        };
        if (plan.StrippedFolder is { } stripped)
            details.Add($"中身がすべて「{stripped}」フォルダーに入っているので、その中身を展開先に置きます");
        if (!_dialogs.Confirm($"「{row.Title}」を展開しますか？",
                "ZIP の隣に同じ名前のフォルダーを作って展開します（上書きはしません）。"
                + "展開できたらフォルダーのゲームとして一覧に出し、元の ZIP はごみ箱へ移します（保管フォルダーの ZIP は残して、ライブラリから解除だけします）。"
                + "中のファイルは実行しません。",
                details, "展開"))
        {
            StatusText = $"展開しませんでした（「{row.Title}」は ZIP のままです）";
            return;
        }

        IsScanning = true;
        ExtractResult result;
        var activity = BeginActivity($"「{row.Title}」を展開中…"); // v0.54.0: 進み具合は展開の欄に出す（終わったあとに届いた進み具合は書かない）
        try
        {
            var total = Math.Max(1, plan.TotalBytes);
            var progress = new ThrottledProgress<long>(done => activity.Percent = 100.0 * done / total);
            result = await Task.Run(() => _library.ExtractZipGame(work, plan, _roots, progress));
        }
        finally
        {
            EndActivity(activity);
            IsScanning = false;
        }
        if (result.Error is { } extractError)
        {
            StatusText = $"「{row.Title}」: {extractError}";
            return;
        }
        // 展開のあとはルートを走査し直している。2026-11-17: そのルートの作品だけを入れ替える（前はライブラリ全体を読み直していた）
        await MergeAsync(new WorksChange { Folders = [(work.RootId, [""])], Ids = [work.Id], Roots = true });
        if (result.Folder is { } folder && Works.FirstOrDefault(w => w.Work.Id == folder.Id) is { } folderRow)
        {
            SelectedItem = folderRow;
            StatusText = $"「{row.Title}」を展開しました。フォルダーのゲーム「{folder.Title}」として起動できます"
                + (result.ZipRecycled ? "（元の ZIP はごみ箱へ移しました）" : $"（元の ZIP は残してライブラリから解除しました: {result.KeptReason}）");
        }
        else
            StatusText = $"「{row.Title}」を展開しました（{Path.GetFileName(plan.Destination)}）。一覧にゲームとして見つからないので、ZIP はそのまま残しました";
    }

    /// <summary>ゲームを起動する。主 EXE が決まっていなければ候補から選んでもらい、保存してから起動する。</summary>
    private async Task LaunchGameAsync(WorkRow row)
    {
        var work = row.Work;
        if (_runningGames.ContainsKey(work.Id))
        {
            StatusText = $"「{row.Title}」は起動中です（終わると遊んだ時間を記録します）";
            return;
        }
        if (work.Unit != WorkUnit.Folder)
        {
            if (GameCandidates.IsFlash(work.SourcePath) && _library.FullPathOf(work, _roots) is { } swf)
                Launch(row, new GameLaunch(swf, Path.GetDirectoryName(swf)!, []), Path.GetFileName(swf));
            else if (GameCandidates.IsFlash(work.SourcePath))
                StatusText = $"「{row.Title}」のドライブが接続されていません";
            else if (LibraryService.IsZipGame(work))
                await ExtractZipGameAsync(row); // 未展開の ZIP は、確かめてから展開する（起動はしない）
            else
                OpenExternal(row); // RAR・7z のゲーム（アプリでは展開しない。2026-11-28）・既定のアプリで開く形式は、既定のアプリで開く
            return;
        }
        if (_library.FullPathOf(work, _roots) is not { } folder)
        {
            StatusText = $"「{row.Title}」のドライブが接続されていません";
            return;
        }
        var (candidates, saved) = await Task.Run(() => (_library.GameCandidatesOf(work), _library.GetGameSettings(work)));
        if (candidates.Count == 0)
        {
            StatusText = $"「{row.Title}」に起動できる EXE がありません（インストーラー等は起動の候補にしません）";
            return;
        }

        var settings = saved is not null && candidates.Contains(saved.ExePath, StringComparer.OrdinalIgnoreCase) ? saved : null;
        if (settings is null)
        {
            var exe = GameCandidates.Automatic(candidates)
                ?? _dialogs.Choose($"「{row.Title}」で起動する EXE",
                    "起動に使う EXE を選んでください。選んだものはこの作品に保存し、次からはそれを起動します。"
                    + "引数や作業フォルダーは右クリックの「起動の設定…」で変えられます。",
                    candidates, saved?.ExePath, "起動");
            if (exe is null)
                return;
            settings = new GameSettings(exe, saved?.Arguments ?? [], saved?.WorkingDirectory);
            _library.SaveGameSettings(work, settings);
        }

        if (GameCandidates.Resolve(folder, settings, candidates) is not { } launch)
        {
            StatusText = $"「{row.Title}」の起動の設定が正しくありません。右クリックの「起動の設定…」で直してください";
            return;
        }
        Launch(row, launch, settings.ExePath);
    }

    /// <summary>起動して結果を出す。SWF は Ruffle に渡す。起動できたら最終利用日を記録し、終わるまでの時間を測る。</summary>
    private void Launch(WorkRow row, GameLaunch launch, string name)
    {
        if (GameCandidates.IsFlash(launch.ExePath))
        {
            if (_flashPlayer is null || !File.Exists(_flashPlayer))
            {
                StatusText = $"「{row.Title}」は Flash のゲームですが、再生部品（ruffle\\ruffle.exe）が見つかりません。入れ直してください";
                return;
            }
            launch = GameCandidates.ForFlash(launch, _flashPlayer);
        }
        var work = row.Work;
        var ui = SynchronizationContext.Current;
        _runningGames[work.Id] = DateTime.UtcNow;
        var result = _games!.Launch(launch, played => OnGameExited(work, played, ui));
        if (result == LaunchResult.Started)
            SavePlayback(work, 0, 0); // 最後に起動した日時（最終利用日）
        else
            _runningGames.TryRemove(work.Id, out _);
        StatusText = result switch
        {
            LaunchResult.Started => $"「{row.Title}」を起動しました（{name}）",
            LaunchResult.NotFound => $"「{row.Title}」の {name} が見つかりません。再走査してください",
            LaunchResult.ElevationRequired => $"「{row.Title}」は管理者権限が必要です。MediaShelf からは昇格しません。エクスプローラーから起動してください",
            _ => $"「{row.Title}」を起動できませんでした（{name}）",
        };
    }

    /// <summary>ゲームが終わった（別のスレッドから呼ばれる）。時間を足し、UI のスレッドで一覧に反映する。</summary>
    private void OnGameExited(WorkSummary work, TimeSpan played, SynchronizationContext? ui)
    {
        // MediaShelf を閉じるときに足し終えていれば何もしない
        if (!_runningGames.TryRemove(work.Id, out _))
            return;
        var saved = new TaskCompletionSource();
        lock (_runningGames)
            _playTimeSave = _playTimeSave.ContinueWith(_ => saved.Task).Unwrap();
        Task.Run(() => _library.AddPlayTime(work, played)).ContinueWith(addTask =>
        {
            async void Refresh()
            {
                try
                {
                    if (addTask.IsCompletedSuccessfully)
                    {
                        await RefreshWorksAsync(new HashSet<string> { work.Id });
                        if (IsHomePage)
                            await RefreshHomeAsync(); // v0.57.0: 最近使ったに出す
                        var total = _allWorks.FirstOrDefault(w => w.Id == work.Id)?.PlayTime ?? played;
                        StatusText = $"「{work.Title}」を終了しました（今回 {PlayTimeText.Format(played)}、合計 {PlayTimeText.Format(total)}）";
                    }
                    else
                        StatusText = $"「{work.Title}」の遊んだ時間を保存できませんでした";
                }
                catch (Exception)
                {
                    StatusText = $"「{work.Title}」の遊んだ時間を一覧に反映できませんでした";
                }
                finally
                {
                    saved.SetResult();
                }
            }
            if (ui is null)
                Refresh();
            else
                ui.Post(_ => Refresh(), null);
        }, TaskScheduler.Default);
    }

    /// <summary>MediaShelf を閉じるとき: 起動中のゲームは、閉じた時点までの時間を足す（ゲームは終了させない）。</summary>
    private void RecordRunningGamesForExit()
    {
        foreach (var id in _runningGames.Keys)
        {
            if (!_runningGames.TryRemove(id, out var started) || _allWorks.FirstOrDefault(w => w.Id == id) is not { } work)
                continue;
            try
            {
                _library.AddPlayTime(work, DateTime.UtcNow - started);
            }
            catch (Exception)
            {
                // 終了を止めない（DB に書けなくても閉じる）
            }
        }
    }
}
