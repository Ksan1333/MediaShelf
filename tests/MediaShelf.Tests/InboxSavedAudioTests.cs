using System.IO;
using MediaShelf.App.Services;
using MediaShelf.App.ViewModels;
using MediaShelf.Collecting;
using MediaShelf.Core.Platform;
using MediaShelf.Data;
using MediaShelf.Scanning;

namespace MediaShelf.Tests;

/// <summary>
/// 2026-11-29 ユーザー回答「音声に関しては1で」（ADR 0013）: 集めるで保存した音声作品（DLsite・ASMR Online）を、確かめるまで新着の整理に出す。
/// ファイルは保存先に置いたまま。保存の記録（collect.db）で見分け、「確認済みにする」で外す。名前はすべて架空。
/// </summary>
public sealed class InboxSavedAudioTests : IDisposable
{
    private static readonly DateTimeOffset Before = new(2026, 11, 12, 12, 0, 0, TimeSpan.FromHours(9)); // 引き継いだころにまとめて保存した日

    private readonly TempDirectory _temp = new();
    private readonly FakeVolumeCatalog _volumes = new();
    private readonly LibraryService _library;
    private readonly string _rootPath;
    private readonly string _data;

    public InboxSavedAudioTests()
    {
        _data = _temp.Combine("data");
        var database = new CatalogDatabase(Path.Combine(_data, "library.db"));
        database.Migrate();
        _library = new LibraryService(new CatalogStore(database), _volumes, new DirectoryWalker(new ZipInspector()));
        _rootPath = _temp.Combine("E", "Library");
        _volumes.Set("vol-e", _temp.Combine("E"));
    }

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools(); // collect.db の接続を閉じてから消す
        _temp.Dispose();
    }

    /// <summary>音声作品のフォルダー（中に mp3 のフォルダーと表紙）を作って、フルパスを返す。</summary>
    private string AudioWork(string relative)
    {
        var folder = Path.Combine(_rootPath, relative);
        Directory.CreateDirectory(Path.Combine(folder, "mp3"));
        File.WriteAllBytes(Path.Combine(folder, "mp3", "01 はじまり.mp3"), [1, 2, 3]);
        File.WriteAllBytes(Path.Combine(folder, "mp3", "02 おわり.mp3"), [1, 2, 3]);
        File.WriteAllBytes(Path.Combine(folder, "cover.jpg"), [1]);
        return folder;
    }

    /// <summary>MediaShelf が引き継いだ collect.db（clock を渡すと、保存した日時をその時刻にする）。</summary>
    private Store Collect(TimeProvider? clock = null)
    {
        var store = new Store(Path.Combine(_data, CollectImport.FileName), clock);
        CollectImport.MarkOwned(store);
        return store;
    }

    private ShellViewModel Shell()
    {
        var shell = TestShell.Flat(new ShellViewModel(_library, new NullOpener(), new Dialogs(),
            settings: new ViewSettingsStore(Path.Combine(_data, "settings.json")), dataDirectory: _data));
        shell.Reload();
        return shell;
    }

    private static List<string> InboxPaths(ShellViewModel shell)
    {
        shell.SelectedNav = shell.NavItems.Single(n => n.IsInbox);
        return [.. shell.Works.Select(w => w.Work.SourcePath)];
    }

    [Fact]
    public void Store_ReadsTheSavedFolders_OfTheSites_SinceTheDay()
    {
        var store = Collect();
        store.RecordSaved(Sources.AsmrOne, "RJ00000101", null, "架空の音声作品", @"E:\架空\6_voice\作者^架空のサークル\架空の音声作品");
        store.RecordSaved(Sources.Dlsite, "RJ00000101", null, "架空の音声作品", @"E:\架空\6_voice\作者^架空のサークル\架空の音声作品"); // ASMR Online は DLsite としても覚える
        store.RecordSaved(Sources.Dlsite, "RJ00000102", null, "架空の音声作品B", @"E:\架空\6_voice\Dlsite\[架空のサークル] 架空の音声作品B");
        store.RecordSaved(Sources.Pixiv, "90000001", null, "架空の投稿", @"E:\架空\5_fan\@tmp\架空の投稿者\1.jpg"); // ほかのサイトは出さない
        store.RecordSaved(Sources.Dlsite, "RJ00000103", null, "場所のない架空の作品", null);
        Collect(new FixedClock(Before)).RecordSaved(Sources.AsmrOne, "RJ00000104", null, "前に保存した架空の作品", @"E:\架空\6_voice\作者^架空のサークル\前の作品");

        var paths = store.GetSavedPathsSince(SavedForReview.SiteSources, SavedForReview.Since);

        Assert.Equal([@"E:\架空\6_voice\Dlsite\[架空のサークル] 架空の音声作品B", @"E:\架空\6_voice\作者^架空のサークル\架空の音声作品"],
            paths.Order(StringComparer.Ordinal));
        Assert.Empty(store.GetSavedPathsSince([], SavedForReview.Since));

        // 集めるを引き継いでいない（collect.db がない）なら読まず、collect.db も作らない
        var empty = _temp.Combine("空のデータ");
        Directory.CreateDirectory(empty);
        Assert.Empty(SavedForReview.ReadSavedPaths(empty)!);
        Assert.False(File.Exists(Path.Combine(empty, CollectImport.FileName)));
        Assert.Empty(SavedForReview.ReadSavedPaths(null)!);
    }

    [Fact]
    public void SavedFolders_MapToTheRoot_AndCoverTheWorksInside()
    {
        Directory.CreateDirectory(_rootPath);
        var rootId = _library.AddRoot(_rootPath).Root!.Id;
        var review = SavedForReview.FromPaths(
        [
            Path.Combine(_rootPath, @"6_voice\作者^架空のサークル\架空の音声作品"),
            _temp.Combine("外", "架空の外の作品"), // 登録フォルダーの外は除く
            _rootPath, // ルートそのものも除く
        ], _library.GetRoots());

        Assert.Equal(1, review.Count);
        Assert.True(review.Covers(rootId, @"6_voice\作者^架空のサークル\架空の音声作品"));
        Assert.True(review.Covers(rootId, @"6_VOICE\作者^架空のサークル\架空の音声作品\mp3\01 はじまり.mp3")); // 中のファイル・大文字小文字を問わない
        Assert.False(review.Covers(rootId, @"6_voice\作者^架空のサークル"));
        Assert.False(review.Covers(rootId, @"6_voice\作者^架空のサークル\架空の音声作品2")); // 名前の頭が同じだけのフォルダー
        Assert.False(review.Covers("ほかのルート", @"6_voice\作者^架空のサークル\架空の音声作品"));
        Assert.False(SavedForReview.Empty.Covers(rootId, @"6_voice\作者^架空のサークル\架空の音声作品"));
    }

    [Fact]
    public void SavedAudioWorks_StayInTheInbox_UntilMarkedReviewed() => UiThread.Run(async () =>
    {
        const string asmr = @"6_voice\作者^架空のサークル\架空の音声作品";
        const string dlsite = @"6_voice\Dlsite\[架空のサークルB] 架空の音声作品B";
        const string before = @"6_voice\作者^架空のサークル\前に保存した架空の音声作品";
        const string manual = @"6_voice\作者^架空のサークル\手で入れた架空の音声作品";
        var store = Collect();
        store.RecordSaved(Sources.AsmrOne, "RJ00000201", null, "架空の音声作品", AudioWork(asmr));
        store.RecordSaved(Sources.Dlsite, "RJ00000201", null, "架空の音声作品", Path.Combine(_rootPath, asmr));
        store.RecordSaved(Sources.Dlsite, "RJ00000202", null, "架空の音声作品B", AudioWork(dlsite));
        Collect(new FixedClock(Before)).RecordSaved(Sources.AsmrOne, "RJ00000203", null, "前に保存した架空の音声作品", AudioWork(before));
        AudioWork(manual); // 集めるで保存していない
        var manga = Path.Combine(_rootPath, @"2_manga\Dlsite\[架空のサークルB] 架空のマンガ");
        Directory.CreateDirectory(manga);
        File.WriteAllBytes(Path.Combine(manga, "001.png"), [1]);
        store.RecordSaved(Sources.Dlsite, "RJ00000204", null, "架空のマンガ", manga); // 音声作品ではない
        _library.AddRoot(_rootPath);
        _library.ScanRoot(_library.GetRoots().Single());
        var shell = Shell();

        var inbox = InboxPaths(shell);
        Assert.Contains(asmr, inbox);
        Assert.Contains(dlsite, inbox);
        Assert.DoesNotContain(before, inbox);
        Assert.DoesNotContain(manual, inbox);
        Assert.DoesNotContain(inbox, p => p.StartsWith(@"2_manga\", StringComparison.Ordinal));

        // 確認済みにすると新着の整理から外れる（ファイルはそのまま）。同じ位置の次の作品を選ぶ
        Assert.Equal(2, shell.Items.OfType<WorkRow>().Count()); // 新着が 1 つのメディアだけなので、カードを飛ばして作品を並べる
        var row = shell.Works.Single(w => w.Work.SourcePath == asmr);
        Assert.True(row.CanMarkReviewed);
        Assert.False(row.CanReturnToInbox);
        shell.SelectedItem = row;
        await shell.MarkReviewedCommand.ExecuteAsync(null);

        Assert.DoesNotContain(shell.Works, w => w.Work.SourcePath == asmr);
        Assert.Contains("確認済みにしました", shell.StatusText);
        Assert.True(Directory.Exists(Path.Combine(_rootPath, asmr, "mp3")));
        var reviewed = _library.ListWorks().Single(w => w.SourcePath == asmr);
        Assert.NotNull(reviewed.ReviewedAt);
        Assert.True(reviewed.AwaitsReview);
        Assert.False(reviewed.IsInInbox);
        Assert.Equal(dlsite, shell.SelectedWork?.Work.SourcePath);

        // 開き直しても外れたまま。右クリックの「新着の整理に戻す」で戻せる
        Assert.DoesNotContain(asmr, InboxPaths(Shell()));
        var again = new WorkRow(reviewed, "E", RootState.Online);
        Assert.True(again.CanReturnToInbox);
        Assert.False(again.CanMarkReviewed);
        await shell.ReturnToInboxCommand.ExecuteAsync(again);
        Assert.Contains(shell.Works, w => w.Work.SourcePath == asmr);
    });

    [Fact]
    public void NewlySavedAudio_ShowsInTheInbox_RightAfterTheSave() => UiThread.Run(async () =>
    {
        Directory.CreateDirectory(_rootPath);
        Collect();
        _library.AddRoot(_rootPath);
        var shell = Shell();
        shell.SavedIntakeDelay = TimeSpan.FromMilliseconds(10);
        Assert.Empty(InboxPaths(shell));

        const string saved = @"6_voice\作者^架空のサークル\新しく保存した架空の音声作品";
        var folder = AudioWork(saved);
        Collect().RecordSaved(Sources.AsmrOne, "RJ00000301", null, "新しく保存した架空の音声作品", folder); // 保存し終えたときに記録してから知らせる
        await shell.TakeInSavedAsync([folder]);
        await shell.WhenSavedTakenIn();

        Assert.Contains(saved, InboxPaths(shell));
        Assert.Contains(shell.Works, w => w.Work.SourcePath == saved && w.CanMarkReviewed);
    });

    private sealed class FixedClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now.ToUniversalTime();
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
