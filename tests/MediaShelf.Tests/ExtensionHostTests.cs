using System.IO;
using MediaShelf.App.Collect;
using MediaShelf.Collecting;

namespace MediaShelf.Tests;

/// <summary>アプリの中のブラウザーで使う拡張機能の、足す・外す・新しくする（拡張機能は架空。ブラウザーに入れるところは WebView2 がある所でだけ試せる）。</summary>
[Collection(ViewCollection.Name)]
public sealed class ExtensionHostTests : IDisposable
{
    private const string A = "aaaabbbbccccddddeeeeffffgggghhhh";
    private const string B = "bbbbccccddddeeeeffffgggghhhhiiii";
    private readonly TempDirectory _temp = new();

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        _temp.Dispose();
    }

    private string Chrome => _temp.Combine("User Data");

    private void InChrome(string id, string version, string name = "架空の拡張機能")
    {
        var folder = Path.Combine(Chrome, "Default", "Extensions", id, version + "_0");
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, "manifest.json"), $$"""{"manifest_version":3,"name":"{{name}}","version":"{{version}}"}""");
    }

    private (ExtensionHost Host, Store Store) Make()
    {
        var folder = _temp.Combine("collect");
        Directory.CreateDirectory(folder);
        var store = new Store(Path.Combine(folder, "collect.db"));
        return (new ExtensionHost(store, folder), store);
    }

    private string[] Copies() => [.. Directory.EnumerateFiles(_temp.Combine("collect", "extensions"), "manifest.json", SearchOption.AllDirectories)
        .Select(f => Path.GetRelativePath(_temp.Combine("collect", "extensions"), Path.GetDirectoryName(f)!)).Order(StringComparer.Ordinal)];

    [Fact]
    public void NothingChanges_UntilOneIsAdded()
    {
        var (host, store) = Make();
        Assert.Empty(host.List);
        Assert.False(host.WasUsed);
        Assert.Null(store.GetSetting(SettingKeys.Extensions));
        host.CleanUp(); // 置き場がなくても困らない
        Assert.False(host.Refresh(Chrome));
    }

    [Fact]
    public void Added_IsCopied_AndANewerVersionInChrome_ReplacesIt()
    {
        InChrome(A, "1.0");
        InChrome(B, "1.0", "ほかの拡張機能");
        var (host, _) = Make();
        host.Add(ChromeExtensions.Find(Chrome).Single(e => e.Id == A));
        Assert.Equal([(A, "1.0", Path.Combine(A, "1.0"))], host.List.Select(e => (e.Id, e.Version, e.Place)));
        Assert.False(host.Refresh(Chrome));

        InChrome(A, "1.2");
        InChrome(B, "1.2", "ほかの拡張機能"); // 使っていないものは写さない
        Assert.True(host.Refresh(Chrome));
        Assert.Equal([(A, "1.2")], host.List.Select(e => (e.Id, e.Version)));
        Assert.Equal([Path.Combine(A, "1.0"), Path.Combine(A, "1.2")], Copies());
        host.CleanUp();
        Assert.Equal([Path.Combine(A, "1.2")], Copies());
        Assert.False(host.Refresh(Chrome));
    }

    [Fact]
    public void Removed_IsRemembered_WhileTheBrowserStillHasIt()
    {
        InChrome(A, "1.0");
        InChrome(B, "1.0", "ほかの拡張機能");
        var (host, store) = Make();
        foreach (var extension in ChromeExtensions.Find(Chrome))
            host.Add(extension);
        // A はブラウザーに入れたことにする（B はまだ）
        store.SetSetting(SettingKeys.Extensions, UsedExtension.ToJson([.. host.List.Select(e => e.Id == A ? e with { Added = e.Place } : e)]));
        foreach (var extension in host.List)
            host.Remove(extension);
        Assert.Empty(host.List);
        Assert.Equal([(A, true)], UsedExtension.FromJson(store.GetSetting(SettingKeys.Extensions)).Select(e => (e.Id, e.IsRemoved)));
        host.CleanUp();
        Assert.Equal([Path.Combine(A, "1.0")], Copies()); // 外すまでは、ファイルも残す

        // また足したら、入れ直さずに使える
        var again = host.Add(ChromeExtensions.Find(Chrome).Single(e => e.Id == A));
        var now = Assert.Single(host.List);
        Assert.Equal((again.Place, false), (now.Added, now.IsRemoved));
        Assert.Empty(UsedExtension.Plan(host.List, [(A, true)]).Add);
    }

    [Fact]
    public void TheLastState_IsRemembered_ToWaitForTheOldBrowser()
    {
        var (host, store) = Make();
        host.RememberUse(true);
        Assert.True(new ExtensionHost(store, _temp.Combine("collect")).WasUsed);
        host.RememberUse(false);
        Assert.False(host.WasUsed);
        Assert.Null(store.GetSetting(SettingKeys.ExtensionsWereOn));
    }

    [Fact]
    public void Settings_ListTheOnesInUse_WithTheirButtons() => UiThread.Run(async () =>
    {
        InChrome(A, "1.0");
        var (_, store) = Make();
        var said = new List<string>();
        var panel = new SettingsPanel(store, _temp.Combine("collect"), said.Add) { ApplyExtensions = () => Task.FromResult(ExtensionStart.AfterRestart) };
        var rows = (MediaShelf.App.Views.SettingsRows)panel.FindName("ExtensionRows");
        Assert.Single(rows.Children);
        await panel.AddExtensionAsync(ChromeExtensions.Find(Chrome).Single());
        Assert.Equal(2, rows.Children.Count);
        var row = (MediaShelf.App.Views.SettingsRow)rows.Children[0];
        Assert.Equal(("架空の拡張機能", "版 1.0"), (row.Header, row.Note));
        Assert.Equal("「架空の拡張機能」を足しました。MediaShelf を開き直すと変わります。", said[^1]);
    });
}
