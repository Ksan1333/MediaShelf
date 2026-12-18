using System.IO;
using MediaShelf.App.Services;
using MediaShelf.App.ViewModels;
using MediaShelf.Data;
using MediaShelf.Platform;
using MediaShelf.Scanning;
using Microsoft.Win32;

namespace MediaShelf.Tests;

/// <summary>2026-12-16 ユーザー希望「エクスプローラー化したい」: フォルダーと Win+E の登録。本物の HKCU\Software には書かず、テスト用の場所に書いて消す。</summary>
[Collection(ViewCollection.Name)]
public sealed class FolderHandlerTests : IDisposable
{
    private const string Exe = @"C:\Apps\MediaShelf\MediaShelf.exe";
    private const string OpenKey = @"Classes\Folder\shell\open\command";
    private const string ExploreKey = @"Classes\Folder\shell\explore\command";
    private const string WinEKey = @"Classes\CLSID\{52205fd8-5dfb-447d-801a-d0b52f2e83e1}\shell\opennewwindow\command";

    private readonly string _keyPath = @"Software\MediaShelfTests\" + Guid.NewGuid().ToString("N");
    private readonly TempDirectory _temp = new();

    private RegistryKey Root() => Registry.CurrentUser.CreateSubKey(_keyPath);

    public void Dispose()
    {
        Registry.CurrentUser.DeleteSubKeyTree(_keyPath, throwOnMissingSubKey: false);
        using (var parent = Registry.CurrentUser.OpenSubKey(@"Software\MediaShelfTests"))
        {
            if (parent is { SubKeyCount: 0 })
            {
                parent.Dispose();
                Registry.CurrentUser.DeleteSubKey(@"Software\MediaShelfTests", throwOnMissingSubKey: false);
            }
        }
        _temp.Dispose();
    }

    private static (string? Command, string? Delegate) Read(RegistryKey root, string key)
    {
        using var command = root.OpenSubKey(key);
        return (command?.GetValue("") as string, command?.GetValue("DelegateExecute") as string);
    }

    /// <summary>何もなかったところに入れて外すと、キーごとなくなる。</summary>
    [Fact]
    public void OnAndOff_LeaveNothingBehind()
    {
        using var root = Root();
        FolderHandler.SetFolders(root, Exe, on: true);
        FolderHandler.SetWinE(root, Exe, on: true);
        Assert.Equal(("\"C:\\Apps\\MediaShelf\\MediaShelf.exe\" --open-folder \"%1\"", ""), Read(root, OpenKey));
        Assert.Equal(Read(root, OpenKey), Read(root, ExploreKey));
        Assert.Equal(("\"C:\\Apps\\MediaShelf\\MediaShelf.exe\" --home", ""), Read(root, WinEKey));
        Assert.True(FolderHandler.OpensFolders(root) && FolderHandler.OpensWinE(root));

        FolderHandler.SetFolders(root, Exe, on: false);
        Assert.True(FolderHandler.OpensWinE(root)); // 片方だけ外せる
        FolderHandler.SetWinE(root, Exe, on: false);
        Assert.False(FolderHandler.OpensFolders(root) || FolderHandler.OpensWinE(root));
        Assert.Null(root.OpenSubKey(@"Classes\Folder"));
        Assert.Null(root.OpenSubKey("MediaShelf"));
    }

    /// <summary>ほかのアプリの登録があれば控えておき、外すとそのとおりに戻す。2 回入れても控えは最初のまま。</summary>
    [Fact]
    public void Off_RestoresTheOtherAppExactly()
    {
        using var root = Root();
        const string other = "\"C:\\架空\\OtherFiler.exe\" \"%1\"";
        using (var key = root.CreateSubKey(OpenKey))
        {
            key.SetValue("", other);
            key.SetValue("DelegateExecute", "{00000000-0000-0000-0000-000000000001}");
            key.SetValue("ほかの値", 1);
        }
        using (var key = root.CreateSubKey(ExploreKey))
            key.SetValue("", @"%SystemRoot%\explorer.exe", RegistryValueKind.ExpandString);
        Assert.Equal("OtherFiler", FolderHandler.OtherFolderApp(root));

        FolderHandler.SetFolders(root, Exe, on: true);
        FolderHandler.SetFolders(root, @"D:\別\MediaShelf.exe", on: true);
        Assert.Null(FolderHandler.OtherFolderApp(root));
        FolderHandler.SetFolders(root, Exe, on: false);

        Assert.Equal((other, "{00000000-0000-0000-0000-000000000001}"), Read(root, OpenKey));
        using var explore = root.OpenSubKey(ExploreKey)!;
        Assert.Equal(@"%SystemRoot%\explorer.exe", explore.GetValue("", null, RegistryValueOptions.DoNotExpandEnvironmentNames));
        Assert.Equal(RegistryValueKind.ExpandString, explore.GetValueKind(""));
        Assert.Null(explore.GetValue("DelegateExecute"));
    }

    /// <summary>入れたあとにほかのアプリが登録し直していたら、外すときに触らない。</summary>
    [Fact]
    public void Off_LeavesALaterRegistrationAlone()
    {
        using var root = Root();
        FolderHandler.SetWinE(root, Exe, on: true);
        using (var key = root.CreateSubKey(WinEKey))
            key.SetValue("", "\"C:\\架空\\OtherFiler.exe\" --home");
        FolderHandler.SetWinE(root, Exe, on: false);
        Assert.Equal("OtherFiler", FolderHandler.OtherWinEApp(root));
    }

    [Theory]
    [InlineData(@"C:\架空のフォルダー", @"C:\架空のフォルダー", false)]
    [InlineData("C:\"", @"C:\", false)] // "C:\" の閉じの引用符まで読まれたもの
    [InlineData(@"\\架空のサーバー\棚", @"\\架空のサーバー\棚", false)]
    [InlineData("::{20D04FE0-3AEA-1069-A2D8-08002B30309D}", "", false)] // PC
    [InlineData("::{645FF040-5081-101B-9F08-00AA002F954E}", "::{645FF040-5081-101B-9F08-00AA002F954E}", true)] // ごみ箱
    public void FolderArgument_ReadsWhatWindowsPasses(string raw, string folder, bool forExplorer)
    {
        var message = FolderArgument.MessageFrom(["MediaShelf.exe", "--open-folder", raw])!;
        Assert.Equal(folder, FolderArgument.FolderOf(message));
        Assert.Equal(forExplorer, FolderArgument.IsForExplorer(message));
    }

    [Fact]
    public void HomeArgument_AndOthers()
    {
        Assert.Equal(FolderArgument.HomeMessage, FolderArgument.MessageFrom(["MediaShelf.exe", "--home"]));
        Assert.Equal(FolderArgument.HomeMessage, FolderArgument.MessageFrom(["MediaShelf.exe", "--open-folder", "::{f874310e-b6b7-47dc-bc84-b9e6b38f5903}"]));
        Assert.Null(FolderArgument.MessageFrom(["MediaShelf.exe", "--open-file", @"C:\a.png"]));
        Assert.Null(FolderArgument.MessageFrom(["MediaShelf.exe"]));
    }

    /// <summary>エクスプローラーに渡したものがすぐ戻ってきたら、渡し直さない。</summary>
    [Fact]
    public void Handoff_DoesNotLoop()
    {
        var started = new List<string>();
        var note = _temp.Combine("note.txt");
        var now = new DateTime(2026, 12, 16, 3, 0, 0, DateTimeKind.Utc);
        bool Hand(string place, double seconds) => FolderArgument.HandToExplorer(FolderArgument.MessageFor(place), note, now.AddSeconds(seconds), started.Add);
        Assert.True(Hand("::{645FF040-5081-101B-9F08-00AA002F954E}", 0));
        Assert.False(Hand("::{645FF040-5081-101B-9F08-00AA002F954E}", 1));
        Assert.True(Hand("::{26EE0668-A00A-44D7-9371-BEB064C98683}", 1));
        Assert.True(Hand("::{26EE0668-A00A-44D7-9371-BEB064C98683}", 10));
        Assert.Equal("shell:::{645FF040-5081-101B-9F08-00AA002F954E}", started[0]);
        Assert.Equal(3, started.Count);
    }

    /// <summary>Win を押したままの E だけを受け取る。押したままの繰り返しでは開かず、離したほうも Windows に渡さない。</summary>
    [Fact]
    public void WinE_TakesOnlyWinPlusE()
    {
        var keys = new WinEKeys();
        Assert.False(keys.Take(WinEKeys.E, down: true, win: false, other: false, out _));
        Assert.False(keys.Take(WinEKeys.E, down: false, win: false, other: false, out _));
        Assert.False(keys.Take(0x44, down: true, win: true, other: false, out _)); // Win+D
        Assert.False(keys.Take(WinEKeys.E, down: true, win: true, other: true, out _)); // Win+Shift+E
        Assert.True(keys.Take(WinEKeys.E, down: true, win: true, other: false, out var open) && open);
        Assert.True(keys.Take(WinEKeys.E, down: true, win: true, other: false, out open) && !open);
        Assert.True(keys.Take(WinEKeys.E, down: false, win: false, other: false, out open) && !open);
        Assert.False(keys.Take(WinEKeys.E, down: true, win: false, other: false, out _)); // もうふつうの E
    }

    // ---- 画面 ----

    private ShellViewModel Shell()
    {
        var database = new CatalogDatabase(_temp.Combine("data", "library.db"));
        database.Migrate();
        var library = new LibraryService(new CatalogStore(database), new FakeVolumeCatalog(), new DirectoryWalker(new ZipInspector()));
        return new ShellViewModel(library, new ShellFileOpener(_ => null), new WpfDialogService()) { AssociationRoot = Root, AssociationExe = Exe };
    }

    [Fact]
    public void Settings_TurnItOnAndOff_AndNameTheOtherApp()
    {
        var shell = Shell();
        var changed = 0;
        shell.WinEChanged += () => changed++;
        Assert.Equal((false, false, ""), (shell.OpensFolders, shell.OpensWinE, shell.FolderHandlerText));
        using (var root = Root())
        using (var key = root.CreateSubKey(OpenKey))
            key.SetValue("", "\"C:\\架空\\OtherFiler.exe\" \"%1\"");
        Assert.StartsWith("今は「OtherFiler」が、フォルダーを受け持っています", shell.FolderHandlerText, StringComparison.Ordinal);
        (shell.OpensFolders, shell.OpensWinE) = (true, true);
        Assert.Equal((true, true, "", 1), (shell.OpensFolders, shell.OpensWinE, shell.FolderHandlerText, changed));
        (shell.OpensFolders, shell.OpensWinE) = (false, false);
        Assert.Equal((false, false, 2), (shell.OpensFolders, shell.OpensWinE, changed));
        Assert.Contains("OtherFiler", shell.FolderHandlerText);
    }

    /// <summary>渡されたフォルダーはフォルダーの画面で開く。同じフォルダーを何度開いても、タブは増えない。Win+E はホームのタブへ。</summary>
    [Fact]
    public void FoldersFromWindows_OpenInTabs_WithoutDuplicates()
    {
        foreach (var name in new[] { "一", "二" })
            Directory.CreateDirectory(_temp.Combine(name));
        string Message(string name) => FolderArgument.MessageFor(_temp.Combine(name));
        var shell = Shell();
        shell.ShowHome();
        Assert.True(shell.OpenFromWindows(Message("一"), inPlace: true));
        Assert.Single(shell.ScreenTabs);
        Assert.True(shell.IsFolderMode);
        shell.OpenFromWindows(Message("二"), inPlace: false);
        shell.OpenFromWindows(Message("二"), inPlace: false);
        Assert.Equal(2, shell.ScreenTabs.Count);
        shell.OpenFromWindows(Message("一"), inPlace: false);
        Assert.Equal(2, shell.ScreenTabs.Count);
        Assert.Same(shell.ScreenTabs[0], shell.ActiveTab);

        shell.OpenFromWindows(FolderArgument.HomeMessage, inPlace: false);
        Assert.True(shell.IsHomePage);
        Assert.Equal(3, shell.ScreenTabs.Count);
        shell.OpenFromWindows(Message("一"), inPlace: false);
        shell.OpenFromWindows(FolderArgument.HomeMessage, inPlace: false);
        Assert.Equal((true, 3), (shell.IsHomePage, shell.ScreenTabs.Count));
        Assert.False(shell.OpenFromWindows(@"C:\架空.png", inPlace: false));
    }

    private const string AddKey = @"Classes\Directory\shell\MediaShelf.AddFolder";
    private const string AddBackgroundKey = @"Classes\Directory\Background\shell\MediaShelf.AddFolder";

    /// <summary>2026-12-18 ユーザー希望「メディアをフォルダ右クリックで登録したりできるだろうか？」: フォルダーの上と、フォルダーの中の何もないところに出す。</summary>
    [Fact]
    public void AddMenu_OnAndOff_AndRemembersBeingTurnedOff()
    {
        using var root = Root();
        Assert.True(FolderHandler.EnsureAddMenu(root, Exe)); // 初めは入れる
        Assert.True(FolderHandler.HasAddMenu(root));
        using (var verb = root.OpenSubKey(AddKey))
            Assert.Equal(("MediaShelf に追加", "\"C:\\Apps\\MediaShelf\\MediaShelf.exe\",0"), (verb!.GetValue("") as string, verb.GetValue("Icon") as string));
        Assert.Equal("\"C:\\Apps\\MediaShelf\\MediaShelf.exe\" --add-folder \"%1\"", Read(root, AddKey + @"\command").Command);
        Assert.Equal("\"C:\\Apps\\MediaShelf\\MediaShelf.exe\" --add-folder \"%V\"", Read(root, AddBackgroundKey + @"\command").Command);
        Assert.False(FolderHandler.EnsureAddMenu(root, Exe)); // 入っていれば書かない
        Assert.True(FolderHandler.EnsureAddMenu(root, @"D:\新しい場所\MediaShelf.exe")); // exe が動いたら書き直す
        Assert.Contains(@"D:\新しい場所", Read(root, AddKey + @"\command").Command);

        FolderHandler.SetAddMenu(root, Exe, on: false);
        Assert.False(FolderHandler.HasAddMenu(root));
        Assert.Null(root.OpenSubKey(@"Classes\Directory")); // 空のキーを残さない
        Assert.False(FolderHandler.EnsureAddMenu(root, Exe)); // 外したら、起動時に入れ直さない
        Assert.False(FolderHandler.HasAddMenu(root));

        FolderHandler.SetAddMenu(root, Exe, on: true); // スイッチで入れ直せば、外したことを忘れる
        FolderHandler.SetAddMenu(root, "", on: false); // アンインストール: 外すが覚えない
        Assert.Null(root.OpenSubKey("MediaShelf"));
        Assert.True(FolderHandler.EnsureAddMenu(root, Exe));
    }

    [Theory]
    [InlineData(@"C:\架空\絵", @"C:\架空\絵")]
    [InlineData("D:\"", @"D:\")] // "D:\" は D:" と渡ってくる
    public void AddArgument_IsReadAsAFolderToAdd(string raw, string folder)
    {
        var message = FolderArgument.MessageFrom(["MediaShelf.exe", "--add-folder", raw])!;
        Assert.Equal(folder, FolderArgument.AddedFolderOf(message));
        Assert.Null(FolderArgument.FolderOf(message)); // 開くのではない
        Assert.False(FolderArgument.IsForExplorer(message));
        Assert.Null(FolderArgument.AddedFolderOf(FolderArgument.MessageFor(@"C:\架空")));
        Assert.Null(FolderArgument.AddedFolderOf(FolderArgument.HomeMessage));
    }

    [Fact]
    public void Settings_AddMenuSwitch()
    {
        var shell = Shell();
        shell.EnsureAddFolderMenu();
        Assert.True(shell.AddsFolderMenu);
        shell.AddsFolderMenu = false;
        Assert.False(shell.AddsFolderMenu);
        shell.EnsureAddFolderMenu(); // 外したら、次の起動でも入れない
        Assert.False(shell.AddsFolderMenu);
        shell.AddsFolderMenu = true;
        Assert.True(shell.AddsFolderMenu);
    }
}
