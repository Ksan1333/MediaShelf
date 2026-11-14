using System.IO;
using MediaShelf.App.Services;
using MediaShelf.App.ViewModels;
using MediaShelf.Core.Catalog;
using MediaShelf.Core.Model;
using MediaShelf.Core.Platform;
using MediaShelf.Data;
using MediaShelf.Scanning;

namespace MediaShelf.Tests;

/// <summary>v0.59.0: ルートの登録を外す（設定の「ルート」）。ファイルには触れない。ファイル名はすべて架空。</summary>
public sealed class RootRemoveTests : IDisposable
{
    private readonly TempDirectory _temp = new();
    private readonly CatalogDatabase _database;
    private readonly LibraryService _library;
    private readonly string _rootA;
    private readonly string _rootB;

    public RootRemoveTests()
    {
        var volumes = new FakeVolumeCatalog();
        volumes.Set("vol-e", _temp.Combine("E"));
        _database = new CatalogDatabase(_temp.Combine("data", "library.db"));
        _database.Migrate();
        _library = new LibraryService(new CatalogStore(_database), volumes, new DirectoryWalker(new ZipInspector()));
        _rootA = _temp.Combine("E", "架空の棚A");
        _rootB = _temp.Combine("E", "架空の棚B");
        Write(Path.Combine(_rootA, "10_video", "架空の動画A.mp4"));
        Write(Path.Combine(_rootA, "10_video", "架空の動画A2.mp4"));
        Write(Path.Combine(_rootB, "10_video", "架空の動画B.mp4"));
        Assert.Null(_library.AddRoot(_rootA).Error);
        Assert.Null(_library.AddRoot(_rootB).Error);
        foreach (var root in _library.GetRoots())
            _library.ScanRoot(root);
    }

    public void Dispose() => _temp.Dispose();

    private static void Write(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, [1, 2, 3]);
    }

    private string RootId(string name) => _library.GetRoots().Single(r => r.Root.DisplayName == name).Root.Id;

    private WorkSummary Work(string title) => _library.ListWorks().Single(w => w.Title == title);

    private long Count(string sql, string rootId)
    {
        using var connection = _database.Open();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.Parameters.AddWithValue("$root", rootId);
        return (long)command.ExecuteScalar()!;
    }

    [Fact]
    public void RemoveRoot_ForgetsItsWorksAndSettings_ButKeepsFilesAndOtherRoots()
    {
        var a = RootId("架空の棚A");
        var video = Work("架空の動画A");
        _library.SetFavorite([video], true);
        Assert.Null(_library.SetWorkTags(video, ["架空のタグ"]));
        _library.SaveProgress(video, null, 60_000);
        _library.SetFolderSetting(new FolderSetting(a, "10_video", FolderHandling.Keep, AgeRating.R18));
        Assert.True(Count("SELECT COUNT(*) FROM media_folders WHERE root_id = $root", a) > 0);

        _library.RemoveRoot(a);

        Assert.Equal(["架空の棚B"], _library.GetRoots().Select(r => r.Root.DisplayName));
        Assert.Equal(["架空の動画B"], _library.ListWorks().Select(w => w.Title));
        foreach (var table in new[] { "works", "assets", "scan_runs", "folder_settings", "excluded_works", "media_folders" })
            Assert.Equal(0, Count($"SELECT COUNT(*) FROM {table} WHERE root_id = $root", a));
        Assert.Equal(0, Count("SELECT COUNT(*) FROM library_roots WHERE id = $root", a));
        Assert.Equal(0, Count("SELECT COUNT(*) FROM work_progress WHERE work_id NOT IN (SELECT id FROM works) AND $root = $root", a));
        Assert.Equal(0, Count("SELECT COUNT(*) FROM work_tags WHERE work_id NOT IN (SELECT id FROM works) AND $root = $root", a));
        // ファイルはそのまま
        Assert.True(File.Exists(Path.Combine(_rootA, "10_video", "架空の動画A.mp4")));
        Assert.True(File.Exists(Path.Combine(_rootA, "10_video", "架空の動画A2.mp4")));

        // もう一度足すと、作品は走査で戻る（お気に入りは戻らない）
        Assert.Null(_library.AddRoot(_rootA).Error);
        _library.ScanRoot(_library.GetRoots().Single(r => r.Root.DisplayName == "架空の棚A"));
        Assert.False(Work("架空の動画A").IsFavorite);
    }

    [Fact]
    public void SettingsRemoveRoot_ConfirmsFirst() => UiThread.Run(async () =>
    {
        var dialogs = new Dialogs { Answer = false };
        var shell = TestShell.Flat(new ShellViewModel(_library, new NullOpener(), dialogs));
        shell.Reload();
        var row = shell.Roots.Single(r => r.Name == "架空の棚A");
        Assert.Equal(RootId("架空の棚A"), row.Id);

        await shell.RemoveRootCommand.ExecuteAsync(row);
        Assert.Equal(2, shell.Roots.Count); // やめたら何も変えない
        Assert.Contains("作品 2 件", string.Join("\n", dialogs.Details!));
        Assert.Contains("ファイルはそのまま", string.Join("\n", dialogs.Details!));

        dialogs.Answer = true;
        await shell.RemoveRootCommand.ExecuteAsync(row);
        Assert.Equal(["架空の棚B"], shell.Roots.Select(r => r.Name));
        Assert.Equal(["架空の動画B"], shell.Works.Select(w => w.Title));
        Assert.Contains("登録を外しました", shell.StatusText);
    });

    /// <summary>v1.0.0: 外したフォルダーの中の「最近使った入れる先」も忘れる（ほかのフォルダーの分は残す）。</summary>
    [Fact]
    public void RemoveRoot_ForgetsItsRecentDestinations() => UiThread.Run(async () =>
    {
        var path = _temp.Combine("data", "settings.json");
        var shell = TestShell.Flat(new ShellViewModel(_library, new NullOpener(), new Dialogs { Answer = true }, settings: new ViewSettingsStore(path)));
        shell.Reload();
        shell.SeedRecentDestination(RootId("架空の棚A"), "中A");
        shell.SeedRecentDestination(RootId("架空の棚B"), "中B");

        await shell.RemoveRootCommand.ExecuteAsync(shell.Roots.Single(r => r.Name == "架空の棚A"));

        var saved = new ViewSettingsStore(path).Load().RecentDestinations!;
        Assert.Equal([(RootId("架空の棚B"), "中B")], saved.Select(r => (r.RootId, r.Path)));
    });

    [Fact]
    public void SettingsXaml_HasNoRootCard_AndFillsTheWidth()
    {
        var xaml = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "src", "MediaShelf.App", "Views", "ShellView.xaml"));
        Assert.DoesNotContain("DataContext.RemoveRootCommand", xaml); // v0.62.0: 外すのは、使われなくなったときの確認から
        var column = xaml[xaml.IndexOf("x:Name=\"SettingsColumn\"", StringComparison.Ordinal)..];
        // 2026-11-15 ユーザー希望「設定画面もほかの画面と統一して」: 真ん中に寄せず、バックアップと同じく右まで広げる
        Assert.DoesNotContain("HorizontalAlignment=\"Center\"", column[..200]);
        Assert.DoesNotContain("MaxWidth", column[..200]);
    }

    private sealed class NullOpener : IFileOpener
    {
        public OpenResult Open(string fullPath) => OpenResult.Opened;

        public OpenResult Reveal(string fullPath) => OpenResult.Opened;
    }

    private sealed class Dialogs : IDialogService
    {
        public bool Answer { get; set; }

        public IReadOnlyList<string>? Details { get; private set; }

        public string? PickFolder(string title) => null;

        public string? PromptRename(string heading, string currentName, string? extension, Func<string, RenamePreview> preview) => null;

        public bool Confirm(string heading, string message, IReadOnlyList<string> details, string confirmText)
        {
            Details = details;
            return Answer;
        }
    }
}
