using Microsoft.Data.Sqlite;

namespace MediaShelf.Collecting.Tests;

/// <summary>統合の段階3: MediaShelf で集め始めるときの引き継ぎ。名前はすべて架空。</summary>
public sealed class CollectTakeoverTests : IDisposable
{
    readonly string dir = Path.Combine(Path.GetTempPath(), "MediaShelfCollectTakeover", Guid.NewGuid().ToString("N"));
    string Source => Path.Combine(dir, "MediaPick");
    string Data => Path.Combine(dir, "MediaShelf");
    string Collect => Path.Combine(Data, "collect");
    string Browser => Path.Combine(Data, "webview", "collect");

    public CollectTakeoverTests() => Directory.CreateDirectory(Source);

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(dir, true); } catch (IOException) { }
    }

    void Write(string relative, string text = "x")
    {
        var path = Path.Combine(Source, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);
    }

    void MediaPick()
    {
        var store = new Store(Path.Combine(Source, CollectImport.SourceFileName));
        store.SaveCreator(null, new CreatorDraft("架空の作家", null, null, false, [], []));
        store.SetSetting(SettingKeys.YtDlpPath, @"C:\古い場所\tools\yt-dlp.exe");
        Write(@"tools\yt-dlp.exe");
        Write(@"tools\ffmpeg.exe");
        Write(@"icons\pixiv.png");
        Write("youtube-archive.txt", "youtube abcdefghijk\n");
        Write(@"browser\EBWebView\Default\Cookies", "架空のログイン");
        Write(@"browser\EBWebView\Default\Cache\data_0", "作り直せるもの");
        Write(@"browser\EBWebView\Default\Code Cache\js\a", "作り直せるもの");
        Write(@"browser\EBWebView\Default\LOCK", "");
        SqliteConnection.ClearAllPools();
    }

    [Fact]
    public void Takeover_CopiesDataToolsAndLogin_ButNotCaches_AndStopsImporting()
    {
        MediaPick();
        Assert.False(CollectTakeover.IsOwned(Data));

        var result = CollectTakeover.Run(Source, Data, Collect, Browser);

        Assert.True(result.Done, result.Message);
        Assert.Contains("サイトのログイン状態", result.Message);
        Assert.True(CollectTakeover.IsOwned(Data));
        var store = new Store(Path.Combine(Data, CollectImport.FileName));
        Assert.Equal(["架空の作家"], store.GetCreators().Select(c => c.Name));
        Assert.Equal(Path.Combine(Collect, "tools", "yt-dlp.exe"), store.GetSetting(SettingKeys.YtDlpPath)); // 写した先に付け替える
        Assert.Equal(Path.Combine(Collect, "tools", "ffmpeg.exe"), store.GetSetting(SettingKeys.FfmpegPath));
        Assert.True(File.Exists(Path.Combine(Collect, "icons", "pixiv.png")));
        Assert.True(File.Exists(Path.Combine(Collect, "youtube-archive.txt")));
        Assert.Equal("架空のログイン", File.ReadAllText(Path.Combine(Browser, "EBWebView", "Default", "Cookies")));
        Assert.False(Directory.Exists(Path.Combine(Browser, "EBWebView", "Default", "Cache")));
        Assert.False(Directory.Exists(Path.Combine(Browser, "EBWebView", "Default", "Code Cache")));
        Assert.False(File.Exists(Path.Combine(Browser, "EBWebView", "Default", "LOCK")));
        Assert.True(File.Exists(Path.Combine(Source, CollectImport.SourceFileName))); // MediaPick のデータは消さない

        // 引き継いだあとは、MediaPick のデータが変わっても取り込まない
        var source = new Store(Path.Combine(Source, CollectImport.SourceFileName));
        source.SaveCreator(null, new CreatorDraft("あとから MediaPick で足した架空の作家", null, null, false, [], []));
        SqliteConnection.ClearAllPools();
        Assert.False(CollectImport.Run(Source, Data).Imported);
        Assert.True(CollectTakeover.Run(Source, Data, Collect, Browser).Done); // 2 回目は何もしない
        Assert.Single(new Store(Path.Combine(Data, CollectImport.FileName)).GetCreators());
    }

    [Fact]
    public void WithoutMediaPick_StartsEmpty()
    {
        var result = CollectTakeover.Run(Source, Data, Collect, Browser);
        Assert.True(result.Done, result.Message);
        Assert.True(CollectTakeover.IsOwned(Data));
        Assert.Empty(new Store(Path.Combine(Data, CollectImport.FileName)).GetCreators());
    }
}
