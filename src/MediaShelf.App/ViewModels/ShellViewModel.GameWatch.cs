using System.Collections.Concurrent;
using System.Text.Json.Nodes;
using MediaShelf.Platform;

namespace MediaShelf.App.ViewModels;

/// <summary>
/// Go から起動したゲームの窓を見張る（2026-12-18 ユーザー「1、2はお願いしたい」）。外付けの HDD のゲームは窓が出るまで 1 分ほどかかり、その間 Moonlight には
/// 何も映らない。そこで窓が出るまで 1 秒おきに探して Go に知らせ（play-state）、主の画面の外に出た窓は主の画面へ移す（Sunshine が送るのは主の画面だけ）。
/// 窓が出たあとも 1 分は見て、出し直された窓（起動の絵のあとの本体の窓など）も移す。
/// </summary>
public sealed partial class ShellViewModel
{
    internal sealed class PhoneGame(DateTime startedUtc)
    {
        public DateTime StartedUtc { get; } = startedUtc;
        public volatile string State = "loading";
        public volatile bool Moved;
    }

    private readonly ConcurrentDictionary<string, PhoneGame> _phoneGames = new(StringComparer.Ordinal);

    /// <summary>窓を探す・移す（テストで差し替える）。</summary>
    internal Func<string, nint> FindGameWindow { get; set; } = GameWindows.Find;
    internal Func<nint, bool> MoveGameWindow { get; set; } = GameWindows.MoveToPrimary;
    internal TimeSpan GameWindowWait { get; set; } = TimeSpan.FromMinutes(3);
    internal TimeSpan GameWindowPoll { get; set; } = TimeSpan.FromSeconds(1);
    internal TimeSpan GameWindowFollow { get; set; } = TimeSpan.FromMinutes(1);

    /// <summary>見張り終えるまで（テスト用）。</summary>
    internal Task GameWatch { get; private set; } = Task.CompletedTask;

    private void WatchGameWindow(string workId, string folder)
    {
        var game = new PhoneGame(DateTime.UtcNow);
        _phoneGames[workId] = game;
        GameWatch = WatchGameWindowAsync(workId, folder, game);
    }

    private async Task WatchGameWindowAsync(string workId, string folder, PhoneGame game)
    {
        var until = DateTime.UtcNow + GameWindowWait;
        DateTime? followUntil = null;
        while (_phoneGames.TryGetValue(workId, out var current) && current == game)
        {
            var hwnd = await Task.Run(() => FindGameWindow(folder));
            if (hwnd != 0)
            {
                if (await Task.Run(() => MoveGameWindow(hwnd)))
                    game.Moved = true;
                if (followUntil is null)
                {
                    game.State = "ready";
                    followUntil = DateTime.UtcNow + GameWindowFollow;
                }
            }
            if (followUntil is { } f ? DateTime.UtcNow >= f : DateTime.UtcNow >= until)
            {
                if (followUntil is null)
                    game.State = _runningGames.ContainsKey(workId) ? "slow" : "exited";
                return;
            }
            // ランチャーが別の EXE を起こして先に終わることがあるので、終わっただけではやめない（窓を探し続ける）
            await Task.Delay(GameWindowPoll);
        }
    }

    /// <summary>Go の play-state：起動したゲームの様子（loading・ready・slow・exited・none）と、たった秒数・窓を移したか。</summary>
    private JsonObject PlayStateForPhone(JsonObject args)
    {
        var id = args["ids"] is JsonArray ids && ids.Count > 0 && ids[0] is JsonValue v && v.TryGetValue<string>(out var s) ? s : "";
        if (!_phoneGames.TryGetValue(id, out var game))
            return new JsonObject { ["state"] = "none" };
        return new JsonObject { ["state"] = game.State, ["seconds"] = (int)(DateTime.UtcNow - game.StartedUtc).TotalSeconds, ["moved"] = game.Moved };
    }
}
