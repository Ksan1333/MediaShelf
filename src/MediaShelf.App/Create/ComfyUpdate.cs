using System.IO;
using System.Text.Json;
using CommunityToolkit.Mvvm.Input;
using MediaShelf.App.ViewModels;
using MediaShelf.Creating;

namespace MediaShelf.App.Create;

/// <summary>ComfyUI の版の様子（engine の comfy_setup_status）。</summary>
internal sealed record ComfyStatus(string? Version, string Bundled, bool Updatable, string? Previous, string? Installed);

/// <summary>
/// MediaShelf が入れた ComfyUI を、いっしょに配る版に入れ替える・1 つ前に戻す（2026-12-19）。自動では更新しない。
/// 入れ替えは生成エンジンがする。ここは、確かめてから頼み、進み具合を右下のパネルに出す。
/// </summary>
internal static class ComfyUpdate
{
    private sealed record Updated(string Version, string[] OwnNodes);

    private sealed record Progress(string Stage, long Done, long Total);

    /// <summary>ComfyUI のフォルダーの版（生成エンジンを起動せずに読む）。分からなければ null。</summary>
    public static string? VersionOf(CreateHub hub)
    {
        var dir = hub.Setting("comfy_dir", "");
        if (dir.Length == 0)
            return null;
        foreach (var inner in new[] { dir, Path.Combine(dir, "ComfyUI") })
            try
            {
                var line = File.ReadLines(Path.Combine(inner, "comfyui_version.py")).FirstOrDefault(l => l.TrimStart().StartsWith("__version__", StringComparison.Ordinal));
                if (line?.Split('=') is [_, var value] && value.Trim().Trim('"', '\'') is { Length: > 0 } version)
                    return version;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException) { } // その場所にはない
        return null;
    }

    /// <summary>更新で残した前の版があるか（生成エンジンの comfy_setup.rs の PREVIOUS）。</summary>
    public static bool HasPrevious(CreateHub hub)
    {
        var dir = hub.Setting("comfy_dir", "").TrimEnd('\\', '/');
        return dir.Length > 0 && new[] { Path.GetDirectoryName(dir), Path.GetDirectoryName(Path.GetDirectoryName(dir)) }.OfType<string>().Any(p => Directory.Exists(Path.Combine(p, "ComfyUI.前の版")));
    }

    /// <summary>モデルに要る版より古いときに出す文。足りていれば空。</summary>
    public static string Note(PartsInfo info) => info.NeedsComfy is not { } need ? "" :
        $"このモデルには ComfyUI の更新が要ります（今は {info.ComfyVersion ?? "版が分かりません"}、要るのは {need} 以上）。" + info.ComfyFix switch
        {
            "own" => "ご自分で用意した ComfyUI なので、MediaShelf からは更新しません。ComfyUI の手順で更新してください。",
            "wait" => "MediaShelf の更新を待ってください。",
            _ => "",
        };

    private static bool _running;

    /// <summary>確かめてから入れ替える。入れ替えたら true。</summary>
    public static async Task<bool> UpdateAsync(ShellViewModel shell, CreateHub hub)
    {
        if (await StatusAsync(shell, hub) is not { } status)
            return false;
        if (!status.Updatable)
        {
            shell.StatusText = status.Installed is null ? "ご自分で用意した ComfyUI は、MediaShelf からは更新しません" : "ComfyUI は、もう新しい版です";
            return false;
        }
        if (!shell.ConfirmCreate("ComfyUI を更新しますか？", "モデル・画像・設定・拡張ノードは引き継ぎます。今の版は残し、設定の「作る」から 1 回だけ戻せます。",
            [$"今：{status.Version ?? "版が分かりません"}", $"更新したあと：{status.Bundled}", "約 2GB をダウンロードします。空き容量は約 10GB 要ります。"], "更新する"))
            return false;
        Updated? done = null;
        await WorkAsync(shell, hub, "ComfyUI を更新しています", async () => done = await hub.CallAsync<Updated>("comfy_update"));
        if (done is null)
            return false;
        shell.StatusText = $"ComfyUI を {done.Version} に更新しました" + (done.OwnNodes.Length > 0 ? $"。自分で入れた拡張ノード（{string.Join("・", done.OwnNodes)}）は、要る部品を入れ直すまで動かないことがあります" : "");
        return true;
    }

    /// <summary>確かめてから、更新の前の版に戻す。戻したら true。</summary>
    public static async Task<bool> RevertAsync(ShellViewModel shell, CreateHub hub)
    {
        if (await StatusAsync(shell, hub) is not { } status)
            return false;
        if (status.Previous is not { } previous)
        {
            shell.StatusText = "戻せる前の版がありません";
            return false;
        }
        if (!shell.ConfirmCreate("ComfyUI を前の版に戻しますか？", "モデル・画像はそのまま使えます。今の版は消えます（また更新できます）。", [$"今：{status.Version}", $"戻したあと：{previous}"], "戻す"))
            return false;
        string? done = null;
        await WorkAsync(shell, hub, "ComfyUI を前の版に戻しています", async () => done = await hub.CallAsync<string>("comfy_revert"));
        if (done is null)
            return false;
        shell.StatusText = $"ComfyUI を {done} に戻しました";
        return true;
    }

    private static async Task<ComfyStatus?> StatusAsync(ShellViewModel shell, CreateHub hub)
    {
        try { return await hub.CallAsync<ComfyStatus>("comfy_setup_status"); }
        catch (EngineException e)
        {
            shell.StatusText = "ComfyUI の版を調べられませんでした: " + e.Message;
            return null;
        }
    }

    private static async Task WorkAsync(ShellViewModel shell, CreateHub hub, string text, Func<Task> work)
    {
        if (_running)
        {
            shell.StatusText = "ComfyUI を入れ替えている途中です";
            return;
        }
        _running = true;
        var activity = shell.BeginActivity(text, new RelayCommand(() => _ = hub.TryAsync(() => hub.CallAsync("comfy_setup_cancel"))));
        void OnEvent(string name, JsonElement data)
        {
            if (name != "comfy-setup")
                return;
            try
            {
                if (data.Deserialize<Progress>(EngineProtocol.Json) is not { } p)
                    return;
                activity.Percent = p.Stage == "download" && p.Total > 0 ? p.Done * 100.0 / p.Total : null;
                activity.Detail = p.Stage switch
                {
                    "download" => "ダウンロードしています", "verify" => "配布元の情報と照らし合わせています", "extract" => "展開しています（数分かかることがあります）",
                    _ => "設定と拡張ノードを引き継いでいます",
                };
            }
            catch (JsonException) { } // 進み具合が読めなくても、入れ替えは続く
        }
        hub.EngineEvent += OnEvent;
        string? error;
        try { error = await hub.TryAsync(work); }
        finally
        {
            hub.EngineEvent -= OnEvent;
            shell.EndActivity(activity);
            _running = false;
        }
        if (error is not null)
            shell.StatusText = "ComfyUI を入れ替えられませんでした: " + error;
    }
}
