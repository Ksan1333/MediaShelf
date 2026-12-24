using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using MediaShelf.App.Services;
using MediaShelf.App.ViewModels;
using MediaShelf.App.Views;
using MediaShelf.Core.Platform;
using MediaShelf.Data;
using MediaShelf.Platform;
using MediaShelf.Scanning;

namespace MediaShelf.Tests;

/// <summary>2026-12-16: Arke を参考にしたもの（中の絵がのぞくフォルダー・クイックルック・パスのコピー・プロパティ）。</summary>
[Collection(ViewCollection.Name)]
public sealed class FolderArtTests : IDisposable
{
    private readonly TempDirectory _temp = new();
    private readonly List<string> _copied = [];
    private readonly List<string> _properties = [];

    public void Dispose() => _temp.Dispose();

    private sealed class Clip(List<string> copied) : IClipboardService
    {
        public bool SetText(string text)
        {
            copied.Add(text);
            return true;
        }
    }

    private readonly PropertyDialogs _dialogs = new();

    private sealed class PropertyDialogs : IDialogService
    {
        public string? PickFolder(string title) => null;

        public string? PromptRename(string heading, string currentName, string? extension, Func<string, RenamePreview> preview) => null;

        public bool Confirm(string heading, string message, IReadOnlyList<string> details, string confirmText) => false;

        public List<FilePropertiesViewModel> Properties { get; } = [];

        public bool WantsWindows { get; set; }

        public bool ShowProperties(FilePropertiesViewModel properties)
        {
            Properties.Add(properties);
            return WantsWindows;
        }
    }

    private sealed class Opener(List<string> properties) : IFileOpener
    {
        public OpenResult Open(string fullPath) => OpenResult.Opened;

        public OpenResult Reveal(string fullPath) => OpenResult.Opened;

        public OpenResult ShowProperties(string fullPath)
        {
            properties.Add(fullPath);
            return OpenResult.Opened;
        }
    }

    private static void WritePng(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(BitmapSource.Create(4, 4, 96, 96, PixelFormats.Bgr32, null, new byte[64], 16)));
        using var file = File.Create(path);
        encoder.Save(file);
    }

    private LibraryService? _library;

    private ShellViewModel Shell()
    {
        var database = new CatalogDatabase(_temp.Combine("data", "library.db"));
        database.Migrate();
        var library = _library = new LibraryService(new CatalogStore(database), new FakeVolumeCatalog(), new DirectoryWalker(new ZipInspector()));
        return new ShellViewModel(library, new Opener(_properties), _dialogs, clipboard: new Clip(_copied));
    }

    private async Task<ShellViewModel> AtShelf()
    {
        for (var i = 0; i < 5; i++)
            WritePng(_temp.Combine("棚", "絵の束", $"{i}.png"));
        WritePng(_temp.Combine("棚", "奥", "中", "a.png"));
        Directory.CreateDirectory(_temp.Combine("棚", "空"));
        WritePng(_temp.Combine("棚", "単品.png"));
        WritePng(_temp.Combine("棚", "単品2.png"));
        var shell = Shell();
        shell.SelectedNav = shell.NavItems.First(n => n.IsFolderBrowser);
        shell.NavigateTo(FolderLocation.OnDisk(_temp.Combine("棚")));
        await shell.FolderLoading;
        return shell;
    }

    /// <summary>フォルダーの絵は 3 枚まで。直下に絵がなければ 1 つ奥を見る。カードが出る（Covers を読む）までは何も読まない。</summary>
    [Fact]
    public void Folder_PeeksUpToThreePictures() => UiThread.Run(async () =>
    {
        var shell = await AtShelf();
        var folders = shell.Items.OfType<FolderItem>().ToDictionary(f => f.Title);
        Assert.True(shell.FolderCoversLoading.IsCompleted);
        foreach (var folder in folders.Values)
            _ = folder.Covers;
        await shell.FolderCoversLoading;
        Assert.Equal((3, 1, 0), (folders["絵の束"].Covers!.Count, folders["奥"].Covers!.Count, folders["空"].Covers!.Count));
    });

    /// <summary>鍵をかけたコレクションのファイルの絵は、フォルダーのカードにも出さない。</summary>
    [Fact]
    public void Folder_LeavesOutLockedPictures() => UiThread.Run(async () =>
    {
        var shell = await AtShelf();
        var id = _library!.CreateCollection("架空の書類");
        Assert.Equal(1, _library.AddFilesToCollection(id, [_temp.Combine("棚", "奥", "中", "a.png")]));
        _library.LockCollection(id, "1234");
        var folder = shell.Items.OfType<FolderItem>().First(f => f.Title == "奥");
        _ = folder.Covers;
        await shell.FolderCoversLoading;
        Assert.Empty(folder.Covers!);
    });

    /// <summary>絵が届いた分だけ見せ、届いていなければただのフォルダー。</summary>
    [Fact]
    public void Art_ShowsOnlyArrivedPictures() => UiThread.Run(async () =>
    {
        var shell = await AtShelf();
        var folder = shell.Items.OfType<FolderItem>().First(f => f.Title == "絵の束");
        _ = folder.Covers;
        await shell.FolderCoversLoading;
        var art = new FolderArt { Covers = folder.Covers };
        UiThread.Layout(art, 160, 120);
        Assert.All(art.TileParts, t => Assert.Equal(Visibility.Collapsed, t.Visibility));
        folder.Covers![0].SetThumbnail(BitmapSource.Create(4, 4, 96, 96, PixelFormats.Bgr32, null, new byte[64], 16));
        art.Covers = [.. folder.Covers];
        UiThread.Layout(art, 160, 120);
        Assert.Single(art.TileParts, t => t.Visibility == Visibility.Visible);
        var body = FolderArt.BodyIn(new Size(160, 120));
        Assert.True(body is { X: >= 0, Y: >= 0 } && body.Right <= 160 && body.Bottom <= 120);
    });

    /// <summary>Space で大きく見て、選ぶ項目を替えると中身も替わり、フォルダーを選ぶか Space で閉じる。開いたことにはしない。</summary>
    [Fact]
    public void QuickLook_FollowsTheSelection() => UiThread.Run(async () =>
    {
        var shell = await AtShelf();
        var files = shell.Items.OfType<WorkRow>().ToList();
        Assert.False(shell.ToggleQuickLook()); // 何も選んでいない
        shell.SelectedItem = files[0];
        Assert.True(shell.ToggleQuickLook());
        await Until(() => shell.HoverPreview?.Work.Id == files[0].Work.Id);
        shell.SelectedItem = files[1];
        await Until(() => shell.HoverPreview?.Work.Id == files[1].Work.Id);
        Assert.True(shell.IsQuickLook && shell.HoverPreview!.IsPages);
        Assert.Null(shell.Viewer);
        shell.SelectedItem = shell.Items.OfType<FolderItem>().First();
        Assert.Equal((false, null), (shell.IsQuickLook, shell.HoverPreview));
        shell.SelectedItem = files[0];
        shell.ToggleQuickLook();
        shell.ToggleQuickLook();
        Assert.False(shell.IsQuickLook);

        static async Task Until(Func<bool> done)
        {
            for (var i = 0; i < 200 && !done(); i++)
                await Task.Delay(20);
            Assert.True(done());
        }
    });

    /// <summary>2026-12-17 ユーザー希望「アプリのフォルダー画面で開くように」: 入っているフォルダーをタブで開いて選ぶ。同じフォルダーのタブがあれば増やさない。</summary>
    [Fact]
    public void ShowPlace_OpensTheFolderTab_AndSelects() => UiThread.Run(async () =>
    {
        var shell = await AtShelf();
        shell.SelectedNav = shell.NavItems.First(n => n.IsHome);
        async Task<string?> Selected(string path)
        {
            shell.ShowPlaceOf(path);
            await shell.ShellOpening;
            return shell.SelectedItem?.Title;
        }

        Assert.Equal("単品2", Path.GetFileNameWithoutExtension(await Selected(_temp.Combine("棚", "単品2.png"))));
        Assert.Equal((2, _temp.Combine("棚")), (shell.ScreenTabs.Count, shell.ActiveTab.Location.Path));
        Assert.Equal("空", await Selected(_temp.Combine("棚", "空"))); // フォルダーは、親の中で選ぶ
        shell.SearchText = "単品";
        WritePng(_temp.Combine("棚", "あとから.png"));
        Assert.Equal("あとから", Path.GetFileNameWithoutExtension(await Selected(_temp.Combine("棚", "あとから.png")))); // 検索で隠れていても・あとから増えても
        Assert.Equal(2, shell.ScreenTabs.Count);

        shell.ShowFolder(_temp.Combine("棚", "奥"));
        await shell.ShellOpening;
        Assert.Equal((3, _temp.Combine("棚", "奥")), (shell.ScreenTabs.Count, shell.ActiveTab.Location.Path));
        shell.ShowPlaceOf(_temp.Combine("棚", "ない.png"));
        await shell.ShellOpening;
        Assert.Equal((3, "「ない.png」が見つかりません"), (shell.ScreenTabs.Count, shell.StatusText));
    });

    [Fact]
    public void PathAndProperties_UseTheSelection_OrTheOpenFolder() => UiThread.Run(async () =>
    {
        var shell = await AtShelf();
        shell.CopySelectedPathsCommand.Execute(null);
        Assert.Equal(_temp.Combine("棚"), _copied[^1]);
        shell.SelectedItem = shell.Items.OfType<FolderItem>().First(f => f.Title == "空");
        shell.CopySelectedPathsCommand.Execute(null);
        Assert.Equal(_temp.Combine("棚", "空"), _copied[^1]);
        await shell.ShowSelectedPropertiesCommand.ExecuteAsync(null); // アプリの中に出す（2026-12-17）。Windows の画面は、押したときだけ
        Assert.Equal(_temp.Combine("棚", "空"), _dialogs.Properties.Single().Path);
        Assert.Empty(_properties);
        _dialogs.WantsWindows = true;
        await shell.ShowSelectedPropertiesCommand.ExecuteAsync(null);
        Assert.Equal([_temp.Combine("棚", "空")], _properties);
        shell.SelectAllCommand.Execute(null);
        shell.CopySelectedPathsCommand.Execute(null);
        Assert.Contains(_temp.Combine("棚", "単品.png"), _copied[^1].Split(Environment.NewLine));
        await shell.ShowSelectedPropertiesCommand.ExecuteAsync(null);
        Assert.Equal(2, _dialogs.Properties.Count); // 2 つ以上なら開かない
    });

    [Fact]
    public void Keys_AreInTheList()
    {
        Assert.Equal(new KeyChord(ModifierKeys.Alt, Key.Enter), KeyMap.All.Single(s => s.Id == "file.properties").Default);
        Assert.Equal(new KeyChord(ModifierKeys.Control | ModifierKeys.Shift, Key.C), KeyMap.All.Single(s => s.Id == "file.copy-path").Default);
    }
}
