using System.IO;
using CommunityToolkit.Mvvm.Input;
using MediaShelf.Core.Catalog;
using MediaShelf.Core.Model;
using MediaShelf.Games;

namespace MediaShelf.App.ViewModels;

// ゲームの起動（P2-4。§5.8）。ユーザーが「起動」を押したときだけ実行する。走査・一覧の表示では実行しない。
// 主 EXE は作品ごとに保存する。候補が 1 つなら自動で決め、複数なら選んでもらう（インストーラー等は候補にしない）。
// Flash（SWF）は同梱の Ruffle で起動する（ADR 0005。2026-10-29 ユーザー希望）。
public sealed partial class ShellViewModel
{
    private readonly IGameLauncher? _games;
    private readonly string? _flashPlayer;

    /// <summary>右クリックの「起動する EXE を選ぶ…」。選んで保存するだけで、起動はしない。</summary>
    [RelayCommand]
    private async Task ChooseGameExeAsync(WorkRow? row)
    {
        if (TryResolvePath(ref row, out _))
            await LaunchGameAsync(row, choose: true);
    }

    /// <summary>ゲームを起動する。choose なら主 EXE を選び直して保存するだけ（起動しない）。</summary>
    private async Task LaunchGameAsync(WorkRow row, bool choose)
    {
        var work = row.Work;
        if (work.Unit != WorkUnit.Folder)
        {
            if (GameCandidates.IsFlash(work.SourcePath) && _library.FullPathOf(work, _roots) is { } swf)
                Launch(row, new GameLaunch(swf, Path.GetDirectoryName(swf)!, []), Path.GetFileName(swf));
            else if (GameCandidates.IsFlash(work.SourcePath))
                StatusText = $"「{row.Title}」のドライブが接続されていません";
            else
                StatusText = $"「{row.Title}」は ZIP のままのゲームです（未展開）。展開してから再走査すると起動できます";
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
        if (choose || settings is null)
        {
            var exe = (choose ? null : GameCandidates.Automatic(candidates))
                ?? _dialogs.Choose($"「{row.Title}」で起動する EXE",
                    "起動に使う EXE を選んでください。選んだものはこの作品に保存し、次からはそれを起動します。",
                    candidates, settings?.ExePath ?? saved?.ExePath, choose ? "保存" : "起動");
            if (exe is null)
                return;
            settings = new GameSettings(exe, saved?.Arguments ?? []);
            _library.SaveGameSettings(work, settings);
            if (choose)
            {
                StatusText = $"「{row.Title}」は次から {exe} を起動します";
                return;
            }
        }

        if (GameCandidates.Resolve(folder, settings, candidates) is not { } launch)
        {
            StatusText = $"「{row.Title}」の起動の設定が正しくありません。右クリックの「起動する EXE を選ぶ…」で選び直してください";
            return;
        }
        Launch(row, launch, settings.ExePath);
    }

    /// <summary>起動して結果を出す。SWF は Ruffle に渡す。起動できたら最終利用日を記録する。</summary>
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
        var result = _games!.Launch(launch);
        if (result == LaunchResult.Started)
            SavePlayback(row.Work, 0, 0); // 最後に起動した日時（最終利用日）
        StatusText = result switch
        {
            LaunchResult.Started => $"「{row.Title}」を起動しました（{name}）",
            LaunchResult.NotFound => $"「{row.Title}」の {name} が見つかりません。再走査してください",
            LaunchResult.ElevationRequired => $"「{row.Title}」は管理者権限が必要です。MediaShelf からは昇格しません。エクスプローラーから起動してください",
            _ => $"「{row.Title}」を起動できませんでした（{name}）",
        };
    }
}
