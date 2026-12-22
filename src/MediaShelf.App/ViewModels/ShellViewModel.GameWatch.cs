using System.Collections.Concurrent;
using System.Text.Json.Nodes;
using MediaShelf.Platform;

namespace MediaShelf.App.ViewModels;

/// <summary>
/// Go から起動したゲームの窓を見張る（2026-12-18。ADR 0022）。外付けの HDD のゲームは窓が出るまで 1 分ほどかかるので、窓が出るまで 1 秒おきに探して
/// Go に様子を知らせる（play-state）。窓が出たら、スマホから見るサーバーがその窓だけを撮って Go に送り、Go のボタンをキーとして伝える（play-window で窓を教える）。
/// 窓を出し直すゲーム（起動の絵のあとに本体の窓を出すものなど）もあるので、窓がなくなるまで見続ける。教えるのは Go から起動したゲームの窓だけ。
/// </summary>
public sealed partial class ShellViewModel
{
    internal sealed class PhoneGame(DateTime startedUtc, string folder, bool launched)
    {
        /// <summary>Go から起動した（もう動いていたゲームを見張り始めたのではない）。窓が出るまでの時間を覚える。</summary>
        public bool Launched { get; } = launched;
        public DateTime StartedUtc { get; } = startedUtc;
        public string Folder { get; } = folder;
        public volatile string State = "loading";
        public nint Window;
    }

    private readonly ConcurrentDictionary<string, PhoneGame> _phoneGames = new(StringComparer.Ordinal);

    /// <summary>窓を探す・まだあるかを見る（テストで差し替える）。</summary>
    internal Func<string, nint> FindGameWindow { get; set; } = GameWindows.Find;
    internal Func<nint, bool> IsGameWindowAlive { get; set; } = GameWindows.IsAlive;

    /// <summary>スマホからゲームを始める前に、消えている PC の画面を点ける（消えたままだと、全画面のゲームが窓を作れない・前に出せないことがある）。</summary>
    internal Action WakeGameScreen { get; set; } = () => ScreenPower.Wake(TimeSpan.FromSeconds(5));
    internal TimeSpan GameWindowWait { get; set; } = TimeSpan.FromMinutes(3);
    internal TimeSpan GameWindowPoll { get; set; } = TimeSpan.FromSeconds(1);

    /// <summary>窓が何回続けて見つからなければ、なくなったとみなすか（全画面の切り替えなどで一瞬消えることがある）。</summary>
    private const int GameWindowGone = 4;

    /// <summary>見張り終えるまで（テスト用）。</summary>
    internal Task GameWatch { get; private set; } = Task.CompletedTask;

    private void WatchGameWindow(string workId, string folder, bool launched = true)
    {
        var game = new PhoneGame(DateTime.UtcNow, folder, launched);
        _phoneGames[workId] = game;
        GameWatch = WatchGameWindowAsync(workId, game);
    }

    private async Task WatchGameWindowAsync(string workId, PhoneGame game)
    {
        var until = DateTime.UtcNow + GameWindowWait;
        var missing = 0;
        var woken = DateTime.UtcNow;
        while (_phoneGames.TryGetValue(workId, out var current) && current == game)
        {
            var hwnd = await Task.Run(() => FindGameWindow(game.Folder));
            if (hwnd != 0)
            {
                if (game.State != "ready" && game.Launched && game.Window == 0)
                    RememberGameStart(workId, DateTime.UtcNow - game.StartedUtc);
                (missing, game.Window, game.State) = (0, hwnd, "ready");
            }
            else if (game.State == "ready")
            {
                // 窓がなくなった：ゲームが終わったか、窓を出し直している
                if (++missing >= GameWindowGone)
                {
                    (game.Window, game.State) = (0, "exited");
                    return;
                }
            }
            else if (DateTime.UtcNow >= until)
            {
                game.State = _runningGames.ContainsKey(workId) ? "slow" : "exited";
                return;
            }
            else if (game.Launched && DateTime.UtcNow - woken > TimeSpan.FromSeconds(20))
            {
                // 読み込みは何分もかかることがある。その間に、画面が消えたり PC がまた眠ったりしないように
                woken = DateTime.UtcNow;
                _ = Task.Run(WakeGameScreen);
            }
            // ランチャーが別の EXE を起こして先に終わることがあるので、終わっただけではやめない（窓を探し続ける）
            await Task.Delay(game.State == "ready" ? GameWindowPoll * 2 : GameWindowPoll);
        }
    }

    /// <summary>Go の play-state：起動したゲームの様子（loading・ready・slow・exited・none）と、たった秒数。</summary>
    private JsonObject PlayStateForPhone(JsonObject args)
    {
        if (!_phoneGames.TryGetValue(FirstId(args), out var game))
            return new JsonObject { ["state"] = "none" };
        return new JsonObject { ["state"] = game.State, ["seconds"] = (int)(DateTime.UtcNow - game.StartedUtc).TotalSeconds };
    }

    /// <summary>
    /// サーバーの play-window：撮る窓（Go から起動したゲームのものだけ。端末からは頼めない）。窓が作り直されていれば探し直す。なければ 0。
    /// </summary>
    private async Task<JsonObject> PlayWindowForServerAsync(JsonObject args)
    {
        if (!_phoneGames.TryGetValue(FirstId(args), out var game))
            return new JsonObject { ["hwnd"] = 0L };
        if (!IsGameWindowAlive(game.Window))
            game.Window = await Task.Run(() => FindGameWindow(game.Folder));
        return new JsonObject { ["hwnd"] = (long)game.Window };
    }

    private static string FirstId(JsonObject args) =>
        args["ids"] is JsonArray ids && ids.Count > 0 && ids[0] is JsonValue v && v.TryGetValue<string>(out var s) ? s : "";
}
