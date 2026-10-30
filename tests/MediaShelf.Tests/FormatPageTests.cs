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
/// v0.46.0 / v0.47.0: サイドバーの項目（v0.47.0 から設定で自分で足す。絞り方はフォルダー・種類・形式。新しい形式も足す。v0.46.0 は 2026-10-30 ユーザー希望: ファンサイトから落としたものだけを見る画面をサイドバーに。自分の形式も設定から足せるように一般化）と、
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

    private ShellViewModel Shell(IDialogService? dialogs = null) =>
        new(_library, new NullOpener(), dialogs ?? new NullDialogs(), settings: new ViewSettingsStore(_temp.Combine("data", "settings.json")));

    private static IReadOnlyList<string> Labels(ShellViewModel shell) => shell.NavItems.Select(n => n.Label).ToList();

    /// <summary>架空のライブラリ: ファンサイトの形式のフォルダー（投稿 2 件）、マンガ 2 冊（作者 A・B）、動画 1 本。</summary>
    private void Library()
    {
        var rootPath = _temp.Combine("E", "Library");
        _volumes.Set("vol-e", _temp.Combine("E"));
        Write(rootPath, @"5_fan\架空作者A\2024-08-11_架空の投稿_0.jpg");
        Write(rootPath, @"5_fan\架空作者A\2024-08-11_架空の投稿_1.jpg");
        Write(rootPath, @"5_fan\架空作者B\架空の投稿フォルダー\a.jpg");
        Write(rootPath, @"30_manga\架空作者A\架空のまんが 第1巻.zip");
        Write(rootPath, @"30_manga\架空作者B\別のまんが 第1巻.zip");
        Write(rootPath, @"10_video\架空の動画.mp4");
        var root = _library.AddRoot(rootPath).Root!;
        _library.SetFolderSetting(new FolderSetting(root.Id, "5_fan", null, null, FormatId: FolderFormats.FanPostsId));
        _library.ScanRoot(Assert.Single(_library.GetRoots()));
    }

    [Fact]
    public void SidebarItems_AreAddedFromTheSettings_FilterWorks_AndAreSaved()
    {
        Library();
        var dialogs = new SidebarDialogs();
        var shell = Shell(dialogs);
        shell.Reload();
        Assert.DoesNotContain(shell.NavItems, n => n.IsCustom); // 既定では何も足さない
        Assert.True(shell.HasNoSidebarItems);

        // 「項目を足す…」: 形式で絞る
        dialogs.Next = new SidebarItemRequest("ファン", null, [], FolderFormats.FanPostsId);
        shell.NewSidebarItemCommand.Execute(null);
        var labels = Labels(shell).ToList();
        Assert.Equal(labels.IndexOf("画像") + 1, labels.IndexOf("ファン"));
        shell.SelectedNav = shell.NavItems.Single(n => n.Label == "ファン");
        Assert.Equal(2, shell.Works.Count);
        Assert.All(shell.Works, w => Assert.StartsWith(@"5_fan\", w.Work.SourcePath, StringComparison.Ordinal));

        // フォルダー（場所で選ぶ）＋種類で絞る
        dialogs.Next = new SidebarItemRequest("作者Aのマンガ", _temp.Combine("E", "Library", "30_manga", "架空作者A"), [MediaKind.Manga], null);
        shell.NewSidebarItemCommand.Execute(null);
        shell.SelectedNav = shell.NavItems.Single(n => n.Label == "作者Aのマンガ");
        Assert.Equal("架空のまんが 第1巻", Assert.Single(shell.Works).Title);
        var row = shell.SidebarItemRows.Single(r => r.Label == "作者Aのマンガ");
        Assert.Equal(@"フォルダー: Library\30_manga\架空作者A ・ 種類: マンガ", row.ConditionText);
        Assert.False(row.CanMoveDown);

        // 種類だけ（フォルダーも形式も問わない）
        dialogs.Next = new SidebarItemRequest("動画だけ", null, [MediaKind.Video], null);
        shell.NewSidebarItemCommand.Execute(null);
        shell.SelectedNav = shell.NavItems.Single(n => n.Label == "動画だけ");
        Assert.Single(shell.Works);

        // 並べ替え: 上へ → サイドバーの順も変わる
        shell.MoveSidebarItemUpCommand.Execute(shell.SidebarItemRows.Single(r => r.Label == "動画だけ"));
        Assert.Equal(["ファン", "動画だけ", "作者Aのマンガ"], shell.NavItems.Where(n => n.IsCustom).Select(n => n.Label));

        // 変える…: 名前と絞り方。開いていた画面はそのまま
        shell.SelectedNav = shell.NavItems.Single(n => n.Label == "作者Aのマンガ");
        dialogs.Next = new SidebarItemRequest("マンガ全部", _temp.Combine("E", "Library", "30_manga"), [MediaKind.Manga], null);
        shell.EditSidebarItemCommand.Execute(shell.SidebarItemRows.Single(r => r.Label == "作者Aのマンガ"));
        Assert.Equal("マンガ全部", shell.SelectedNav.Label);
        Assert.Equal(2, shell.Works.Count);
        Assert.Equal(@"Library\30_manga\架空作者A", dialogs.LastInitial?.FolderPath is { } p ? Path.GetRelativePath(_temp.Combine("E"), p) : null);

        // 次の起動でも同じ並び・同じ絞り方
        var again = Shell(new SidebarDialogs());
        again.Reload();
        Assert.Equal(["ファン", "動画だけ", "マンガ全部"], again.NavItems.Where(n => n.IsCustom).Select(n => n.Label));
        again.SelectedNav = again.NavItems.Single(n => n.Label == "マンガ全部");
        Assert.Equal(2, again.Works.Count);

        // 外す: 開いていたら「すべて」に戻る
        shell.RemoveSidebarItemCommand.Execute(shell.SidebarItemRows.Single(r => r.Label == "マンガ全部"));
        Assert.DoesNotContain(shell.NavItems, n => n.Label == "マンガ全部");
        Assert.Equal("すべて", shell.SelectedNav.Label);
    }

    [Fact]
    public void SidebarItem_Input_IsChecked()
    {
        Library();
        var shell = Shell(new SidebarDialogs());
        shell.Reload();
        string? Error(SidebarItemRequest r) => shell.ValidateSidebarItem(r, null).Error;

        Assert.Contains("名前", Error(new(" ", null, [MediaKind.Video], null)));
        Assert.Contains("もうあります", Error(new("設定", null, [MediaKind.Video], null))); // ほかの項目と同じ名前
        Assert.Contains("1 つ以上", Error(new("何も選ばない", null, [], null)));
        Assert.Contains("ルート", Error(new("外のフォルダー", _temp.Combine("F", "ほか"), [], null)));
        Assert.Contains("ルート", Error(new("相対パス", "30_manga", [], null)));
        Assert.Null(Error(new("ルート全体", _temp.Combine("E", "Library"), [], null)));
        Assert.Null(Error(new("ファン", null, [], FolderFormats.FanPostsId)));
    }

    [Fact]
    public void NewFormat_IsAddedToTheSidebar_AndGoesAwayWithTheFormat_AndOldSettingsMove() => OnUiThread(async () =>
    {
        Library();
        // v0.46.0 の設定（形式の画面）は、同じ名前の項目に移る
        new ViewSettingsStore(_temp.Combine("data", "settings.json")).Save(new ViewSettings(SidebarFormats: [new(FolderFormats.FanPostsId, "ファン")]));
        var dialogs = new SidebarDialogs { Texts = new(["{タイトル}_{番号}", "架空の形式"]) };
        var shell = Shell(dialogs);
        shell.Reload();
        Assert.Equal("ファン", Assert.Single(shell.NavItems, n => n.IsCustom).Label);

        // 新しい形式を作ると、その形式の項目も足す（2026-10-30 ユーザー決定）
        await shell.CreateFolderFormatCommand.ExecuteAsync(null);
        Assert.Equal(["ファン", "架空の形式"], shell.NavItems.Where(n => n.IsCustom).Select(n => n.Label));
        Assert.Contains("サイドバーに「架空の形式」を足しました", shell.StatusText);
        shell.SelectedNav = shell.NavItems.Single(n => n.Label == "架空の形式");
        Assert.True(shell.ShowEmpty);
        Assert.Contains("合う作品はまだありません（形式: 架空の形式）", shell.EmptyMessage);

        // 形式を消すと、その項目も外す
        dialogs.ConfirmResult = true;
        await shell.DeleteFolderFormatCommand.ExecuteAsync(shell.FolderFormatRows.Single(r => r.Name == "架空の形式"));
        Assert.Equal(["ファン"], shell.NavItems.Where(n => n.IsCustom).Select(n => n.Label));
    });

    /// <summary>アプリと同じく、画面のスレッド（await のあとも同じスレッドに戻る）で動かす。サイドバーの一覧はそのスレッドでしか変えられない。</summary>
    private static void OnUiThread(Func<Task> body)
    {
        Exception? error = null;
        var thread = new Thread(() =>
        {
            SynchronizationContext.SetSynchronizationContext(new System.Windows.Threading.DispatcherSynchronizationContext());
            var frame = new System.Windows.Threading.DispatcherFrame();
            body().ContinueWith(t => { error = t.Exception?.GetBaseException(); frame.Continue = false; }, TaskScheduler.FromCurrentSynchronizationContext());
            System.Windows.Threading.Dispatcher.PushFrame(frame);
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        if (error is not null)
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(error).Throw();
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

    /// <summary>v0.48.0（2026-10-30 ユーザー決定）: 標準のライブラリは最初「すべて・動画・マンガ・音声」だけ。ほかは設定で出し入れし、次の起動でも残る。</summary>
    [Fact]
    public void LibraryItems_StartFew_AndAreTurnedOnAndOffInTheSettings()
    {
        Library();
        var shell = Shell();
        shell.Reload();
        IReadOnlyList<string> Shown(ShellViewModel s) =>
            s.NavView.Cast<NavItem>().Where(n => n.Section == "ライブラリ").Select(n => n.Label).ToList();
        Assert.Equal(["すべて", "動画", "マンガ", "音声"], Shown(shell));
        Assert.Equal(["動画", "マンガ", "音声"], shell.LibraryToggles.Where(t => t.IsShown).Select(t => t.Label));

        shell.LibraryToggles.Single(t => t.Label == "画像").IsShown = true;
        Assert.Equal(["すべて", "動画", "マンガ", "音声", "画像"], Shown(shell));
        shell.SelectedNav = shell.NavItems.Single(n => n.Label == "動画");
        shell.LibraryToggles.Single(t => t.Label == "動画").IsShown = false;
        Assert.Equal("すべて", shell.SelectedNav.Label); // 開いていた項目を隠したら「すべて」へ
        Assert.Equal(["すべて", "マンガ", "音声", "画像"], Shown(shell));

        var again = Shell();
        Assert.Equal(["すべて", "マンガ", "音声", "画像"], Shown(again));
        Assert.False(again.LibraryToggles.Single(t => t.Label == "動画").IsShown);
    }

    /// <summary>v0.50.0（2026-10-30 ユーザー決定「束をマンガにするだけ」）: 番号で束ねた画像の投稿はマンガになり、番号の順のページとして開く。</summary>
    [Fact]
    public void NumberedPost_IsAManga_AndOpensAsPagesInNumberOrder()
    {
        var rootPath = _temp.Combine("E", "Library");
        Write(rootPath, @"5_fan\架空作者A\2024-08-11_架空の投稿_10.jpg");
        Write(rootPath, @"5_fan\架空作者A\2024-08-11_架空の投稿_2.jpg");
        Write(rootPath, @"5_fan\架空作者A\2024-08-11_架空の投稿_1.jpg");
        Library();
        var post = _library.ListWorks().Single(w => w.SourcePath == @"5_fan\架空作者A\2024-08-11_架空の投稿");

        Assert.Equal((MediaKind.Manga, WorkUnit.Group), (post.Kind, post.Unit));
        Assert.True(ShellViewModel.CanOpenInApp(post));
        var (book, error) = _library.OpenBook(post, _library.GetRoots());
        Assert.Null(error);
        using (book)
            Assert.Equal(["0", "1", "2", "10"], book!.Pages.Select(p => Path.GetFileNameWithoutExtension(p).Split('_')[^1]));
    }

    /// <summary>v0.48.0（2026-10-30 ユーザー決定）: 形式の項目（ファンなど）は、おまかせのとき親フォルダー（作者）ごとに見出しで分ける。</summary>
    [Fact]
    public void FormatItem_IsGroupedByTheParentFolder()
    {
        Library();
        var dialogs = new SidebarDialogs { Next = new SidebarItemRequest("ファン", null, [], FolderFormats.FanPostsId) };
        var shell = Shell(dialogs);
        shell.Reload();
        shell.ColumnCount = 4;
        shell.GroupBy = GroupBy.Auto;
        shell.NewSidebarItemCommand.Execute(null);

        shell.SelectedNav = shell.NavItems.Single(n => n.Label == "ファン");

        Assert.Equal(["架空作者A", "架空作者B"], shell.Rows.OfType<GroupHeaderRow>().Select(h => h.Label));
    }

    private static void Write(string root, string relative)
    {
        var path = Path.Combine(root, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        if (path.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
        {
            // マンガ: 画像の入った ZIP
            using var zip = System.IO.Compression.ZipFile.Open(path, System.IO.Compression.ZipArchiveMode.Create);
            using var entry = zip.CreateEntry("001.jpg").Open();
            entry.Write([1, 2, 3]);
            return;
        }
        File.WriteAllBytes(path, [1, 2, 3, (byte)relative.Length]);
    }

    private sealed class NullOpener : IFileOpener
    {
        public OpenResult Open(string fullPath) => OpenResult.Opened;

        public OpenResult Reveal(string fullPath) => OpenResult.Opened;
    }

    private sealed class SidebarDialogs : IDialogService
    {
        public SidebarItemRequest? Next { get; set; }

        public SidebarItemRequest? LastInitial { get; private set; }

        public Queue<string> Texts { get; init; } = [];

        public bool ConfirmResult { get; set; }

        public string? PickFolder(string title) => null;

        public string? PromptRename(string heading, string currentName, string? extension, Func<string, RenamePreview> preview) => null;

        public bool Confirm(string heading, string message, IReadOnlyList<string> details, string confirmText) => ConfirmResult;

        public string? PromptText(string heading, string message, string initial, string confirmText,
            IReadOnlyList<string> suggestions, Func<string, string?> validate) => Texts.TryDequeue(out var text) ? text : null;

        public SidebarItemRequest? EditSidebarItem(string heading, SidebarItemRequest initial, IReadOnlyList<FolderFormat> formats,
            Func<SidebarItemRequest, string?> validate)
        {
            LastInitial = initial;
            Assert.Null(Next is null ? null : validate(Next)); // 画面の検査を通る入力だけを渡す
            return Next;
        }
    }

    private sealed class NullDialogs : IDialogService
    {
        public string? PickFolder(string title) => null;

        public string? PromptRename(string heading, string currentName, string? extension, Func<string, RenamePreview> preview) => null;

        public bool Confirm(string heading, string message, IReadOnlyList<string> details, string confirmText) => false;
    }
}
