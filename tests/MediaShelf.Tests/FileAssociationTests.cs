using System.IO;
using MediaShelf.App.Services;
using MediaShelf.App.ViewModels;
using MediaShelf.Core.Platform;
using MediaShelf.Data;
using MediaShelf.Scanning;
using Microsoft.Win32;

namespace MediaShelf.Tests;

/// <summary>
/// v1.13.0: エクスプローラーで画像を開いたら MediaShelf で開けるようにする登録（2026-11-11 ユーザー希望）。
/// 本物の HKCU\Software には書かず、HKCU\Software\MediaShelfTests\{乱数} の下に書いて、終わったら消す。
/// </summary>
public sealed class FileAssociationTests : IDisposable
{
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

    [Fact]
    public void Register_WritesTheOpenCommand_AndUnregister_RemovesOnlyOurs()
    {
        const string exe = @"C:\Apps\MediaShelf\MediaShelf.exe";
        using (var root = Root())
        {
            // ほかのアプリの「プログラムから開く」の候補は残す
            using (var other = root.CreateSubKey(@"Classes\.png\OpenWithProgids"))
                other.SetValue("OtherApp.Image", Array.Empty<byte>(), RegistryValueKind.None);

            FileAssociation.Register(root, exe);
            Assert.True(FileAssociation.IsRegistered(root, exe));
            Assert.False(FileAssociation.IsRegistered(root, @"D:\別の場所\MediaShelf.exe"));

            using (var command = root.OpenSubKey(@"Classes\MediaShelf.Image\shell\open\command"))
                Assert.Equal("\"C:\\Apps\\MediaShelf\\MediaShelf.exe\" --open-file \"%1\"", command!.GetValue(""));
            using (var with = root.OpenSubKey(@"Classes\.jpg\OpenWithProgids"))
                Assert.Contains("MediaShelf.Image", with!.GetValueNames());
            using (var app = root.OpenSubKey(@"Classes\Applications\MediaShelf.exe\SupportedTypes"))
                Assert.Contains(".webp", app!.GetValueNames());
            using (var capabilities = root.OpenSubKey(@"MediaShelf\Capabilities\FileAssociations"))
                Assert.Equal("MediaShelf.Image", capabilities!.GetValue(".png"));
            using (var registered = root.OpenSubKey("RegisteredApplications"))
                Assert.Equal(@"Software\MediaShelf\Capabilities", registered!.GetValue("MediaShelf"));
            // ドキュメント（ZIP・PDF）と動画も
            using (var capabilities = root.OpenSubKey(@"MediaShelf\Capabilities\FileAssociations"))
            {
                Assert.Equal("MediaShelf.Document", capabilities!.GetValue(".pdf"));
                Assert.Equal("MediaShelf.Document", capabilities.GetValue(".zip"));
                Assert.Equal("MediaShelf.Video", capabilities.GetValue(".mp4"));
            }
            using (var command = root.OpenSubKey(@"Classes\MediaShelf.Video\shell\open\command"))
                Assert.Equal("\"C:\\Apps\\MediaShelf\\MediaShelf.exe\" --open-file \"%1\"", command!.GetValue(""));
            using (var with = root.OpenSubKey(@"Classes\.mkv\OpenWithProgids"))
                Assert.Contains("MediaShelf.Video", with!.GetValueNames());
            // RAR・7z（CBR・CB7）もドキュメント（2026-11-28。ADR 0009）
            using (var capabilities = root.OpenSubKey(@"MediaShelf\Capabilities\FileAssociations"))
            {
                Assert.Equal("MediaShelf.Document", capabilities!.GetValue(".rar"));
                Assert.Equal("MediaShelf.Document", capabilities.GetValue(".cbr"));
                Assert.Equal("MediaShelf.Document", capabilities.GetValue(".7z"));
                Assert.Equal("MediaShelf.Document", capabilities.GetValue(".cb7"));
            }
            using (var with = root.OpenSubKey(@"Classes\.rar\OpenWithProgids"))
                Assert.Contains("MediaShelf.Document", with!.GetValueNames());

            // 画像だけを登録した前の版の登録は「登録していない」（押し直してもらう）
            root.DeleteSubKeyTree(@"Classes\MediaShelf.Video");
            Assert.False(FileAssociation.IsRegistered(root, exe));
            FileAssociation.Register(root, exe);

            FileAssociation.Unregister(root);
            Assert.Null(root.OpenSubKey(@"Classes\MediaShelf.Document"));
            Assert.Null(root.OpenSubKey(@"Classes\MediaShelf.Video"));
            using (var with = root.OpenSubKey(@"Classes\.pdf\OpenWithProgids"))
                Assert.Empty(with!.GetValueNames());
            Assert.False(FileAssociation.IsRegistered(root, exe));
            Assert.Null(root.OpenSubKey(@"Classes\MediaShelf.Image"));
            Assert.Null(root.OpenSubKey(@"Classes\Applications\MediaShelf.exe"));
            Assert.Null(root.OpenSubKey("MediaShelf"));
            using (var registered = root.OpenSubKey("RegisteredApplications"))
                Assert.Null(registered!.GetValue("MediaShelf"));
            using (var with = root.OpenSubKey(@"Classes\.png\OpenWithProgids"))
                Assert.Equal(["OtherApp.Image"], with!.GetValueNames());
        }
    }

    [Fact]
    public void LauncherPath_UsesTheStubOfAnInstalledApp()
    {
        var installed = _temp.Combine("MediaShelf");
        Directory.CreateDirectory(Path.Combine(installed, "current"));
        File.WriteAllText(Path.Combine(installed, "MediaShelf.exe"), "");
        File.WriteAllText(Path.Combine(installed, "current", "MediaShelf.exe"), "");

        // KsanHub（Velopack）で入れたもの: 更新で入れ替わる current\ ではなく、上の起動用の exe
        Assert.Equal(Path.Combine(installed, "MediaShelf.exe"), FileAssociation.LauncherPath(Path.Combine(installed, "current", "MediaShelf.exe")));
        // 手元の exe はそのまま
        var built = _temp.Combine("MediaShelf.exe");
        Assert.Equal(built, FileAssociation.LauncherPath(built));
    }

    [Fact]
    public void PreferredExe_UsesTheInstalledAppEvenWhenStartedFromABuiltExe()
    {
        var built = _temp.Combine("Claude", "MediaShelf.exe");
        var installed = _temp.Combine("LocalAppData", "MediaShelf");

        // 入れていなければ、起動した exe
        Assert.Equal(built, FileAssociation.PreferredExe(built, installed));

        Directory.CreateDirectory(Path.Combine(installed, "current"));
        File.WriteAllText(Path.Combine(installed, "MediaShelf.exe"), "");
        File.WriteAllText(Path.Combine(installed, "current", "MediaShelf.exe"), "");
        // 手元の exe は消すことがあるので、入れてあればそちらの起動用の exe
        Assert.Equal(Path.Combine(installed, "MediaShelf.exe"), FileAssociation.PreferredExe(built, installed));
    }

    [Fact]
    public void Settings_RegisterOpensTheDefaultAppsPage_AndUnregisterRemoves()
    {
        var volumes = new FakeVolumeCatalog();
        var database = new CatalogDatabase(_temp.Combine("data", "library.db"));
        database.Migrate();
        var library = new LibraryService(new CatalogStore(database), volumes, new DirectoryWalker(new ZipInspector()));
        var opened = new List<string>();
        var shell = new ShellViewModel(library, new NullOpener(), new NullDialogs(), settings: new ViewSettingsStore(_temp.Combine("data", "settings.json")))
        {
            AssociationRoot = Root,
            AssociationExe = @"C:\Apps\MediaShelf\MediaShelf.exe",
            OpenUri = opened.Add,
        };
        Assert.False(shell.IsImageOpenerRegistered);
        Assert.StartsWith("まだ登録していません", shell.ImageOpenerText, StringComparison.Ordinal);

        shell.RegisterImageOpenerCommand.Execute(null);
        Assert.True(shell.IsImageOpenerRegistered);
        Assert.StartsWith("登録済みです", shell.ImageOpenerText, StringComparison.Ordinal);
        Assert.Equal(["ms-settings:defaultapps?registeredAppUser=MediaShelf"], opened);

        shell.UnregisterImageOpenerCommand.Execute(null);
        Assert.False(shell.IsImageOpenerRegistered);
        Assert.Equal("エクスプローラーから開く登録を外しました", shell.StatusText);
    }

    [Fact]
    public void RegistrationFromBeforeRarAnd7z_AsksToRegisterAgain_AndCanBeRemoved()
    {
        const string exe = @"C:\Apps\MediaShelf\MediaShelf.exe";
        var volumes = new FakeVolumeCatalog();
        var database = new CatalogDatabase(_temp.Combine("data", "library.db"));
        database.Migrate();
        var library = new LibraryService(new CatalogStore(database), volumes, new DirectoryWalker(new ZipInspector()));
        var shell = new ShellViewModel(library, new NullOpener(), new NullDialogs(), settings: new ViewSettingsStore(_temp.Combine("data", "settings.json")))
        {
            AssociationRoot = Root,
            AssociationExe = exe,
            OpenUri = _ => { },
        };
        using (var root = Root())
        {
            Assert.False(FileAssociation.IsOutdated(root, exe)); // 登録していない
            FileAssociation.Register(root, exe);
            Assert.False(FileAssociation.IsOutdated(root, exe));

            // 2026-11-28 より前の版の登録: ドキュメントは .zip・.cbz・.pdf だけ
            foreach (var extension in new[] { ".rar", ".cbr", ".7z", ".cb7" })
            {
                using var with = root.OpenSubKey($@"Classes\{extension}\OpenWithProgids", writable: true);
                with!.DeleteValue("MediaShelf.Document");
            }
            Assert.False(FileAssociation.IsRegistered(root, exe));
            Assert.True(FileAssociation.IsOutdated(root, exe));
            Assert.False(FileAssociation.IsOutdated(root, @"D:\別の場所\MediaShelf.exe"));
        }
        Assert.False(shell.IsImageOpenerRegistered);
        Assert.True(shell.HasImageOpenerRegistration); // 「登録を外す」は出す
        Assert.StartsWith("前の版で登録したままです。もう一度「MediaShelf で開けるようにする…」を押すと、RAR・7z", shell.ImageOpenerText, StringComparison.Ordinal);

        shell.RegisterImageOpenerCommand.Execute(null);
        Assert.True(shell.IsImageOpenerRegistered);
        Assert.False(shell.IsImageOpenerOutdated);
        using (var root = Root())
        using (var with = root.OpenSubKey(@"Classes\.cb7\OpenWithProgids"))
            Assert.Contains("MediaShelf.Document", with!.GetValueNames());

        shell.UnregisterImageOpenerCommand.Execute(null);
        Assert.False(shell.HasImageOpenerRegistration);
        Assert.StartsWith("まだ登録していません", shell.ImageOpenerText, StringComparison.Ordinal);
    }

    private sealed class NullOpener : IFileOpener
    {
        public OpenResult Open(string fullPath) => OpenResult.Opened;

        public OpenResult Reveal(string fullPath) => OpenResult.Opened;
    }

    private sealed class NullDialogs : IDialogService
    {
        public string? PickFolder(string title) => null;

        public string? PromptRename(string heading, string currentName, string? extension, Func<string, RenamePreview> preview) => null;

        public bool Confirm(string heading, string message, IReadOnlyList<string> details, string confirmText) => false;
    }
}
