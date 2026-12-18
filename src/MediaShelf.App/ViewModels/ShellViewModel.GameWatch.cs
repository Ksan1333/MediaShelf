using System.Collections.Concurrent;
using System.Text.Json.Nodes;
using MediaShelf.App.Views;
using MediaShelf.Platform;

namespace MediaShelf.App.ViewModels;

/// <summary>
/// Go から起動したゲームの窓を見張る（2026-12-18 ユーザー「1、2はお願いしたい」）。外付けの HDD のゲームは窓が出るまで 1 分ほどかかり、その間 Moonlight には
/// 何も映らない。そこで窓が出るまで 1 秒おきに探して Go に知らせる（play-state）。
/// 窓が出たら、ゲームだけを映す（同日ユーザー指摘「パソコン全体の画面がでてしまう」）：Sunshine が送るのは主の画面の全体なので、窓の枠を外して主の画面いっぱいに広げ、
/// 後ろに黒い幕を敷く。出し直された窓（起動の絵のあとの本体の窓など）も同じようにする。窓がなくなったら幕を外して見張りを終える。Go の「元の窓に戻す」（play-view）で戻せる。
/// </summary>
public sealed partial class ShellViewModel
{
    internal sealed class PhoneGame(DateTime startedUtc)
    {
        public DateTime StartedUtc { get; } = startedUtc;
        public volatile string State = "loading";
        public volatile bool Moved;
        /// <summary>ゲームだけを映す（Go の「元の窓に戻す」で false）。</summary>
        public volatile bool Fill = true;
        public nint Window;
        public GameFit? Fit;
        public IGameCover? Cover;
    }

    private readonly ConcurrentDictionary<string, PhoneGame> _phoneGames = new(StringComparer.Ordinal);

    /// <summary>窓を探す・移す・広げる・戻す・幕を敷く（テストで差し替える）。</summary>
    internal Func<string, nint> FindGameWindow { get; set; } = GameWindows.Find;
    internal Func<nint, bool> MoveGameWindow { get; set; } = GameWindows.MoveToPrimary;
    internal Func<nint, GameFit?> FitGameWindow { get; set; } = h => GameWindows.Fit(h, TimeSpan.FromSeconds(1.5));
    internal Action<nint, GameFit> UnfitGameWindow { get; set; } = GameWindows.Unfit;
    internal Func<nint, IGameCover> ShowGameCover { get; set; } = GameCover.Show;
    internal TimeSpan GameWindowWait { get; set; } = TimeSpan.FromMinutes(3);
    internal TimeSpan GameWindowPoll { get; set; } = TimeSpan.FromSeconds(1);

    /// <summary>窓が何回続けて見つからなければ、なくなったとみなすか（全画面の切り替えなどで一瞬消えることがある）。</summary>
    private const int GameWindowGone = 4;

    /// <summary>見張り終えるまで（テスト用）。</summary>
    internal Task GameWatch { get; private set; } = Task.CompletedTask;

    private void WatchGameWindow(string workId, string folder)
    {
        if (_phoneGames.TryRemove(workId, out var old))
            DropCover(old);
        var game = new PhoneGame(DateTime.UtcNow);
        _phoneGames[workId] = game;
        GameWatch = WatchGameWindowAsync(workId, folder, game);
    }

    private async Task WatchGameWindowAsync(string workId, string folder, PhoneGame game)
    {
        var until = DateTime.UtcNow + GameWindowWait;
        var missing = 0;
        try
        {
            while (_phoneGames.TryGetValue(workId, out var current) && current == game)
            {
                var hwnd = await Task.Run(() => FindGameWindow(folder));
                if (hwnd != 0)
                {
                    missing = 0;
                    if (hwnd != game.Window)
                        await ShowOnlyAsync(game, hwnd);
                    else
                        game.Cover?.Behind(hwnd);   // ほかの窓を押して幕が前に出ても、ゲームのすぐ後ろに戻す
                    game.State = "ready";
                }
                else if (game.State == "ready")
                {
                    // 窓がなくなった：ゲームが終わったか、窓を出し直している
                    if (++missing >= GameWindowGone)
                        return;
                }
                else if (DateTime.UtcNow >= until)
                {
                    game.State = _runningGames.ContainsKey(workId) ? "slow" : "exited";
                    return;
                }
                // ランチャーが別の EXE を起こして先に終わることがあるので、終わっただけではやめない（窓を探し続ける）
                await Task.Delay(GameWindowPoll);
            }
        }
        finally
        {
            DropCover(game);
        }
    }

    /// <summary>新しく出た窓を、主の画面にゲームだけが映るようにする（Fill でなければ主の画面へ移すだけ）。</summary>
    private async Task ShowOnlyAsync(PhoneGame game, nint hwnd)
    {
        game.Window = hwnd;
        game.Fit = null;
        if (!game.Fill)
        {
            if (await Task.Run(() => MoveGameWindow(hwnd)))
                game.Moved = true;
            return;
        }
        game.Fit = await Task.Run(() => FitGameWindow(hwnd));
        if (game.Fit is null && await Task.Run(() => MoveGameWindow(hwnd)))   // もう画面いっぱい（ゲームが自分で全画面にした）
            game.Moved = true;
        if (game.Cover is null)
            game.Cover = ShowGameCover(hwnd);
        else
            game.Cover.Behind(hwnd);
    }

    private static void DropCover(PhoneGame game)
    {
        game.Cover?.Dispose();
        game.Cover = null;
    }

    /// <summary>Go の play-state：起動したゲームの様子（loading・ready・slow・exited・none）と、たった秒数・窓を移したか・ゲームだけを映しているか。</summary>
    private JsonObject PlayStateForPhone(JsonObject args)
    {
        if (!_phoneGames.TryGetValue(FirstId(args), out var game))
            return new JsonObject { ["state"] = "none" };
        return new JsonObject
        {
            ["state"] = game.State,
            ["seconds"] = (int)(DateTime.UtcNow - game.StartedUtc).TotalSeconds,
            ["moved"] = game.Moved,
            ["fill"] = game.Fill && game.Cover is not null,
        };
    }

    /// <summary>Go の play-view：fill=false で、ゲームだけを映すのをやめて元の窓に戻す（fill=true でまた広げる）。</summary>
    private async Task<MediaShelf.Remote.Desk.DeskReply> PlayViewForPhoneAsync(JsonObject args)
    {
        if (!_phoneGames.TryGetValue(FirstId(args), out var game) || game.Window == 0)
            return Failed("PC でゲームの窓が見つかりません");
        var fill = args["fill"]?.GetValue<bool>() ?? false;
        game.Fill = fill;
        var hwnd = game.Window;
        if (fill)
        {
            await ShowOnlyAsync(game, hwnd);
            return Done("ゲームだけを PC の主の画面いっぱいに映しました");
        }
        if (game.Fit is { } fit)
            await Task.Run(() => UnfitGameWindow(hwnd, fit));
        game.Fit = null;
        DropCover(game);
        return Done("ゲームの窓を元に戻しました");
    }

    private static string FirstId(JsonObject args) =>
        args["ids"] is JsonArray ids && ids.Count > 0 && ids[0] is JsonValue v && v.TryGetValue<string>(out var s) ? s : "";
}
