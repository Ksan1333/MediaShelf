using System.IO;
using MediaShelf.App.Services;
using MediaShelf.App.ViewModels;
using MediaShelf.Core.Catalog;
using MediaShelf.Core.Model;
using MediaShelf.Core.Platform;
using MediaShelf.Data;
using MediaShelf.Organizing;
using MediaShelf.Scanning;

namespace MediaShelf.Tests;

/// <summary>
/// 2026-11-17 ユーザー指摘「MediaShelf が重い」: 走査・名前の変更・フォルダーの名前の変更・タグの変更・フォルダーの設定のあとは、
/// ライブラリ全体を読み直さず、変わった作品だけを入れ替える。変わっていない作品の行はそのまま残り、一覧は全体を読み直したときと同じになる。
/// 名前はすべて架空。
/// </summary>
public sealed class PartialRefreshTests : IDisposable
{
    private readonly TempDirectory _temp = new();
    private readonly FakeVolumeCatalog _volumes = new();
    private readonly LibraryService _library;
    private readonly string _rootPath;
    private readonly Dialogs _dialogs = new();

    public PartialRefreshTests()
    {
        var database = new CatalogDatabase(_temp.Combine("data", "library.db"));
        database.Migrate();
        var journal = new OperationJournal(_temp.Combine("data", "journal", "operations.jsonl"));
        _library = new LibraryService(new CatalogStore(database), _volumes, new DirectoryWalker(new ZipInspector()), new FakeRecycleBin(), journal);
        _rootPath = _temp.Combine("E", "Library");
        _volumes.Set("vol-e", _temp.Combine("E"));
    }

    public void Dispose() => _temp.Dispose();

    private string Write(string relative)
    {
        var path = Path.Combine(_rootPath, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, [1, 2, 3]);
        return path;
    }

    /// <summary>書いたファイルを登録して走査する。</summary>
    private void Register()
    {
        Directory.CreateDirectory(_rootPath);
        _library.AddRoot(_rootPath);
        _library.ScanRoot(_library.GetRoots().Single());
    }

    private ShellViewModel NewShell() =>
        TestShell.Flat(new ShellViewModel(_library, new NullOpener(), _dialogs, settings: new ViewSettingsStore(_temp.Combine("data", "settings.json"))));

    private async Task<ShellViewModel> OpenAsync()
    {
        var shell = NewShell();
        await shell.ApplyAutoTagsAsync(); // 起動のときと同じく、前からある作品には自動のタグを付けてある
        shell.Reload();
        return shell;
    }

    /// <summary>一覧の中身（並び・題・場所・タグ・フォルダーの年齢区分）。</summary>
    private static List<string> Describe(IEnumerable<WorkRow> rows) =>
        [.. rows.Select(r => $"{r.Title}|{r.Work.SourcePath}|{string.Join(",", r.Work.Tags)}|{r.Work.Policy.AgeRating}")];

    /// <summary>全体を読み直したときの一覧。</summary>
    private List<string> FullReload()
    {
        var full = NewShell();
        full.Reload();
        return Describe(full.Works);
    }

    [Fact]
    public void Rename_ReplacesOnlyThatWork_InItsNewPlace() => UiThread.Run(async () =>
    {
        Write(@"動画\架空の動画 A.mp4");
        Write(@"動画\架空の動画 B.mp4");
        Write(@"動画\架空の動画 C.mp4");
        Register();
        var shell = await OpenAsync();
        var (a, b, c) = (shell.Works.Single(r => r.Title == "架空の動画 A"), shell.Works.Single(r => r.Title == "架空の動画 B"),
            shell.Works.Single(r => r.Title == "架空の動画 C"));

        _dialogs.NewName = "架空の動画 D";
        await shell.RenameCommand.ExecuteAsync(a);

        Assert.Same(b, shell.Works.Single(r => r.Title == "架空の動画 B")); // 読み直していない（行を作り直していない）
        Assert.Same(c, shell.Works.Single(r => r.Title == "架空の動画 C"));
        Assert.Equal("架空の動画 D", shell.SelectedWork?.Title);
        Assert.Equal(FullReload(), Describe(shell.Works)); // 新しい名前の並びの位置に入る
    });

    [Fact]
    public void Rescan_ReplacesOnlyTheChangedWorks() => UiThread.Run(async () =>
    {
        Write(@"動画\架空の動画 1.mp4");
        var gone = Write(@"動画\架空の動画 2.mp4");
        Write(@"2_manga\作者^架空の作家\架空の本 1.zip");
        Register();
        var shell = await OpenAsync();
        var video = shell.Works.Single(r => r.Title == "架空の動画 1");
        var book = shell.Works.Single(r => r.Title == "架空の本 1");
        shell.SelectedItem = video;

        File.Delete(gone);
        Write(@"動画\架空の動画 3.mp4");
        await shell.ScanAllCommand.ExecuteAsync(null);

        Assert.Same(video, shell.Works.Single(r => r.Title == "架空の動画 1"));
        Assert.Same(book, shell.Works.Single(r => r.Title == "架空の本 1"));
        Assert.Same(video, shell.SelectedItem);
        Assert.Equal(["架空の動画 1", "架空の動画 3", "架空の本 1"], shell.Works.Select(r => r.Title).Order(StringComparer.Ordinal));
        Assert.Equal(3, shell.Roots.Single().WorkCount); // 設定の「ルート」の作品の数も数え直す
        Assert.Equal(FullReload(), Describe(shell.Works));
    });

    /// <summary>たくさん増えたとき（並べてから合わせる）も、全体を読み直したときと同じ並び。</summary>
    [Fact]
    public void Rescan_WithManyNewWorks_KeepsTheOrderOfAFullReload() => UiThread.Run(async () =>
    {
        for (var i = 1; i <= 20; i += 2)
            Write($@"動画\架空の動画 {i}.mp4");
        Register();
        var shell = await OpenAsync();
        var first = shell.Works.Single(r => r.Title == "架空の動画 1");

        for (var i = 2; i <= 200; i += 2)
            Write($@"動画\架空の動画 {i}.mp4");
        await shell.ScanAllCommand.ExecuteAsync(null);

        Assert.Same(first, shell.Works.Single(r => r.Title == "架空の動画 1"));
        Assert.Equal(110, shell.Works.Count);
        Assert.Equal(FullReload(), Describe(shell.Works));
    });

    [Fact]
    public void FolderRename_ReplacesOnlyTheWorksInside() => UiThread.Run(async () =>
    {
        Write(@"2_manga\作者^架空の作家\架空の本 1.zip");
        Write(@"2_manga\作者^架空の作家\架空の本 2.zip");
        Write(@"動画\架空の動画 1.mp4");
        Register();
        var shell = await OpenAsync();
        var video = shell.Works.Single(r => r.Title == "架空の動画 1");
        var all = shell.SelectedNav;

        shell.SelectedNav = shell.NavItems.Single(n => n.IsFolderBrowser);
        shell.NavigateTo(FolderLocation.OnDisk(Path.Combine(_rootPath, "2_manga")));
        await shell.FolderLoading;
        var folder = shell.Items.OfType<FolderItem>().Single(f => f.Location.Path.EndsWith("作者^架空の作家", StringComparison.Ordinal));
        shell.PrepareCardMenu(folder);
        _dialogs.NewName = "作者^架空の新しい作家";
        await shell.CardActionCommand.ExecuteAsync("rename-folder");
        await shell.FolderLoading;
        Assert.Null(_dialogs.Preview?.Error); // 名前の画面の確かめ（中の作品を読むのは画面を出す前の 1 回だけ）
        shell.SelectedNav = all;

        Assert.Same(video, shell.Works.Single(r => r.Title == "架空の動画 1")); // 読み直していない
        Assert.All(shell.Works.Where(r => r.Title.StartsWith("架空の本", StringComparison.Ordinal)),
            r => Assert.StartsWith(@"2_manga\作者^架空の新しい作家\", r.Work.SourcePath));
        Assert.Equal(FullReload(), Describe(shell.Works));
    });

    [Fact]
    public void TagRename_ReplacesOnlyTheTaggedWorks() => UiThread.Run(async () =>
    {
        Write(@"動画\架空の動画 1.mp4");
        Write(@"動画\架空の動画 2.mp4");
        Register();
        _library.SetWorkTags(_library.ListWorks().Single(w => w.Title == "架空の動画 1"), ["架空のタグ"]);
        var shell = await OpenAsync();
        var plain = shell.Works.Single(r => r.Title == "架空の動画 2");

        _dialogs.Text = "架空の新しいタグ";
        await shell.RenameTagCommand.ExecuteAsync(shell.TagItems.Single(t => t.Name == "架空のタグ"));

        Assert.Same(plain, shell.Works.Single(r => r.Title == "架空の動画 2"));
        var tagged = shell.Works.Single(r => r.Title == "架空の動画 1").Work.Tags;
        Assert.Contains("架空の新しいタグ", tagged);
        Assert.DoesNotContain("架空のタグ", tagged);
        Assert.Equal(1, shell.TagItems.Single(t => t.Name == "架空の新しいタグ").Info.Count);
        Assert.DoesNotContain(shell.TagItems, t => t.Name == "架空のタグ");
        Assert.Equal(FullReload(), Describe(shell.Works));
    });

    [Fact]
    public void FolderSetting_ReplacesOnlyTheWorksInside() => UiThread.Run(async () =>
    {
        Write(@"動画\架空の動画 1.mp4");
        Write(@"2_manga\作者^架空の作家\架空の本 1.zip");
        Register();
        var shell = await OpenAsync();
        var book = shell.Works.Single(r => r.Title == "架空の本 1");
        var all = shell.SelectedNav;

        shell.SelectedNav = shell.NavItems.Single(n => n.IsFolderBrowser);
        shell.NavigateTo(FolderLocation.OnDisk(_rootPath));
        await shell.FolderLoading;
        shell.SelectCommand.Execute(shell.Items.OfType<FolderItem>().Single(f => f.Title == "動画"));
        await shell.SetFolderAgeRatingCommand.ExecuteAsync("r18");
        await shell.FolderLoading;
        shell.SelectedNav = all;

        Assert.Same(book, shell.Works.Single(r => r.Title == "架空の本 1"));
        var video = shell.Works.Single(r => r.Title == "架空の動画 1");
        Assert.Equal(AgeRating.R18, video.Work.Policy.AgeRating);
        Assert.True(video.IsBlurred); // 既定は R18 をぼかす
        Assert.Equal(FullReload(), Describe(shell.Works));
    });

    /// <summary>作品のどの項目が変わっても「同じ」にしない（作品に項目が増えたら、ここで変え方を足す）。中身が同じなら、一覧が別のものでも同じ。</summary>
    [Fact]
    public void SameContent_NoticesAChangeInEveryField()
    {
        var at = new DateTime(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc);
        var work = new WorkSummary("id-1", "root-1", @"動画\架空の動画.mp4", WorkUnit.File, MediaKind.Video, "架空の動画", AgeRating.General,
            false, "架空の理由", Availability.Online, 100, at, @"thumb\架空.jpg", ThumbnailMode.Image)
        {
            Facts = [new NameFact("作者", "架空の作家", "架空の形")],
            MainExtension = ".mp4",
            PreviousName = "架空の前の名前",
            Tags = ["架空のタグ"],
            CreatedAt = at,
            ModifiedAt = at,
            ReviewedAt = at,
            PlayTime = TimeSpan.FromMinutes(1),
            AiAgeRating = AgeRating.R15, // 2026-11-21
        };
        Assert.True(ShellViewModel.SameContent(work, work with { Tags = [.. work.Tags], Facts = [.. work.Facts] }));

        var clone = typeof(WorkSummary).GetMethod("<Clone>$")!;
        foreach (var property in typeof(WorkSummary).GetProperties().Where(p => p.CanWrite))
        {
            var changed = (WorkSummary)clone.Invoke(work, null)!;
            property.SetValue(changed, Changed(property.GetValue(work), property.PropertyType));
            Assert.False(ShellViewModel.SameContent(work, changed), property.Name);
        }
    }

    private static object Changed(object? value, Type type) => value switch
    {
        string s => s + "x",
        bool b => !b,
        long l => l + 1,
        int i => i + 1,
        DateTime d => d.AddSeconds(1),
        TimeSpan t => t + TimeSpan.FromSeconds(1),
        Enum e => Enum.GetValues(Nullable.GetUnderlyingType(type) ?? type).Cast<object>().First(v => !v.Equals(e)), // AgeRating? なども
        IReadOnlyList<string> list => list.Append("x").ToList(),
        IReadOnlyList<NameFact> facts => facts.Append(new NameFact("x", "y", "z")).ToList(),
        FolderPolicy policy => policy with { AgeRating = policy.AgeRating == AgeRating.R18 ? AgeRating.General : AgeRating.R18 },
        _ => throw new InvalidOperationException($"{type} の項目の変え方を足してください"),
    };

    [Theory]
    [InlineData(10, 5)] // 少しなら、その位置に入れる
    [InlineData(300, 200)] // 多ければ、並べてから合わせる
    public void InsertInOrder_GivesTheOrderOfSortingEverything(int kept, int added)
    {
        var random = new Random(kept + added);
        var all = Enumerable.Range(0, kept + added)
            .Select(i => new WorkSummary($"id-{random.Next(100_000):D6}-{i}", "root", $"架空の作品 {random.Next(50)}.mp4", WorkUnit.File, MediaKind.Video,
                $"架空の作品 {random.Next(50)}", AgeRating.General, false, null, Availability.Online, 1, DateTime.UnixEpoch))
            .ToList();
        var sorted = all.Take(kept).Order(CatalogStore.WorkOrder).ToList();

        var merged = ShellViewModel.InsertInOrder(sorted, [.. all.Skip(kept)]);

        Assert.Equal(all.Order(CatalogStore.WorkOrder).Select(w => w.Id), merged.Select(w => w.Id));
    }

    private sealed class NullOpener : IFileOpener
    {
        public OpenResult Open(string fullPath) => OpenResult.Opened;

        public OpenResult Reveal(string fullPath) => OpenResult.Opened;
    }

    private sealed class Dialogs : IDialogService
    {
        /// <summary>名前の変更の画面で入れる名前。</summary>
        public string? NewName { get; set; }

        /// <summary>文字を入れる画面（タグの名前など）で入れる文字。</summary>
        public string? Text { get; set; }

        /// <summary>名前の変更の画面が、入れた名前で出した確かめ。</summary>
        public RenamePreview? Preview { get; private set; }

        public string? PickFolder(string title) => null;

        public string? PromptRename(string heading, string currentName, string? extension, Func<string, RenamePreview> preview)
        {
            if (NewName is not null)
                Preview = preview(NewName);
            return NewName;
        }

        public bool Confirm(string heading, string message, IReadOnlyList<string> details, string confirmText) => true;

        public string? PromptText(string heading, string message, string initial, string confirmText,
            IReadOnlyList<string> suggestions, Func<string, string?> validate) => Text;
    }
}
