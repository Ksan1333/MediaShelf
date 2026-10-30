using System.Text.RegularExpressions;
using MediaShelf.Core.Catalog;
using MediaShelf.Core.Model;

namespace MediaShelf.Games;

/// <summary>
/// ゲームを起動する内容（§5.8）。シェルの文字列にせず、EXE・作業フォルダー・引数の配列を分けてプロセスの API に渡す。
/// </summary>
public sealed record GameLaunch(string ExePath, string WorkingDirectory, IReadOnlyList<string> Arguments);

public enum LaunchResult
{
    Started,
    NotFound,
    /// <summary>管理者権限が必要な EXE。自動では昇格しない。</summary>
    ElevationRequired,
    Failed,
}

/// <summary>プロセスを起動する部品（テストでは偽物に差し替える）。ユーザーの起動操作のときだけ呼ぶ。</summary>
public interface IGameLauncher
{
    /// <summary>
    /// 起動する。exited を渡すと、起動したプロセスが終わったときに動いていた時間を渡す（別のスレッドから 1 回だけ呼ぶ。
    /// 起動できなかったとき・プロセスを追えないときは呼ばない）。
    /// </summary>
    LaunchResult Launch(GameLaunch launch, Action<TimeSpan>? exited = null);
}

/// <summary>遊んだ時間の表示（v0.37.0。例「3 時間 12 分」）。</summary>
public static class PlayTimeText
{
    public static string Format(TimeSpan played) =>
        played <= TimeSpan.Zero ? ""
        : played < TimeSpan.FromMinutes(1) ? "1 分未満"
        : played.TotalHours >= 1 ? $"{(int)played.TotalHours} 時間 {played.Minutes} 分"
        : $"{played.Minutes} 分";
}

/// <summary>主 EXE の候補（§5.8: インストーラー等を自動で主 EXE にしない）。</summary>
public static partial class GameCandidates
{
    /// <summary>
    /// 作品フォルダーの中の EXE（作品フォルダーからの相対パス）から、主 EXE の候補を浅い順・自然順に返す。
    /// インストーラー・アンインストーラー・ランタイム・不具合報告などの補助の EXE は除く。
    /// </summary>
    public static IReadOnlyList<string> From(IEnumerable<string> relativeExePaths)
    {
        var paths = relativeExePaths.ToList();
        var exes = paths
            .Where(p => Path.GetExtension(p).Equals(".exe", StringComparison.OrdinalIgnoreCase))
            .Where(p => !HelperPattern().IsMatch(Path.GetFileNameWithoutExtension(p)))
            .Where(p => !p.Split('\\', '/').SkipLast(1).Any(folder => HelperFolderPattern().IsMatch(folder)))
            .ToList();
        // EXE がなければ Flash（SWF）を候補にする（Ruffle で起動する。EXE の Flash プロジェクターがあればそちら）
        return (exes.Count > 0 ? exes : paths.Where(IsFlash))
            .OrderBy(p => p.Count(c => c is '\\' or '/'))
            .ThenBy(p => p, NaturalStringComparer.Instance)
            .ToList();
    }

    public static bool IsFlash(string path) => FileClassifier.Classify(path) == FileCategory.Flash;

    /// <summary>SWF を Flash の再生部品（Ruffle）で起動する内容にする。設定の引数は Ruffle に渡し、SWF は最後に置く。</summary>
    public static GameLaunch ForFlash(GameLaunch swf, string player) =>
        new(player, swf.WorkingDirectory, [.. swf.Arguments, swf.ExePath]);

    /// <summary>自動で決めてよい主 EXE。一番浅い階層に候補が 1 つだけのとき。それ以外（複数・なし）は null でユーザーが選ぶ。</summary>
    public static string? Automatic(IReadOnlyList<string> candidates)
    {
        if (candidates.Count == 0)
            return null;
        static int Depth(string p) => p.Count(c => c is '\\' or '/');
        var top = Depth(candidates[0]);
        return candidates.Count(c => Depth(c) == top) == 1 ? candidates[0] : null;
    }

    /// <summary>
    /// 起動の内容を作る。EXE は作品フォルダーの中で、候補に含まれるものだけ（DB の値が壊れていても外の EXE を起動しない）。
    /// </summary>
    public static GameLaunch? Resolve(string workFolder, GameSettings settings, IReadOnlyList<string> candidates)
    {
        if (!candidates.Contains(settings.ExePath, StringComparer.OrdinalIgnoreCase))
            return null;
        var folder = Path.TrimEndingDirectorySeparator(Path.GetFullPath(workFolder));
        var exe = Path.GetFullPath(Path.Combine(folder, settings.ExePath));
        var working = Path.GetFullPath(Path.Combine(folder, settings.WorkingDirectory ?? Path.GetDirectoryName(settings.ExePath) ?? ""));
        if (!IsInside(exe, folder) || !(IsInside(working, folder) || working.Equals(folder, StringComparison.OrdinalIgnoreCase)))
            return null;
        return new GameLaunch(exe, working, settings.Arguments);
    }

    /// <summary>
    /// 起動の設定画面（v0.37.0）の検証。直せない点を理由で返す（なければ null）。
    /// EXE は候補の中から、作業フォルダーは作品フォルダーの中（作品フォルダー自身も可）にある既存のフォルダー。
    /// </summary>
    public static string? Check(string workFolder, GameSettings settings, IReadOnlyList<string> candidates)
    {
        if (!candidates.Contains(settings.ExePath, StringComparer.OrdinalIgnoreCase))
            return "起動する EXE を候補から選んでください";
        if (settings.WorkingDirectory is { } dir && (Path.IsPathRooted(dir) || dir.Split('\\', '/').Contains("..")))
            return "作業フォルダーは作品フォルダーからの相対パスで書いてください（「..」やドライブは使えません）";
        if (settings.Arguments.Any(a => a.Contains('\0')))
            return "引数に使えない文字が入っています";
        if (Resolve(workFolder, settings, candidates) is not { } launch)
            return "作業フォルダーは作品フォルダーの中にしてください";
        if (!Directory.Exists(launch.WorkingDirectory))
            return $"作業フォルダーが見つかりません（{settings.WorkingDirectory}）";
        return null;
    }

    /// <summary>引数の入力欄（1 行に 1 つ）を配列にする。空の行は除き、行の中の空白や引用符はそのまま 1 つの引数にする。</summary>
    public static IReadOnlyList<string> ArgumentsFromLines(string text) =>
        text.Replace("\r\n", "\n").Split('\n').Where(line => line.Length > 0).ToList();

    private static bool IsInside(string path, string folder) =>
        path.StartsWith(folder + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);

    // unins000 / setup / installer / vc_redist.x64 / dxsetup / UnityCrashHandler64 / notification_helper / crashpad_handler など
    [GeneratedRegex(@"^(?:unins\d*|uninstall.*|setup.*|install.*|.*_?installer|vc_?redist.*|vcredist.*|dxsetup|dxwebsetup|dotnetfx.*|ndp\d.*|oalinst|physx.*|unitycrashhandler(?:32|64)?|crashpad_handler|crashreporter.*|.*crashhandler|notification_helper|.*updater|7za?|zsync.*)$", RegexOptions.IgnoreCase)]
    private static partial Regex HelperPattern();

    // _CommonRedist / redist / DirectX / vcredist / Installers など
    [GeneratedRegex(@"^(?:_?commonredist|redist.*|directx|vcredist|.*installers?|support)$", RegexOptions.IgnoreCase)]
    private static partial Regex HelperFolderPattern();
}
