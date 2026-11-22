using System.IO;
using MediaShelf.App.Services;
using MediaShelf.App.ViewModels;
using MediaShelf.Core.Catalog;
using MediaShelf.Core.Model;
using MediaShelf.Core.Platform;
using MediaShelf.Data;
using MediaShelf.Scanning;

namespace MediaShelf.Tests;

/// <summary>
/// 2026-11-22 ユーザー希望「ギャラリーのグループ化は日時（年ごと、月ごと、日ごと）、年齢区分でできるようにしてほしく、そのグループは開閉可能なセクションに分けてほしい」。
/// ファイル名はすべて架空。
/// </summary>
public sealed class SectionGroupTests : IDisposable
{
    private readonly TempDirectory _temp = new();
    private readonly LibraryService _library;
    private readonly FakeVolumeCatalog _volumes = new();

    public SectionGroupTests()
    {
        _volumes.Set("vol-e", _temp.Combine("E"));
        var database = new CatalogDatabase(_temp.Combine("data", "library.db"));
        database.Migrate();
        _library = new LibraryService(new CatalogStore(database), _volumes, new DirectoryWalker(new ZipInspector()));
    }

    public void Dispose() => _temp.Dispose();

    /// <summary>更新日時を決めた動画を作って走査する。</summary>
    private void Videos(params (string Name, DateTime Modified)[] files)
    {
        var root = _temp.Combine("E", "Library");
        foreach (var (name, modified) in files)
        {
            var path = Path.Combine(root, "架空の棚", name);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllBytes(path, [1, 2, 3]);
            File.SetLastWriteTime(path, modified);
        }
        _library.AddRoot(root);
        _library.ScanRoot(_library.GetRoots().Single());
    }

    private ShellViewModel Shell()
    {
        var shell = new ShellViewModel(_library, new NullOpener(), new Dialogs());
        TestShell.Flat(shell);
        shell.Reload();
        TestShell.ShowAllMedia(shell);
        shell.ColumnCount = 4;
        return shell;
    }

    private static List<string> Headers(ShellViewModel shell) => [.. shell.Rows.OfType<GroupHeaderRow>().Select(h => h.Label)];

    private void ThreeDates() => Videos(
        ("架空の動画A.mp4", new DateTime(2023, 5, 1, 12, 0, 0)),
        ("架空の動画B.mp4", new DateTime(2024, 3, 5, 12, 0, 0)),
        ("架空の動画C.mp4", new DateTime(2024, 3, 20, 12, 0, 0)),
        ("架空の動画D.mp4", new DateTime(2024, 11, 2, 12, 0, 0)));

    [Fact]
    public void DateGroups_SplitByYearMonthDay_NewestFirst()
    {
        ThreeDates();
        var shell = Shell();
        shell.GroupDisplay = GroupDisplay.Folders; // 日時はいつも見出しで分ける（見せ方を使わない）

        shell.GroupBy = GroupBy.Year;
        Assert.Equal(["2024年", "2023年"], Headers(shell));
        Assert.Equal([3, 1], shell.Rows.OfType<GroupHeaderRow>().Select(h => h.Count));
        Assert.All(shell.Items, i => Assert.IsType<WorkRow>(i));
        Assert.False(shell.CanChooseGroupDisplay);
        Assert.True(shell.CanToggleAllGroups);

        shell.GroupBy = GroupBy.Month;
        Assert.Equal(["2024年11月", "2024年3月", "2023年5月"], Headers(shell));

        shell.GroupBy = GroupBy.Day;
        Assert.Equal(["2024年11月2日（土）", "2024年3月20日（水）", "2024年3月5日（火）", "2023年5月1日（月）"], Headers(shell));
    }

    [Fact]
    public void DateGroups_FollowTheSortDirection_WhenSortedByADate()
    {
        ThreeDates();
        var shell = Shell();
        shell.GroupBy = GroupBy.Year;

        shell.SortBy = SortBy.Modified;
        shell.SortDescending = false;

        Assert.Equal(["2023年", "2024年"], Headers(shell));
    }

    [Fact]
    public void AgeGroups_UseTheEffectiveRating_InFixedOrder()
    {
        ThreeDates();
        var works = _library.ListWorks().OrderBy(w => w.SourcePath, StringComparer.Ordinal).ToList();
        _library.SetWorkAgeRating(works[0], AgeRating.R18);
        _library.SetWorkAgeRating(works[1], AgeRating.General);
        _library.SetWorkAgeRating(works[2], AgeRating.R15);
        var shell = Shell();

        shell.GroupBy = GroupBy.Age;

        Assert.Equal(["一般", "R15", "R18", "未分類"], Headers(shell));
        Assert.Equal(AgeRating.R18, shell.Rows.OfType<GroupHeaderRow>().Single(h => h.Label == "R18").Age);
        Assert.Equal("年齢区分", shell.GroupByLabel);
    }

    [Fact]
    public void Sections_CollapseAndExpand_OneOrAll()
    {
        ThreeDates();
        var shell = Shell();
        shell.GroupBy = GroupBy.Year;

        shell.ToggleGroupLabelCommand.Execute("2024年");
        Assert.True(shell.IsGroupLabelCollapsed("2024年"));
        Assert.True(shell.Rows.OfType<GroupHeaderRow>().Single(h => h.Label == "2024年").IsCollapsed);
        Assert.Equal(1, shell.Rows.OfType<CardRow>().Sum(r => r.Items.Count));

        shell.CollapseAllGroupsCommand.Execute(null);
        Assert.All(shell.Rows.OfType<GroupHeaderRow>(), h => Assert.True(h.IsCollapsed));
        Assert.Empty(shell.Rows.OfType<CardRow>());

        shell.ExpandAllGroupsCommand.Execute(null);
        Assert.All(shell.Rows.OfType<GroupHeaderRow>(), h => Assert.False(h.IsCollapsed));
        Assert.Equal(4, shell.Rows.OfType<CardRow>().Sum(r => r.Items.Count));
    }

    [Fact]
    public void DateKey_UsesTheWorksOwnDate_AtItsPrecision()
    {
        Assert.Equal("2024年", ShellViewModel.DateGroupLabel("2024"));
        Assert.Equal("2024年3月", ShellViewModel.DateGroupLabel("2024-03"));
        Assert.Equal(ShellViewModel.NoDateLabel, ShellViewModel.DateGroupLabel(""));
    }

    [Fact]
    public void Settings_RememberTheNewGrouping()
    {
        ThreeDates();
        var path = _temp.Combine("data", "settings.json");
        var shell = new ShellViewModel(_library, new NullOpener(), new Dialogs(), settings: new ViewSettingsStore(path));
        shell.Reload();
        shell.SetGroupByCommand.Execute(GroupBy.Month);

        Assert.Contains("\"Month\"", File.ReadAllText(path));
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

        public bool Confirm(string heading, string message, IReadOnlyList<string> details, string confirmText) => true;
    }
}
