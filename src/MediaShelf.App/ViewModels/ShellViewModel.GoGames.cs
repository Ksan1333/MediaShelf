using System.Text.Json;
using System.Text.Json.Nodes;
using System.IO;
using MediaShelf.Core.Catalog;
using MediaShelf.Core.Model;
using MediaShelf.Games;
using MediaShelf.Platform;
using MediaShelf.Remote.Desk;

namespace MediaShelf.App.ViewModels;

/// <summary>
/// Go の遊ぶ画面から頼まれること（2026-12-18 ユーザー「1〜9 をやって」。ADR 0022）：
/// - play-setup：作った道具（はじめのボタンを決める）・作品ごとに変えたボタン・前に窓が出るまでかかった時間。
/// - play-keys：作品ごとのボタンを覚える。
/// - play-stop：ゲームを終わらせる（まず窓に「閉じて」と頼み、force なら子のプロセスごと終わらせる）。
/// - play-restart：終わらせて起動し直す（窓が出ないまま止まったときなど）。
/// 覚えることは、データのフォルダーの go-games.json に置く（作品の番号ごと）。
/// </summary>
public sealed partial class ShellViewModel
{
    internal const string GoGamesFile = "go-games.json";

    /// <summary>ゲームを終わらせる・窓を閉じる（テストで差し替える）。</summary>
    internal Func<string, int> KillGameProcesses { get; set; } = GameWindows.KillUnder;
    internal Func<nint, bool> CloseGameWindow { get; set; } = GameWindows.Close;

    /// <summary>起動し直す前に、前のゲームが終わるのを待つ長さ。</summary>
    internal TimeSpan GameStopWait { get; set; } = TimeSpan.FromSeconds(10);

    private readonly Lock _goGamesGate = new();
    private JsonObject? _goGames;

    private JsonObject GoGames()
    {
        lock (_goGamesGate)
        {
            if (_goGames is not null)
                return _goGames;
            try
            {
                if (_dataDirectory is not null && File.Exists(Path.Combine(_dataDirectory, GoGamesFile)))
                    _goGames = JsonNode.Parse(File.ReadAllText(Path.Combine(_dataDirectory, GoGamesFile))) as JsonObject;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException)
            {
                // 読めなければ新しく始める
            }
            return _goGames ??= [];
        }
    }

    /// <summary>作品ごとに覚えたこと（keys・start）を変えて保存する。</summary>
    private void SaveGoGame(string workId, Action<JsonObject> change)
    {
        lock (_goGamesGate)
        {
            var all = GoGames();
            if (all[workId] is not JsonObject entry)
                all[workId] = entry = [];
            change(entry);
            if (_dataDirectory is null)
                return;
            try
            {
                var path = Path.Combine(_dataDirectory, GoGamesFile);
                File.WriteAllText(path + ".tmp", all.ToJsonString());
                File.Move(path + ".tmp", path, overwrite: true);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                // 覚えられなくても遊べる
            }
        }
    }

    /// <summary>窓が出るまでの時間を覚える（Go から起動したときだけ。次からの「読み込んでいます」に出す）。</summary>
    private void RememberGameStart(string workId, TimeSpan took) => SaveGoGame(workId, e => e["start"] = (int)Math.Round(took.TotalSeconds));

    private async Task<DeskReply> PlaySetupForPhoneAsync(WorkSummary work)
    {
        var engine = GameCandidates.IsFlash(work.SourcePath) ? GameEngine.Flash
            : work.Unit == WorkUnit.Folder && _library.FullPathOf(work, _roots) is { } folder ? await Task.Run(() => GameEngine.Detect(folder))
            : GameEngine.Other;
        JsonNode? keys, start;
        lock (_goGamesGate)
        {
            var entry = GoGames()[work.Id] as JsonObject;
            keys = entry?["keys"]?.DeepClone();
            start = entry?["start"]?.DeepClone();
        }
        return Answer(new JsonObject { ["engine"] = engine, ["keys"] = keys, ["start"] = start });
    }

    private DeskReply PlayKeysForPhone(WorkSummary work, JsonObject args)
    {
        if (args["keys"] is null)
        {
            SaveGoGame(work.Id, e => e.Remove("keys"));
            return Done("ボタンをはじめの並びに戻しました");
        }
        if (args["keys"] is not JsonObject keys || !ValidPad(keys))
            return Failed("ボタンの並びが正しくありません");
        SaveGoGame(work.Id, e => e["keys"] = keys.DeepClone());
        return Done("ボタンの並びを覚えました");

        static bool ValidPad(JsonObject keys)
        {
            bool Key(JsonNode? n) => n is JsonValue v && v.TryGetValue<string>(out var k) && PlayKeys.All.Contains(k);
            return Key(keys["a"]) && Key(keys["b"]) && keys["small"] is JsonArray small && small.Count <= 8 && small.All(Key) && keys.Count == 3;
        }
    }

    /// <summary>Go の「ゲームを終わる」。force でなければ窓に閉じてと頼むだけ（セーブの確認を出すゲームもある）。</summary>
    private async Task<DeskReply> StopGameForPhoneAsync(WorkSummary work, bool force)
    {
        var name = $"「{UndoName(work.Title)}」";
        if (GameFolderOf(work) is not { } folder)
            return Failed($"{name}は、Go から起動したゲームではありません");
        if (!force)
        {
            var window = _phoneGames.TryGetValue(work.Id, out var game) && IsGameWindowAlive(game.Window) ? game.Window : await Task.Run(() => FindGameWindow(folder));
            return window != 0 && CloseGameWindow(window) ? Done($"{name}に閉じるよう頼みました") : Failed($"{name}の窓が見つかりません");
        }
        var killed = await Task.Run(() => KillGameProcesses(folder));
        return killed > 0 ? Done($"{name}を終わらせました") : Failed($"{name}は動いていないか、終わらせられませんでした");
    }

    /// <summary>Go の「起動し直す」。動いていれば終わらせて、終わるのを待ってから起動する。</summary>
    private async Task<DeskReply> RestartGameForPhoneAsync(WorkSummary work)
    {
        if (_runningGames.ContainsKey(work.Id) && GameFolderOf(work) is { } folder)
        {
            await Task.Run(() => KillGameProcesses(folder));
            var until = DateTime.UtcNow + GameStopWait;
            while (_runningGames.ContainsKey(work.Id) && DateTime.UtcNow < until)
                await Task.Delay(200);
            if (_runningGames.ContainsKey(work.Id))
                return Failed($"「{UndoName(work.Title)}」を終わらせられませんでした。PC で閉じてください");
        }
        _phoneGames.TryRemove(work.Id, out _);
        return await LaunchForPhoneAsync(work, "");
    }

    /// <summary>ゲームの EXE があるフォルダー（Go が見張っているもの。なければ作品の場所から）。</summary>
    private string? GameFolderOf(WorkSummary work)
    {
        if (_phoneGames.TryGetValue(work.Id, out var game))
            return game.Folder;
        if (_library.FullPathOf(work, _roots) is not { } path)
            return null;
        return work.Unit == WorkUnit.Folder ? path : Path.GetDirectoryName(path);
    }
}
