using MediaShelf.Organizing;
using System.IO;
using MediaShelf.App.Services;
using MediaShelf.App.ViewModels;
using MediaShelf.Core.Catalog;
using MediaShelf.Core.Model;
using MediaShelf.Core.Platform;
using MediaShelf.Data;
using MediaShelf.Scanning;

namespace MediaShelf.Tests;

/// <summary>v1.15.0: 基本メディア「ファンサイト」（投稿ごとに束ね、1 投稿 1 行で並べる）。名前はすべて架空。</summary>
public sealed class FanSiteTests : IDisposable
{
    private readonly TempDirectory _temp = new();
    private readonly FakeVolumeCatalog _volumes = new();
    private readonly LibraryService _library;
    private readonly string _rootPath;

    public FanSiteTests()
    {
        var database = new CatalogDatabase(_temp.Combine("data", "library.db"));
        database.Migrate();
        _library = new LibraryService(new CatalogStore(database), _volumes, new DirectoryWalker(new ZipInspector()),
            new FakeRecycleBin { Holding = _temp.Combine("recycle-bin") }, new OperationJournal(_temp.Combine("data", "journal", "operations.jsonl")));
        _rootPath = _temp.Combine("E", "Library");
        _volumes.Set("vol-e", _temp.Combine("E"));
    }

    public void Dispose() => _temp.Dispose();

    private string RootId => _library.GetRoots().Single().Root.Id;

    private MediaDefinition Fan => _library.GetMediaDefinitions().Single(m => m.BuiltinKey == BuiltinMedia.Fan);

    private void Write(string relative)
    {
        var path = Path.Combine(_rootPath, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, [1, 2, 3]);
    }

    private void Library()
    {
        for (var i = 0; i < 3; i++)
            Write($@"fan\架空の作家\2024-08-11_架空の夏の投稿_{i}.jpg");
        Write(@"fan\架空の作家\2024-08-11_架空の夏の投稿_3.mp4");
        Write(@"fan\架空の作家\2024-09-01_架空の秋の投稿_0.png");
        Write(@"fan\架空の作家\2024-09-01_架空の秋の投稿_1.zip");
        Write(@"fan\別の架空の作家\架空の冬の投稿\01.jpg");
        Write(@"写真\架空の写真.jpg");
        Directory.CreateDirectory(_rootPath);
        _library.AddRoot(_rootPath);
        _library.ScanRoot(_library.GetRoots().Single());
    }

    private ShellViewModel Shell()
    {
        var shell = TestShell.Flat(new ShellViewModel(_library, new NullOpener(), new Dialogs(), settings: new ViewSettingsStore(_temp.Combine("data", "settings.json"))));
        shell.Reload();
        return shell;
    }

    [Fact]
    public void FanMedia_IsBuiltin_AndNewRootsAreNotAddedToIt()
    {
        Library();
        var fan = Fan;
        Assert.Equal(("ファンサイト", false), (fan.Name, fan.Hidden));
        Assert.Empty(fan.Folders); // 対象フォルダーは自分で選ぶ
        Assert.All(_library.GetMediaDefinitions().Where(m => m.IsBuiltin && m.BuiltinKey != BuiltinMedia.Fan), m => Assert.NotEmpty(m.Folders));
        // 画像の拡張子の候補に動画は入らない（ファンサイトは種類を問わないので、開き方の候補に混ぜない）
        Assert.DoesNotContain("mp4", MediaExtensions.CandidatesOf(MediaKind.Image));
    }

    [Fact]
    public void FanMatcher_TakesPostsOfAnyKind()
    {
        var media = Fan with { Folders = [new MediaFolder("r", "fan")] };
        var matcher = new MediaMatcher(media);
        WorkSummary Work(string path, WorkUnit unit, MediaKind kind) =>
            new("id", "r", path, unit, kind, "t", AgeRating.Unrated, false, null, Availability.Online, 1, DateTime.UtcNow);

        Assert.True(matcher.Contains(Work(@"fan\架空\2024-08-11_架空の投稿", WorkUnit.Group, MediaKind.Mixed)));
        Assert.True(matcher.Contains(Work(@"fan\架空\架空の動画.mp4", WorkUnit.File, MediaKind.Video)));
        Assert.True(matcher.Contains(Work(@"fan\架空\架空の本.zip", WorkUnit.File, MediaKind.Manga)));
        Assert.False(matcher.Contains(Work(@"fan\架空\架空のゲーム.exe", WorkUnit.File, MediaKind.Game)));
        Assert.False(matcher.Contains(Work(@"写真\架空の写真.jpg", WorkUnit.File, MediaKind.Image)));
    }

    [Theory]
    [InlineData("2024-08-11_架空の投稿", "2024-08-11")]
    [InlineData("20230105 架空の投稿", "2023-01-05")]
    [InlineData("架空の投稿", null)]
    [InlineData("12345678_架空の投稿", null)]
    public void DateOf_ReadsLeadingDate(string key, string? date) => Assert.Equal(date, FolderFormats.DateOf(key));

    /// <summary>
    /// 新着の整理のファンサイト（2026-11-22 ユーザー指摘「fan サイトの整理が難しい。表示形式が作品ごとで、どの作者の作品かわかりづらい」・
    /// 同日の回答「作者ごとの見出しで分ける」）: 投稿を @tmp の下の作者のフォルダーごとに分ける。
    /// 2026-11-24 から、作者で分けるのは新着の整理のまとめ方「作者別」（作者のカード）。メディア別のカードの中は分けない。
    /// </summary>
    [Fact]
    public void InboxFan_GroupsPostsByAuthorFolder() => UiThread.Run(async () =>
    {
        for (var i = 0; i < 2; i++)
            Write($@"fan\@tmp\架空の作家A\20251109-架空の投稿_{i}.jpg");
        Write(@"fan\@tmp\作者^架空の作家B\20251108-架空の別の投稿_0.png");
        Write(@"fan\@tmp\20251107-架空の直下の投稿_0.png");
        Directory.CreateDirectory(_rootPath);
        _library.AddRoot(_rootPath);
        _library.ScanRoot(_library.GetRoots().Single());
        var shell = Shell();
        var fan = Fan;
        Assert.True(await shell.SaveMediaAsync(fan.Id, new MediaEditRequest(fan.Name, fan.Icon, fan.OpenAs, fan.Extensions, [new MediaFolder(RootId, "fan")], null)));
        shell.GroupBy = GroupBy.None; // 共通の表示はグループなし（実際の設定と同じ）

        shell.SelectedNav = shell.NavItems.Single(n => n.IsInbox);
        TestShell.EnterInboxMedia(shell, c => c.Label == fan.Name);
        Assert.Equal(3, shell.Works.Count);
        Assert.Empty(shell.Rows.OfType<GroupHeaderRow>()); // メディア別のカードの中は分けない

        shell.SetInboxGroupingCommand.Execute("author");
        Assert.Equal(new[] { "架空の作家A", "架空の作家B", AutoGrouping.NoAuthorFolderLabel }.Order(StringComparer.Ordinal),
            shell.Items.OfType<GroupCard>().Select(c => c.Label).Order(StringComparer.Ordinal));
    });

    /// <summary>
    /// 2026-11-23 ユーザー希望「ファンのグループを右クリックして削除できるようにしたい（アーティストごととか）」: 作者の見出しの右クリックの「ごみ箱へ」で、
    /// その作者の投稿をまとめてごみ箱へ移し、空になった作者のフォルダーも消す。ほかの作者はそのまま。Ctrl+Z で戻せる。
    /// </summary>
    [Fact]
    public void InboxFan_DeletesAnAuthorGroup_AndCanBeUndone() => UiThread.Run(async () =>
    {
        for (var i = 0; i < 2; i++)
            Write($@"fan\@tmp\架空の作家A\20251109-架空の投稿_{i}.jpg");
        for (var i = 0; i < 2; i++)
            Write($@"fan\@tmp\架空の作家A\20251110-架空の次の投稿_{i}.jpg");
        Write(@"fan\@tmp\架空の作家B\20251108-架空の別の投稿_0.png");
        Write(@"fan\@tmp\架空の作家B\20251108-架空の別の投稿_1.png");
        Directory.CreateDirectory(_rootPath);
        _library.AddRoot(_rootPath);
        _library.ScanRoot(_library.GetRoots().Single());
        var shell = Shell();
        var fan = Fan;
        Assert.True(await shell.SaveMediaAsync(fan.Id, new MediaEditRequest(fan.Name, fan.Icon, fan.OpenAs, fan.Extensions, [new MediaFolder(RootId, "fan")], null)));
        shell.SelectedNav = shell.NavItems.Single(n => n.IsInbox);
        shell.SetInboxGroupingCommand.Execute("author"); // 2026-11-24: 作者で分けるのは「作者別」（作者のカード）
        var card = shell.Items.OfType<GroupCard>().Single(c => c.Label == "架空の作家A");
        shell.PrepareCardMenu(card); // グループのカードも見出しも同じメニュー（CardMenu）
        Assert.Contains("架空の作家A", shell.CardDeleteText);
        Assert.True(shell.CardCanDelete);

        await shell.DeleteCardCommand.ExecuteAsync(null);
        shell.EndCardMenu(card);

        Assert.False(Directory.Exists(Path.Combine(_rootPath, @"fan\@tmp\架空の作家A"))); // 空になった作者のフォルダーも消す
        Assert.True(Directory.Exists(Path.Combine(_rootPath, @"fan\@tmp"))); // @tmp は残す
        Assert.Equal(["架空の作家B"], shell.Items.OfType<GroupCard>().Select(c => c.Label));
        Assert.True(shell.CanUndo);

        await shell.UndoCommand.ExecuteAsync(null);

        Assert.True(File.Exists(Path.Combine(_rootPath, @"fan\@tmp\架空の作家A\20251109-架空の投稿_0.jpg")));
        Assert.Contains(shell.Items.OfType<GroupCard>(), c => c.Label == "架空の作家A");
    });

    /// <summary>ファンサイトの作者のフォルダーのカード（グループのカード）の右クリックの「ごみ箱へ」で、その作者の投稿をまとめて消す。</summary>
    [Fact]
    public void FanMedia_DeletesAnAuthorCard() => UiThread.Run(async () =>
    {
        Library();
        var shell = Shell();
        var fan = Fan;
        Assert.True(await shell.SaveMediaAsync(fan.Id, new MediaEditRequest(fan.Name, fan.Icon, fan.OpenAs, fan.Extensions, [new MediaFolder(RootId, "fan")], null)));
        shell.SelectedNav = shell.NavItems.Single(n => n.Media?.Id == fan.Id);
        var card = shell.Items.OfType<GroupCard>().Single(c => c.Label == "別の架空の作家");
        shell.ContextSelectCommand.Execute(card);
        shell.PrepareCardMenu(card); // 2026-11-24: グループのカードもフォルダー・作者・タグと同じメニュー（CardMenu）
        Assert.StartsWith("このフォルダーの ", shell.CardSelectionText); // ファンサイトはフォルダーの階層
        Assert.StartsWith("「別の架空の作家」の ", shell.CardDeleteText);
        Assert.True(shell.CardCanOpen);
        Assert.True(shell.CardCanOpenInNewTab);

        await shell.DeleteCardCommand.ExecuteAsync(null);
        shell.EndCardMenu(card);

        Assert.False(Directory.Exists(Path.Combine(_rootPath, @"fan\別の架空の作家")));
        Assert.True(Directory.Exists(Path.Combine(_rootPath, @"fan\架空の作家")));
        Assert.DoesNotContain(shell.Items.OfType<GroupCard>(), c => c.Label == "別の架空の作家");
    });

    [Theory]
    [InlineData(@"5_fan\@tmp\hi\20251109-投稿", false, "hi")]
    [InlineData(@"5_fan\@tmp\作者^架空\20251109-投稿_1.png", false, "架空")]
    [InlineData(@"5_fan\@tmp\20251109-投稿.png", false, "作者のフォルダーなし")]
    [InlineData(@"5_fan\@tmp\hi", true, "hi")] // 投稿が 1 つだけの作者のフォルダーは、フォルダーごと 1 つの作品になる
    [InlineData(@"5_fan\@tmp\a\@tmp\b\投稿.png", false, "b")]
    [InlineData(@"5_fan\架空\投稿.png", false, null)]
    public void InboxAuthorLabel_IsTheFolderUnderTmp(string path, bool isFolder, string? label) =>
        Assert.Equal(label, AutoGrouping.InboxAuthorLabel(path, isFolder));

    [Fact]
    public void ChoosingFolders_GroupsPosts_AndShowsOneRowPerPost() => UiThread.Run(async () =>
    {
        Library();
        var shell = Shell();
        var fan = Fan;

        var saved = await shell.SaveMediaAsync(fan.Id, new MediaEditRequest(fan.Name, fan.Icon, fan.OpenAs, fan.Extensions, [new MediaFolder(RootId, "fan")], null));

        Assert.True(saved);
        Assert.Equal(FolderFormats.FanPostsId, _library.GetFolderPolicies().Own(RootId, "fan")!.FormatId); // 投稿ごとの形式を自動で付ける
        shell.GroupBy = GroupBy.None; // 共通の表示はグループなし（実際の設定と同じ）
        shell.SelectedNav = shell.NavItems.Single(n => n.Media?.Id == fan.Id);
        // まだ表示を変えていないファンサイトは、作者のフォルダーのカードで開き、入ると投稿の行（2026-11-11 ユーザー希望）。
        // 2026-11-22 からはフォルダーの階層（いちばん上は作者のフォルダーのカード）
        Assert.Equal((GroupBy.Tree, GroupDisplay.Folders), (shell.GroupBy, shell.GroupDisplay));
        Assert.Equal(["別の架空の作家", "架空の作家"], shell.Items.OfType<GroupCard>().Select(g => g.Label).Order(StringComparer.Ordinal));
        Assert.False(shell.IsPostView);
        shell.OpenItemCommand.Execute(shell.Items.OfType<GroupCard>().Single(g => g.Label == "架空の作家"));
        Assert.True(shell.IsPostView);
        Assert.Equal(2, shell.Items.Count);
        // 並び順は投稿の日付順（2026-11-11 ユーザー希望。日付は名前の頭から読む）
        Assert.Equal((SortBy.Date, false), (shell.SortBy, shell.SortDescending));
        Assert.Equal(["架空の夏の投稿", "架空の秋の投稿"], shell.Items.OfType<WorkRow>().Select(r => r.Title));
        // メディアごとの再走査（同日ユーザー希望）: ボタンが出て、押すと走査し直す（新しい投稿が増える）
        Assert.True(shell.ShowRescanMedia);
        Write(@"fan\架空の作家\2024-10-02_架空の新しい投稿_0.jpg");
        // メディアのフォルダーの外は読まない（同日ユーザー指示「走査するときはそのメディアだけを対象にして。全部走査しないで」）:
        // 外に足したファイルは入らず、外で消したファイルも見つからないにならない
        Write(@"写真\架空の外の写真.jpg");
        File.Delete(Path.Combine(_rootPath, @"写真\架空の写真.jpg"));
        await shell.RescanMediaCommand.ExecuteAsync(null);
        Assert.Contains(shell.Works, r => r.Title == "架空の新しい投稿");
        var outside = _library.ListWorks().Where(w => w.SourcePath.StartsWith("写真", StringComparison.Ordinal)).ToList();
        Assert.Equal([("架空の写真", Availability.Online)], outside.Select(w => (w.Title, w.Availability)));

        // 見出しで分けると（2026-11-22 から見出しで分けるのは日時・年齢区分）、見出しの下に投稿の行
        shell.SetGroupByCommand.Execute(GroupBy.Year);
        Assert.True(shell.IsPostView);
        Assert.False(shell.ShowCardList);
        Assert.False(shell.ShowDetailList);
        Assert.NotNull(shell.ListItems);
        var rows = shell.Works.OrderBy(r => r.Title, StringComparer.Ordinal).ToList();
        // 2026-11-27: 作者のフォルダーの中で分けたので、そのフォルダーの投稿だけ（「別の架空の作家」の冬の投稿は出さない）
        Assert.Equal(["架空の夏の投稿", "架空の新しい投稿", "架空の秋の投稿"], rows.Select(r => r.Title).Order(StringComparer.Ordinal));
        Assert.All(rows, r => Assert.EndsWith("年", r.GroupLabel)); // 投稿の日付の年ごと

        await shell.WhenPostFilesLoaded();
        var summer = rows.Single(r => r.Title == "架空の夏の投稿");
        Assert.Equal("2024/08/11", summer.PostDateText);
        Assert.Equal(4, summer.PostFiles!.Count); // 画像 3 枚と動画 1 本が 1 つの投稿
        Assert.StartsWith("2024/08/11 · 4 ファイル", summer.PostInfoText);
        Assert.Contains("2024-08-11_架空の夏の投稿_3.mp4", summer.PostFileChips);

        // 変えた表示はその作者のフォルダーに覚え、次も同じ（2026-11-27 から。ファンサイトのいちばん上はフォルダーの階層のまま）
        shell.SelectedNav = shell.NavItems.Single(n => n.Label == "メディア別");
        shell.SelectedNav = shell.NavItems.Single(n => n.Media?.Id == fan.Id);
        Assert.Equal(GroupBy.Tree, shell.GroupBy);
        shell.OpenItemCommand.Execute(shell.Items.OfType<GroupCard>().Single(g => g.Label == "架空の作家"));
        Assert.Equal(GroupBy.Year, shell.GroupBy);

        // 対象から外すと、自動で付けた形式も外す
        await shell.SaveMediaAsync(fan.Id, new MediaEditRequest(fan.Name, fan.Icon, fan.OpenAs, fan.Extensions, [], null));
        Assert.Null(_library.GetFolderPolicies().Own(RootId, "fan")?.FormatId);
    });

    /// <summary>
    /// 2026-11-13 ユーザー希望「混在のファイルもファンサイトとして見れるようにしてほしい」「画像と動画を同じ欄で並べてほしい」
    /// 「pngとzipが保存されるファンサイトがある」（決定「展開せずアプリで中を読む」「投稿のビューアのページ」）。
    /// </summary>
    [Fact]
    public void MixedPosts_OpenInTheViewer_WithZipContentsAndVideos() => UiThread.Run(async () =>
    {
        void Zip(string relative, params string[] entries)
        {
            var path = Path.Combine(_rootPath, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            using var archive = System.IO.Compression.ZipFile.Open(path, System.IO.Compression.ZipArchiveMode.Create);
            foreach (var entry in entries)
            {
                using var output = archive.CreateEntry(entry).Open();
                output.Write([1, 2, 3]);
            }
        }
        Write(@"fan\架空の作家\20250101-架空の差分_1.png");
        Zip(@"fan\架空の作家\20250101-架空の差分_2.zip", "01.png", "02.png");
        Zip(@"fan\架空の作家\20250102-架空の圧縮_1.zip", "01.png", "02.png", "03.mp4");
        Write(@"fan\架空の作家\20250103-架空の動き_1.png");
        Write(@"fan\架空の作家\20250103-架空の動き_2.mp4");
        Write(@"fan\架空の作家\20250103-架空の動き_3.mp4");
        _library.AddRoot(_rootPath);
        _library.ScanRoot(_library.GetRoots().Single());
        var shell = Shell();
        var fan = Fan;
        await shell.SaveMediaAsync(fan.Id, new MediaEditRequest(fan.Name, fan.Icon, fan.OpenAs, fan.Extensions, [new MediaFolder(RootId, "fan")], null));
        WorkRow Post(string title) => shell.Works.Single(r => r.Title.Contains(title, StringComparison.Ordinal));

        // 画像と ZIP の投稿: ZIP の中の画像も同じ並びのページ（ZIP は展開しない）
        await shell.OpenCommand.ExecuteAsync(Post("架空の差分"));
        Assert.Equal(3, shell.Viewer!.PageCount);
        Assert.Equal(["20250101-架空の差分_1.png", "20250101-架空の差分_2.zip"],
            Directory.GetFiles(Path.Combine(_rootPath, @"fan\架空の作家"), "20250101*").Select(Path.GetFileName).Order(StringComparer.Ordinal));

        // ZIP だけの投稿（前はアプリ内で開けなかった）: 中の画像と動画
        var zipOnly = Post("架空の圧縮");
        Assert.True(ShellViewModel.CanOpenInApp(zipOnly.Work));
        // カードの絵は ZIP の中の最初の画像
        Assert.Equal((ThumbnailMode.ZipFirstImage, @"fan\架空の作家\20250102-架空の圧縮_1.zip"), (zipOnly.Work.ThumbnailMode, zipOnly.Work.ThumbnailPath));
        await shell.OpenCommand.ExecuteAsync(zipOnly);
        Assert.Equal(3, shell.Viewer!.PageCount);
        Assert.True(shell.Viewer.HasVideoPages);

        // 動画の多い投稿でも、画像があればビューアで画像と動画を同じ並びに
        var moving = Post("架空の動き");
        Assert.Equal(MediaKind.Video, moving.Work.Kind);
        await shell.OpenCommand.ExecuteAsync(moving);
        Assert.Equal(3, shell.Viewer!.PageCount);
        Assert.True(shell.Viewer.HasVideoPages);
        shell.CloseViewerCommand.Execute(null);
    });

    [Fact]
    public void OtherMedia_KeepCardsAndDetails() => UiThread.Run(() =>
    {
        Library();
        var shell = Shell();
        shell.SelectedNav = shell.NavItems.Single(n => n.Label == "メディア別");
        Assert.False(shell.IsPostView);
        Assert.Equal(shell.IsGridView, shell.ShowCardList);
        return Task.CompletedTask;
    });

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
