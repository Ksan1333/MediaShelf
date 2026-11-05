using System.IO;
using MediaShelf.App.Services;
using MediaShelf.App.ViewModels;
using MediaShelf.Core.Model;
using MediaShelf.Core.Platform;
using MediaShelf.Data;
using MediaShelf.Scanning;

namespace MediaShelf.Tests;

/// <summary>
/// v0.78.0 の UI/UX の見直し（2026-11-06 ユーザー回答「1〜8 をお願いします」）。ファイル名はすべて架空。
/// </summary>
public sealed class UiTidyTests : IDisposable
{
    private readonly TempDirectory _temp = new();
    private readonly FakeVolumeCatalog _volumes = new();
    private readonly LibraryService _library;

    public UiTidyTests()
    {
        var database = new CatalogDatabase(_temp.Combine("data", "library.db"));
        database.Migrate();
        _library = new LibraryService(new CatalogStore(database), _volumes, new DirectoryWalker(new ZipInspector()));
    }

    public void Dispose() => _temp.Dispose();

    private ShellViewModel Shell() =>
        new(_library, new NullOpener(), new Dialogs(), settings: new ViewSettingsStore(_temp.Combine("data", "settings.json")));

    /// <summary>動画 1・音声 2・画像 1（画像は既定で隠したメディア）。</summary>
    private void Library()
    {
        var rootPath = _temp.Combine("E", "Library");
        _volumes.Set("vol-e", _temp.Combine("E"));
        foreach (var relative in new[] { @"10_video\架空の動画.mp4", @"40_audio\架空の曲.mp3", @"40_audio\架空の曲 2.mp3", @"60_picture\架空の絵.png" })
        {
            var path = Path.Combine(rootPath, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllBytes(path, [1, 2, 3]);
        }
        _library.AddRoot(rootPath);
        _library.ScanRoot(Assert.Single(_library.GetRoots()));
    }

    private static NavItem Nav(ShellViewModel shell, string label) => shell.NavItems.Single(n => n.Label == label);

    /// <summary>2: ホームの作品・お気に入りの数は、押して開く「すべて」の件数と同じ（隠したメディアだけの作品は数えない）。</summary>
    [Fact]
    public void HomeCounts_MatchTheAllList() => UiThread.Run(() =>
    {
        Library();
        var shell = Shell();
        shell.Reload();

        shell.SelectedNav = Nav(shell, "すべて");
        var all = shell.Works.Count;
        Assert.Equal(3, all); // 画像は隠したメディアなので出ない
        shell.SelectedNav = shell.NavItems.First(n => n.IsHome);
        Assert.Equal(all, shell.HomeStats.Single(s => s.Label == "作品").Count);
        return Task.CompletedTask;
    });

    /// <summary>6: カードの種類の札は、一覧に種類が 2 つ以上あるときだけ出す。</summary>
    [Fact]
    public void KindBadges_OnlyWhenKindsAreMixed() => UiThread.Run(() =>
    {
        Library();
        var shell = Shell();
        shell.Reload();
        shell.SelectedNav = Nav(shell, "すべて");
        Assert.True(shell.ShowKindBadges);
        shell.SelectedNav = Nav(shell, "音声");
        Assert.False(shell.ShowKindBadges);
        shell.SelectedNav = Nav(shell, "動画");
        Assert.False(shell.ShowKindBadges);
        shell.SelectedNav = Nav(shell, "すべて");
        shell.SearchText = "架空の曲";
        Assert.False(shell.ShowKindBadges); // 絞り込んで 1 種類になったら出さない
        return Task.CompletedTask;
    });

    /// <summary>7: フォルダー画面で作品のない階層は「N フォルダー」だけ（「0 件」を出さない）。</summary>
    [Fact]
    public void FolderCount_HidesZeroWorks() => UiThread.Run(() =>
    {
        Library();
        var shell = Shell();
        shell.Reload();
        shell.SelectedNav = Nav(shell, "フォルダー");
        Assert.True(shell.IsFolderMode);
        Assert.DoesNotContain("0 件", shell.CountText);
        Assert.EndsWith("フォルダー", shell.CountText);
        return Task.CompletedTask;
    });

    /// <summary>1・3: ホームのガイドの札に初期設定の文が残っていない。ガイドの種類の呼び方がアプリと同じ。</summary>
    [Fact]
    public void Guide_UsesTheAppNames()
    {
        // 3: ガイドの種類の呼び方はアプリと同じ「ドキュメント」（2026-11-03 の決定 D2）。フォルダー名の 30_manga は別
        var text = string.Join("\n", GuideDocument.Load(null).SelectMany(c => c.Blocks)
            .SelectMany(b => b.Rows.SelectMany(r => r.Cells.Select(x => x.Text).Append(r.Text)).Append(b.Text)));
        Assert.DoesNotContain("マンガの歯車", text);
        Assert.DoesNotContain("・マンガ・", text);
        Assert.Contains("ドキュメント", text);
        // 1: 初期設定の手伝いはない（ホームのガイドの札の文も）
        var xaml = File.ReadAllText(Path.Combine(RepoRoot(), "src", "MediaShelf.App", "Views", "ShellView.xaml"));
        Assert.DoesNotContain("使い方・初期設定", xaml);
        Assert.DoesNotContain("整理の考え方・初期設定", xaml);
    }

    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "MediaShelf.slnx")))
            dir = dir.Parent;
        return dir?.FullName ?? throw new InvalidOperationException("リポジトリが見つかりません");
    }

    private sealed class NullOpener : IFileOpener
    {
        public OpenResult Open(string fullPath) => OpenResult.Opened;

        public OpenResult Reveal(string fullPath) => OpenResult.Opened;
    }

    private sealed class Dialogs : IDialogService
    {
        public string? PickFolder(string title) => null;

        public string? PromptRename(string heading, string currentName, string? extension, Func<string, RenamePreview> preview) => null;

        public bool Confirm(string heading, string message, IReadOnlyList<string> details, string confirmText) => false;
    }
}
