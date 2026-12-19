using System.IO;
using System.Windows.Input;
using MediaShelf.App.Services;
using MediaShelf.App.ViewModels;
using MediaShelf.App.Views;
using MediaShelf.Data;
using MediaShelf.Platform;
using MediaShelf.Scanning;

namespace MediaShelf.Tests;

/// <summary>2026-12-16 ユーザー希望: 新しいタブの窓（開くものを選ぶ）と、キーボードの操作の一覧・割り当ての変更。</summary>
[Collection(ViewCollection.Name)]
public sealed class PaletteAndKeysTests : IDisposable
{
    private readonly TempDirectory _temp = new();
    private readonly LibraryService _library;

    public PaletteAndKeysTests()
    {
        var database = new CatalogDatabase(_temp.Combine("data", "library.db"));
        database.Migrate();
        _library = new LibraryService(new CatalogStore(database), new FakeVolumeCatalog(), new DirectoryWalker(new ZipInspector()));
    }

    public void Dispose() => _temp.Dispose();

    private ShellViewModel CreateShell(IPinnedFolders? pins = null) =>
        new(_library, new ShellFileOpener(_ => null), new WpfDialogService(), settings: new ViewSettingsStore(_temp.Combine("data", "settings.json"))) { PinnedSource = pins };

    private static Shortcut Key(string id) => KeyMap.All.First(s => s.Id == id);

    private static string[] Titles(ShellViewModel shell) => [.. shell.PaletteRows.Select(r => r.Title)];

    // ---- キー ----

    /// <summary>一覧の変えられるキーはどれも読み書きでき、同じキーが 2 つの操作に付いていない。</summary>
    [Fact]
    public void EveryChangeableKey_RoundTrips_AndIsUnique()
    {
        var keys = KeyMap.All.Where(s => s.CanChange).ToList();
        Assert.All(keys, s => Assert.Equal(s.Keys, s.Default?.ToString()));
        Assert.Equal(keys.Count, keys.Select(s => s.Default).Distinct().Count());
        Assert.Equal(KeyMap.All.Count, KeyMap.All.Select(s => s.Id).Distinct().Count());
    }

    /// <summary>変えたキーは決まったキーに読み替え、前のキーは何もしない。ほかの操作のキーを付けると、その操作は「なし」になる。</summary>
    [Fact]
    public void ChangedKeys_AreTranslated_AndTakenFromOtherActions()
    {
        var map = new KeyMap();
        var ctrlT = new KeyChord(ModifierKeys.Control, System.Windows.Input.Key.T);
        var ctrlE = new KeyChord(ModifierKeys.Control, System.Windows.Input.Key.E);
        Assert.Equal(ctrlT, map.Translate(ctrlT));

        Assert.Null(map.Set(Key("tab.new"), ctrlE));
        Assert.Equal(ctrlT, map.Translate(ctrlE));
        Assert.Null(map.Translate(ctrlT));

        Assert.Equal("tab.new", map.Set(Key("view.sidebar"), ctrlE)?.Id);
        Assert.Null(map.Of(Key("tab.new")));
        Assert.Equal(Key("view.sidebar").Default, map.Translate(ctrlE));

        var again = new KeyMap(map.Save());
        Assert.Null(again.Of(Key("tab.new")));
        Assert.Equal(ctrlE, again.Of(Key("view.sidebar")));
        Assert.Null(new KeyMap().Save());
        Assert.Null(new KeyMap(new Dictionary<string, string> { ["知らない操作"] = "Ctrl+Q", ["tab.new"] = "読めないキー" }).Save());
    }

    [Theory]
    [InlineData(ModifierKeys.None, System.Windows.Input.Key.A, false)] // 検索欄に打てなくなる
    [InlineData(ModifierKeys.Shift, System.Windows.Input.Key.A, false)]
    [InlineData(ModifierKeys.Control, System.Windows.Input.Key.A, true)]
    [InlineData(ModifierKeys.None, System.Windows.Input.Key.F8, true)]
    [InlineData(ModifierKeys.None, System.Windows.Input.Key.Escape, false)]
    [InlineData(ModifierKeys.Windows, System.Windows.Input.Key.E, false)]
    public void OnlyKeysThatDoNotBlockTyping_CanBeAssigned(ModifierKeys modifiers, Key key, bool usable) =>
        Assert.Equal(usable, new KeyChord(modifiers, key).IsUsable);

    /// <summary>設定の「キーボード」: 行を押して新しいキーを押すと変わり、次に起動しても残る。Esc でやめる。</summary>
    [Fact]
    public void KeyboardSettings_RecordAndKeepTheNewKey()
    {
        var shell = CreateShell();
        shell.ShowShortcutsCommand.Execute(null);
        Assert.True(shell.IsSettingsPage);
        Assert.Equal(ShellViewModel.KeyboardSection, shell.SettingsSection);

        shell.ShortcutSearch = "さいどばー";
        Assert.Empty(shell.ShortcutRows);
        shell.ShortcutSearch = "サイドバー";
        var row = Assert.Single(shell.ShortcutRows);
        Assert.Equal("Ctrl+B", row.Keys);
        var f8 = new KeyChord(ModifierKeys.None, System.Windows.Input.Key.F8);
        Assert.False(shell.TakeRecordedKey(f8)); // 待っていなければ受け取らない

        shell.RecordShortcutCommand.Execute(row);
        Assert.True(shell.TakeRecordedKey(new KeyChord(ModifierKeys.None, System.Windows.Input.Key.Escape)));
        Assert.Equal(("Ctrl+B", false, false), (row.Keys, row.IsChanged, row.IsRecording));

        shell.RecordShortcutCommand.Execute(row);
        Assert.True(shell.TakeRecordedKey(new KeyChord(ModifierKeys.Control, System.Windows.Input.Key.LeftCtrl)));
        Assert.True(shell.TakeRecordedKey(f8));
        Assert.Equal(("F8", true, false), (row.Keys, row.IsChanged, row.IsRecording));
        Assert.Equal(f8, CreateShell().KeyMap.Of(row.Shortcut));

        shell.ResetShortcutCommand.Execute(row);
        Assert.Equal(("Ctrl+B", false), (row.Keys, row.IsChanged));
        Assert.Null(CreateShell().KeyMap.Save());
    }

    // ---- 新しいタブの窓 ----

    /// <summary>何も打たなければ、今のフォルダー・ホーム・開いているタブ・お気に入り。Enter で新しいタブに開く。</summary>
    /// <summary>メニューとツールチップのキーは、変えた割り当てのとおりに出る。外した操作は、かっこごと出さない。</summary>
    [Fact]
    public void MenusAndTooltips_ShowTheCurrentKeys() => UiThread.Run(() =>
    {
        var map = new KeyMap();
        Assert.Equal("新しいタブ（Ctrl+T）", KeyTip.Fill("新しいタブ（[tab.new]）", map));
        map.Set(Key("tab.new"), new(ModifierKeys.Control, System.Windows.Input.Key.J));
        map.Set(Key("file.undo"), null);
        Assert.Equal("新しいタブ（Ctrl+J）", KeyTip.Fill("新しいタブ（[tab.new]）", map));
        Assert.Equal("ごみ箱へ（Delete）。元に戻せます", KeyTip.Fill("ごみ箱へ（[file.delete]）。元に戻せます（[file.undo]）", map));

        var item = new System.Windows.Controls.MenuItem();
        KeyTip.SetId(item, "file.rename");
        Assert.Equal("F2", item.InputGestureText);
        return Task.CompletedTask;
    });

    /// <summary>変えられるキーを画面に直に書くと、割り当てを変えたときに違うキーが出る。KeyTip で書く。</summary>
    [Fact]
    public void ChangeableKeys_AreNotWrittenIntoTheScreens()
    {
        var changeable = KeyMap.All.Where(s => s.CanChange).Select(s => s.Keys).ToHashSet();
        var views = Path.Combine(RepositoryRoot(), "src", "MediaShelf.App", "Views");
        var ids = KeyMap.All.Select(s => s.Id).ToHashSet();
        foreach (var file in Directory.EnumerateFiles(views, "*.xaml"))
        {
            var text = File.ReadAllText(file);
            Assert.DoesNotContain(System.Text.RegularExpressions.Regex.Matches(text, "InputGestureText=\"([^\"]*)\"").Select(m => m.Groups[1].Value), changeable.Contains);
            foreach (System.Text.RegularExpressions.Match m in System.Text.RegularExpressions.Regex.Matches(text, "KeyTip\\.Id=\"([^\"]*)\"|\\[([a-z]+\\.[a-z-]+)\\]"))
                Assert.Contains(m.Groups[1].Success ? m.Groups[1].Value : m.Groups[2].Value, ids);
        }
    }

    private static string RepositoryRoot()
    {
        var folder = new DirectoryInfo(AppContext.BaseDirectory);
        while (!File.Exists(Path.Combine(folder.FullName, "MediaShelf.slnx")))
            folder = folder.Parent!;
        return folder.FullName;
    }

    [Fact]
    public async Task EmptyPalette_OffersHereTabsAndPins()
    {
        Directory.CreateDirectory(_temp.Combine("棚", "架空の巻"));
        Directory.CreateDirectory(_temp.Combine("ピン"));
        var shell = CreateShell(new Pins(new PinnedFolder(_temp.Combine("ピン"), "架空のピン")));
        await shell.RefreshPinnedAsync(force: true);
        shell.OpenPaletteCommand.Execute(null);
        Assert.Equal(["ホーム", "架空のピン"], Titles(shell));

        shell.MovePalette(1);
        shell.RunPalette(other: false);
        Assert.False(shell.IsPaletteOpen);
        Assert.Equal(2, shell.ScreenTabs.Count);
        Assert.True(shell.IsFolderMode);

        shell.OpenPaletteCommand.Execute(null);
        Assert.Equal("ピン", shell.PaletteRows[0].Title); // 今のフォルダー
        Assert.Equal("今のフォルダー", shell.PaletteRows[0].Hint);
        Assert.DoesNotContain("架空のピン", Titles(shell)); // 同じ場所は 1 回だけ
        Assert.Contains(shell.PaletteRows, r => r.Hint == "開いているタブ");

        shell.RunPalette(other: true); // Shift+Enter: 今のタブ
        Assert.Equal(2, shell.ScreenTabs.Count);
    }

    /// <summary>パスを打つと、その中のフォルダーを裏で読んで出す。Tab で続きを入れる。</summary>
    [Fact]
    public async Task TypedPath_ListsTheFoldersInside()
    {
        Directory.CreateDirectory(_temp.Combine("棚", "架空の巻"));
        Directory.CreateDirectory(_temp.Combine("棚", "別の架空"));
        Directory.CreateDirectory(_temp.Combine("棚", "ほか"));
        var shell = CreateShell();
        shell.ShowPalette(_temp.Combine("棚") + "\\", inPlace: false);
        await shell.PaletteLoading;
        Assert.Equal(["棚", "ほか", "架空の巻", "別の架空"], Titles(shell));

        shell.PaletteText = _temp.Combine("棚", "架空");
        await shell.PaletteLoading;
        Assert.Equal(["架空の巻", "別の架空"], Titles(shell)); // 頭が合うものが先
        shell.CompletePalette();
        await shell.PaletteLoading;
        Assert.Equal(_temp.Combine("棚", "架空の巻") + "\\", shell.PaletteText);
    }

    // ---- アドレスバーに打った場所 ----

    /// <summary>打ったフォルダーを今のタブで開く。「"」で囲んだもの・「/」・「..」も読む。なければ知らせて、今の場所のまま。</summary>
    [Fact]
    public void AddressBar_OpensTheTypedFolder() => UiThread.Run(async () =>
    {
        Directory.CreateDirectory(_temp.Combine("棚", "架空の巻"));
        var shell = CreateShell();
        Assert.Equal("", shell.AddressText); // フォルダー画面のほか

        Assert.True(await shell.OpenTypedPlaceAsync($"  \"{_temp.Combine("棚").Replace('\\', '/')}/\" "));
        Assert.Equal(_temp.Combine("棚"), shell.AddressText);
        Assert.Single(shell.ScreenTabs);

        Assert.True(await shell.OpenTypedPlaceAsync(_temp.Combine("棚", "架空の巻", "..", "架空の巻")));
        Assert.Equal(_temp.Combine("棚", "架空の巻"), shell.AddressText);

        Assert.False(await shell.OpenTypedPlaceAsync(_temp.Combine("ない架空")));
        Assert.Contains("見つかりません", shell.StatusText);
        Assert.False(await shell.OpenTypedPlaceAsync("架空"));
        Assert.Contains("ドライブから", shell.StatusText);
        Assert.False(await shell.OpenTypedPlaceAsync("C:架空")); // アプリの今の場所からの相対にしない
        Assert.False(await shell.OpenTypedPlaceAsync(_temp.Combine("棚"), () => true)); // 調べている間にやめた
        Assert.Equal(_temp.Combine("棚", "架空の巻"), shell.AddressText);
    });

    /// <summary>空いている所を押すと今の場所の文字になり、開くか Esc でパンくずに戻る。見つからなければ打ったものを残す。</summary>
    [Fact]
    public void AddressBar_TurnsIntoTextAndBack() => UiThread.Run(async () =>
    {
        Directory.CreateDirectory(_temp.Combine("棚", "架空の巻"));
        var shell = CreateShell();
        shell.OpenFolderPath(_temp.Combine("棚"), newTab: false);
        var view = new ShellView { DataContext = shell };
        UiThread.Layout(view, 1280, 800);
        var bar = (NavBar)view.FindName("Nav");
        var input = (System.Windows.Controls.TextBox)bar.FindName("AddressInput");
        var crumbs = (System.Windows.UIElement)bar.FindName("Crumbs");

        void Press() => ((System.Windows.UIElement)bar.FindName("AddressBar")).RaiseEvent(
            new MouseButtonEventArgs(Mouse.PrimaryDevice, 0, MouseButton.Left) { RoutedEvent = System.Windows.UIElement.MouseLeftButtonDownEvent });
        void AssertEditing(bool editing)
        {
            Assert.Equal(editing, bar.IsAddressEditing);
            Assert.Equal((editing, !editing), (input.Visibility == System.Windows.Visibility.Visible, crumbs.Visibility == System.Windows.Visibility.Visible));
        }

        AssertEditing(false);
        Press();
        AssertEditing(true);
        Assert.Equal((_temp.Combine("棚"), _temp.Combine("棚")), (input.Text, input.SelectedText));

        input.Text = _temp.Combine("ない架空");
        await bar.OpenAddressAsync();
        AssertEditing(true);
        Assert.Equal(_temp.Combine("ない架空"), input.Text);

        input.Text = _temp.Combine("棚", "架空の巻");
        await bar.OpenAddressAsync();
        AssertEditing(false);
        Assert.Equal(_temp.Combine("棚", "架空の巻"), shell.AddressText);

        Press();
        bar.EndAddress(); // Esc・ほかの所へ移った
        AssertEditing(false);

        Press();
        shell.OpenFolderPath(_temp.Combine("棚"), newTab: false); // ほかの操作で場所が変わった
        AssertEditing(false);
    });

    [Theory]
    [InlineData("C:", @"C:\")]
    [InlineData("c:/架空", @"c:\架空")]
    [InlineData(@"\\架空のサーバー\棚", @"\\架空のサーバー\棚")]
    [InlineData("架空", null)]
    [InlineData("a", null)]
    public void PathLikeText_IsRecognized(string text, string? path) => Assert.Equal(path, ShellViewModel.AsPath(text));

    /// <summary>言葉を打つと、画面・検索・操作が出る。「>」で始めると操作だけで、選ぶとその操作を頼む。</summary>
    [Fact]
    public void Words_FindPagesAndCommands()
    {
        var shell = CreateShell();
        shell.ShowPalette("作者", inPlace: false);
        Assert.Equal("作者別", shell.PaletteRows[0].Title);
        Assert.Contains("「作者」の作品を探す", Titles(shell));

        Shortcut? asked = null;
        shell.ShortcutRequested += s => asked = s;
        shell.PaletteText = ">サイドバー";
        Assert.Equal(["サイドバーを閉じる・開く"], Titles(shell));
        shell.RunPalette(other: false);
        Assert.Equal("view.sidebar", asked?.Id);
    }

    /// <summary>最近使ったフォルダーは、新しい順に重なりなく覚え、次に起動しても残る。</summary>
    [Fact]
    public void RecentFolders_AreRememberedNewestFirst() => UiThread.Run(async () =>
    {
        foreach (var name in new[] { "一", "二" })
            Directory.CreateDirectory(_temp.Combine(name));
        var shell = CreateShell();
        foreach (var name in new[] { "一", "二", "一" })
        {
            shell.OpenFolderPath(_temp.Combine(name), newTab: false);
            for (var i = 0; i < 100 && shell.Breadcrumbs.Count > 0 && new ViewSettingsStore(_temp.Combine("data", "settings.json")).Load()?.RecentFolders?.FirstOrDefault() != _temp.Combine(name); i++)
                await Task.Delay(20);
        }
        var again = CreateShell();
        again.OpenPaletteCommand.Execute(null);
        Assert.Equal(["ホーム", "一", "二"], Titles(again));
    });

    /// <summary>窓の中身: 矢印で選び、行の数だけ並ぶ。</summary>
    [Fact]
    public void PaletteView_MovesWithArrows() => UiThread.Run(() =>
    {
        var shell = CreateShell();
        shell.ShowPalette(">タブ", inPlace: false);
        var view = new PaletteView { DataContext = shell };
        UiThread.Layout(view, 680, 560);
        var list = (System.Windows.Controls.ListBox)view.FindName("Rows");
        Assert.Equal(shell.PaletteRows.Count, list.Items.Count);
        Assert.True(view.OnKey(System.Windows.Input.Key.Up, ModifierKeys.None)); // 先頭から上へは、いちばん下
        Assert.Equal(shell.PaletteRows.Count - 1, list.SelectedIndex);
        Assert.True(view.OnKey(System.Windows.Input.Key.Escape, ModifierKeys.None));
        Assert.False(shell.IsPaletteOpen);
        Assert.False(view.OnKey(System.Windows.Input.Key.A, ModifierKeys.None));
        return Task.CompletedTask;
    });

    private sealed class Pins(params PinnedFolder[] folders) : IPinnedFolders
    {
        public IReadOnlyList<PinnedFolder> Read() => folders;

        public bool Set(string path, bool pinned) => true;
    }
}
