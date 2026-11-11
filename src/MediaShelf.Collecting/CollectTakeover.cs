namespace MediaShelf.Collecting;

/// <summary>引き継ぎの結果。</summary>
public sealed record CollectTakeoverResult(bool Done, string Message);

/// <summary>
/// MediaShelf で集め始めるときの引き継ぎ（統合の段階3。2026-11-11）。一度だけ行う。
/// 1. MediaPick のデータを最後にもう一度取り込む（<see cref="CollectImport"/>）
/// 2. 道具（yt-dlp・ffmpeg）、サイトのアイコン、YouTube の保存履歴を写す
/// 3. サイトのログイン状態（WebView2 のプロフィール）を写す。キャッシュは写さない（約 1.1 GB → 約 80 MB）
/// 4. 道具の場所の設定を写した先に付け替え、MediaShelf が使い始めた印（collect_owner）を付ける。これ以降は MediaPick から取り込まない
/// MediaPick のデータフォルダーは消さない（廃止のあとも念のため残す）。
/// </summary>
public static class CollectTakeover
{
    /// <summary>写さないフォルダー（作り直せるキャッシュ）。</summary>
    static readonly HashSet<string> SkippedFolders = new(StringComparer.OrdinalIgnoreCase)
    {
        "Cache", "Code Cache", "GPUCache", "DawnCache", "DawnGraphiteCache", "DawnWebGPUCache", "GrShaderCache", "ShaderCache",
        "CacheStorage", "ScriptCache", "component_crx_cache", "Crashpad",
    };

    /// <summary>MediaShelf が使い始めたか（collect.db に印があるか）。</summary>
    public static bool IsOwned(string dataFolder)
    {
        var db = Path.Combine(dataFolder, CollectImport.FileName);
        return File.Exists(db) && new Store(db).GetSetting(CollectImport.OwnerKey) is not null;
    }

    /// <param name="sourceFolder">MediaPick のデータ領域（%USERPROFILE%\.ksanhub\MediaPick）。</param>
    /// <param name="dataFolder">MediaShelf のデータ領域（collect.db を置く）。</param>
    /// <param name="collectFolder">集めるの作業フォルダー（道具・アイコン・保存履歴を置く）。</param>
    /// <param name="browserFolder">WebView2 のプロフィールを置くフォルダー。</param>
    public static CollectTakeoverResult Run(string sourceFolder, string dataFolder, string collectFolder, string browserFolder)
    {
        if (IsOwned(dataFolder))
            return new(true, "");
        var import = CollectImport.Run(sourceFolder, dataFolder);
        if (!import.Imported && import.Message.Contains("取り込めません", StringComparison.Ordinal))
            return new(false, import.Message);

        Directory.CreateDirectory(collectFolder);
        var copied = new List<string>();
        try
        {
            if (Directory.Exists(Path.Combine(sourceFolder, "tools")) && CopyTree(Path.Combine(sourceFolder, "tools"), Path.Combine(collectFolder, "tools")) > 0)
                copied.Add("yt-dlp・ffmpeg");
            CopyTree(Path.Combine(sourceFolder, "icons"), Path.Combine(collectFolder, "icons"));
            var archive = Path.Combine(sourceFolder, "youtube-archive.txt");
            if (File.Exists(archive))
            {
                File.Copy(archive, Path.Combine(collectFolder, "youtube-archive.txt"), overwrite: true);
                copied.Add("YouTube の保存履歴");
            }
            if (!Directory.Exists(browserFolder) && Directory.Exists(Path.Combine(sourceFolder, "browser")))
            {
                CopyTree(Path.Combine(sourceFolder, "browser"), browserFolder);
                copied.Add("サイトのログイン状態");
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new(false, $"MediaPick のデータを写せませんでした（MediaPick を閉じてから、もう一度試してください）: {ex.Message}");
        }

        var db = Path.Combine(dataFolder, CollectImport.FileName);
        var store = new Store(db);
        var tools = Path.Combine(collectFolder, "tools");
        foreach (var (key, exe) in new[] { (SettingKeys.YtDlpPath, "yt-dlp.exe"), (SettingKeys.FfmpegPath, "ffmpeg.exe") })
        {
            var path = Path.Combine(tools, exe);
            if (File.Exists(path))
                store.SetSetting(key, path);
        }
        CollectImport.MarkOwned(store);
        var what = copied.Count == 0 ? "" : $"（{string.Join("・", copied)}も写しました）";
        return new(true, $"MediaPick のデータを引き継ぎました{what}。これからは MediaShelf で集めます。");
    }

    /// <summary>フォルダーを写す（キャッシュは除く）。写したファイルの数を返す。</summary>
    static int CopyTree(string from, string to)
    {
        if (!Directory.Exists(from))
            return 0;
        Directory.CreateDirectory(to);
        var count = 0;
        foreach (var file in Directory.EnumerateFiles(from))
        {
            var name = Path.GetFileName(file);
            // Chromium が使っている印のファイルは写さない（写すと、使用中とみなされて起動できないことがある）
            if (name is "lockfile" or "LOCK" or "SingletonLock")
                continue;
            File.Copy(file, Path.Combine(to, name), overwrite: true);
            count++;
        }
        foreach (var dir in Directory.EnumerateDirectories(from))
        {
            if (!SkippedFolders.Contains(Path.GetFileName(dir)))
                count += CopyTree(dir, Path.Combine(to, Path.GetFileName(dir)));
        }
        return count;
    }
}
