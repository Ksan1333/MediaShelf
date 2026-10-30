using System.IO;
using MediaShelf.App.Services;
using MediaShelf.App.ViewModels;
using MediaShelf.Core.Catalog;
using MediaShelf.Core.Platform;
using MediaShelf.Data;
using MediaShelf.Scanning;

namespace MediaShelf.Tests;

/// <summary>
/// v0.46.0: 形式の画面（2026-10-30 ユーザー希望: ファンサイトから落としたものだけを見る画面をサイドバーに。自分の形式も設定から足せるように一般化）と、
/// ガイドの「初期設定の手伝い」が押しても何も起きなかった不具合。ファイル名はすべて架空。
/// </summary>
public sealed class FormatPageTests : IDisposable
{
    private readonly TempDirectory _temp = new();
    private readonly FakeVolumeCatalog _volumes = new();
    private readonly LibraryService _library;

    public FormatPageTests()
    {
        var database = new CatalogDatabase(_temp.Combine("data", "library.db"));
        database.Migrate();
        _library = new LibraryService(new CatalogStore(database), _volumes, new DirectoryWalker(new ZipInspector()));
    }

    public void Dispose() => _temp.Dispose();

    private ShellViewModel Shell() =>
        new(_library, new NullOpener(), new NullDialogs(), settings: new ViewSettingsStore(_temp.Combine("data", "settings.json")));

    private static IReadOnlyList<string> Labels(ShellViewModel shell) => shell.NavItems.Select(n => n.Label).ToList();

    [Fact]
    public void FormatPage_ShowsOnlyWorksOfThatFormat_AndIsSavedInTheSettings()
    {
        var rootPath = _temp.Combine("E", "Library");
        _volumes.Set("vol-e", _temp.Combine("E"));
        Write(rootPath, @"5_fan\架空作者A\2024-08-11_架空の投稿_0.jpg");
        Write(rootPath, @"5_fan\架空作者A\2024-08-11_架空の投稿_1.jpg");
        Write(rootPath, @"5_fan\架空作者B\架空の投稿フォルダー\a.jpg");
        Write(rootPath, @"10_video\架空の動画.mp4");
        var root = _library.AddRoot(rootPath).Root!;
        _library.SetFolderSetting(new FolderSetting(root.Id, "5_fan", null, null, FormatId: FolderFormats.FanPostsId));
        _library.ScanRoot(Assert.Single(_library.GetRoots()));

        var shell = Shell();
        shell.Reload();
        Assert.DoesNotContain(shell.NavItems, n => n.IsFormatPage); // 既定では出さない

        // 設定の「サイドバーに出す」: 既定の名前「ファン」で「画像」のすぐあとに出る
        var fan = shell.FolderFormatRows.Single(r => r.Format.Id == FolderFormats.FanPostsId);
        Assert.False(fan.CanDelete);
        fan.ShowInSidebar = true;
        var labels = Labels(shell);
        Assert.Equal(labels.ToList().IndexOf("画像") + 1, labels.ToList().IndexOf("ファン"));
        var page = shell.NavItems.Single(n => n.IsFormatPage);
        Assert.Equal("ライブラリ", page.Section);

        shell.SelectedNav = page;
        Assert.Equal(2, shell.Works.Count); // 投稿 2 件だけ（動画は出ない）
        Assert.All(shell.Works, w => Assert.StartsWith(@"5_fan\", w.Work.SourcePath, StringComparison.Ordinal));

        // 名前を変える。ほかの画面と同じ名前・空は拒んで元のまま
        shell.FolderFormatRows.Single(r => r.Format.Id == FolderFormats.FanPostsId).SidebarLabel = "設定";
        Assert.Contains("もうあります", shell.StatusText);
        shell.FolderFormatRows.Single(r => r.Format.Id == FolderFormats.FanPostsId).SidebarLabel = " ";
        Assert.Equal("ファン", shell.NavItems.Single(n => n.IsFormatPage).Label);
        shell.FolderFormatRows.Single(r => r.Format.Id == FolderFormats.FanPostsId).SidebarLabel = "ファンサイト";
        Assert.Equal("ファンサイト", shell.SelectedNav.Label); // 開いていた画面のまま名前が変わる
        Assert.Equal(2, shell.Works.Count);

        // 次の起動でも出る
        var again = Shell();
        again.Reload();
        Assert.Equal("ファンサイト", again.NavItems.Single(n => n.IsFormatPage).Label);

        // 外すと消え、開いていたら「すべて」に戻る
        shell.FolderFormatRows.Single(r => r.Format.Id == FolderFormats.FanPostsId).ShowInSidebar = false;
        Assert.DoesNotContain(shell.NavItems, n => n.IsFormatPage);
        Assert.Equal("すべて", shell.SelectedNav.Label);
    }

    [Fact]
    public void FormatPage_ForAOwnFormat_HasAnEmptyHint_AndGoesAwayWithTheFormat()
    {
        var (format, _) = _library.AddFolderFormat("架空の形式", ["{タイトル}_{番号}"]);
        var shell = Shell();
        shell.Reload();
        _volumes.Set("vol-e", _temp.Combine("E"));
        Write(_temp.Combine("E", "Library"), @"10_video\架空の動画.mp4");
        _library.AddRoot(_temp.Combine("E", "Library"));
        _library.ScanRoot(Assert.Single(_library.GetRoots()));
        shell.Reload();

        var row = shell.FolderFormatRows.Single(r => r.Format.Id == format!.Id);
        Assert.True(row.CanDelete);
        row.ShowInSidebar = true;
        shell.SelectedNav = shell.NavItems.Single(n => n.Label == "架空の形式");
        Assert.True(shell.ShowEmpty);
        Assert.Contains("形式を付けたフォルダーがありません", shell.EmptyMessage);

        // 形式を消すと、サイドバーの画面も出なくなる
        _library.DeleteFolderFormat(format!);
        shell.Reload();
        Assert.DoesNotContain(shell.NavItems, n => n.IsFormatPage);
    }

    [Fact]
    public void GuideInTheSample_LastButtonShowsTheWorks_InsteadOfDoingNothing()
    {
        var shell = Shell();
        shell.IsSample = true;
        shell.OpenGuide(shell.GuideChapters.Count - 1);
        Assert.Equal("作品を見る", shell.GuideNextText);

        shell.GuideNextCommand.Execute(null);

        Assert.Equal("すべて", shell.SelectedNav.Label);
        shell.SetupLibraryCommand.Execute(null);
        Assert.Contains("サンプルでは初期設定をしません", shell.StatusText);
    }

    private static void Write(string root, string relative)
    {
        var path = Path.Combine(root, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, [1, 2, 3, (byte)relative.Length]);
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
