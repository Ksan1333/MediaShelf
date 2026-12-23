using System.IO;
using MediaShelf.App;
using MediaShelf.App.Services;
using MediaShelf.App.ViewModels;
using MediaShelf.Core.Catalog;
using MediaShelf.Core.Features;
using MediaShelf.Core.Model;
using MediaShelf.Data;
using MediaShelf.Organizing;
using MediaShelf.Platform;
using MediaShelf.Scanning;

namespace MediaShelf.Tests;

/// <summary>容量を減らす変換の、ライブラリの側（docs/design/features/shrink.md）。変換するものは偽物で、E のドライブごと登録した形で確かめる。</summary>
[Collection(ViewCollection.Name)]
public sealed class ShrinkLibraryTests : IDisposable
{
    private readonly TempDirectory _temp = new();
    private readonly FakeVolumeCatalog _volumes = new();
    private readonly CatalogStore _store;
    private readonly LibraryService _library;
    private readonly FakeShrinker _shrinker = new();
    private VideoInfo _video = new(100, 1920, 1080, 24_000_000, "h264");
    private readonly string _drive;

    public ShrinkLibraryTests()
    {
        _drive = Directory.CreateDirectory(_temp.Combine("E")).FullName;
        _volumes.Set("vol-e", _drive);
        var database = new CatalogDatabase(_temp.Combine("data", "library.db"));
        database.Migrate();
        _store = new CatalogStore(database);
        _library = new LibraryService(_store, _volumes, new DirectoryWalker(new ZipInspector()), new FakeRecycleBin(), new OperationJournal(_temp.Combine("data", "journal", "operations.jsonl")))
        {
            ShrinkerFactory = () => _shrinker,
            VideoReaderFactory = () => new FakeVideoReader(_video),
        };
    }

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        _temp.Dispose();
    }

    /// <summary>元の 4 分の 1 の大きさのファイルを作る。</summary>
    private sealed class FakeShrinker : IShrinker
    {
        public string Extension { get; set; } = ".mp4";

        public string? Problem { get; set; }

        public Action<string>? Before { get; set; }

        public ShrinkFit? Fit { get; private set; }

        public ShrinkResult Convert(string source, string output, ShrinkKind kind, (double Start, double Seconds)? from, IProgress<double>? progress, CancellationToken cancel, ShrinkFit? fit)
        {
            Fit = fit;
            Before?.Invoke(source);
            cancel.ThrowIfCancellationRequested();
            if (Problem is not null)
                return new(null, 0, Problem);
            var path = output + (kind == ShrinkKind.Picture ? ".webp" : Extension);
            File.WriteAllBytes(path, new byte[new FileInfo(source).Length / 4]);
            return new(path, new FileInfo(path).Length, null);
        }

        public byte[] Png { get; set; } = [];

        public byte[]? Frame(string path, double seconds, CancellationToken cancel) => Png;
    }

    private sealed class FakeVideoReader(VideoInfo video) : IVideoReader
    {
        public VideoInfo? Probe(string path, CancellationToken cancel) => video;

        public IReadOnlyList<byte[]?> Frames(string path, IReadOnlyList<double> seconds, CancellationToken cancel) => [];
    }

    private string Write(string relative, int size = 4000)
    {
        var path = Path.Combine(_drive, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var bytes = new byte[size];
        new Random(relative.Length).NextBytes(bytes);
        File.WriteAllBytes(path, bytes);
        File.SetLastWriteTimeUtc(path, new DateTime(2020, 5, 4, 3, 2, 0, DateTimeKind.Utc));
        return path;
    }

    private void Register(params (string Folder, FolderHandling Handling)[] kept)
    {
        Assert.Null(_library.AddRoot(_drive).Error);
        var root = _library.GetRoots().Single();
        foreach (var (folder, handling) in kept)
            _store.SetFolderSetting(new FolderSetting(root.Root.Id, folder, handling, null));
        _library.ScanRoot(root);
        Watched(Directory.EnumerateFiles(_drive, "*", SearchOption.AllDirectories));
    }

    /// <summary>見張りで正常と分かったことにする（中身は見本なので、本物の調べ方では開けない）。</summary>
    private void Watched(IEnumerable<string> paths) => _store.SaveWatchedFiles([.. paths.Select(p => new FileInfo(p)).Select(f =>
        new WatchedFile(f.FullName, f.Length, FileWatcher.StampOf(f.LastWriteTimeUtc), "指紋" + f.Name, WatchState.Ok, DateTime.UtcNow, DateTime.UtcNow))]);

    private WorkSummary Work(string title) => _store.ListWorks(null).Single(w => w.Title == title);

    private ShrinkRun Shrink(string path, ShrinkKind kind = ShrinkKind.Video) => _library.Shrink([path], kind, () => false);

    [Fact]
    public void Converted_KeepsTheWork_AndTheOriginalComesBack()
    {
        var source = Write(@"動画\架空の旅.mov");
        var bytes = File.ReadAllBytes(source);
        Register();
        var before = Work("架空の旅");
        Assert.Null(_library.SetTagsForWorks([before], ["旅行"], []));
        var index = new IndexStore(_temp.Combine("data", IndexStore.FileName));
        var info = new FileInfo(source);
        index.SaveTranscript(new(CatalogStore.PathKey(source), source, info.Length, FileWatcher.StampOf(info.LastWriteTimeUtc), TextState.Done, "見本", DateTime.UtcNow, 1), [new(0, 1000, "海へ行きました")]);

        var run = Shrink(source);
        Assert.Empty(run.Failed);
        var job = Assert.Single(run.Done);
        var made = Path.Combine(_drive, @"動画\架空の旅.mp4");
        var kept = Path.Combine(_drive, @"変換前\動画\架空の旅.mov");
        Assert.False(File.Exists(source));
        Assert.Equal((1000, bytes.Length), (new FileInfo(made).Length, (int)new FileInfo(kept).Length));
        Assert.Equal(info.LastWriteTimeUtc, File.GetLastWriteTimeUtc(made));
        var after = Work("架空の旅");
        Assert.Equal((before.Id, @"動画\架空の旅.mp4", 1000L), (after.Id, after.SourcePath, after.SizeBytes));
        Assert.Contains("旅行", after.Tags);
        Assert.Equal("海へ行きました", Assert.Single(_library.GetTranscript(made)!.Value.Lines).Text);
        Assert.Equal(1000, _library.GetTranscript(made)!.Value.Info.Size);

        // 走査しても、元のファイルは作品にならず、同じ作品のまま
        _library.ScanRoot(_library.GetRoots().Single());
        Assert.Equal(before.Id, Assert.Single(_store.ListWorks(null)).Id);

        Assert.Empty(_library.RestoreOriginals([job.Id]).Failed);
        Assert.Equal(bytes, File.ReadAllBytes(source));
        Assert.False(File.Exists(made));
        Assert.Equal([KeptOriginals.Marker], Directory.EnumerateFiles(Path.Combine(_drive, "変換前"), "*", SearchOption.AllDirectories).Select(Path.GetFileName));
        after = Work("架空の旅");
        Assert.Equal((before.Id, @"動画\架空の旅.mov", 4000L), (after.Id, after.SourcePath, after.SizeBytes));
        Assert.Contains("旅行", after.Tags);
        Assert.Equal(4000, _library.GetTranscript(source)!.Value.Info.Size);
        Assert.Equal(WatchState.Ok, _store.GetWatchedFile(source)!.State); // 正常と分かっていることも戻る
        Assert.Empty(_library.GetKeptOriginals().Kept);
    }

    [Fact]
    public void SameExtension_AndRenamedAfterwards_AlsoComeBack()
    {
        var source = Write("架空の海.mp4");
        var bytes = File.ReadAllBytes(source);
        Register();
        var job = Assert.Single(Shrink(source).Done);
        Assert.Equal(1000, new FileInfo(source).Length);
        var work = Work("架空の海");
        Assert.Null(_library.ApplyName(work, _library.GetRoots(), "架空の山"));
        Assert.Equal(Path.Combine(_drive, "架空の山.mp4"), Assert.Single(_library.GetKeptOriginals().Kept).MadeFullPath); // 一覧から開くのも、今の名前のもの
        Assert.Empty(_library.RestoreOriginals([job.Id]).Failed);
        Assert.Equal(bytes, File.ReadAllBytes(Path.Combine(_drive, "架空の山.mp4"))); // 今の名前のまま、中身だけ戻る
        Assert.Equal((work.Id, 4000L), (Work("架空の山").Id, Work("架空の山").SizeBytes));
    }

    [Fact]
    public void FailedConversion_LeavesTheOriginal_AndIsNotOfferedAgain()
    {
        var source = Write("架空の旅.mov");
        var bytes = File.ReadAllBytes(source);
        Register();
        Assert.Single(_library.FindShrinkable([]).Candidates);
        _shrinker.Problem = "変換したものの長さが違います（10.0 秒 → 4.0 秒）";
        Assert.Equal(_shrinker.Problem, Assert.Single(Shrink(source).Failed).Problem);
        Assert.Equal(bytes, File.ReadAllBytes(source));
        var survey = _library.FindShrinkable([]);
        Assert.Equal((0, 1), (Assert.Single(survey.Candidates).Saving, survey.Refused)); // 別の型（AV1）では、まだ試していない
        Assert.True(survey.Candidates[0].SmallerSaving > 0);

        _shrinker.Problem = null;
        _shrinker.Before = path => File.AppendAllText(path, "途中で変わった");
        Assert.Equal("変換している間に、元のファイルが変わりました", Assert.Single(Shrink(source).Failed).Problem);
        _shrinker.Before = null;
        _library.OpenChecker = (_, _) => null; // 変わったので、変換の前に調べ直す
        Write("架空の旅.mp4");
        Assert.Equal("「架空の旅.mp4」がもうあります", Assert.Single(Shrink(source).Failed).Problem);
        Assert.True(File.Exists(source));
        Assert.Empty(_library.GetKeptOriginals().Kept);
        Assert.Empty(Directory.EnumerateFiles(Path.Combine(_drive, "変換前", ".途中")));
    }

    [Fact]
    public void Candidates_AreFilesThatMayChange_CheckedOrNot_ButNotBrokenOnes()
    {
        Write(@"動画\大きい.mov", 9000);
        Write(@"動画\小さい.mov", 5000);
        Write(@"保管\残す.mov");
        Write(@"ゲーム\架空のゲーム\game.exe");
        Write(@"ゲーム\架空のゲーム\背景.png");
        Write(@"絵\架空の絵.png");
        Register(("保管", FolderHandling.Keep));
        var late = Write(@"動画\まだ調べていない.mov", 3000);
        var broken = new FileInfo(Write(@"動画\壊れた疑い.mov"));
        _store.SaveWatchedFiles([new(broken.FullName, broken.Length, FileWatcher.StampOf(broken.LastWriteTimeUtc), "前の指紋", WatchState.Broken, DateTime.UtcNow, null)]);
        _library.ScanRoot(_library.GetRoots().Single());
        var survey = _library.FindShrinkable([]);
        Assert.Equal(["大きい.mov", "小さい.mov", "まだ調べていない.mov", "架空の絵.png"], survey.Candidates.Select(c => Path.GetFileName(c.Path)));
        Assert.Equal((1, 2), (survey.Broken, survey.Protected));
        Assert.Equal(["架空の絵.png"], _library.FindShrinkable([Path.Combine(_drive, "絵")]).Candidates.Select(c => Path.GetFileName(c.Path)));
        Assert.Contains("保管", Assert.Single(Shrink(Path.Combine(_drive, @"保管\残す.mov")).Failed).Problem);

        // まだ調べていないものは、変換の前に確かめる。開けなければ元のまま残し、次からは出さない
        Assert.Contains("壊れた疑い", Assert.Single(Shrink(broken.FullName).Failed).Problem);
        _library.OpenChecker = (_, _) => "途中で切れています";
        Assert.Contains("途中で切れています", Assert.Single(Shrink(late).Failed).Problem);
        Assert.True(File.Exists(late));
        Assert.Equal(2, _library.FindShrinkable([]).Broken);
        _library.OpenChecker = (_, _) => null;
        var fresh = Write(@"動画\調べずに変換.mov");
        _library.ScanRoot(_library.GetRoots().Single());
        Assert.Single(Shrink(fresh).Done);

        // 1 枚の絵も同じ（フォルダーの作品の中でも、作品はそのまま）
        var picture = Path.Combine(_drive, @"絵\架空の絵.png");
        Assert.Single(Shrink(picture, ShrinkKind.Picture).Done);
        Assert.True(File.Exists(Path.ChangeExtension(picture, ".webp")));
        Assert.DoesNotContain(_library.FindShrinkable([]).Candidates, c => c.IsPicture);
    }

    [Fact]
    public void Originals_AreDeletedOnlyWhenTheConvertedFileIsThere()
    {
        var (one, two) = (Write("架空の一.mov"), Write("架空の二.mov"));
        Register();
        var run = _library.Shrink([one, two], ShrinkKind.Video, () => false);
        Assert.Equal(2, run.Done.Count);
        Assert.Equal((2, 0L), (_library.GetKeptOriginals().Kept.Count, _library.GetKeptOriginals().Freed));
        File.Delete(Path.ChangeExtension(two, ".mp4"));
        var (freed, failed) = _library.DeleteOriginals([.. run.Done.Select(j => j.Id)]);
        Assert.Equal(3000, freed);
        Assert.Equal("架空の二.mov", Assert.Single(failed).Name);
        Assert.Equal(3000, _library.GetKeptOriginals().Freed);
        Assert.Equal([Path.Combine(_drive, @"変換前\架空の二.mov")], _library.GetKeptOriginals().Kept.Select(k => k.FullPath));
        Assert.Empty(_library.RestoreOriginals([run.Done[1].Id]).Failed); // 変換したものをなくしても、元に戻せる
        Assert.True(File.Exists(two));
    }

    private sealed class Dialogs : IDialogService
    {
        public List<string> Asked { get; } = [];

        public string? PickFolder(string title) => null;

        public string? PromptRename(string heading, string currentName, string? extension, Func<string, RenamePreview> preview) => null;

        public bool Confirm(string heading, string message, IReadOnlyList<string> details, string confirmText)
        {
            Asked.Add(heading);
            return true;
        }
    }

    [Fact]
    public async Task Page_Converts_UndoBringsTheOriginalBack_AndDeletingWaitsForTheDays()
    {
        var source = Write("架空の旅.mov");
        var bytes = File.ReadAllBytes(source);
        Register();
        _shrinker.Png = Png();
        var dialogs = new Dialogs();
        var shell = new ShellViewModel(_library, new ShellFileOpener(_ => null), dialogs, settings: new ViewSettingsStore(_temp.Combine("data", "settings.json")));
        TestShell.Flat(shell);
        shell.Reload();
        shell.SetFeature(Feature.Shrink, false);
        Assert.DoesNotContain(shell.CareCards, c => c.Page == ShellViewModel.ShrinkLabel);
        shell.SetFeature(Feature.Shrink, true);
        shell.SelectedNav = shell.NavItems.Single(n => n.IsCare);
        var card = shell.CareCards.Single(c => c.Page == ShellViewModel.ShrinkLabel);
        Assert.Equal(("まだ調べていません", "調べる"), (card.State, card.Action));
        await shell.RunCareCommand.ExecuteAsync(card);
        Assert.True(shell.IsShrinkPage);
        Assert.StartsWith("約 ", shell.ShrinkHeading);
        var row = Assert.Single(shell.ShrinkRows);
        Assert.Equal(("架空の旅.mov", "H.264・24 Mbps・1920×1080", false), (row.Name, row.InfoText, shell.CanShrinkChosen));

        await shell.TryShrinkCommand.ExecuteAsync(null);
        Assert.True(shell.HasTrial);
        Assert.Equal("別の場面で試す", shell.TrialAction);
        Assert.Equal(bytes, File.ReadAllBytes(source));

        shell.AllShrinkChosen = true;
        Assert.Equal("選んだ 1 件を変換…", shell.ShrinkChosenText);
        dialogs.Asked.Clear();
        await shell.ShrinkChosenCommand.ExecuteAsync(null);
        Assert.Equal(["1 件を変換しますか？"], dialogs.Asked);
        Assert.Empty(shell.ShrinkRows);
        Assert.Equal(("あと 30 日", false), (Assert.Single(shell.KeptOriginals).StateText, shell.CanDeleteOriginals));
        // ダブルクリックで開くのは変換したもの、右クリックの「変換前を開く」は残した元のファイル（2026-12-21 ユーザー希望）
        var keptRow = shell.KeptOriginals.Single();
        Assert.Equal((Path.Combine(_drive, "架空の旅.mp4"), Path.Combine(_drive, @"変換前\架空の旅.mov")), (keptRow.FilePath, keptRow.OriginalPath));
        Assert.Null(keptRow.Thumbnail); // 絵を作る道具がないときは、頼まずに空のまま
        shell.SelectedNav = shell.NavItems.First(n => n.IsGallery && n.Label == "動画");
        Assert.Equal("架空の旅.mp4", Assert.Single(shell.Works).Work.SourcePath);

        await shell.UndoCommand.ExecuteAsync(null);
        Assert.Equal(bytes, File.ReadAllBytes(source));
        Assert.Equal("架空の旅.mov", Assert.Single(shell.Works).Work.SourcePath);
        Assert.False(shell.HasKeptOriginals);

        // 日数がたつまでは消せない
        var job = Assert.Single(Shrink(source).Done);
        _store.SaveShrinkJob(job with { MadeAtUtc = DateTime.UtcNow.AddDays(-31) });
        await shell.LoadKeptOriginalsAsync();
        Assert.Equal("30 日たった 1 件を消す…", shell.DeleteOriginalsText);
        shell.ShrinkKeep = ShellViewModel.ShrinkKeepOptions.Single(o => o.Days == 90);
        await shell.ShrinkLoading;
        Assert.False(shell.CanDeleteOriginals);
        shell.ShrinkKeep = ShellViewModel.ShrinkKeepOptions.Single(o => o.Days == 7);
        await shell.ShrinkLoading;
        await shell.DeleteOriginalsCommand.ExecuteAsync(null);
        Assert.False(shell.HasKeptOriginals);
        Assert.False(File.Exists(Path.Combine(_drive, @"変換前\架空の旅.mov")));
        Assert.StartsWith("これまでに空けた大きさ", shell.ShrinkFreedText);
    }

    /// <summary>2026-12-23 ユーザー希望「元に戻さずすべて削除するボタンがほしい」: 日数を待たずに、確かめてから全部消す。変換したものは残る。</summary>
    [Fact]
    public async Task Page_DeletesAllOriginals_WithoutWaitingForTheDays()
    {
        var source = Write("架空の旅.mov");
        Register();
        var dialogs = new Dialogs();
        var shell = new ShellViewModel(_library, new ShellFileOpener(_ => null), dialogs, settings: new ViewSettingsStore(_temp.Combine("data", "settings.json")));
        shell.Reload();
        shell.SetFeature(Feature.Shrink, true);
        Assert.False(shell.CanDeleteAllOriginals);
        var again = Assert.Single(Shrink(source).Done);
        await shell.LoadKeptOriginalsAsync();
        Assert.Equal((false, true), (shell.CanDeleteOriginals, shell.CanDeleteAllOriginals));
        dialogs.Asked.Clear();
        await shell.DeleteAllOriginalsCommand.ExecuteAsync(null);
        Assert.Equal(["元のファイル 1 件を完全に消しますか？"], dialogs.Asked);
        Assert.False(shell.HasKeptOriginals);
        Assert.False(File.Exists(Path.Combine(_drive, again.KeptPath)));
        Assert.True(File.Exists(Path.Combine(_drive, again.MadePath)));
        Assert.Equal("元のファイル 1 件を消しました", shell.StatusText);
    }

    /// <summary>
    /// 2026-12-21 ユーザー「4K 動画もあると思うんだけど、ディスプレイ性能的にそこまで描けてない気がする」:
    /// 「画面の大きさまで縮める」を入れると、4K のままでは減らない動画も候補に出て、縮める先を変換に渡す。設定に覚える。
    /// </summary>
    [Fact]
    public async Task Page_FitsBigVideosToTheScreen_WhenAsked()
    {
        _video = new(100, 3840, 2160, 25_000_000, "h264"); // 4K のままなら、2 割も減らない
        Write("架空の 4K.mp4");
        Register();
        var settings = new ViewSettingsStore(_temp.Combine("data", "settings.json"));
        var before = ShellViewModel.ScreenSize;
        ShellViewModel.ScreenSize = () => new(2560, 1440);
        try
        {
            var shell = new ShellViewModel(_library, new ShellFileOpener(_ => null), new Dialogs(), settings: settings);
            TestShell.Flat(shell);
            shell.Reload();
            shell.SetFeature(Feature.Shrink, true);
            shell.SelectedNav = shell.NavItems.Single(n => n.IsShrink);
            await shell.ToggleShrinkCommand.ExecuteAsync(null);
            Assert.Empty(shell.ShrinkRows);
            Assert.Equal(("画面の大きさまで縮める（2560×1440 まで）", true, false), (shell.ShrinkFitText, shell.CanFitShrink, shell.ShrinkFitScreen));

            shell.ShrinkFitScreen = true; // 調べ直さずに、見込みが変わる
            var row = Assert.Single(shell.ShrinkRows);
            Assert.Equal("H.264・25 Mbps・3840×2160 → 2560×1440", row.InfoText);
            Assert.True(settings.Load().ShrinkFitScreen);

            shell.AllShrinkChosen = true;
            await shell.ShrinkChosenCommand.ExecuteAsync(null);
            Assert.Equal(new ShrinkFit(2560, 1440), _shrinker.Fit);

            shell.ChooseShrinkKindCommand.Execute(shell.ShrinkKinds.Single(k => k.Kind == ShrinkKind.Picture));
            Assert.False(shell.CanFitShrink); // 画像は縮めない
        }
        finally
        {
            ShellViewModel.ScreenSize = before;
        }
    }

    /// <summary>
    /// 2026-12-23 ユーザー「容量を減らすの元に戻せるもののところをダブルクリックしても開けない」:
    /// 既定のアプリが MediaShelf 自身のときは、アプリの中で開く。閉じると「容量を減らす」に戻る。
    /// </summary>
    [Fact]
    public void Page_DoubleClickOpensInTheApp_WhenMediaShelfIsTheDefaultApp() => UiThread.Run(async () =>
    {
        var picture = Write(@"絵\架空の絵.png");
        Register();
        Assert.Single(Shrink(picture, ShrinkKind.Picture).Done);
        var started = new List<string>();
        var opener = new ShellFileOpener(info => { started.Add(info.FileName); return null; }, _ => @"C:\架空\MediaShelf.exe");
        var shell = new ShellViewModel(_library, opener, new Dialogs(), settings: new ViewSettingsStore(_temp.Combine("data", "settings.json")));
        TestShell.Flat(shell);
        shell.Reload();
        shell.SetFeature(Feature.Shrink, true);
        var view = new MediaShelf.App.Views.ShellView { DataContext = shell };
        shell.SelectedNav = shell.NavItems.Single(n => n.IsShrink);
        await shell.ShrinkLoading;
        UiThread.Layout(view, 1280, 1400);
        var row = Assert.Single(shell.KeptOriginals);
        var name = Descendants(view).OfType<System.Windows.Controls.TextBlock>().First(t => t.DataContext == row && t.Text == row.Name);
        var press = new System.Windows.Input.MouseButtonEventArgs(System.Windows.Input.Mouse.PrimaryDevice, 0, System.Windows.Input.MouseButton.Left) { RoutedEvent = System.Windows.Input.Mouse.MouseDownEvent };
        typeof(System.Windows.Input.MouseButtonEventArgs).GetProperty("ClickCount")!.SetValue(press, 2);
        name.RaiseEvent(press);
        await shell.ShellOpening;
        Assert.True(shell.IsViewerOpen, shell.StatusText);
        Assert.EndsWith("架空の絵.webp", shell.ActionWork!.Work.SourcePath);
        shell.CloseViewerCommand.Execute(null);
        Assert.Equal((false, true), (shell.IsViewerOpen, shell.IsShrinkPage));

        shell.OpenShrinkOriginalCommand.Execute(row); // 右クリックの「変換前を開く」
        await shell.ShellOpening;
        Assert.True(shell.IsViewerOpen, shell.StatusText);
        Assert.EndsWith(@"変換前\絵\架空の絵.png", shell.ActionWork!.Work.SourcePath);
        shell.CloseViewerCommand.Execute(null);
        Assert.Empty(started); // MediaShelf をもう 1 つ起動しない
    });

    private static IEnumerable<System.Windows.DependencyObject> Descendants(System.Windows.DependencyObject node)
    {
        for (var i = 0; i < System.Windows.Media.VisualTreeHelper.GetChildrenCount(node); i++)
        {
            var child = System.Windows.Media.VisualTreeHelper.GetChild(node, i);
            yield return child;
            foreach (var inner in Descendants(child))
                yield return inner;
        }
    }

    /// <summary>試して変換できないと分かった絵は、一覧から外し、次も出さない。ほかの行の選択は残す。</summary>
    [Fact]
    public async Task Page_DropsAPictureThatCannotBeConverted()
    {
        Write(@"絵\架空の大きい絵.png", 8000);
        Write(@"絵\架空の絵.png");
        Register();
        _shrinker.Png = Png();
        var shell = new ShellViewModel(_library, new ShellFileOpener(_ => null), new Dialogs(), settings: new ViewSettingsStore(_temp.Combine("data", "settings.json")));
        TestShell.Flat(shell);
        shell.Reload();
        shell.SetFeature(Feature.Shrink, true);
        shell.SelectedNav = shell.NavItems.Single(n => n.IsCare);
        await shell.RunCareCommand.ExecuteAsync(shell.CareCards.Single(c => c.Page == ShellViewModel.ShrinkLabel));
        shell.ChooseShrinkKindCommand.Execute(shell.ShrinkKinds.Single(k => k.Kind == ShrinkKind.Picture));
        shell.ShrinkRows[1].IsChosen = true;
        _shrinker.Problem = "変換できませんでした";
        await shell.TryShrinkCommand.ExecuteAsync(null);
        Assert.Equal(2, shell.ShrinkRows.Count); // 次はできるかもしれない
        _shrinker.Problem = "動く PNG は変換しません";
        await shell.TryShrinkCommand.ExecuteAsync(null);
        Assert.Equal(("架空の絵.png", true), (Assert.Single(shell.ShrinkRows).Name, shell.ShrinkRows[0].IsChosen));
        Assert.Equal("「架空の大きい絵.png」は一覧から外しました。動く PNG は変換しません。", shell.TrialText);
        var survey = _library.FindShrinkable([]);
        Assert.Equal((1, 1), (survey.Candidates.Count, survey.Refused));

        // 4.4.0 が断った、記録の入った絵は、また出す
        var old = Assert.Single(_store.GetShrinkJobs());
        _store.SaveShrinkJob(old with { Detail = "画像に文字の記録（AI の作り方など）が入っているので変換しません" });
        Assert.Equal(2, _library.FindShrinkable([]).Candidates.Count);
    }

    private static byte[] Png()
    {
        using var bitmap = new SkiaSharp.SKBitmap(8, 8);
        using var data = bitmap.Encode(SkiaSharp.SKEncodedImageFormat.Png, 100);
        return data.ToArray();
    }

    [Fact]
    public void AFolderTheOwnerMade_IsLeftAlone()
    {
        Write(@"変換前\自分の動画.mov");
        var source = Write("架空の旅.mov");
        Register();
        Assert.Equal(2, _store.ListWorks(null).Count); // 印のない「変換前」は、ふつうのフォルダー
        Assert.Single(Shrink(source).Done);
        Assert.True(File.Exists(Path.Combine(_drive, "変換前（MediaShelf）", "架空の旅.mov")));
    }
}
