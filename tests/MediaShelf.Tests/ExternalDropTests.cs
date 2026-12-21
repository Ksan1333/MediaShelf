using System.IO;
using MediaShelf.App.Diagnostics;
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
/// 2026-11-22 ユーザー希望「エクスプローラーからファイルをドラッグアンドドロップして入れることができるようにしてほしい(MediaShelfに)」:
/// 窓に落としたファイル・フォルダーを、開いている場所（フォルダー画面は開いているフォルダー・落としたフォルダー、ほかの画面は新着の整理のフォルダー）へ入れる。
/// 同じドライブなら移し、別のドライブなら写す（Shift で移す・Ctrl で写す）。上書きはしない。移したものは Ctrl+Z で戻せる。
/// 別のドライブは、同じドライブのまま「別のボリューム」とみなす部品で、写して照合してから確定する手順を通す。
/// </summary>
public sealed class ExternalDropTests : IDisposable
{
    private const string VideoPath = @"10_video\星見サークル; 夜明けの記録.mp4";
    private const string SubtitlePath = @"10_video\星見サークル; 夜明けの記録.ja.srt";
    private const string AudioFolder = @"40_voice\[RJ00000001] 架空の音声作品";

    private readonly TempDirectory _temp = new();
    private readonly FakeMoveEnvironment _environment = new();
    private readonly LibraryService _library;
    private readonly string _rootId;
    private readonly string _rootPath;

    public ExternalDropTests()
    {
        var volumes = new FakeVolumeCatalog();
        volumes.Set("vol-e", _temp.Combine("E"));
        var database = new CatalogDatabase(_temp.Combine("data", "library.db"));
        database.Migrate();
        _library = new LibraryService(new CatalogStore(database), volumes, new DirectoryWalker(new ZipInspector()), new FakeRecycleBin(),
            new OperationJournal(_temp.Combine("data", "journal", "operations.jsonl")))
        {
            MoveEnvironment = _environment,
        };
        _rootPath = DemoLibrary.Create(_temp.Combine("E"));
        _rootId = _library.AddRoot(_rootPath).Root!.Id;
        Rescan();
    }

    public void Dispose() => _temp.Dispose();

    private void Rescan() => _library.ScanRoot(_library.GetRoots().Single());

    private string Full(string relative) => Path.Combine(_rootPath, relative);

    /// <summary>ライブラリの作品として（見つかる状態で）あるか。</summary>
    private bool InLibrary(string relative) => _library.ListWorks().Any(w => w.SourcePath == relative && w.Availability == Availability.Online);

    /// <summary>登録したフォルダーの外（エクスプローラーのダウンロードのフォルダーのつもり）に、落とすファイルを作る。</summary>
    private string Outside(string name, int size = 4_000)
    {
        var path = _temp.Combine("E", "ダウンロード", name);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, [.. Enumerable.Range(0, size).Select(i => (byte)(i * 7))]);
        return path;
    }

    private string[] Partials(string relative) => Directory.GetFileSystemEntries(Full(relative), "*" + MoveExecutor.PartialSuffix, SearchOption.AllDirectories);

    private ShellViewModel Shell(Dialogs? dialogs = null)
    {
        var shell = TestShell.Flat(new ShellViewModel(_library, new NullOpener(), dialogs ?? new Dialogs()));
        shell.Reload();
        TestShell.ShowAllMedia(shell);
        return shell;
    }

    /// <summary>フォルダー画面で PC のフォルダーを開き、読み終わるまで待つ。</summary>
    private async Task<ShellViewModel> FolderScreen(string path, Dialogs? dialogs = null)
    {
        var shell = Shell(dialogs);
        shell.SelectedNav = shell.NavItems.Single(n => n.IsFolderBrowser);
        shell.NavigateTo(FolderLocation.OnDisk(path));
        await shell.FolderLoading;
        return shell;
    }

    /// <summary>メディア「アニメ」（対象フォルダーは 20_anime）を足す。</summary>
    private string AddAnime()
    {
        _library.AddMediaDefinition("アニメ", "tv", MediaKind.Video, ["mp4", "mkv"], [new MediaFolder(_rootId, "20_anime")], null);
        return _library.GetMediaDefinitions().Single(m => m.Name == "アニメ").Id;
    }

    /// <summary>別のドライブから落とすと写す（元は残る）。開いているフォルダーに入り、走査して作品になる。写したものは Ctrl+Z の対象にしない。</summary>
    [Fact]
    public async Task FolderScreen_FromAnotherDrive_CopiesIntoTheOpenFolder_AndScansIt()
    {
        _environment.Same = false;
        var file = Outside("架空の新しい動画.mp4");
        var shell = await FolderScreen(Full("10_video"));

        var plan = shell.UpdateExternalDrag([file], null, new DropKeys());
        Assert.Equal(DropAction.Copy, plan.Action);
        Assert.Equal("「10_video」へコピー", plan.Text);
        Assert.Contains(@"10_video ・ Shift で移動", plan.Detail, StringComparison.Ordinal);
        Assert.True(shell.IsExternalDragging);

        await shell.DropExternalAsync([file], null, new DropKeys());

        Assert.False(shell.IsExternalDragging);
        Assert.True(File.Exists(file)); // 元は残る
        Assert.Equal(File.ReadAllBytes(file), File.ReadAllBytes(Full(@"10_video\架空の新しい動画.mp4")));
        Assert.Empty(Partials("10_video"));
        Assert.True(InLibrary(@"10_video\架空の新しい動画.mp4")); // 入れた先を走査した
        Assert.Contains(shell.Items.OfType<WorkRow>(), r => Path.GetFileName(r.Work.SourcePath) == "架空の新しい動画.mp4"); // 開いているフォルダーに出る
        Assert.Equal("「架空の新しい動画.mp4」を「10_video」へコピーしました", shell.StatusText);
        Assert.False(shell.CanUndo);
    }

    /// <summary>同じドライブから落とすと移す。Ctrl+Z で元の場所へ戻し、戻したあとも走査する。</summary>
    [Fact]
    public async Task FolderScreen_FromTheSameDrive_MovesTheFile_AndCtrlZPutsItBack()
    {
        var file = Outside("架空の新しい動画.mp4");
        var shell = await FolderScreen(Full("10_video"));

        var plan = shell.UpdateExternalDrag([file], null, new DropKeys());
        Assert.Equal(DropAction.Move, plan.Action);
        Assert.Equal("「10_video」へ移動", plan.Text);
        Assert.Contains("Ctrl でコピー", plan.Detail, StringComparison.Ordinal);

        await shell.DropExternalAsync([file], null, new DropKeys());

        var moved = Full(@"10_video\架空の新しい動画.mp4");
        Assert.False(File.Exists(file));
        Assert.True(File.Exists(moved));
        Assert.True(InLibrary(@"10_video\架空の新しい動画.mp4"));
        Assert.Equal("「架空の新しい動画.mp4」を「10_video」へ移しました（Ctrl+Z で元に戻せます）", shell.StatusText);
        Assert.True(shell.CanUndo);

        await shell.UndoCommand.ExecuteAsync(null);

        Assert.True(File.Exists(file));
        Assert.False(File.Exists(moved));
        Assert.False(InLibrary(@"10_video\架空の新しい動画.mp4")); // 戻したあとも走査した
    }

    /// <summary>移すか写すかはエクスプローラーと同じ: 同じドライブは移し、別のドライブは写す。Shift で移し、Ctrl で写す。ドラッグ元が許さないほうはしない。</summary>
    [Fact]
    public async Task Keys_ChooseMoveOrCopy_LikeExplorer()
    {
        var file = Outside("架空の新しい動画.mp4");
        var shell = await FolderScreen(Full("10_video"));
        DropAction Action(DropKeys keys) => shell.UpdateExternalDrag([file], null, keys).Action;

        _environment.Same = true;
        Assert.Equal(DropAction.Move, Action(new DropKeys()));
        Assert.Equal(DropAction.Copy, Action(new DropKeys(Ctrl: true)));
        Assert.Equal(DropAction.Copy, Action(new DropKeys(CanMove: false)));
        _environment.Same = false;
        Assert.Equal(DropAction.Copy, Action(new DropKeys()));
        Assert.Equal(DropAction.Move, Action(new DropKeys(Shift: true)));
        Assert.Equal(DropAction.Move, Action(new DropKeys(CanCopy: false)));
        Assert.Equal(DropAction.None, Action(new DropKeys(CanMove: false, CanCopy: false)));
        Assert.DoesNotContain("Shift", shell.UpdateExternalDrag([file], null, new DropKeys(CanMove: false)).Detail, StringComparison.Ordinal); // 選べないキーは出さない

        shell.EndExternalDrag();
        Assert.False(shell.IsExternalDragging);
        Assert.True(File.Exists(file)); // ドラッグしているだけでは何もしない
    }

    /// <summary>フォルダー画面: 一覧のフォルダーのカードに落とすと、そのフォルダーへ入れる（カードを目立たせる）。</summary>
    [Fact]
    public async Task FolderScreen_FolderCard_IsTheTarget()
    {
        var file = Outside("架空の新しい写真.jpg");
        var shell = await FolderScreen(Full("60_picture"));
        var camera = shell.Items.OfType<FolderItem>().Single(f => f.Title == "@camera");

        var plan = shell.UpdateExternalDrag([file], camera, new DropKeys());
        Assert.Equal("「@camera」へ移動", plan.Text);
        Assert.Same(camera, plan.Target);

        await shell.DropExternalAsync([file], camera, new DropKeys());

        Assert.True(File.Exists(Full(@"60_picture\@camera\架空の新しい写真.jpg")));
        Assert.False(File.Exists(file));
    }

    /// <summary>フォルダーも落とせる。別のドライブへは中身ごと写して照合する。Shift で移すときは、写して照合してから元を消す。</summary>
    [Fact]
    public async Task Folder_FromAnotherDrive_IsCopiedWithItsContents_OrMovedWithShift()
    {
        _environment.Same = false;
        string MakeFolder(string name)
        {
            var folder = _temp.Combine("E", "ダウンロード", name);
            Directory.CreateDirectory(Path.Combine(folder, "おまけ"));
            File.WriteAllBytes(Path.Combine(folder, "本編.mp4"), [.. Enumerable.Range(0, 5_000).Select(i => (byte)i)]);
            File.WriteAllBytes(Path.Combine(folder, "おまけ", "特典.mp4"), [.. Enumerable.Range(0, 3_000).Select(i => (byte)(i * 3))]);
            return folder;
        }
        var copied = MakeFolder("架空の新しい作品");
        var moved = MakeFolder("架空のもう一つの作品");
        var shell = await FolderScreen(Full("40_voice"));

        await shell.DropExternalAsync([copied], null, new DropKeys());
        await shell.DropExternalAsync([moved], null, new DropKeys(Shift: true));

        Assert.True(Directory.Exists(copied));
        Assert.Equal(File.ReadAllBytes(Path.Combine(copied, "おまけ", "特典.mp4")), File.ReadAllBytes(Full(@"40_voice\架空の新しい作品\おまけ\特典.mp4")));
        Assert.True(File.Exists(Full(@"40_voice\架空の新しい作品\本編.mp4")));
        Assert.False(Directory.Exists(moved));
        Assert.True(File.Exists(Full(@"40_voice\架空のもう一つの作品\おまけ\特典.mp4")));
        Assert.Empty(Partials("40_voice"));
        Assert.Contains(_library.ListWorks(), w => w.SourcePath.StartsWith(@"40_voice\架空の新しい作品", StringComparison.Ordinal));
    }

    /// <summary>ライブラリの作品のファイルをそのまま落として移すと、作品として移す（Id・字幕を保つ）。Ctrl+Z で作品のまま戻す。</summary>
    [Fact]
    public async Task LibraryWork_IsMovedAsAWork_KeepingItsIdAndSubtitle_AndCtrlZPutsItBack()
    {
        var work = _library.ListWorks().Single(w => w.SourcePath == VideoPath);
        var shell = await FolderScreen(Full("20_anime"));

        await shell.DropExternalAsync([Full(VideoPath)], null, new DropKeys());

        Assert.Equal(@"20_anime\星見サークル; 夜明けの記録.mp4", _library.ListWorks().Single(w => w.Id == work.Id).SourcePath);
        Assert.True(File.Exists(Full(@"20_anime\星見サークル; 夜明けの記録.ja.srt"))); // 字幕もいっしょに移る
        Assert.False(File.Exists(Full(VideoPath)));
        Assert.True(shell.CanUndo);

        await shell.UndoCommand.ExecuteAsync(null);

        Assert.Equal(VideoPath, _library.ListWorks().Single(w => w.Id == work.Id).SourcePath);
        Assert.True(File.Exists(Full(SubtitlePath)));
        Assert.True(File.Exists(Full(VideoPath)));
    }

    /// <summary>上書きはしない: 入れる先に同じ名前のものがあれば入れず、どちらもそのまま残す。</summary>
    [Fact]
    public async Task NeverOverwrites_AnItemWithTheSameName()
    {
        _environment.Same = false;
        var file = Outside(Path.GetFileName(VideoPath), size: 123);
        var before = File.ReadAllBytes(Full(VideoPath));
        var shell = await FolderScreen(Full("10_video"));

        await shell.DropExternalAsync([file], null, new DropKeys());

        Assert.Equal(before, File.ReadAllBytes(Full(VideoPath)));
        Assert.True(File.Exists(file));
        Assert.Equal("「星見サークル; 夜明けの記録.m…」をコピーできませんでした: 入れる先に同じ名前のものがあります（上書きしません）", shell.StatusText); // 長い名前は先頭だけ
        Assert.Empty(Partials("10_video"));
        Assert.False(shell.CanUndo);
    }

    /// <summary>落とせない: 同じフォルダー・フォルダーをその中へ・ドライブそのもの・フォルダー画面のドライブの一覧。</summary>
    [Fact]
    public async Task CannotDrop_IntoTheSameFolder_IntoItself_OrADrive()
    {
        var shell = await FolderScreen(Full("10_video"));
        var same = shell.UpdateExternalDrag([Full(VideoPath)], null, new DropKeys());
        Assert.Equal(DropAction.None, same.Action);
        Assert.False(same.CanDrop);
        Assert.Equal("同じフォルダーにあります", same.Text);
        Assert.Equal("ドライブはそのまま入れられません", shell.UpdateExternalDrag([Path.GetPathRoot(_rootPath)!], null, new DropKeys()).Text);

        var inner = await FolderScreen(Full(AudioFolder));
        Assert.Equal("フォルダーをその中へは入れられません", inner.UpdateExternalDrag([Full("40_voice")], null, new DropKeys()).Text);
        await inner.DropExternalAsync([Full("40_voice")], null, new DropKeys());
        Assert.Equal("フォルダーをその中へは入れられません", inner.StatusText);
        Assert.True(Directory.Exists(Full(AudioFolder)));

        var top = Shell();
        top.SelectedNav = top.NavItems.Single(n => n.IsFolderBrowser);
        var drives = top.UpdateExternalDrag([Outside("架空の新しい動画.mp4")], null, new DropKeys());
        Assert.Equal(DropAction.None, drives.Action);
        Assert.StartsWith("フォルダーを開いてから落としてください", drives.Text, StringComparison.Ordinal);
    }

    /// <summary>新着の整理: メディアのカードに落とすと、そのメディアの新着の整理のフォルダー（対象フォルダーの @tmp）に入れる。</summary>
    [Fact]
    public async Task Inbox_MediaCard_PutsItIntoThatMediasTmp()
    {
        _library.SetFolderSetting(new FolderSetting(_rootId, "10_video", FolderHandling.Inbox, null));
        var anime = AddAnime();
        Directory.CreateDirectory(Full(@"20_anime\@tmp"));
        File.Copy(Full(@"20_anime\架空アニメ\架空アニメ - 01.mkv"), Full(@"20_anime\@tmp\架空の新着アニメ.mkv"));
        Rescan();
        var file = Outside("架空の新しい動画.mp4");
        var shell = Shell();
        shell.SelectedNav = shell.NavItems.Single(n => n.IsInbox);
        await shell.PrepareExternalDragAsync();
        var card = shell.Items.OfType<GroupCard>().Single(c => c.MediaId == anime);

        var plan = shell.UpdateExternalDrag([file], card, new DropKeys());
        Assert.Equal("新着の整理（アニメ）へ移動", plan.Text);
        Assert.Contains(@"20_anime\@tmp", plan.Detail, StringComparison.Ordinal);
        Assert.Same(card, plan.Target);
        // 登録したフォルダー全体が対象の基本のメディア（動画）は、自分だけの新着の整理のフォルダーがないので、どのメディアのものでもないフォルダー（10_video）へ
        var video = shell.Items.OfType<GroupCard>().Single(c => c.Label == "動画");
        Assert.EndsWith(@"10_video ・ Ctrl でコピー", shell.UpdateExternalDrag([file], video, new DropKeys()).Detail, StringComparison.Ordinal);

        await shell.DropExternalAsync([file], card, new DropKeys());

        Assert.True(File.Exists(Full(@"20_anime\@tmp\架空の新しい動画.mp4")));
        Assert.True(InLibrary(@"20_anime\@tmp\架空の新しい動画.mp4"));
        Assert.Equal("「架空の新しい動画.mp4」を新着の整理（アニメ）へ移しました（Ctrl+Z で元に戻せます）", shell.StatusText);
    }

    /// <summary>新着の整理のフォルダーが 2 つ以上あって決まらなければ、落としたあとで選ぶ（前に選んだものを選んでおく。やめたら何もしない）。</summary>
    [Fact]
    public async Task Inbox_TwoFolders_AsksWhichOne_AndRemembersTheChoice()
    {
        _library.SetFolderSetting(new FolderSetting(_rootId, "10_video", FolderHandling.Inbox, null));
        _library.SetFolderSetting(new FolderSetting(_rootId, "70_youtube", FolderHandling.Inbox, null));
        Rescan();
        var dialogs = new Dialogs { Pick = options => options.Single(o => o.Contains("70_youtube", StringComparison.Ordinal)) };
        var shell = Shell(dialogs);
        shell.SelectedNav = shell.NavItems.Single(n => n.IsInbox);
        if (shell.IsInGroup)
            shell.CloseGroupCommand.Execute(null); // 2026-11-23: メディアのカードが 1 枚だと開いたときに入るので、カードの一覧へ出て確かめる
        await shell.PrepareExternalDragAsync();
        var first = Outside("架空の新しい動画.mp4");

        var plan = shell.UpdateExternalDrag([first], null, new DropKeys());
        Assert.Equal("新着の整理へ移動", plan.Text);
        Assert.Contains("落としたあとで、入れるフォルダーを選びます（2 か所）", plan.Detail, StringComparison.Ordinal);

        await shell.DropExternalAsync([first], null, new DropKeys());

        Assert.Equal(2, dialogs.Offered.Count);
        Assert.True(File.Exists(Full(@"70_youtube\架空の新しい動画.mp4")));
        Assert.Equal("「架空の新しい動画.mp4」を新着の整理へ移しました（Ctrl+Z で元に戻せます）", shell.StatusText);

        var second = Outside("架空のもう一つの動画.mp4");
        dialogs.Pick = _ => null; // やめる
        await shell.DropExternalAsync([second], null, new DropKeys());
        Assert.Contains("70_youtube", dialogs.Selected, StringComparison.Ordinal); // 前に選んだものを選んでおく
        Assert.True(File.Exists(second));
        Assert.False(File.Exists(Full(@"10_video\架空のもう一つの動画.mp4")));
        Assert.False(File.Exists(Full(@"70_youtube\架空のもう一つの動画.mp4")));
    }

    /// <summary>メディアの画面: そのメディアの新着の整理のフォルダーに入れる。まだなければ、対象フォルダーに @tmp を作る。</summary>
    [Fact]
    public async Task MediaPage_WithoutTmp_CreatesTheMediasTmp()
    {
        var anime = AddAnime();
        var shell = Shell();
        shell.SelectedNav = shell.NavItems.Single(n => n.Media?.Id == anime);
        await shell.PrepareExternalDragAsync();
        var file = Outside("架空の新しい動画.mp4");

        var plan = shell.UpdateExternalDrag([file], null, new DropKeys());
        Assert.Equal("新着の整理（アニメ）へ移動", plan.Text);
        Assert.Contains(@"20_anime\@tmp（新しく作ります）", plan.Detail, StringComparison.Ordinal);

        await shell.DropExternalAsync([file], null, new DropKeys());

        Assert.True(File.Exists(Full(@"20_anime\@tmp\架空の新しい動画.mp4")));
        Assert.True(InLibrary(@"20_anime\@tmp\架空の新しい動画.mp4"));
    }

    /// <summary>新着の整理のフォルダーがなければ落とせない（作り方を知らせる）。</summary>
    [Fact]
    public async Task NoInboxFolder_TellsHowToMakeOne()
    {
        var shell = Shell();
        await shell.PrepareExternalDragAsync();
        var file = Outside("架空の新しい動画.mp4");

        var plan = shell.UpdateExternalDrag([file], null, new DropKeys());
        Assert.Equal(DropAction.None, plan.Action);
        Assert.Equal("新着の整理のフォルダーがありません", plan.Text);
        Assert.StartsWith("登録したフォルダーのすぐ下に「@tmp」", plan.Detail, StringComparison.Ordinal);

        await shell.DropExternalAsync([file], null, new DropKeys());
        Assert.StartsWith("新着の整理のフォルダーがありません。", shell.StatusText, StringComparison.Ordinal);
        Assert.True(File.Exists(file));
    }

    /// <summary>札のパスは、長ければ途中を「…」にして、ドライブと入れる先に近い終わりのほうを残す。</summary>
    [Fact]
    public void ShortPath_KeepsTheDriveAndTheEnd()
    {
        Assert.Equal(@"C:\架空\短いパス", ShellViewModel.ShortPath(@"C:\架空\短いパス"));
        Assert.Equal(@"C:\…\デモライブラリ\60_picture\@camera",
            ShellViewModel.ShortPath(@"C:\Users\someone\AppData\Local\Temp\0123456789abcdef\デモライブラリ\60_picture\@camera", 40));
        Assert.Equal(@"\\架空のサーバー\共有\…\60_picture\@camera",
            ShellViewModel.ShortPath(@"\\架空のサーバー\共有\とても長いフォルダーの名前\もう一つの長いフォルダー\60_picture\@camera", 36));
    }

    private sealed class FakeMoveEnvironment : IMoveEnvironment
    {
        public bool Same { get; set; } = true;

        public bool SameVolume(string a, string b) => Same;

        public long? FreeSpace(string path) => null;
    }

    private sealed class NullOpener : IFileOpener
    {
        public OpenResult Open(string fullPath) => OpenResult.Opened;

        public OpenResult Reveal(string fullPath) => OpenResult.Opened;
    }

    // ---- 切り取り・コピー・貼り付けと新しいフォルダー（2026-11-22 ユーザー希望「整理の 1」「整理の 2」）----

    /// <summary>Windows のクリップボードの代わり（置いたものを覚える）。</summary>
    private sealed class FakeClipboard : IFileClipboard
    {
        public FileClipboardContent? Content { get; set; }

        public bool SetFiles(IReadOnlyList<string> paths, bool cut)
        {
            Content = new FileClipboardContent([.. paths], cut);
            return true;
        }

        public FileClipboardContent? GetFiles() => Content;

        public void Clear() => Content = null;
    }

    /// <summary>フォルダー画面で切り取って別のフォルダーに貼ると移す（Ctrl+Z で戻せる）。移し終えたらクリップボードを空にする。</summary>
    [Fact]
    public async Task CutAndPaste_MovesTheFile_AndEmptiesTheClipboard()
    {
        var file = Outside("架空の切り取る動画.mp4");
        var clipboard = new FakeClipboard();
        var shell = await FolderScreen(Path.GetDirectoryName(file)!);
        shell.FileClipboard = clipboard;
        shell.SelectedItem = shell.Items.OfType<WorkRow>().Single(r => r.Work.SourcePath == file);

        shell.CopyToClipboardCommand.Execute("cut");
        Assert.Equal([file], clipboard.Content!.Paths);
        Assert.True(clipboard.Content.Cut);
        Assert.Equal("「架空の切り取る動画.mp4」を切り取りました（Ctrl+V で貼ると移します）", shell.StatusText);

        shell.NavigateTo(FolderLocation.OnDisk(Full("10_video")));
        await shell.FolderLoading;
        await shell.PasteFromClipboardCommand.ExecuteAsync(null);

        Assert.False(File.Exists(file));
        Assert.True(File.Exists(Full(@"10_video\架空の切り取る動画.mp4")));
        Assert.Null(clipboard.Content);
        Assert.True(shell.CanUndo);
    }

    /// <summary>切り取ったものは半透明（IsCut）。コピーし直す・ほかのアプリでコピーすると戻る（2026-12-21）。</summary>
    [Fact]
    public async Task Cut_DimsTheCard_UntilTheClipboardChanges()
    {
        var file = Outside("架空の半透明の動画.mp4");
        var clipboard = new FakeClipboard();
        var shell = await FolderScreen(Path.GetDirectoryName(file)!);
        shell.FileClipboard = clipboard;
        var row = shell.Items.OfType<WorkRow>().Single(r => r.Work.SourcePath == file);
        shell.SelectedItem = row;

        shell.CopyToClipboardCommand.Execute("cut");
        Assert.True(row.IsCut);
        Assert.All(shell.Items.Where(i => i != row), i => Assert.False(i.IsCut));

        shell.CheckCutStillOnClipboard(); // まだクリップボードにある
        Assert.True(row.IsCut);

        shell.CopyToClipboardCommand.Execute("copy");
        Assert.False(row.IsCut);

        shell.CopyToClipboardCommand.Execute("cut");
        Assert.True(row.IsCut);
        clipboard.Content = new FileClipboardContent([Outside("架空のほかの動画.mp4")], false); // ほかのアプリでコピーした
        shell.CheckCutStillOnClipboard();
        Assert.False(row.IsCut);

        shell.CopyToClipboardCommand.Execute("cut");
        shell.NavigateTo(FolderLocation.OnDisk(Full("10_video")));
        await shell.FolderLoading;
        shell.NavigateTo(FolderLocation.OnDisk(Path.GetDirectoryName(file)!));
        await shell.FolderLoading;
        Assert.True(shell.Items.OfType<WorkRow>().Single(r => r.Work.SourcePath == file).IsCut); // 作り直した行にも付く
    }

    /// <summary>コピーして貼ると、同じドライブでも写す（元は残る）。同じフォルダーには貼れない。</summary>
    [Fact]
    public async Task CopyAndPaste_CopiesEvenOnTheSameDrive_ButNotIntoTheSameFolder()
    {
        var file = Outside("架空のコピーする動画.mp4");
        var clipboard = new FakeClipboard { Content = new FileClipboardContent([file], false) };
        var shell = await FolderScreen(Path.GetDirectoryName(file)!);
        shell.FileClipboard = clipboard;

        await shell.PasteFromClipboardCommand.ExecuteAsync(null);
        Assert.Contains("同じフォルダーには貼れません", shell.StatusText);

        shell.NavigateTo(FolderLocation.OnDisk(Full("10_video")));
        await shell.FolderLoading;
        await shell.PasteFromClipboardCommand.ExecuteAsync(null);

        Assert.True(File.Exists(file)); // 元は残る
        Assert.True(File.Exists(Full(@"10_video\架空のコピーする動画.mp4")));
        Assert.NotNull(clipboard.Content); // コピーはもう一度貼れる
    }

    /// <summary>何も選んでいない・クリップボードが空のときは知らせるだけ。</summary>
    [Fact]
    public async Task NothingToCopyOrPaste_OnlyTells()
    {
        var shell = await FolderScreen(Full("10_video"));
        shell.FileClipboard = new FakeClipboard();
        shell.SelectedItem = null;
        shell.CopyToClipboardCommand.Execute("copy");
        Assert.Contains("選んでください", shell.StatusText);
        await shell.PasteFromClipboardCommand.ExecuteAsync(null);
        Assert.Equal("クリップボードにファイル・フォルダーがありません", shell.StatusText);
    }

    /// <summary>Ctrl+Shift+N: 開いているフォルダーに「新しいフォルダー」を作り、選ぶ。2 つ目は「新しいフォルダー (2)」を勧める。使えない名前は断る。</summary>
    [Fact]
    public async Task NewFolder_IsCreatedInTheOpenFolder_AndSelected()
    {
        var dialogs = new Dialogs();
        var shell = await FolderScreen(Full("10_video"), dialogs);

        await shell.NewFolderCommand.ExecuteAsync(null);
        Assert.Equal("新しいフォルダー", dialogs.Prompted);
        Assert.True(Directory.Exists(Full(@"10_video\新しいフォルダー")));
        Assert.Equal(Full(@"10_video\新しいフォルダー"), Assert.IsType<FolderItem>(shell.SelectedItem).Location.Path);

        await shell.NewFolderCommand.ExecuteAsync(null);
        Assert.Equal("新しいフォルダー (2)", dialogs.Prompted);
        Assert.True(Directory.Exists(Full(@"10_video\新しいフォルダー (2)")));
        Assert.Equal("同じ名前のフォルダー・ファイルがあります", dialogs.Validate!("新しいフォルダー"));
        Assert.NotNull(dialogs.Validate!("a:b"));
        Assert.Null(dialogs.Validate!("架空の新しい名前"));
    }

    /// <summary>左のツリーで、ドライブの行からそのフォルダーの行まで開いていく（子を読む）。</summary>
    private static async Task<SideTreeNode> TreeNode(ShellViewModel shell, string path)
    {
        static bool Under(string path, string folder) =>
            (path.TrimEnd('\\') + "\\").StartsWith(folder.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase);
        var node = shell.DiskTree.SelectMany(g => g.Children).Where(n => n.FolderPath is { } p && Under(path, p))
            .OrderByDescending(n => n.FolderPath!.Length).First();
        while (!string.Equals(node.FolderPath!.TrimEnd('\\'), path.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase))
        {
            await node.LoadChildrenAsync();
            node = node.Children.Where(n => n.FolderPath is { } p && Under(path, p)).OrderByDescending(n => n.FolderPath!.Length).First();
        }
        await node.LoadChildrenAsync();
        return node;
    }

    private static string[] ChildNames(SideTreeNode node) => [.. node.Children.Select(c => c.Header)];

    /// <summary>
    /// 2026-11-24 ユーザー指摘「わざわざ移動して追加してもサイドバーに反映されない」: 開いているフォルダーに作ったフォルダーは、
    /// 左のツリーの同じフォルダーの行（前に開いて子を読んだ行）にも出す。
    /// </summary>
    [Fact]
    public async Task NewFolder_ShowsInTheSideTree()
    {
        var dialogs = new Dialogs();
        var shell = await FolderScreen(Full("10_video"), dialogs);
        var node = await TreeNode(shell, Full("10_video"));
        Assert.DoesNotContain("新しいフォルダー", ChildNames(node));

        await shell.NewFolderCommand.ExecuteAsync(null);

        Assert.Contains("新しいフォルダー", ChildNames(node));
        Assert.True(node.IsExpanded);
    }

    /// <summary>
    /// 2026-11-24 ユーザー指摘「サイドバー右クリックでフォルダ追加とかできない」「フォルダー上で Ctrl+X や C、V がきかない」:
    /// 左のツリーのフォルダーの右クリックで、そのフォルダーの中に新しいフォルダーを作り、切り取ったフォルダーをそのフォルダーへ貼れる。ツリーも追従する。
    /// </summary>
    [Fact]
    public async Task SideTreeFolderMenu_CreatesCutsAndPastes()
    {
        var dialogs = new Dialogs();
        var clipboard = new FakeClipboard();
        var shell = await FolderScreen(Full("10_video"), dialogs);
        shell.FileClipboard = clipboard;
        var root = await TreeNode(shell, _rootPath);
        var video = await TreeNode(shell, Full("10_video"));

        // 開いていないフォルダー（登録したフォルダーの一番上）の行の右クリックで「新しいフォルダー…」
        var rootCard = shell.CardForTreeNode(root);
        shell.PrepareCardMenu(rootCard);
        Assert.True(shell.CardIsDiskFolder);
        Assert.True(shell.CardCanCopyFolder);
        await shell.CardActionCommand.ExecuteAsync("new-folder");
        shell.EndCardMenu(rootCard);
        Assert.True(Directory.Exists(Full("新しいフォルダー")));
        Assert.Contains("新しいフォルダー", ChildNames(root));

        // 作ったフォルダーをツリーの行で切り取り（Ctrl+X と同じ）、10_video の行の右クリックの「このフォルダーに貼り付け」で移す
        shell.CopyFolderToClipboard(Full("新しいフォルダー"), cut: true);
        Assert.Equal([Full("新しいフォルダー")], clipboard.Content!.Paths);
        var videoCard = shell.CardForTreeNode(video);
        shell.PrepareCardMenu(videoCard);
        await shell.CardActionCommand.ExecuteAsync("paste");
        shell.EndCardMenu(videoCard);

        Assert.True(Directory.Exists(Full(@"10_video\新しいフォルダー")));
        Assert.False(Directory.Exists(Full("新しいフォルダー")));
        Assert.DoesNotContain("新しいフォルダー", ChildNames(root));
        Assert.Contains("新しいフォルダー", ChildNames(video));
        Assert.Null(clipboard.Content); // 切り取ったものを移し終えたら空にする
    }

    private sealed class Dialogs : IDialogService
    {
        /// <summary>名前を聞く画面に最初に入れてあった名前と、名前の確かめ方（最後に出したとき）。</summary>
        public string? Prompted { get; private set; }

        public Func<string, string?>? Validate { get; private set; }

        public string? PromptText(string heading, string message, string initial, string confirmText, IReadOnlyList<string> suggestions, Func<string, string?> validate)
        {
            (Prompted, Validate) = (initial, validate);
            return initial;
        }

        /// <summary>選ぶ画面で選ぶもの（出した選択肢から。null はやめる）。</summary>
        public Func<IReadOnlyList<string>, string?> Pick { get; set; } = _ => null;

        /// <summary>選ぶ画面に出した選択肢と、最初に選んでおいたもの（最後に出したとき）。</summary>
        public IReadOnlyList<string> Offered { get; private set; } = [];

        public string? Selected { get; private set; }

        public string? PickFolder(string title) => null;

        public string? PromptRename(string heading, string currentName, string? extension, Func<string, RenamePreview> preview) => null;

        public bool Confirm(string heading, string message, IReadOnlyList<string> details, string confirmText) => true;

        public string? Choose(string heading, string message, IReadOnlyList<string> options, string? selected, string confirmText)
        {
            Offered = options;
            Selected = selected;
            return Pick(options);
        }
    }
}
