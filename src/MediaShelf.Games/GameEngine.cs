namespace MediaShelf.Games;

/// <summary>
/// ゲームを作った道具を、フォルダーの中のファイルから見分ける（2026-12-18 ユーザー「ボタンを作品ごとに変える」）。
/// Go の遊ぶ画面で、道具ごとに決まったキー（決定・取り消し・ダッシュなど）をはじめのボタンにするために使う。
/// </summary>
public static class GameEngine
{
    public const string Mv = "mv", Rgss = "rgss", Wolf = "wolf", Tyrano = "tyrano", Unity = "unity", Flash = "flash", Other = "other";

    /// <summary>folder（ゲームのフォルダー）の道具。中が 1 つのフォルダーだけなら、その中を見る。読めなければ <see cref="Other"/>。</summary>
    public static string Detect(string folder)
    {
        try
        {
            if (!Directory.Exists(folder))
                return Other;
            var root = folder;
            if (Directory.GetFiles(root).Length == 0 && Directory.GetDirectories(root) is [var only])
                root = only;
            bool Has(params string[] parts) => File.Exists(Path.Combine([root, .. parts])) || Directory.Exists(Path.Combine([root, .. parts]));
            bool Any(string dir, string pattern) => Directory.Exists(Path.Combine(root, dir)) && Directory.EnumerateFiles(Path.Combine(root, dir), pattern).Any();

            if (Has("www", "js", "rpg_core.js") || Has("js", "rpg_core.js") || Has("js", "rmmz_core.js") || Has("www", "js", "rmmz_core.js"))
                return Mv;
            if (Has("tyrano") || Has("www", "tyrano") || Has("data", "system", "Config.tjs"))
                return Tyrano;
            if (Any("", "*.rgss*a") || Any("", "*.rgssad") || Any("System", "RGSS*.dll") || Any("", "RGSS*.dll"))
                return Rgss;
            if (Any("", "*.wolf") || Any("Data", "*.wolf") || Has("Data", "BasicData"))
                return Wolf;
            if (Has("UnityPlayer.dll"))
                return Unity;
            if (Any("", "*.swf"))
                return Flash;
            return Other;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return Other;
        }
    }
}
