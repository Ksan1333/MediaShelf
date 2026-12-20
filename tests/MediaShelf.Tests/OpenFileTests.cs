using System.IO;
using MediaShelf.App.Diagnostics;
using MediaShelf.App.Services;
using MediaShelf.App.ViewModels;
using MediaShelf.Core.Catalog;
using MediaShelf.Core.Model;
using MediaShelf.Core.Platform;
using MediaShelf.Data;
using MediaShelf.Playback;
using MediaShelf.Scanning;

namespace MediaShelf.Tests;

/// <summary>
/// v1.13.0: ほかのアプリ（Hiroi）から渡されたパスを開く（<c>--open-file</c>）。
/// ライブラリの作品ならその作品を開き、外のファイルはライブラリに足さずにそのファイルだけを開く（2026-11-10 ユーザー決定）。
/// </summary>
public sealed class OpenFileTests : IDisposable
{
    private readonly TempDirectory _temp = new();

    public void Dispose() => _temp.Dispose();

    private (LibraryService Library, ShellViewModel Shell, string Root) DemoShell(bool reload = true, IDialogService? dialogs = null, IRecycleBin? recycleBin = null,
        IFileOpener? opener = null, IMediaPlayerFactory? players = null)
    {
        var volumes = new FakeVolumeCatalog();
        volumes.Set("vol-e", _temp.Combine("E"));
        var database = new CatalogDatabase(_temp.Combine("data", "library.db"));
        database.Migrate();
        var library = new LibraryService(new CatalogStore(database), volumes, new DirectoryWalker(new ZipInspector()), recycleBin);
        var root = DemoLibrary.Create(_temp.Combine("E"));
        library.AddRoot(root);
        library.ScanRoot(library.GetRoots().Single());
        var shell = TestShell.Flat(new ShellViewModel(library, opener ?? new NullOpener(), dialogs ?? new NullDialogs(), settings: new ViewSettingsStore(_temp.Combine("data", "settings.json")), players: players));
        if (reload)
            shell.Reload();
        return (library, shell, root);
    }

    [Fact]
    public void FindWorkByPath_FindsTheWork_TheFolderWorkAroundAFile_AndNothingOutside()
    {
        var (library, _, root) = DemoShell();
        var works = library.ListWorks();
        var roots = library.GetRoots();

        var file = works.First(w => w.Unit == WorkUnit.File && w.Kind == MediaKind.Manga);
        var full = Path.Combine(root, file.SourcePath);
        Assert.Equal(file.Id, LibraryService.FindWorkByPath(full, works, roots)?.Id);
        Assert.Equal(file.Id, LibraryService.FindWorkByPath(full.ToUpperInvariant(), works, roots)?.Id); // 大文字・小文字は区別しない

        var folder = works.First(w => w.Unit == WorkUnit.Folder);
        var inside = Directory.EnumerateFiles(Path.Combine(root, folder.SourcePath), "*", SearchOption.AllDirectories).First();
        Assert.Equal(folder.Id, LibraryService.FindWorkByPath(inside, works, roots)?.Id);
        Assert.Equal(folder.Id, LibraryService.FindWorkByPath(Path.Combine(root, folder.SourcePath) + Path.DirectorySeparatorChar, works, roots)?.Id);

        Assert.Null(LibraryService.FindWorkByPath(_temp.Combine("外", "a.png"), works, roots));
        // ルートと名前の頭が同じだけの別のフォルダーは外
        Assert.Null(LibraryService.FindWorkByPath(root + "2" + Path.DirectorySeparatorChar + file.SourcePath, works, roots));
    }

    [Fact]
    public async Task OpenFile_InTheLibrary_OpensThatWork()
    {
        var (library, shell, root) = DemoShell();
        var book = library.ListWorks().First(w => w.Unit == WorkUnit.File && w.Kind == MediaKind.Manga && ShellViewModel.CanOpenInApp(w));

        await shell.OpenFileAsync(Path.Combine(root, book.SourcePath));

        Assert.NotNull(shell.Viewer);
        Assert.Equal(book.Id, shell.ViewerCurrent?.Work.Id);
        await shell.WhenProgressSaved();
        Assert.NotNull(library.GetProgress(book)); // ライブラリの作品は、ふつうに開いたときと同じく記録する
    }

    [Fact]
    public async Task OpenFile_OutsideTheLibrary_OpensJustThatImage_WithoutAddingIt()
    {
        var (library, shell, root) = DemoShell();
        var image = library.ListWorks().First(w => w.Unit == WorkUnit.File && FileClassifier.Classify(w.SourcePath) == FileCategory.Image);
        var outside = _temp.Combine("外", "保存した画像" + Path.GetExtension(image.SourcePath));
        Directory.CreateDirectory(Path.GetDirectoryName(outside)!);
        File.Copy(Path.Combine(root, image.SourcePath), outside);
        var count = library.ListWorks().Count;

        await shell.OpenFileAsync(outside);

        var viewer = Assert.IsType<ViewerViewModel>(shell.Viewer);
        await viewer.LoadTask;
        Assert.Equal(1, viewer.PageCount);
        Assert.True(ShellViewModel.IsLoose(shell.ViewerCurrent!.Work));
        Assert.Contains("ライブラリの外", shell.StatusText, StringComparison.Ordinal);
        Assert.False(shell.HasActionWork); // DB にない作品なので、お気に入り・名前の変更・削除の帯は出さない
        Assert.Empty(shell.ActionTargets);
        await shell.WhenProgressSaved();
        Assert.Equal(count, library.ListWorks().Count); // ライブラリには足さない
    }

    /// <summary>テキストは、既定のアプリではなくアプリの中で読む（2026-12-19 ユーザー希望）。作品のフォルダーの中のファイルでも、その文字を出す。</summary>
    [Fact]
    public async Task OpenFile_Text_IsReadInTheApp()
    {
        var (opener, dialogs) = (new CountingOpener(), new ScriptedDialogs());
        var (library, shell, root) = DemoShell(opener: opener, dialogs: dialogs);
        var folder = library.ListWorks().First(w => w.Unit == WorkUnit.Folder);
        var path = Path.Combine(root, folder.SourcePath, "説明.md");
        File.WriteAllText(path, "# 架空の見出し\n本文");

        await shell.OpenFileAsync(path);
        Assert.Equal(("説明.md", "# 架空の見出し\n本文", ""), (dialogs.Text!.Name, dialogs.Text.Text, dialogs.Text.Note));
        Assert.Null(shell.Viewer);
        Assert.Equal(0, opener.Count);

        dialogs.WantsOutside = true;
        await shell.OpenFileAsync(path);
        Assert.Equal(1, opener.Count);
    }

    [Fact]
    public void TextFile_ReadsShiftJis_AndOnlyTheHeadOfBigFiles()
    {
        var path = _temp.Combine("a.txt");
        File.WriteAllBytes(path, [0x89, 0xCB, 0x8B, 0xF3]); // 「架空」（Shift_JIS）
        Assert.Equal("架空", TextFile.Read(path)!.Text);
        File.WriteAllText(path, "あいう\nえおか\nきくけ");
        var cut = TextFile.Read(path, most: 22)!; // 3 行目の途中（字の途中）まで
        Assert.Equal((true, "あいう\nえおか\n"), (cut.IsCut, cut.Text));
        File.WriteAllText(path, "");
        Assert.Equal("中身は空です", TextFile.Read(path)!.Note);
        Assert.Null(TextFile.Read(_temp.Combine("ない.txt")));
    }

    private sealed class CountingOpener : IFileOpener
    {
        public int Count { get; private set; }

        public OpenResult Open(string fullPath)
        {
            Count++;
            return OpenResult.Opened;
        }

        public OpenResult Reveal(string fullPath) => OpenResult.Opened;
    }

    [Fact]
    public async Task OpenFile_AtStartup_FromHome_OpensTheViewer()
    {
        var (library, shell, root) = DemoShell();
        var image = library.ListWorks().First(w => w.Unit == WorkUnit.File && FileClassifier.Classify(w.SourcePath) == FileCategory.Image);
        var outside = _temp.Combine("外", "起動時" + Path.GetExtension(image.SourcePath));
        Directory.CreateDirectory(Path.GetDirectoryName(outside)!);
        File.Copy(Path.Combine(root, image.SourcePath), outside);
        shell.ShowHome();
        await shell.ReloadAsync();
        await shell.OpenFileAsync(outside);
        Assert.True(shell.IsViewerFull, shell.StatusText);
        await shell.ResumePendingRescansAsync();
        Assert.True(shell.IsViewerFull, shell.StatusText);
    }

    [Fact]
    public async Task OpenFile_WhileLoading_OpensOutsideFilesAtOnce_AndLibraryFilesAfterLoading()
    {
        var (library, shell, root) = DemoShell();
        var image = library.ListWorks().First(w => w.Unit == WorkUnit.File && FileClassifier.Classify(w.SourcePath) == FileCategory.Image);
        var outside = _temp.Combine("外", "すぐ開く" + Path.GetExtension(image.SourcePath));
        Directory.CreateDirectory(Path.GetDirectoryName(outside)!);
        File.Copy(Path.Combine(root, image.SourcePath), outside);

        // 外のファイルは、一覧の読み込み（20 万件では 10 秒以上）を待たない
        var loading = new TaskCompletionSource();
        await shell.OpenFileAsync(outside, loading.Task);
        Assert.True(shell.IsViewerFull);
        Assert.True(ShellViewModel.IsLoose(shell.ViewerCurrent!.Work));

        // ライブラリのファイルは、読み込み終わってから開く（待っている間はそう知らせる）
        var book = library.ListWorks().First(w => w.Unit == WorkUnit.File && w.Kind == MediaKind.Manga && ShellViewModel.CanOpenInApp(w));
        var opening = shell.OpenFileAsync(Path.Combine(root, book.SourcePath), loading.Task);
        await Task.Delay(200);
        Assert.False(opening.IsCompleted);
        Assert.StartsWith("ライブラリを読み込んでいます", shell.StatusText, StringComparison.Ordinal);
        loading.SetResult();
        await opening;
        Assert.Equal(book.Id, shell.ViewerCurrent?.Work.Id);
    }

    [Fact]
    public async Task OpenFile_Image_CanSlideToTheOtherImagesInTheFolder()
    {
        var (library, shell, root) = DemoShell();
        var image = library.ListWorks().First(w => w.Unit == WorkUnit.File && FileClassifier.Classify(w.SourcePath) == FileCategory.Image);
        var ext = Path.GetExtension(image.SourcePath);
        var folder = _temp.Combine("外", "作者");
        Directory.CreateDirectory(folder);
        foreach (var name in new[] { "20261109-架空の投稿_10", "20261109-架空の投稿_2", "20261109-架空の投稿_1", "20261108-別の投稿_1", "20261108-別の投稿_2" })
            File.Copy(Path.Combine(root, image.SourcePath), Path.Combine(folder, name + ext));
        File.WriteAllText(Path.Combine(folder, "メモ.txt"), "画像ではない");

        // ライブラリの外: 同じフォルダーの画像をすべて（2026-11-21 から投稿で絞らない）エクスプローラーと同じ名前の順（1, 2, 10）に並べ、開いた画像から
        shell.ShowHome();
        await shell.OpenFileAsync(Path.Combine(folder, "20261109-架空の投稿_2" + ext));
        var viewer = Assert.IsType<ViewerViewModel>(shell.Viewer);
        Assert.Equal(5, viewer.PageCount);
        Assert.Equal(3, viewer.CurrentPage);
        Assert.Equal(["20261108-別の投稿_1" + ext, "20261108-別の投稿_2" + ext, "20261109-架空の投稿_1" + ext, "20261109-架空の投稿_2" + ext, "20261109-架空の投稿_10" + ext],
            shell.ViewerItems.Select(r => r.Title)); // ファイル名は拡張子まで出す
        Assert.Equal("20261109-架空の投稿_2" + ext, shell.ViewerCurrent?.Title);
        viewer.Next();
        Assert.Equal(4, viewer.CurrentPage);
        Assert.Equal("20261109-架空の投稿_10" + ext, shell.ViewerCurrent?.Title); // 送ると左の一覧の選択もついてくる
        Assert.True(ShellViewModel.IsLoose(shell.ViewerCurrent!.Work));
        Assert.False(shell.HasActionWork);

        // 左の一覧で選ぶと、そのページへ移る
        shell.ViewerCurrent = shell.ViewerItems[0];
        Assert.Equal(0, viewer.CurrentPage);
        Assert.Same(viewer, shell.Viewer);

        // ビューアを閉じたら、左の一覧はふだんどおり
        shell.CloseViewerCommand.Execute(null);
        Assert.Empty(shell.ViewerItems);
    }

    [Fact]
    public async Task OpenFile_ImageNotInAPost_ShowsAllImagesInTheFolder()
    {
        var (library, shell, root) = DemoShell();
        var image = library.ListWorks().First(w => w.Unit == WorkUnit.File && FileClassifier.Classify(w.SourcePath) == FileCategory.Image);
        var folder = _temp.Combine("外", "写真");
        Directory.CreateDirectory(folder);
        // png も jpg も同じフォルダーなら並べる（中身は同じ見本の画像。拡張子だけ変える）
        foreach (var name in new[] { "海.png", "山.jpg", "空.jpeg", "20261109-架空の投稿_1.png" })
            File.Copy(Path.Combine(root, image.SourcePath), Path.Combine(folder, name));
        File.WriteAllText(Path.Combine(folder, "メモ.txt"), "画像ではない");

        // 2026-11-11 ユーザー指摘「pngを開いたらその一枚しか出ない。そのフォルダなら全て一覧に表示してほしい。jpgもね」
        await shell.OpenFileAsync(Path.Combine(folder, "山.jpg"));
        var viewer = Assert.IsType<ViewerViewModel>(shell.Viewer);
        Assert.Equal(4, viewer.PageCount);
        Assert.Equal("山.jpg", shell.ViewerCurrent?.Title);
        Assert.StartsWith("同じフォルダーのメディア（4）", shell.ViewerItemsText, StringComparison.Ordinal);

        // 1 枚だけの投稿も、同じフォルダーの画像を並べる
        Assert.Equal(4, ShellViewModel.ImagesBeside(Path.Combine(folder, "20261109-架空の投稿_1.png")).Images.Count);
    }

    [Fact]
    public async Task OpenFile_LibraryImage_ShowsTheWholeFolder()
    {
        var (library, shell, root) = DemoShell();
        var image = library.ListWorks().First(w => w.Unit == WorkUnit.File && FileClassifier.Classify(w.SourcePath) == FileCategory.Image);
        var ext = Path.GetExtension(image.SourcePath);
        var folder = Path.GetDirectoryName(Path.Combine(root, image.SourcePath))!;
        foreach (var name in new[] { "20261109-架空の投稿_2", "20261109-架空の投稿_1", "20261108-別の投稿_1" })
            File.Copy(Path.Combine(root, image.SourcePath), Path.Combine(folder, name + ext));
        library.ScanRoot(library.GetRoots().Single());
        shell.Reload();
        shell.ShowHome();

        var opened = Path.Combine(folder, "20261109-架空の投稿_2" + ext);
        var work = LibraryService.FindWorkByPath(opened, library.ListWorks(), library.GetRoots());
        Assert.NotNull(work);
        Assert.Equal(WorkUnit.File, work.Unit); // この見本では 1 枚ずつの作品

        // 2026-11-21: 同じ投稿で絞らず、同じフォルダーのメディアをすべて並べる（ライブラリの 1 ファイルの作品はその作品の行）
        await shell.OpenFileAsync(opened);
        var viewer = Assert.IsType<ViewerViewModel>(shell.Viewer);
        var media = ShellViewModel.FolderMediaBeside(opened, (_, _) => null);
        Assert.Equal(media.Count(p => FileClassifier.Classify(p) == FileCategory.Image), viewer.PageCount);
        Assert.Equal(media.Select(Path.GetFileName), shell.ViewerItems.Select(r => Path.GetFileName(r.Work.SourcePath)));
        Assert.Equal(work.Id, shell.ViewerCurrent?.Work.Id);
        Assert.Equal(media.Where(p => FileClassifier.Classify(p) == FileCategory.Image).ToList().IndexOf(opened), viewer.CurrentPage);
        Assert.True(shell.HasActionWork); // ライブラリの作品なので、下の帯の操作はできる
    }

    [Fact]
    public async Task OpenFile_FanPostsFolder_ListsThePostsInTheSidebar()
    {
        var (library, shell, root) = DemoShell();
        var image = library.ListWorks().First(w => w.Unit == WorkUnit.File && FileClassifier.Classify(w.SourcePath) == FileCategory.Image);
        var ext = Path.GetExtension(image.SourcePath);
        var folder = Path.Combine(root, "80_fan", "架空の作者");
        Directory.CreateDirectory(folder);
        foreach (var name in new[] { "20261108-前の投稿_1", "20261108-前の投稿_2", "20261109-架空の投稿_1", "20261109-架空の投稿_2", "20261109-架空の投稿_3", "20261110-次の投稿_1" })
            File.Copy(Path.Combine(root, image.SourcePath), Path.Combine(folder, name + ext));
        var status = library.GetRoots().Single();
        library.SetFolderSetting(new FolderSetting(status.Root.Id, "80_fan", null, null, FormatId: FolderFormats.FanPostsId));
        library.ScanRoot(library.GetRoots().Single());
        shell.Reload();
        shell.ShowHome();

        // 投稿はライブラリでは束（1 投稿 1 作品）だが、外から開いたときはフォルダーのファイルをそのまま並べる（2026-11-21「純粋に同じフォルダにあるメディアをすべて」）
        var opened = Path.Combine(folder, "20261109-架空の投稿_2" + ext);
        await shell.OpenFileAsync(opened);
        var viewer = Assert.IsType<ViewerViewModel>(shell.Viewer);
        Assert.Equal(6, viewer.PageCount);
        Assert.Equal(3, viewer.CurrentPage);
        Assert.Equal(6, shell.ViewerItems.Count);
        Assert.StartsWith("同じフォルダーのメディア（6）", shell.ViewerItemsText, StringComparison.Ordinal);

        // 左の一覧で選ぶと、そのページへ移り、一覧はそのまま
        shell.ViewerCurrent = shell.ViewerItems[5];
        Assert.Equal(5, viewer.CurrentPage);
        Assert.Same(viewer, shell.Viewer);
        Assert.Equal(6, shell.ViewerItems.Count);
    }

    private static async Task WaitUntil(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline)
                throw new TimeoutException();
            await Task.Delay(20);
        }
    }

    [Fact]
    public void PostKey_DropsTheNumberAtTheEnd()
    {
        Assert.Equal("20261109-架空の投稿", ShellViewModel.PostKey(@"E:\a\20261109-架空の投稿_01.png"));
        Assert.Equal("20240101-1234567890", ShellViewModel.PostKey(@"E:\x\20240101-1234567890_3.jpg"));
        Assert.Equal("番号なし", ShellViewModel.PostKey(@"E:\a\番号なし.png"));
        Assert.Equal("a_b", ShellViewModel.PostKey(@"E:\a\a_b.png"));
    }

    [Fact]
    public async Task OpenFile_OutsideFolderOfImages_OpensAsPages()
    {
        var (library, shell, root) = DemoShell();
        var image = library.ListWorks().First(w => w.Unit == WorkUnit.File && FileClassifier.Classify(w.SourcePath) == FileCategory.Image);
        var folder = _temp.Combine("外", "架空の投稿");
        Directory.CreateDirectory(folder);
        foreach (var name in new[] { "p10", "p2", "p1" })
            File.Copy(Path.Combine(root, image.SourcePath), Path.Combine(folder, name + Path.GetExtension(image.SourcePath)));

        await shell.OpenFileAsync(folder);

        var viewer = Assert.IsType<ViewerViewModel>(shell.Viewer);
        Assert.Equal(3, viewer.PageCount);
        Assert.Equal("架空の投稿", shell.ViewerCurrent?.Title);
    }

    [Fact]
    public async Task ViewerOnly_OpensWithoutLoadingTheLibrary_AndStartsItOnceWhenClosed()
    {
        var (library, shell, root) = DemoShell(reload: false);
        var image = library.ListWorks().First(w => w.Unit == WorkUnit.File && FileClassifier.Classify(w.SourcePath) == FileCategory.Image);
        var started = 0;
        shell.EnterViewerOnly(() =>
        {
            started++;
            return shell.ReloadAsync();
        });

        // ライブラリの中の画像でも、読み込まずにその場で開く
        await shell.OpenFileAsync(Path.Combine(root, image.SourcePath));
        await shell.LeaveViewerOnlyIfNothingOpenAsync();
        Assert.NotNull(shell.Viewer);
        Assert.True(shell.IsViewerOnly);
        Assert.Equal(0, started);
        Assert.Empty(shell.Works); // 一覧は読んでいない

        // 「一覧に戻る」（Esc）で、ふつうの MediaShelf として動き始める
        shell.CloseViewerCommand.Execute(null);
        Assert.False(shell.IsViewerOnly);
        Assert.Equal(1, started);
        await shell.GoHomeCommand.ExecuteAsync(null);
        Assert.Equal(1, started); // 一度だけ
    }

    [Fact]
    public async Task ViewerOnly_HomeButton_StartsTheLibrary()
    {
        var (library, shell, root) = DemoShell(reload: false);
        var image = library.ListWorks().First(w => w.Unit == WorkUnit.File && FileClassifier.Classify(w.SourcePath) == FileCategory.Image);
        var started = 0;
        shell.EnterViewerOnly(() =>
        {
            started++;
            return Task.CompletedTask;
        });
        await shell.OpenFileAsync(Path.Combine(root, image.SourcePath));
        await shell.GoHomeCommand.ExecuteAsync(null); // 左上の MediaShelf
        Assert.Null(shell.Viewer);
        Assert.True(shell.IsHomePage);
        Assert.Equal(1, started);
    }

    [Fact]
    public async Task ViewerOnly_NothingOpened_StartsTheLibrary()
    {
        // 開けなかった（見つからないなど）ときは、ビュワーだけにせず、ふつうの MediaShelf にする
        var (_, other, _) = DemoShell(reload: false);
        var otherStarted = 0;
        other.EnterViewerOnly(() =>
        {
            otherStarted++;
            return Task.CompletedTask;
        });
        await other.OpenFileAsync(_temp.Combine("ない.png"));
        await other.LeaveViewerOnlyIfNothingOpenAsync();
        Assert.False(other.IsViewerOnly);
        Assert.Equal(1, otherStarted);
    }

    [Fact]
    public async Task OpenFile_MissingPath_Says()
    {
        var (_, shell, _) = DemoShell();
        await shell.OpenFileAsync(_temp.Combine("ない.mp4"));
        Assert.Null(shell.Viewer);
        Assert.Equal("「ない.mp4」が見つかりません", shell.StatusText);
    }

    [Fact]
    public void PathFromArgs_ReadsOpenFile()
    {
        Assert.Equal(@"E:\a b\c.mp4", OpenFileChannel.PathFromArgs([@"C:\app\MediaShelf.exe", "--open-file", @"E:\a b\c.mp4"]));
        Assert.Equal(@"E:\c.png", OpenFileChannel.PathFromArgs(["--OPEN-FILE", @"E:\c.png"], skipExe: false));
        Assert.Null(OpenFileChannel.PathFromArgs([@"C:\app\MediaShelf.exe", "--open-file"]));
        Assert.Null(OpenFileChannel.PathFromArgs([@"C:\app\MediaShelf.exe"]));
        Assert.Null(OpenFileChannel.PathFromArgs(["--open-file", @"E:\c.png"])); // 先頭（exe のパス）は見ない
    }

    [Fact]
    public async Task Channel_PassesThePathToTheRunningApp()
    {
        var name = "MediaShelf.OpenFile.Test." + Guid.NewGuid().ToString("N");
        Assert.False(OpenFileChannel.TrySend(@"E:a.png", 200, name)); // 動いていなければ渡せない（ふつうに起動する）

        using var cancel = new CancellationTokenSource();
        var received = new List<string>();
        var second = new TaskCompletionSource();
        OpenFileChannel.Listen(path =>
        {
            lock (received)
            {
                received.Add(path);
                if (received.Count == 2)
                    second.TrySetResult();
            }
        }, cancel.Token, name);

        await WaitUntil(() => OpenFileChannel.PipeExists(name)); // 動いている MediaShelf は待ち受けている
        Assert.True(OpenFileChannel.TrySend(@"E:日本語 フォルダー動画.mp4", 3000, name));
        Assert.True(OpenFileChannel.TrySend(@"F:.png", 3000, name)); // 続けて何度でも受け取る
        await second.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal([@"E:日本語 フォルダー動画.mp4", @"F:.png"], received);

        cancel.Cancel();
    }

    /// <summary>ライブラリの外の画像を 3 枚（あ・い・う）置いて、真ん中の「い」を開く（ビュワーだけのモード）。</summary>
    private async Task<(ShellViewModel Shell, string Folder, string Ext, Func<int> Started)> OpenLooseImages(IDialogService dialogs, IRecycleBin? recycleBin = null,
        IFileOpener? opener = null)
    {
        var (library, shell, root) = DemoShell(reload: false, dialogs, recycleBin, opener);
        var image = library.ListWorks().First(w => w.Unit == WorkUnit.File && FileClassifier.Classify(w.SourcePath) == FileCategory.Image);
        var ext = Path.GetExtension(image.SourcePath);
        var folder = _temp.Combine("外", "写真");
        Directory.CreateDirectory(folder);
        foreach (var name in new[] { "あ", "い", "う" })
            File.Copy(Path.Combine(root, image.SourcePath), Path.Combine(folder, name + ext));
        var started = 0;
        shell.EnterViewerOnly(() =>
        {
            started++;
            return Task.CompletedTask;
        });
        await shell.OpenFileAsync(Path.Combine(folder, "い" + ext));
        return (shell, folder, ext, () => started);
    }

    [Fact]
    public async Task LooseFile_RightClick_HasTheFileActions()
    {
        // 2026-11-11 ユーザー希望「エクスプローラーから直接開いた時でも右クリックでエクスプローラーと同じ操作はできるようにしたい」
        var opener = new RecordingOpener();
        var dialogs = new ScriptedDialogs();
        var (shell, folder, ext, _) = await OpenLooseImages(dialogs, opener: opener);

        Assert.False(shell.HasActionWork);
        Assert.True(shell.IsLooseAction);
        Assert.True(shell.IsLooseSingle);
        Assert.Equal("い" + ext, shell.LooseTargetText);

        await shell.WorkActionCommand.ExecuteAsync("properties");
        await shell.WorkActionCommand.ExecuteAsync("open-with");
        await shell.WorkActionCommand.ExecuteAsync("reveal");
        await shell.ShellOpening;
        var path = Path.Combine(folder, "い" + ext);
        Assert.Equal([$"open-with:{path}"], opener.Calls);
        Assert.Equal((2, folder), (shell.ScreenTabs.Count, shell.ActiveTab.Location.Path)); // 場所は、アプリのフォルダー画面のタブで開く
        Assert.Equal("い" + ext, Path.GetFileName((shell.SelectedItem as WorkRow)?.Work.SourcePath));
        shell.ActiveTab = shell.ScreenTabs[0]; // 見ていた画像は元のタブに残っている
        Assert.Equal("い" + ext, shell.LooseTargetText);
        Assert.Equal(path, dialogs.Properties?.Path); // アプリの中に出す

        // 左の一覧で 2 枚選ぶと、相手はその 2 枚（1 件だけの操作は出さない）
        shell.TogglePickCommand.Execute(shell.ViewerItems[0]);
        shell.TogglePickCommand.Execute(shell.ViewerItems[2]);
        Assert.Equal(2, shell.LooseTargets.Count);
        Assert.False(shell.IsLooseSingle);
        Assert.Equal("2 個の項目を選択中", shell.LooseTargetText);
    }

    [Fact]
    public async Task LooseFile_Delete_RecyclesIt_AndShowsTheNextImage()
    {
        var recycle = new FakeRecycleBin();
        var dialogs = new ScriptedDialogs { ConfirmAnswer = false };
        var (shell, folder, ext, started) = await OpenLooseImages(dialogs, recycle);

        await shell.WorkActionCommand.ExecuteAsync("delete");

        Assert.Equal([Path.Combine(folder, "い" + ext)], recycle.Recycled);
        Assert.False(File.Exists(Path.Combine(folder, "い" + ext)));
        Assert.Null(dialogs.LastConfirm); // 2026-11-20 ユーザー指摘「ビュワーでの削除にダイアログが挟まる」: 確認なし（Ctrl+Z で戻せる）
        var viewer = Assert.IsType<ViewerViewModel>(shell.Viewer);
        Assert.Equal(2, viewer.PageCount);
        Assert.Equal("う" + ext, shell.ViewerCurrent?.Title); // 次の画像へ
        Assert.Equal(["あ" + ext, "う" + ext], shell.ViewerItems.Select(r => r.Title));
        Assert.True(shell.IsViewerOnly);
        Assert.Equal(0, started());

        // 残りの 2 枚を選んでまとめて消すと、見るものがなくなるので閉じて、ふつうの MediaShelf として動き始める
        shell.PickAllCommand.Execute(null);
        await shell.WorkActionCommand.ExecuteAsync("delete");
        Assert.Equal(3, recycle.Recycled.Count);
        Assert.Null(shell.Viewer);
        Assert.False(shell.IsViewerOnly);
        Assert.Equal(1, started());
    }

    /// <summary>ごみ箱を連打しても、見ていた 1 枚だけを消す。手を止めてから押せば、次の 1 枚を消す。</summary>
    [Fact]
    public async Task LooseFile_PressingDeleteRepeatedly_RecyclesOnlyTheOneShown()
    {
        var recycle = new FakeRecycleBin();
        var (shell, folder, ext, _) = await OpenLooseImages(new ScriptedDialogs(), recycle);
        var now = 10_000L;
        shell.PressClock = () => now;

        for (var i = 0; i < 6; i++, now += 400) // 押し続けて 2 秒を超えても
            await shell.WorkActionCommand.ExecuteAsync("delete");
        Assert.Equal([Path.Combine(folder, "い" + ext)], recycle.Recycled);
        Assert.Equal("う" + ext, shell.ViewerCurrent?.Title);

        now += 1000;
        await WaitUntilShown(shell);
        await shell.WorkActionCommand.ExecuteAsync("delete");
        Assert.Equal(2, recycle.Recycled.Count);
    }

    private static async Task WaitUntilShown(ShellViewModel shell)
    {
        var until = DateTime.UtcNow.AddSeconds(20);
        while (shell.Viewer is { IsPageLoading: true })
        {
            Assert.True(DateTime.UtcNow < until, "次の画像が映らない");
            await Task.Delay(20);
        }
    }

    /// <summary>
    /// 2026-11-20 ユーザー指摘「削除の取り消しができない」: ビューアで消したファイルも Ctrl+Z でごみ箱から戻す。
    /// 左の一覧（同じフォルダーの画像）にも元の位置に戻り、前後へ送れる。見ている画像はそのまま。
    /// </summary>
    [Fact]
    public async Task LooseFile_Delete_CanBeUndone_AndComesBackToTheList()
    {
        var recycle = new FakeRecycleBin { Holding = _temp.Combine("recycle-bin") };
        var (shell, folder, ext, _) = await OpenLooseImages(new ScriptedDialogs(), recycle);

        await shell.WorkActionCommand.ExecuteAsync("delete");
        Assert.Equal("う" + ext, shell.ViewerCurrent?.Title);
        Assert.Equal(["あ" + ext, "う" + ext], shell.ViewerItems.Select(r => r.Title));
        Assert.Equal($"「い{ext}」をごみ箱へ移しました（Ctrl+Z で元に戻せます）", shell.StatusText);
        Assert.True(shell.CanUndo);

        await shell.UndoCommand.ExecuteAsync(null);

        Assert.True(File.Exists(Path.Combine(folder, "い" + ext)));
        Assert.Equal($"「い{ext}」をごみ箱から戻しました", shell.StatusText);
        Assert.Equal("う" + ext, shell.ViewerCurrent?.Title); // 見ているものはそのまま
        Assert.Equal(["あ" + ext, "い" + ext, "う" + ext], shell.ViewerItems.Select(r => r.Title)); // 元の位置に戻る
        var viewer = Assert.IsType<ViewerViewModel>(shell.Viewer);
        Assert.Equal(3, viewer.PageCount); // 戻した画像も前後へ送れる
        Assert.Equal(2, viewer.CurrentPage);
        Assert.False(shell.CanUndo);
    }

    [Fact]
    public async Task LooseFile_Rename_KeepsTheExtension_AndKeepsShowingIt()
    {
        var dialogs = new ScriptedDialogs { RenameAnswer = "高い山" };
        var (shell, folder, ext, _) = await OpenLooseImages(dialogs);

        await shell.WorkActionCommand.ExecuteAsync("rename");

        Assert.Equal("い", dialogs.RenameCurrent);
        Assert.Equal(ext, dialogs.RenameExtension);
        Assert.False(File.Exists(Path.Combine(folder, "い" + ext)));
        Assert.True(File.Exists(Path.Combine(folder, "高い山" + ext)));
        var viewer = Assert.IsType<ViewerViewModel>(shell.Viewer);
        Assert.Equal(3, viewer.PageCount);
        Assert.Equal(1, viewer.CurrentPage);
        Assert.Equal("高い山" + ext, shell.ViewerCurrent?.Title);
        Assert.Equal(Path.Combine(folder, "高い山" + ext), shell.ViewerCurrent?.Work.SourcePath);
        Assert.False(shell.IsViewedHolding);
        Assert.True(shell.IsViewerOnly);

        // ダイアログの検証: 同じ名前のファイル・使えない文字は止める（変える前の名前で調べる）
        Assert.Equal("同じ名前のファイル・フォルダーがあります", dialogs.Preview!("あ").Error);
        Assert.NotNull(dialogs.Preview!("a/b").Error);
        Assert.Null(dialogs.Preview!("別の名前").Error);
    }

    [Fact]
    public void PlanLooseRename_ChecksTheName()
    {
        var folder = _temp.Combine("外", "名前");
        Directory.CreateDirectory(folder);
        var a = Path.Combine(folder, "a.png");
        File.WriteAllText(a, "");
        File.WriteAllText(Path.Combine(folder, "b.png"), "");

        Assert.Equal(Path.Combine(folder, "c.png"), LibraryService.PlanLooseRename(a, "c").NewPath);
        Assert.Equal(Path.Combine(folder, "A.png"), LibraryService.PlanLooseRename(a, "A").NewPath); // 大文字・小文字だけの変更はできる
        Assert.Equal("", LibraryService.PlanLooseRename(a, "a").Error); // 変わらない
        Assert.NotNull(LibraryService.PlanLooseRename(a, "b").Error);
        Assert.NotNull(LibraryService.PlanLooseRename(a, " ").Error);
        Assert.NotNull(LibraryService.PlanLooseRename(a, "x:y").Error);
        Assert.NotNull(LibraryService.PlanLooseRename(a, "x.").Error);
    }

    [Fact]
    public async Task OpenFile_LibraryManga_ListsTheFolder_WithoutTheInfoPanel()
    {
        // 2026-11-11 ユーザー希望「マンガも情報ださないでほしくて同じフォルダのを全部出してほしい」
        var (library, shell, root) = DemoShell();
        shell.ShowWorkInfoOnOpen = true;
        var first = library.ListWorks().Single(w => w.SourcePath.EndsWith("第1巻.zip", StringComparison.Ordinal));

        await shell.OpenFileAsync(Path.Combine(root, first.SourcePath));

        Assert.NotNull(shell.Viewer);
        Assert.True(shell.HasActionWork); // ライブラリの作品としては開く
        Assert.False(shell.ShowWorkInfo);
        Assert.False(shell.IsWorkInfoVisible);
        // 2026-11-21: 同じフォルダーのメディアをすべて（マンガだけでない）
        var media = ShellViewModel.FolderMediaBeside(Path.Combine(root, first.SourcePath), (_, _) => null);
        Assert.StartsWith($"同じフォルダーのメディア（{media.Count}）", shell.ViewerItemsText, StringComparison.Ordinal);
        Assert.Equal(media.Select(Path.GetFileName), shell.ViewerItems.Select(r => Path.GetFileName(r.Work.SourcePath)));
    }

    [Fact]
    public async Task OpenFile_OutsideZip_ListsTheZipsAndPdfsInTheFolder_AndSwitches()
    {
        var (library, shell, root) = DemoShell();
        var zip = library.ListWorks().Single(w => w.SourcePath.EndsWith("第1巻.zip", StringComparison.Ordinal));
        var folder = _temp.Combine("外", "まんが");
        Directory.CreateDirectory(folder);
        foreach (var name in new[] { "あ.zip", "い.cbz", "う.zip" })
            File.Copy(Path.Combine(root, zip.SourcePath), Path.Combine(folder, name));
        File.WriteAllText(Path.Combine(folder, "メモ.txt"), "マンガではない");

        await shell.OpenFileAsync(Path.Combine(folder, "い.cbz"));

        Assert.NotNull(shell.Viewer);
        Assert.Equal("い.cbz", shell.ViewerCurrent?.Title);
        Assert.Equal(["あ.zip", "い.cbz", "う.zip"], shell.ViewerItems.Select(r => r.Title));
        Assert.StartsWith("同じフォルダーのメディア（3）", shell.ViewerItemsText, StringComparison.Ordinal);

        // 左の一覧で選ぶとその ZIP を開き、一覧は同じフォルダーのまま
        var viewer = shell.Viewer;
        shell.ViewerCurrent = shell.ViewerItems[2];
        await WaitUntil(() => shell.Viewer is { } v && v != viewer);
        Assert.Equal("う.zip", shell.ViewerCurrent?.Title);
        Assert.Equal(3, shell.ViewerItems.Count);
    }

    [Fact]
    public async Task OpenFile_OutsideVideo_ListsTheVideosInTheFolder_AndSwitches()
    {
        // 2026-11-11 ユーザー指摘「動画がそのフォルダの動画全部表示されてなくて気になる」
        var (_, shell, _) = DemoShell(players: new PlaybackTests.FakeFactory());
        var folder = _temp.Combine("外", "動画");
        Directory.CreateDirectory(folder);
        foreach (var name in new[] { "ABC-123 架空の作品.mp4", "ABC-124 架空の作品.mkv", "ABC-125 架空の作品.mp4" })
            File.WriteAllBytes(Path.Combine(folder, name), new byte[64]);

        await shell.OpenFileAsync(Path.Combine(folder, "ABC-124 架空の作品.mkv"));

        Assert.True(shell.IsVideoOpen);
        Assert.Equal("ABC-124 架空の作品.mkv", shell.ActionWork?.Title); // 品番も拡張子も消さない
        Assert.Equal(["ABC-123 架空の作品.mp4", "ABC-124 架空の作品.mkv", "ABC-125 架空の作品.mp4"], shell.ViewerItems.Select(r => r.Title));
        Assert.StartsWith("同じフォルダーのメディア（3）", shell.ViewerItemsText, StringComparison.Ordinal);

        shell.ViewerCurrent = shell.ViewerItems[0];
        await WaitUntil(() => shell.ActionWork?.Title == "ABC-123 架空の作品.mp4");
        Assert.True(shell.IsVideoOpen);
        Assert.Equal(3, shell.ViewerItems.Count);
    }

    [Fact]
    public async Task OpenFile_MixedFolder_ListsAllMedia_AndSwitchesBetweenKinds()
    {
        // 2026-11-21 ユーザー希望「エクスプローラーなどから直接メディアクリックして開いた場合は純粋に同じフォルダにあるメディアをすべて表示する形式にして」
        var (library, shell, root) = DemoShell(players: new PlaybackTests.FakeFactory());
        var image = library.ListWorks().First(w => w.Unit == WorkUnit.File && FileClassifier.Classify(w.SourcePath) == FileCategory.Image);
        var zip = library.ListWorks().Single(w => w.SourcePath.EndsWith("第1巻.zip", StringComparison.Ordinal));
        var folder = _temp.Combine("外", "いろいろ");
        Directory.CreateDirectory(folder);
        File.Copy(Path.Combine(root, image.SourcePath), Path.Combine(folder, "1 画像.png"));
        File.WriteAllBytes(Path.Combine(folder, "2 動画.mp4"), new byte[64]);
        File.Copy(Path.Combine(root, zip.SourcePath), Path.Combine(folder, "3 まんが.zip"));
        File.Copy(Path.Combine(root, image.SourcePath), Path.Combine(folder, "10 画像.jpg"));
        File.WriteAllBytes(Path.Combine(folder, "4 音声.mp3"), new byte[64]);
        File.WriteAllText(Path.Combine(folder, "メモ.txt"), "メディアではない");

        await shell.OpenFileAsync(Path.Combine(folder, "10 画像.jpg"));
        string[] all = ["1 画像.png", "2 動画.mp4", "3 まんが.zip", "4 音声.mp3", "10 画像.jpg"];
        var viewer = Assert.IsType<ViewerViewModel>(shell.Viewer);
        Assert.Equal(2, viewer.PageCount); // 画像どうしは前後へ送れる
        Assert.Equal(1, viewer.CurrentPage);
        Assert.Equal(all, shell.ViewerItems.Select(r => r.Title));

        // 動画を選ぶと動画を再生し、一覧はそのまま
        shell.ViewerCurrent = shell.ViewerItems[1];
        await WaitUntil(() => shell.IsVideoOpen && shell.ActionWork?.Title == "2 動画.mp4");
        Assert.Equal(all, shell.ViewerItems.Select(r => r.Title));

        // ZIP を選ぶとビューアで開き、一覧はそのまま
        shell.ViewerCurrent = shell.ViewerItems[2];
        await WaitUntil(() => shell.Viewer is not null && shell.ViewerCurrent?.Title == "3 まんが.zip");
        Assert.Equal(all, shell.ViewerItems.Select(r => r.Title));

        // 画像へ戻ると、一覧の画像を一覧の順で送れる
        shell.ViewerCurrent = shell.ViewerItems[0];
        await WaitUntil(() => shell.Viewer is { PageCount: 2, CurrentPage: 0 });
        Assert.Equal(all, shell.ViewerItems.Select(r => r.Title));
    }

    [Fact]
    public void FolderMediaBeside_FollowsTheExplorerWindowOrder()
    {
        var folder = _temp.Combine("外", "並び");
        Directory.CreateDirectory(folder);
        foreach (var name in new[] { "a.png", "b.mp4", "c.zip", "d.pdf", "e.mp3", "f.txt", ".隠し.png" })
            File.WriteAllBytes(Path.Combine(folder, name), new byte[8]);
        var opened = Path.Combine(folder, "c.zip");

        // 窓がなければ、エクスプローラーと同じ名前の順。メディアでないものは出さない
        Assert.Equal([".隠し.png", "a.png", "b.mp4", "c.zip", "d.pdf", "e.mp3"], ShellViewModel.FolderMediaBeside(opened, (_, _) => null).Select(Path.GetFileName));

        // 窓の順（更新日時の新しい順など）があればその順。フォルダー・メディアでないものは飛ばし、窓に出ていないもの（隠しファイル）は名前の順で後ろ
        string? askedFolder = null, askedFile = null;
        var order = ShellViewModel.FolderMediaBeside(opened, (f, file) =>
        {
            (askedFolder, askedFile) = (f, file);
            return [Path.Combine(folder, "サブフォルダー"), Path.Combine(folder, "E.MP3"), Path.Combine(folder, "f.txt"), Path.Combine(folder, "c.zip"),
                Path.Combine(folder, "a.png"), Path.Combine(folder, "d.pdf"), Path.Combine(folder, "b.mp4")];
        });
        Assert.Equal(["e.mp3", "c.zip", "a.png", "d.pdf", "b.mp4", ".隠し.png"], order.Select(Path.GetFileName));
        Assert.Equal(folder, askedFolder);
        Assert.Equal(opened, askedFile);
    }

    [Fact]
    public void RefreshProductCodeTitles_PutsTheCodeBack_ButKeepsTitlesSetByHand()
    {
        var volumes = new FakeVolumeCatalog();
        volumes.Set("vol-e", _temp.Combine("E"));
        var database = new CatalogDatabase(_temp.Combine("data", "library.db"));
        database.Migrate();
        var store = new CatalogStore(database);
        var library = new LibraryService(store, volumes, new DirectoryWalker(new ZipInspector()));
        library.AddRoot(DemoLibrary.Create(_temp.Combine("E")));
        library.ScanRoot(library.GetRoots().Single());
        var coded = library.ListWorks().Single(w => w.SourcePath.Contains("ABC-123", StringComparison.Ordinal));
        Assert.Equal("ABC-123 架空の品番作品 (1)", coded.Title); // 品番をタイトルに残す（2026-11-11 ユーザー指摘）

        // 前の版で取り込んだタイトル（品番を外していた）を、DB の上で読み直す
        store.UpdateTitlesUnlessLocked([(coded.Id, "架空の品番作品 (1)")]);
        Assert.Equal(1, library.RefreshProductCodeTitles());
        Assert.Equal("ABC-123 架空の品番作品 (1)", library.ListWorks([coded.Id]).Single().Title);

        // 手で決めたタイトルは変えない
        store.SetTitleManually(coded.Id, "手で決めた題");
        Assert.Equal(0, library.RefreshProductCodeTitles());
        Assert.Equal("手で決めた題", library.ListWorks([coded.Id]).Single().Title);
    }

    private sealed class RecordingOpener : IFileOpener
    {
        public List<string> Calls { get; } = [];

        public OpenResult Open(string fullPath) => OpenResult.Opened;

        public OpenResult Reveal(string fullPath) => Record("reveal", fullPath);

        public OpenResult OpenWith(string fullPath) => Record("open-with", fullPath);

        public OpenResult ShowProperties(string fullPath) => Record("properties", fullPath);

        private OpenResult Record(string what, string path)
        {
            Calls.Add($"{what}:{path}");
            return OpenResult.Opened;
        }
    }

    private sealed class ScriptedDialogs : IDialogService
    {
        public bool ConfirmAnswer { get; init; }

        public string? RenameAnswer { get; init; }

        public string? LastConfirm { get; private set; }

        public FilePropertiesViewModel? Properties { get; private set; }

        public bool ShowProperties(FilePropertiesViewModel properties)
        {
            Properties = properties;
            return false;
        }

        public TextFile? Text { get; private set; }

        public bool WantsOutside { get; set; }

        public bool ShowText(TextFile file)
        {
            Text = file;
            return WantsOutside;
        }

        public string? RenameCurrent { get; private set; }

        public string? RenameExtension { get; private set; }

        public Func<string, RenamePreview>? Preview { get; private set; }

        public string? PickFolder(string title) => null;

        public string? PromptRename(string heading, string currentName, string? extension, Func<string, RenamePreview> preview)
        {
            (RenameCurrent, RenameExtension, Preview) = (currentName, extension, preview);
            return RenameAnswer;
        }

        public bool Confirm(string heading, string message, IReadOnlyList<string> details, string confirmText)
        {
            LastConfirm = heading;
            return ConfirmAnswer;
        }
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
