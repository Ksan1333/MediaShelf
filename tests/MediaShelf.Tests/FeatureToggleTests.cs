using System.IO;
using MediaShelf.App.Services;
using MediaShelf.App.ViewModels;
using MediaShelf.Core.Features;
using MediaShelf.Data;
using MediaShelf.Platform;
using MediaShelf.Scanning;

namespace MediaShelf.Tests;

/// <summary>機能の入れ外し（docs/design/features/feature-toggles.md）の、画面への反映。</summary>
public sealed class FeatureToggleTests : IDisposable
{
    private readonly TempDirectory _temp = new();

    public void Dispose() => _temp.Dispose();

    private string SettingsPath => _temp.Combine("data", "settings.json");

    private ShellViewModel Shell(bool existing = true)
    {
        Directory.CreateDirectory(_temp.Combine("data"));
        if (existing && !File.Exists(SettingsPath))
            File.WriteAllText(SettingsPath, "{}");
        var database = new CatalogDatabase(_temp.Combine("data", "library.db"));
        database.Migrate();
        return new(new LibraryService(new CatalogStore(database), new FakeVolumeCatalog(), new DirectoryWalker(new ZipInspector())), new ShellFileOpener(_ => null),
            new WpfDialogService(), settings: new ViewSettingsStore(SettingsPath), dataDirectory: _temp.Combine("data"));
    }

    private static string[] Sidebar(ShellViewModel shell) => [.. shell.NavView.Cast<NavItem>().Select(n => n.Label)];

    [Fact]
    public void SwitchedOff_LeavesTheSidebarHomeAndSettings_AndComesBack()
    {
        var shell = Shell();
        Assert.Contains("生成", Sidebar(shell));
        shell.ShowNavPage("生成");
        Assert.True(shell.SetFeature(Feature.Create, false));
        Assert.True(shell.SelectedNav!.IsHome); // 見ていた画面がなくなったら、ホームへ
        Assert.DoesNotContain(Sidebar(shell), l => l is "生成" or "生成結果" or "プロンプト・モデル" or "生成の記録");
        Assert.DoesNotContain(shell.Home.Shortcuts, n => n.Label == "生成");
        Assert.DoesNotContain(shell.Home.Cards, c => c.Page == "生成結果");
        Assert.Equal(3, shell.Home.Shortcuts.Count(n => n.Label is "即売会" or "撮影会" or "お役立ち情報"));
        Assert.True(shell.SetFeature(Feature.Comike, false));
        Assert.DoesNotContain(shell.Home.Shortcuts, n => n.Label is "即売会" or "撮影会" or "お役立ち情報");
        Assert.DoesNotContain(shell.SettingsTree, n => n.Key == "作る");
        shell.OpenCreatePage("生成");
        Assert.True(shell.SelectedNav!.IsHome);
        Assert.Contains("切ってあります", shell.StatusText);
        shell.OpenCreateSettings();
        Assert.Equal("機能", shell.SettingsSection);
        Assert.Contains(shell.SettingsTree, n => n.Key == "集める");
        Assert.True(shell.SetFeature(Feature.Collect, false)); // 2027-01-02: 集めるも、切ったら設定の節ごと出さない
        Assert.DoesNotContain(shell.SettingsTree, n => n.Key == "集める");
        shell.SelectSettingsSectionCommand.Execute("集める");
        Assert.Equal("機能", shell.SettingsSection);
        Assert.True(shell.SetFeature(Feature.Collect, true));

        ViewSettingsStore.Flush();
        var again = Shell();
        Assert.False(again.IsFeatureOn(Feature.Create)); // 次に開いても切のまま
        Assert.True(again.IsFeatureOn(Feature.Collect));
        again.Features["create"].IsOn = true;
        Assert.Contains("生成", Sidebar(again));
        Assert.Contains(again.SettingsTree, n => n.Key == "作る");
    }

    [Fact]
    public void Collect_IsNotSwitchedOff_WhileDownloading()
    {
        var shell = Shell();
        shell.IsDownloading = () => true;
        Assert.False(shell.SetFeature(Feature.Collect, false));
        Assert.Contains("サイト", Sidebar(shell));
        shell.IsDownloading = () => false;
        Assert.True(shell.SetFeature(Feature.Collect, false));
        Assert.Contains("新着の整理", Sidebar(shell)); // いつもある
        Assert.DoesNotContain("サイト", Sidebar(shell));
    }

    [Fact]
    public void Phone_StopsTheServer_AndRestoresAutostartLater() => UiThread.Run(async () => // 本物と同じく、続きは画面のスレッドで動く
    {
        var calls = new List<string>();
        PhoneServerSwitch Server() => new(() => false, () => { calls.Add("off"); return true; }, autostart => calls.Add($"on:{autostart}"));
        var shell = Shell();
        shell.PhoneServer = Server();
        shell.SetFeature(Feature.Phone, false);
        await shell.FeatureStopping;
        ViewSettingsStore.Flush();
        var again = Shell();
        again.PhoneServer = Server();
        again.SetFeature(Feature.Phone, true);
        await again.FeatureStopping;
        Assert.Equal(["off", "on:True"], calls);
    });

    [Fact]
    public void NewUser_ChoosesOnce()
    {
        var shell = Shell(existing: false);
        Assert.True(shell.IsChoosingFeatures);
        Assert.DoesNotContain("サイト", Sidebar(shell));
        shell.ShowRatings = true; // ほかの設定を書いても、選ぶまでは聞き続ける
        ViewSettingsStore.Flush();
        var again = Shell();
        Assert.True(again.IsChoosingFeatures);
        again.ShowNavPage("ホーム");
        Assert.True(again.IsHomeIntro);
        again.ChooseFeaturesCommand.Execute("make");
        Assert.Equal((false, true, true, false), (again.IsChoosingFeatures, again.IsFeatureOn(Feature.Collect), again.IsFeatureOn(Feature.Create), again.IsFeatureOn(Feature.Phone)));
        Assert.Equal((true, true, false), (again.IsFeatureOn(Feature.Comike), again.IsFeatureOn(Feature.Records), again.IsFeatureOn(Feature.Watch)));
        Assert.Equal(again.IsHomeWelcome, again.IsHomeIntro); // 選んだら、作品がないときだけ
        ViewSettingsStore.Flush();
        Assert.False(Shell().IsChoosingFeatures);
    }
}
