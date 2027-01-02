using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using MediaShelf.App.Diagnostics;
using MediaShelf.App.Services;
using MediaShelf.App.ViewModels;
using MediaShelf.App.Views;
using MediaShelf.Core.Model;
using MediaShelf.Core.Platform;
using MediaShelf.Data;
using MediaShelf.Organizing;
using MediaShelf.Playback;
using MediaShelf.Scanning;

namespace MediaShelf.Tests;

/// <summary>
/// 音声の画面（2026-12-23 作り直し）: 一覧の選択、見る場所を 2 つ並べる、台本を再生に合わせて送る、文の中を探す、
/// ファイルの削除・名前の変更と元に戻す。作品名・文はすべて架空。
/// </summary>
[Collection(ViewCollection.Name)]
public sealed class AudioViewerTests : IDisposable
{
    private readonly TempDirectory _temp = new();

    public void Dispose() => _temp.Dispose();

    private static Func<string>? Trace;

    private static async Task WaitUntil(Func<bool> condition, string what)
    {
        var deadline = DateTime.UtcNow.AddSeconds(8);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline)
                throw new TimeoutException(what + " " + Trace?.Invoke());
            await Task.Delay(20);
        }
    }

    // ---- 画面の中身だけ（ファイルはメモリーの中） ----

    private const string Script = "架空の台本\n\n（扉の開く音）\nこんばんは、今夜もお疲れさまでした\nまずは肩の力を抜いてくださいね\n\n（足音）\nそれでは、耳かきを始めていきます\nおやすみなさい、また明日";

    private const string Lyrics = "[00:02.00]こんばんは。今夜もお疲れさまでした\n[00:06.00]まずは肩の力を抜いてくださいね\n[00:11.50]それでは耳かきを始めていきます\n[00:20.00]おやすみなさい、また明日\n";

    private static byte[] Picture(int width = 40, int height = 30)
    {
        var pixels = new byte[width * height * 4];
        for (var i = 0; i < pixels.Length; i++)
            pixels[i] = (byte)(i % 4 == 3 ? 255 : (i / 3) % 200);
        var encoder = new PngBitmapEncoder { Frames = { BitmapFrame.Create(BitmapSource.Create(width, height, 96, 96, PixelFormats.Bgra32, null, pixels, width * 4)) } };
        using var stream = new MemoryStream();
        encoder.Save(stream);
        return stream.ToArray();
    }

    private static WorkContentsViewModel Sample(WorkRow row, bool inZip = false)
    {
        var files = new Dictionary<string, byte[]>
        {
            [@"本編\01 こんばんは.mp3"] = [1],
            [@"本編\02 おやすみ.mp3"] = [1],
            [@"本編\01 こんばんは.lrc"] = Encoding.UTF8.GetBytes(Lyrics),
            [@"おまけ\03 雨の音.mp3"] = [1],
            [@"絵\1.png"] = Picture(),
            [@"絵\2.png"] = Picture(30, 40),
            [@"絵\3.png"] = Picture(),
            ["台本.txt"] = Encoding.UTF8.GetBytes(Script),
            ["説明.pdf"] = [1],
        };
        return new WorkContentsViewModel(row, [.. files.Select(f => new ContentEntry(f.Key, f.Value.Length, @"X:\架空の棚\耳\" + (inZip ? "a.zip" : f.Key), inZip ? f.Key : null))],
            (entry, _) => files[entry.RelativePath]) { AllowsTranscribe = true, Tab = ContentTab.Folders };
    }

    private WorkRow AnyRow() => Shell().Shell.Works.First(w => w.HasContents);

    private static ContentNode Node(WorkContentsViewModel contents, string name) => contents.AllNodes.Concat(contents.AllNodes.Where(n => n.IsGallery).SelectMany(n => n.Images)).First(n => n.Name == name);

    [Fact]
    public void Selection_WorksLikeTheWorkList()
    {
        var contents = Sample(AnyRow());
        var (first, second, script) = (Node(contents, "01 こんばんは.mp3"), Node(contents, "02 おやすみ.mp3"), Node(contents, "台本.txt"));

        contents.Pick(first);
        Assert.Equal(("01 こんばんは.mp3", "ここから再生", true, true), (contents.SelectionText, contents.PlaySelectedText, contents.CanSeeWords, contents.CanRenameSelected));
        contents.Pick(second, range: true);
        Assert.Contains(first, contents.Selected);
        Assert.Contains(second, contents.Selected);
        Assert.Equal(contents.Selected.Count, contents.Rows.SkipWhile(r => r != first && r != second).TakeWhile(r => contents.Selected.Contains(r)).Count()); // 間も選ぶ
        contents.Pick(script, toggle: true);
        Assert.Contains(script, contents.Selected);
        contents.PickForMenu(first); // 選んだものの上の右クリックでは、選び直さない
        Assert.Contains(script, contents.Selected);

        // フォルダーを選ぶと、中の曲が相手
        contents.Pick(Node(contents, "本編"));
        Assert.Equal(("このフォルダーを再生", "文字に起こす（2 曲）", false), (contents.PlaySelectedText, contents.TranscribeText, contents.CanRenameSelected));
        Assert.Equal(@"X:\架空の棚\耳\本編", WorkContentsViewModel.PathOf(Node(contents, "本編")));

        // 閉じたフォルダーの中のものは、選んだままにしない
        contents.PickAll();
        var before = contents.Selected.Count;
        Node(contents, "本編").IsExpanded = false;
        Assert.Equal(before - 3, contents.Selected.Count);
        Assert.DoesNotContain(first, contents.Rows);
        Node(contents, "本編").IsExpanded = true;
        Assert.Contains(first, contents.Rows);

        // 囲む。Ctrl のときは、前の選択を残す
        contents.PickArea(new HashSet<ContentNode> { first }, new HashSet<ContentNode> { script });
        Assert.Equal([first, script], contents.Selected.OrderBy(n => n.Name));
        contents.Pick(contents.Rows[0]);
        contents.ClearSelection();
        contents.Move(+1, extend: false); // 選択を外しても、最後にさわった所から
        Assert.Equal([contents.Rows[1]], contents.Selected);
    }

    [Fact]
    public void FilesInsideAZip_CannotBeChangedOrTranscribed()
    {
        var contents = Sample(AnyRow(), inZip: true);
        contents.Pick(Node(contents, "01 こんばんは.mp3"));
        Assert.True(contents.CanPlaySelected);
        Assert.Equal((false, false, false), (contents.CanChangeSelected, contents.CanRenameSelected, contents.CanTranscribeSelected));
        contents.Pick(Node(contents, "本編"));
        Assert.False(contents.CanChangeSelected);
    }

    [Fact]
    public async Task Panes_ShowOneOrTwo_AndTheClickedFileGoesToTheLastTouched()
    {
        var contents = Sample(AnyRow());
        Assert.True(contents.First.IsJacket);

        await contents.SelectAsync(Node(contents, "2.png"));
        Assert.Equal((PaneKind.Image, "2.png", "2 / 3"), (contents.First.Kind, contents.First.Title, contents.First.ImagePlace));
        await contents.First.NextImageCommand.ExecuteAsync(null);
        Assert.Equal("3.png", contents.First.Title);
        await contents.First.NextImageCommand.ExecuteAsync(null); // 最後より先へは行かない
        Assert.Equal("3.png", contents.First.Title);

        await contents.ShowBesideCommand.ExecuteAsync(Node(contents, "台本.txt"));
        Assert.True(contents.IsSplit);
        Assert.Equal((PaneKind.Image, PaneKind.Text, true), (contents.First.Kind, contents.Second!.Kind, contents.Second.IsActive));
        Assert.Equal(Script, contents.Second.Text);
        contents.Activate(contents.First);
        await contents.SelectAsync(Node(contents, "1.png"));
        Assert.Equal(("1.png", "台本.txt"), (contents.First.Title, contents.Second.Title));

        // 曲を選んでも、出しているものは変えない
        await contents.SelectAsync(Node(contents, "02 おやすみ.mp3"));
        Assert.Equal("1.png", contents.First.Title);

        // 左を閉じると右が残り、最後の 1 つを閉じるとジャケット
        contents.First.CloseCommand.Execute(null);
        Assert.False(contents.IsSplit);
        Assert.Equal("台本.txt", contents.First.Title);
        contents.First.CloseCommand.Execute(null);
        Assert.True(contents.First.IsJacket);

        // 2 枚を選んで並べる
        Node(contents, "絵").IsExpanded = true;
        contents.Pick(Node(contents, "1.png"));
        contents.Pick(Node(contents, "3.png"), toggle: true);
        Assert.Equal("2 つを並べて表示", contents.ShowBesideText);
        await contents.ShowSelectedBesideCommand.ExecuteAsync(null);
        Assert.Equal(("1.png", "3.png"), (contents.First.Title, contents.Second!.Title));

        await contents.DropAsync(Node(contents, "説明.pdf"), right: true); // 読めない PDF は、わけを出す
        Assert.Equal(PaneKind.Note, contents.Second.Kind);
        Assert.NotEqual("", contents.Second.Note);
    }

    [Fact]
    public async Task Script_FollowsTheTrack_AndALinePlaysFromThere()
    {
        var contents = Sample(AnyRow());
        double? seeked = null;
        (string Title, double Seconds)? played = null;
        contents.SeekRequested += s => seeked = s;
        contents.PlayRequested += (items, index, seconds) => played = (items[index].Title, seconds);
        await contents.ShowAsync(Node(contents, "台本.txt"));
        Assert.False(contents.First.CanFollow);
        Assert.Equal("", contents.First.FollowProblem); // 再生していなければ、何も言わない

        contents.MarkCurrent(@"X:\架空の棚\耳\本編\01 こんばんは.mp3");
        await contents.Alignment;
        Assert.True(contents.First.CanFollow);
        contents.Follow(7);
        Assert.StartsWith("まずは肩", contents.First.Lines[contents.First.CurrentLine]);
        contents.Follow(12);
        Assert.StartsWith("それでは", contents.First.Lines[contents.First.CurrentLine]);
        contents.First.ChooseLine(4);
        Assert.Equal(6, seeked);
        seeked = null;
        contents.First.ChooseLine(2); // （扉の開く音）には時刻がない
        Assert.Null(seeked);

        // 字幕も文字起こしもない曲では、わけと「文字に起こす」
        IReadOnlyList<ContentNode>? asked = null;
        contents.TranscribeRequested += (tracks, _) => asked = tracks;
        contents.MarkCurrent(@"X:\架空の棚\耳\本編\02 おやすみ.mp3");
        await contents.Alignment;
        Assert.Equal((false, true, -1), (contents.First.CanFollow, contents.First.OffersTranscribe, contents.First.CurrentLine));
        contents.First.TranscribeCommand.Execute(null);
        Assert.Equal("02 おやすみ.mp3", Assert.Single(asked!).Name);

        // 字幕のファイルは、その曲の時刻で。流していない曲の行を押すと、その曲の途中から
        await contents.ShowAsync(Node(contents, "01 こんばんは.lrc"));
        Assert.StartsWith("0:02　こんばんは", contents.First.Text);
        Assert.False(contents.First.CanFollow);
        contents.First.ChooseLine(2);
        Assert.Equal(("本編 / 01 こんばんは.mp3", 11.5), played);
    }

    [Fact]
    public async Task Words_ComeFromTheTranscript_AndRefreshWhenItIsDone()
    {
        var row = AnyRow();
        IReadOnlyList<Core.Model.TimedLine>? spoken = null;
        var sample = Sample(row);
        var contents = new WorkContentsViewModel(row, [.. sample.AllNodes.Where(n => n.Entry is not null).Select(n => n.Entry!)], (_, _) => Encoding.UTF8.GetBytes(Script)) { AllowsTranscribe = true, Transcript = _ => spoken };
        var track = Node(contents, "02 おやすみ.mp3");
        await contents.ShowAsync(track);
        Assert.Equal((PaneKind.Note, true), (contents.First.Kind, contents.First.OffersTranscribe));

        spoken = [new(1_000, 3_000, "それでは耳かきを始めていきます"), new(4_000, 6_000, "おやすみなさい、また明日")];
        await contents.RefreshWordsAsync([track.Entry!.FullPath]);
        Assert.Equal(PaneKind.Text, contents.First.Kind);
        Assert.Equal([1_000, 4_000], contents.First.Starts.Select(s => s!.Value));
    }

    [Fact]
    public async Task Find_IgnoresKanaWidthAndCase()
    {
        var contents = Sample(AnyRow());
        await contents.ShowAsync(Node(contents, "台本.txt"));
        var pane = contents.First;
        pane.ToggleFindCommand.Execute(null);
        pane.Query = "オヤスミ";
        Assert.Equal("1 / 1", pane.FindText);
        Assert.Equal("おやすみ", pane.Text.Substring(pane.Matches[0].Start, pane.Matches[0].Length));
        pane.Query = "を";
        Assert.Equal((2, "1 / 2"), (pane.Matches.Count, pane.FindText));
        pane.PreviousMatchCommand.Execute(null); // 最初の前は、最後
        Assert.Equal("2 / 2", pane.FindText);
        pane.Query = "ありません";
        Assert.Equal("見つかりません", pane.FindText);
        pane.ToggleFindCommand.Execute(null);
        Assert.Equal(("", false), (pane.Query, pane.IsFinding));
        Assert.Equal("abc123 あ", ContentPane.Fold("ＡＢＣ１２３　ア"));
    }

    // ---- 本物のファイルで ----

    private const string Work = @"40_voice\[RJ00000001] 架空の音声作品";

    private sealed class NullOpener : IFileOpener
    {
        public OpenResult Open(string path) => OpenResult.Opened;

        public OpenResult Reveal(string path) => OpenResult.Opened;
    }

    private sealed class RenameTo : IDialogService
    {
        public string? Name { get; set; }

        public string? PickFolder(string title) => null;

        public string? Picture { get; set; }

        public string? SelectPicture(string title) => Picture;

        public string? PromptRename(string heading, string currentName, string? extension, Func<string, RenamePreview> preview) => Name;

        public bool Confirm(string heading, string message, IReadOnlyList<string> details, string confirmText) => false;

        public string? PromptText(string heading, string message, string initial, string confirmText, IReadOnlyList<string> suggestions, Func<string, string?> validate) => null;
    }

    private FakeRecycleBin _bin = new();

    private (LibraryService Library, ShellViewModel Shell, RenameTo Dialogs, string Folder) Shell(Action<string>? arrange = null, IMediaPlayerFactory? players = null, string? noBin = null)
    {
        var place = _temp.Combine(Guid.NewGuid().ToString("N"));
        var volumes = new FakeVolumeCatalog();
        volumes.Set("vol-e", Path.Combine(place, "E"));
        var database = new CatalogDatabase(Path.Combine(place, "data", "library.db"));
        database.Migrate();
        _bin = new FakeRecycleBin { Holding = Path.Combine(place, "ごみ箱"), Unavailable = noBin };
        var library = new LibraryService(new CatalogStore(database), volumes, new DirectoryWalker(new ZipInspector()), _bin,
            new OperationJournal(Path.Combine(place, "data", "journal", "operations.jsonl")));
        var root = DemoLibrary.Create(Path.Combine(place, "E"));
        var folder = Path.Combine(root, Work);
        File.WriteAllText(Path.Combine(folder, "台本.txt"), Script);
        arrange?.Invoke(root);
        library.AddRoot(root);
        library.ScanRoot(library.GetRoots().Single());
        var dialogs = new RenameTo();
        var shell = TestShell.Flat(new ShellViewModel(library, new NullOpener(), dialogs, settings: new ViewSettingsStore(Path.Combine(place, "data", "settings.json")), players: players ?? new PlaybackTests.FakeFactory()));
        shell.Reload();
        TestShell.ShowAllMedia(shell);
        Trace = () =>
        {
            var now = library.ListWorks().FirstOrDefault(w => w.SourcePath == Work);
            var (entries, error) = now is null ? (null, "作品なし") : library.ListContents(now, library.GetRoots());
            var all = string.Join("; ", library.ListWorks().Where(w => w.SourcePath.StartsWith("40_voice", StringComparison.Ordinal)).Select(w => w.Unit + " " + w.SourcePath));
            return $"[{all}] {shell.StatusText} / {shell.Contents?.AllNodes.Count()} / DB kept={now?.IsKept} {now?.Id} {entries?.Count} {error}";
        };
        return (library, shell, dialogs, folder);
    }

    private static async Task<WorkContentsViewModel> OpenAsync(ShellViewModel shell, string title)
    {
        await shell.ShowContentsCommand.ExecuteAsync(shell.Works.First(w => w.Title.Contains(title, StringComparison.Ordinal)));
        var contents = Assert.IsType<WorkContentsViewModel>(shell.Contents);
        contents.Tab = ContentTab.Folders; // 全部のファイルが並ぶ形で確かめる
        return contents;
    }

    [Fact]
    public async Task Delete_MovesTheFileToTheBin_KeepsPlaying_AndUndoBringsItBack()
    {
        var (_, shell, _, folder) = Shell();
        var contents = await OpenAsync(shell, "架空の音声作品");
        await contents.ShowAsync(Node(contents, "台本.txt"));
        contents.Play(Node(contents, "02 おわり.mp3"));
        await WaitUntil(() => shell.Player is not null, "再生");
        var player = shell.Player!;
        Assert.Equal((2, 1), (player.Items.Count, player.Index));

        // 流していない方の曲: 止めずに、曲の一覧から外す
        contents.Pick(Node(contents, "01 はじまり.mp3"));
        contents.FileActionCommand.Execute("delete");
        await WaitUntil(() => shell.Player is { Items.Count: 1 }, "曲の一覧から外れる");
        Assert.False(File.Exists(Path.Combine(folder, "mp3", "01 はじまり.mp3")));
        Assert.EndsWith("02 おわり.mp3", shell.Player!.Items[0].Path);
        await WaitUntil(() => shell.Contents is { } now && !ReferenceEquals(now, contents) && now.First.IsText, "中身の作り直し");
        Assert.DoesNotContain(shell.Contents!.AllNodes, n => n.Name == "01 はじまり.mp3");
        Assert.Equal("台本.txt", shell.Contents.First.Title); // 読んでいたものは、そのまま

        await shell.UndoCommand.ExecuteAsync(null);
        Assert.True(File.Exists(Path.Combine(folder, "mp3", "01 はじまり.mp3")));
        await WaitUntil(() => shell.Contents!.AllNodes.Any(n => n.Name == "01 はじまり.mp3"), "一覧に戻る");

        // フォルダーと、その中の曲を一緒に選んでも、フォルダーだけを移す
        contents = shell.Contents!;
        contents.Pick(Node(contents, "wav"));
        Node(contents, "wav").IsExpanded = true;
        contents.Pick(Node(contents, "wav").Children[0], toggle: true);
        contents.FileActionCommand.Execute("delete");
        await WaitUntil(() => !Directory.Exists(Path.Combine(folder, "wav")), "フォルダーの削除");
        await WaitUntil(() => shell.Contents!.AllNodes.All(n => n.Name != "wav"), "一覧から消える");
        Assert.Contains("wav", shell.UndoText);
    }

    /// <summary>2027-01-02 ユーザー指摘「削除をしてもすぐ反映されない」: ファイルを移し終えるのを待たずに、曲の一覧から外す。移している途中に Ctrl+Z を押しても、移し終えてから戻る。</summary>
    [Fact]
    public void Delete_LeavesTheListAtOnce_WhileTheFileIsStillMoving() => UiThread.Run(async () =>
    {
        var (_, shell, _, folder) = Shell();
        var contents = await OpenAsync(shell, "架空の音声作品");
        using var open = new ManualResetEventSlim();
        _bin.BeforeMove = _ => open.Wait(TimeSpan.FromSeconds(20));
        contents.Pick(Node(contents, "wav"));
        contents.FileActionCommand.Execute("delete");
        var shown = shell.Contents!;
        Assert.DoesNotContain(shown.AllNodes, n => n.Name == "wav");
        Assert.True(Directory.Exists(Path.Combine(folder, "wav")));
        Assert.True(shell.CanUndo);

        // 続けてもう 1 つ消しても、前に消したものは戻って見えない
        shown.Pick(Node(shown, "01 はじまり.mp3"));
        shown.FileActionCommand.Execute("delete");
        Assert.DoesNotContain(shell.Contents!.AllNodes, n => n.Name is "wav" or "01 はじまり.mp3");
        open.Set();
        await shell.FileWork;
        Assert.False(Directory.Exists(Path.Combine(folder, "wav")));
        Assert.False(File.Exists(Path.Combine(folder, "mp3", "01 はじまり.mp3")));
        Assert.DoesNotContain(shell.Contents!.AllNodes, n => n.Name is "wav" or "01 はじまり.mp3");
        Assert.Equal("「01 はじまり.mp3」をごみ箱へ移しました（Ctrl+Z で元に戻せます）", shell.StatusText);
        Assert.Equal(2, shell.UndoCount);

        // 移している途中の Ctrl+Z
        open.Reset();
        shown = shell.Contents!;
        shown.Pick(Node(shown, "台本.txt"));
        shown.FileActionCommand.Execute("delete");
        var undoing = shell.UndoCommand.ExecuteAsync(null);
        open.Set();
        await undoing;
        Assert.True(File.Exists(Path.Combine(folder, "台本.txt")));
        Assert.Contains(shell.Contents!.AllNodes, n => n.Name == "台本.txt");
        Assert.Equal(2, shell.UndoCount);
    });

    /// <summary>ごみ箱へ移せなかったら、一覧に戻して理由を出す。そのときの Ctrl+Z は、前の操作を戻さない。</summary>
    [Fact]
    public void Delete_ThatFails_ComesBackWithTheReason() => UiThread.Run(async () =>
    {
        var (_, shell, _, folder) = Shell(noBin: "このドライブではごみ箱が使えないため、削除しません");
        shell.SeedUndo("前の操作");
        var contents = await OpenAsync(shell, "架空の音声作品");
        contents.Pick(Node(contents, "台本.txt"));
        contents.FileActionCommand.Execute("delete");
        Assert.DoesNotContain(shell.Contents!.AllNodes, n => n.Name == "台本.txt");
        await shell.UndoCommand.ExecuteAsync(null);
        await shell.FileWork;
        Assert.Contains(shell.Contents!.AllNodes, n => n.Name == "台本.txt");
        Assert.True(File.Exists(Path.Combine(folder, "台本.txt")));
        Assert.Equal("「台本.txt」をごみ箱へ移せませんでした: このドライブではごみ箱が使えないため、削除しません", shell.StatusText);
        Assert.Equal(1, shell.UndoCount);
    });

    /// <summary>走査中でも断らず、一覧から外しておいて、走査が終わってから移す。</summary>
    [Fact]
    public void Delete_DuringAScan_Waits() => UiThread.Run(async () =>
    {
        var (_, shell, _, folder) = Shell();
        var contents = await OpenAsync(shell, "架空の音声作品");
        var script = Path.Combine(folder, "台本.txt");
        string? said = null;
        shell.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName != nameof(ShellViewModel.IsScanning) || !shell.IsScanning || said is not null)
                return;
            contents.Pick(Node(contents, "台本.txt"));
            contents.FileActionCommand.Execute("delete");
            said = shell.StatusText;
            Assert.DoesNotContain(shell.Contents!.AllNodes, n => n.Name == "台本.txt");
            Assert.True(File.Exists(script));
        };
        await shell.ScanAllCommand.ExecuteAsync(null);
        await shell.FileWork;
        Assert.Equal("「台本.txt」は、走査が終わりしだいごみ箱へ移します", said);
        Assert.False(File.Exists(script));
    });

    /// <summary>wav を消しても、同じ曲の mp3 が残っていれば、そう知らせる（同じ名前の曲が並び、消えていないように見えた。2027-01-02 ユーザー指摘）。</summary>
    [Fact]
    public void Delete_SaysWhenTheSameTracksRemainInAnotherFormat() => UiThread.Run(async () =>
    {
        var (_, shell, _, folder) = Shell(root =>
        {
            var reversed = Directory.CreateDirectory(Path.Combine(root, Work, "左右逆")).FullName;
            foreach (var name in new[] { "01 はじまり 左右逆.wav", "02 おわり 左右逆.wav", "01 はじまり 左右逆　SEなし.mp3", "02 おわり 左右逆　SEなし.mp3" })
                File.WriteAllBytes(Path.Combine(reversed, name), [1, 2, 3]);
        });
        var contents = await OpenAsync(shell, "架空の音声作品");
        var version = contents.Versions.Single(v => v.Name == "左右逆 / wav");
        Assert.Contains(contents.Versions, v => v.Name == "左右逆 / mp3");
        version.DeleteCommand.Execute(null);
        Assert.DoesNotContain(shell.Contents!.Versions, v => v.Name == "左右逆 / wav");
        await shell.FileWork;
        Assert.Equal("2 個のファイルをごみ箱へ移しました（Ctrl+Z で元に戻せます）。同じ曲の mp3 が 2 曲残っています", shell.StatusText);
        Assert.Equal(2, Directory.GetFiles(Path.Combine(folder, "左右逆")).Length);
        Assert.Contains(shell.Contents!.Versions, v => v.Name == "左右逆 / mp3");
    });

    /// <summary>ジャケットの下に、作者・声優・イラスト・公開日・ジャンルを並べる（2027-01-02 ユーザー希望）。タグを変えたら、開いたままでも変わる。</summary>
    [Fact]
    public void Credits_ShowTheTagsOfTheWork() => UiThread.Run(async () =>
    {
        var (library, shell, _, _) = Shell();
        var work = library.ListWorks().Single(w => w.SourcePath == Work);
        Assert.Null(library.SetWorkTags(work, ["作者:架空サークル", "声優:架空 花子", "声優:架空 月子", "イラスト:架空絵師", "ジャンル:癒し", "ジャンル:耳かき", "寝る前"]));
        shell.Reload();
        var contents = await OpenAsync(shell, "架空の音声作品");
        Assert.Equal(["作者=架空サークル", "声優=架空 月子/架空 花子", "イラスト=架空絵師", "ジャンル=癒し/耳かき", "タグ=寝る前"],
            contents.Credits.Where(l => l.Label != "公開日").Select(l => $"{l.Label}={string.Join("/", l.Items.Select(i => i.Text).Order(StringComparer.Ordinal))}"));
        var view = new ShellView { DataContext = shell };
        UiThread.Layout(view, 1400, 860);
        var lines = (ItemsControl)((ContentPaneView)view.AudioScreen.FindName("FirstView")).FindName("CreditLines");
        Assert.Equal(contents.Credits.Count, lines.Items.Count);
        Assert.True(lines.ActualHeight > 60);
        if (Environment.GetEnvironmentVariable("ZZ_SHOT") is { Length: > 0 } shot)
        {
            var bitmap = new RenderTargetBitmap(1400, 860, 96, 96, PixelFormats.Pbgra32);
            bitmap.Render(view);
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(bitmap));
            using var file = File.Create(shot);
            encoder.Save(file);
        }
    });

    /// <summary>操作の結果の知らせは、音声の画面の上に出す（前は画面の裏に隠れ、消せたのか分からなかった）。</summary>
    [Fact]
    public void Results_AreShownOverTheAudioScreen() => UiThread.Run(async () =>
    {
        var (_, shell, _, _) = Shell();
        var view = new ShellView { DataContext = shell };
        UiThread.Layout(view, 1280, 800);
        Assert.Equal(0, Panel.GetZIndex(view.Toast));
        await OpenAsync(shell, "架空の音声作品");
        UiThread.Layout(view, 1280, 800);
        Assert.True(Panel.GetZIndex(view.Toast) > Panel.GetZIndex(view.AudioScreen));
        shell.StatusText = "「架空の曲」をごみ箱へ移しました（Ctrl+Z で元に戻せます）";
        UiThread.Layout(view, 1280, 800);
        var toast = view.Toast.Card;
        Assert.Equal(Visibility.Visible, toast.Visibility);
        var bar = (FrameworkElement)view.AudioScreen.FindName("Bar");
        Assert.True(toast.TranslatePoint(new Point(0, toast.ActualHeight), view).Y <= bar.TranslatePoint(default, view).Y); // 操作の段に重ねない
    });

    [Fact]
    public async Task Rename_OfThePlayingTrack_GoesOnFromTheSamePlace()
    {
        var (_, shell, dialogs, folder) = Shell();
        var contents = await OpenAsync(shell, "架空の音声作品");
        contents.Play(Node(contents, "01 はじまり.mp3"), 1.5);
        await WaitUntil(() => shell.Player is not null, "再生");
        var before = shell.Player!;

        dialogs.Name = "01 はじめに";
        contents.Pick(Node(contents, "01 はじまり.mp3"));
        contents.FileActionCommand.Execute("rename");
        await WaitUntil(() => shell.Player is { } now && !ReferenceEquals(now, before), "流し直す");
        Assert.True(File.Exists(Path.Combine(folder, "mp3", "01 はじめに.mp3")));
        Assert.Equal((2, 0, "mp3 / 01 はじめに.mp3"), (shell.Player!.Items.Count, shell.Player.Index, shell.Player.Items[0].Title));
        Assert.Equal(1.5, shell.Player.Position);
        await WaitUntil(() => shell.Contents!.CurrentTrack?.Name == "01 はじめに.mp3", "流している印");
    }

    [Fact]
    public async Task ASingleTrack_IsListedWithTheFilesBesideIt_AndDeletingItClosesTheScreen()
    {
        var (_, shell, _, _) = Shell(root =>
        {
            var place = Path.Combine(root, @"40_voice\単体");
            File.WriteAllText(Path.Combine(place, "朗読の台本.txt"), Script);
            File.Delete(Path.Combine(root, @"40_voice\RJ00000004.zip")); // 後ろに並ぶ音声の作品がないとき（あれば、次の作品を開く）
        });
        var contents = await OpenAsync(shell, "架空の朗読");
        Assert.Contains(contents.Roots, n => n.Name == "朗読の台本.txt");
        var track = contents.Roots.Single(n => n.IsAudio);
        contents.Play(track);
        await WaitUntil(() => shell.Player is not null, "再生");

        // 曲と隣の台本を一緒に選んで消す
        var script = contents.Roots.Single(n => n.Name == "朗読の台本.txt");
        contents.PickAll();
        contents.FileActionCommand.Execute("delete");
        await WaitUntil(() => !File.Exists(track.Entry!.FullPath) && !File.Exists(script.Entry!.FullPath), "削除");
        await WaitUntil(() => shell.Contents is null && !shell.IsContentsOpen, "画面をしまう");
        Assert.Null(shell.Player);
        // 曲（作品）と台本は別々の取り消しになる。どちらが先に積まれるかは決まっていない
        for (var i = 0; i < 2; i++)
        {
            await WaitUntil(() => shell.CanUndo, "元に戻せる");
            await shell.UndoCommand.ExecuteAsync(null);
        }
        Assert.True(File.Exists(track.Entry!.FullPath));
        Assert.True(File.Exists(script.Entry!.FullPath));
    }

    [Fact]
    public async Task TheBar_OpensAndClosesTheScreen()
    {
        var (_, shell, _, _) = Shell();
        var contents = await OpenAsync(shell, "架空の音声作品");
        contents.PlayFromStartCommand.Execute(null);
        await WaitUntil(() => contents.IsNowPlaying, "再生");
        Assert.False(shell.ShowMiniPlayerBar); // 出している間は、その画面の操作の段を使う
        await shell.ToggleContentsCommand.ExecuteAsync(null);
        Assert.False(shell.IsContentsOpen);
        Assert.True(shell.ShowMiniPlayerBar);
        // ほかの作品の中身を見ているときに押すと、流している作品の中身に替わる
        await OpenAsync(shell, "架空のささやき");
        Assert.True(shell.ShowMiniPlayerBar); // ほかの作品を流している
        await shell.ToggleContentsCommand.ExecuteAsync(null);
        Assert.True(shell.IsContentsOpen);
        Assert.Contains("架空の音声作品", shell.Contents!.Work.Title);
    }

    /// <summary>2026-12-23 ユーザー希望「ビュワーを開いてるときは裏の作業を隠してほしい。もちろん音声ビュワーも」。</summary>
    [Fact]
    public void WhileTheScreenIsOpen_TheWorkPanelIsHidden_AndTheScreenHasCaptions() => UiThread.Run(async () =>
    {
        await Task.Yield();
        var (_, shell, _, folder) = Shell();
        shell.BeginActivity("架空のコピー").Percent = 40;
        var view = new ShellView { DataContext = shell };
        UiThread.Layout(view, 1280, 800);
        Assert.True(shell.ShowsActivityPanel);

        var contents = await OpenAsync(shell, "架空の音声作品");
        Assert.False(shell.ShowsActivityPanel);
        contents.PlayFromStartCommand.Execute(null);
        await WaitUntil(() => contents.CurrentTrack is not null, "再生");
        UiThread.Layout(view, 1280, 800);
        var screen = All<WorkContentsView>(view).Single();
        Assert.Equal(Visibility.Visible, screen.Visibility);
        var button = (Button)screen.FindName("CaptionButton");
        button.Command.Execute(null);
        Assert.True(shell.ShowsCaptions);
        Assert.True(contents.HasCaptionBand);
        await WaitUntil(() => contents.CaptionNote.Length > 1, "字幕の知らせ");
        UiThread.Layout(view, 1280, 800);
        Draw(view, "audio-captions", 1280, 800);

        await shell.ToggleContentsCommand.ExecuteAsync(null);
        Assert.True(shell.ShowsActivityPanel);
        UiThread.Layout(view, 1280, 800);
        Assert.Equal(Visibility.Collapsed, screen.Visibility);
        var place = Directory.GetParent(folder)!.Parent!.Parent!.Parent!.FullName;
        Assert.True(new ViewSettingsStore(Path.Combine(place, "data", "settings.json")).Load().ShowCaptions);
    });

    // ---- 版と曲だけの並び（2026-12-23 ユーザー希望「音声の一覧が見にくい」） ----

    private static WorkContentsViewModel Album(WorkRow row, params string[] names) =>
        new(row, [.. names.Select(n => new ContentEntry(n, 100, @"X:\架空の棚\耳\" + n))], (_, _) => Picture()) { AllowsTranscribe = true };

    private static List<string> Listed(WorkContentsViewModel contents) =>
        [.. contents.Rows.Select(r => r.IsHeading ? $"[{r.Name}]" : r.IsGallery ? $"絵 {r.Images.Count}" : r.IsTrackRow ? $"{r.TrackNumber} {r.TrackTitle}" : r.Name)];

    [Fact]
    public void Tracks_AreListedByVersion_AndPicturesAndScriptsHaveTheirOwnTabs() => UiThread.Run(async () =>
    {
        await Task.Yield();
        var contents = Album(AnyRow(), @"SEあり\mp3\01_はじめに.mp3", @"SEあり\mp3\02_おやすみ.mp3", @"SEあり\wav\01_はじめに.wav", @"SEあり\wav\02_おやすみ.wav",
            @"SEなし\mp3\01_はじめに.mp3", @"SEなし\mp3\02_おやすみ.mp3", @"おまけ\雨の音.mp3", @"絵\1.png", @"絵\2.png", "台本.txt", @"SEあり\mp3\01_はじめに.vtt");
        Assert.Equal(ContentTab.Tracks, contents.Tab);
        Assert.Equal(["SEあり / mp3", "SEあり / wav", "SEなし / mp3"], contents.Versions.Select(v => v.Name));
        Assert.Equal(["[そのほか]", "1 はじめに", "2 おやすみ", "[おまけ]", "1 雨の音"], Listed(contents));
        Assert.Equal(("曲 3", "画像 2", "台本 2", true), (contents.TracksTabText, contents.PicturesTabText, contents.ScriptsTabText, contents.ShowsVersions));

        // 選んだ版を上から流す。区切りをまたいで続ける
        var asked = new List<(string[] Names, int Index)>();
        var preferred = new List<string>();
        contents.PlayRequested += (items, index, _) => asked.Add(([.. items.Select(i => i.Name)], index));
        contents.DefaultVariantRequested += preferred.Add;
        contents.Play(contents.Rows[2]);
        Assert.Equal((3, 1), (asked[^1].Names.Length, asked[^1].Index));

        // 別版のフォルダーを選ぶと、次からもその版を流す。見えなくなった曲は、選んだままにしない
        contents.Pick(contents.Rows[1]);
        contents.ChooseVersionCommand.Execute(contents.Versions[2]);
        Assert.Equal(["SEなし"], preferred);
        Assert.Empty(contents.Selected);
        Assert.Equal(@"SEなし\mp3\01_はじめに.mp3", contents.Rows[1].Entry!.RelativePath);

        // wav は「続きから再生」の版ではないので、「再生」はその版を最初から流す
        contents.ChooseVersionCommand.Execute(contents.Versions[1]);
        contents.ResumeCommand.Execute(null);
        Assert.Equal(0, asked[^1].Index);
        Assert.StartsWith("01_はじめに.wav", asked[^1].Names[0]);

        // 見出しは選べない
        contents.PickAll();
        Assert.Equal(3, contents.Selected.Count);

        contents.Tab = ContentTab.Pictures;
        Assert.Equal(["絵 2"], Listed(contents));
        contents.Tab = ContentTab.Scripts;
        Assert.Equal(["台本.txt", "[字幕]", "01_はじめに.vtt"], Listed(contents));
        contents.Tab = ContentTab.Folders;
        Assert.Equal("SEあり", contents.Rows[0].Name);
        Assert.Contains(contents.Rows, r => r.Depth == 2);

        // 流している曲の版を出す。ほかの版を見ているときは、曲が進んでも変えない
        contents.Tab = ContentTab.Tracks;
        contents.MarkCurrent(contents.Versions[0].Tracks.First().Entry!.MediaPath);
        Assert.True(contents.Versions[0].IsChosen);
        contents.ChooseVersionCommand.Execute(contents.Versions[2]);
        contents.MarkCurrent(contents.Versions[0].Tracks.ElementAt(1).Entry!.MediaPath);
        Assert.True(contents.Versions[2].IsChosen);
    });

    [Fact]
    public void Lengths_ArriveInTheBackground_AndOnlyForTheShownVersion() => UiThread.Run(async () =>
    {
        var asked = new List<int>();
        var contents = new WorkContentsViewModel(AnyRow(), [.. new[] { @"mp3\01 朝.mp3", @"mp3\02 夜.mp3", @"wav\01 朝.wav", @"wav\02 夜.wav" }.Select(n => new ContentEntry(n, 100, @"X:\架空の棚\" + n))])
        {
            ReadLengths = (tracks, found, _) =>
            {
                asked.Add(tracks.Count);
                found(tracks[0], 754);
                found(tracks[1], 0);
            },
        };
        var (first, second) = (contents.Rows[0], contents.Rows[1]);
        Assert.Equal(ContentNode.UnknownLength, first.Length);
        await contents.LoadLengthsAsync();
        await WaitUntil(() => second.Length.Length == 0, "長さ");
        Assert.Equal("12:34", first.Length);
        await contents.LoadLengthsAsync(); // 分かっているものは、もう読まない
        Assert.Equal([2], asked);
        contents.ChooseVersionCommand.Execute(contents.Versions[1]);
        await WaitUntil(() => contents.Rows[0].Length == "12:34", "wav の長さ");
        Assert.Equal([2, 2], asked);
    });

    // ---- 画面の下の字幕（2026-12-23 ユーザー希望「台本を字幕に」「字幕ボタンがほしい」） ----

    [Fact]
    public void Captions_UseTheScript_AndAskToListenOnlyOnce() => UiThread.Run(async () =>
    {
        await Task.Yield();
        IReadOnlyList<Core.Model.TimedLine>? heard = null;
        var script = "タイトル：架空の夜\n【効果音：雨】\n話し手「こんばんは、今夜は静かな雨が降っていますね」\n話し手「窓のそばで、温かいお茶をゆっくり飲みましょうか」\n（ため息）\n話し手「それでは、目を閉じて深く息を吸ってください」";
        var contents = new WorkContentsViewModel(AnyRow(), [new("01 雨.mp3", 1, @"X:\架空の棚\耳\01 雨.mp3"), new("台本.txt", 900, @"X:\架空の棚\耳\台本.txt")], (_, _) => Encoding.UTF8.GetBytes(script))
        {
            AllowsTranscribe = true, Transcript = _ => heard, ShowsCaptions = true, IsSheetShown = true,
        };
        var asked = 0;
        contents.TranscribeRequested += (tracks, _) => asked += tracks.Count;
        Assert.False(contents.HasCaptionBand); // 何も流していない
        contents.MarkCurrent(contents.Rows[0].Entry!.MediaPath);
        await WaitUntil(() => asked == 1, "聞き取りを頼む");
        Assert.True(contents.HasCaptionBand);
        Assert.Contains("順番を待っています", contents.CaptionNote);
        contents.Hear(@"X:\架空の棚\耳\01 雨.mp3", 0.45);
        Assert.Equal("聞き取っています… 45%", contents.CaptionNote);

        // 聞き取れなかったら、もう一度は頼まない
        await contents.RefreshWordsAsync([@"X:\架空の棚\耳\01 雨.mp3"]);
        Assert.Equal((1, "この曲を聞き取れませんでした"), (asked, contents.CaptionNote));

        // 聞き取った文は聞き間違いがあるが、出すのは台本の文
        heard = [new(1000, 5000, "こんばんは 今夜は静かな飴が降っていますね"), new(6000, 11000, "窓のそばで暖かいお茶をゆっくり飲みましょうか"), new(14000, 19000, "それでは目を閉じて深く息を吸って下さい"), new(40000, 42000, "おやすみなさい")];
        await contents.RefreshWordsAsync([@"X:\架空の棚\耳\01 雨.mp3"]);
        Assert.Equal("", contents.CaptionNote);
        contents.Follow(2);
        Assert.Equal("こんばんは、今夜は静かな雨が降っていますね", contents.CaptionText);
        contents.Follow(7);
        Assert.Equal("窓のそばで、温かいお茶をゆっくり飲みましょうか", contents.CaptionText);
        var view = new WorkContentsView { DataContext = contents };
        UiThread.Layout(view, 1280, 620);
        Draw(view, "audio-caption-words", 1280, 620);
        contents.Follow(30);
        Assert.Equal("", contents.CaptionText); // 話していない所
        contents.Follow(41);
        Assert.Equal("おやすみなさい", contents.CaptionText); // 台本にない所は、聞き取った文

        contents.ShowsCaptions = false;
        Assert.Equal((false, ""), (contents.HasCaptionBand, contents.CaptionText));
    });

    private const string Translated = "[00:01.00]晚上好，今天晚上下着安静的雨呢。\n[00:05.00]我们坐在窗边慢慢喝一杯热茶吧。\n[00:09.00]那么，请闭上眼睛。";

    /// <summary>隣の字幕が中国語だけなら、日本語の聞き取りを使う（2027-01-01 ユーザー「なぜかこれ中国語の字幕になってる」）。聞き取れない曲では、隣の字幕を出す。</summary>
    [Fact]
    public void Captions_InChinese_GiveWayToTheJapaneseOnes() => UiThread.Run(async () =>
    {
        await Task.Yield();
        const string track = @"X:\架空の棚\耳\01 雨.mp3";
        IReadOnlyList<Core.Model.TimedLine>? heard = null;
        var asked = 0;
        WorkContentsViewModel Open(bool canListen, params (string Name, string Text)[] subtitles)
        {
            var contents = new WorkContentsViewModel(AnyRow(), [new("01 雨.mp3", 1, track), .. subtitles.Select(s => new ContentEntry(s.Name, 900, @"X:\架空の棚\耳\" + s.Name))],
                (entry, _) => Encoding.UTF8.GetBytes(subtitles.Single(s => s.Name == entry.RelativePath).Text))
            {
                AllowsTranscribe = canListen, Transcript = _ => heard, ShowsCaptions = true, IsSheetShown = true,
            };
            contents.TranscribeRequested += (tracks, _) => asked += tracks.Count;
            contents.MarkCurrent(track);
            return contents;
        }

        var contents = Open(true, ("01 雨.lrc", Translated));
        await WaitUntil(() => asked == 1, "聞き取りを頼む");
        contents.Follow(2);
        Assert.Equal("", contents.CaptionText);
        heard = [new(1000, 5000, "こんばんは、今夜は雨です", Core.Model.WordTimes.Write(12, [(0, 0), (6, 800)]))];
        await contents.RefreshWordsAsync([track]);
        contents.Follow(2);
        Assert.Equal("こんばんは、今夜は雨です", contents.CaptionText);

        // 日本語の字幕も付いていれば、それを使う
        contents = Open(true, ("01 雨.lrc", Translated), ("01 雨.ja.srt", "1\n00:00:01,000 --> 00:00:04,000\n静かな雨の音がします\n"));
        await WaitUntil(() => contents.CaptionNote != "…", "日本語の字幕");
        contents.Follow(2);
        Assert.Equal((1, "静かな雨の音がします"), (asked, contents.CaptionText));

        heard = null;
        contents = Open(false, ("01 雨.lrc", Translated));
        await WaitUntil(() => contents.CaptionNote != "…", "隣の字幕");
        contents.Follow(2);
        Assert.StartsWith("晚上好", contents.CaptionText);
    });

    /// <summary>言葉ごとの時刻がない、前の聞き取りは、字幕を出したまま 1 回だけ聞き取り直し、終われば入れ替える。</summary>
    [Fact]
    public void Captions_FromAnOldListening_AreListenedAgainOnce() => UiThread.Run(async () =>
    {
        await Task.Yield();
        const string track = @"X:\架空の棚\耳\01 雨.mp3";
        IReadOnlyList<Core.Model.TimedLine> heard = [new(1000, 9000, "静かな雨の音がします")];
        var asked = 0;
        var contents = new WorkContentsViewModel(AnyRow(), [new("01 雨.mp3", 1, track)], (_, _) => []) { AllowsTranscribe = true, Transcript = _ => heard, ShowsCaptions = true };
        contents.TranscribeRequested += (tracks, _) => asked += tracks.Count;
        contents.MarkCurrent(contents.Rows[0].Entry!.MediaPath);
        await WaitUntil(() => contents.CaptionNote != "…", "字幕");
        contents.Follow(2);
        Assert.Equal((0, "静かな雨の音がします"), (asked, contents.CaptionText)); // 画面をしまっている間は、聞き取りを始めない
        contents.IsSheetShown = true;
        await WaitUntil(() => asked == 1, "聞き取り直しを頼む");
        contents.Hear(track, 0.5);
        contents.Follow(2);
        Assert.Equal(("", "静かな雨の音がします"), (contents.CaptionNote, contents.CaptionText));

        heard = [new(6000, 9000, "静かな雨の音がします", Core.Model.WordTimes.Write(9, [(0, 0), (4, 800)]))];
        await contents.RefreshWordsAsync([track]);
        contents.Follow(2);
        Assert.Equal((1, ""), (asked, contents.CaptionText));
        contents.Follow(7);
        Assert.Equal("静かな雨の音がします", contents.CaptionText);

        // 時刻を出せなかったもの（空）は、頼み直さない
        heard = [new(1000, 9000, "静かな雨の音がします", "")];
        (contents.ShowsCaptions, contents.ShowsCaptions) = (false, true);
        await contents.LoadCaptionsAsync();
        Assert.Equal(1, asked);
    });

    [Fact]
    public void NewList_IsDrawn() => UiThread.Run(async () =>
    {
        await Task.Yield();
        string[] titles = ["はじめに", "静かな雨の夜に、窓のそばで温かいお茶をゆっくり飲みながらお話しする時間", "耳かき（右）", "耳かき（左）", "肩たたき", "本の読み聞かせ「架空の森の小さな灯り」", "おやすみなさい"];
        var names = new[] { @"SEあり\mp3", @"SEあり\wav", @"SEなし\mp3" }.SelectMany(f => titles.Select((t, i) => $@"本編\{f}\{i + 1:00}_{t}.{f[^3..]}"))
            .Concat([@"おまけ\雨の音.mp3", @"おまけ\たき火の音.mp3", @"絵\1.png", @"絵\2.png", "台本.txt"]).ToArray();
        var contents = Album(AnyRow(), names);
        contents.ShowsCaptions = true;
        contents.MarkCurrent(contents.Rows.Last(r => r.TrackTitle == "耳かき（右）").Entry!.MediaPath);
        foreach (var (row, i) in contents.Rows.Where(r => r.IsTrackRow).Select((r, i) => (r, i)))
            row.Length = PlayerViewModel.Clock(300 + (i * 217));
        await WaitUntil(() => contents.CaptionNote != "…", "字幕");
        foreach (var (width, height) in new[] { (1280.0, 620.0), (1000.0, 520.0) })
        {
            var view = new WorkContentsView { DataContext = contents };
            UiThread.Layout(view, width, height);
            Assert.Equal(76, ((Border)view.FindName("CaptionBand")).ActualHeight);
            Assert.Equal(contents.Versions.Count, All<Button>((DependencyObject)view.FindName("VersionButtons")).Count());
            var longRow = Part(view, "Row", contents.Rows.First(r => r.TrackTitle.StartsWith("静かな", StringComparison.Ordinal)).Name);
            Assert.InRange(longRow.ActualHeight, 50, 54); // 長い曲名は 2 行まで
            Draw(view, $"audio-list-{width}", width, height);
        }
        contents.Tab = ContentTab.Pictures;
        var pictures = new WorkContentsView { DataContext = contents };
        UiThread.Layout(pictures, 1280, 620);
        Draw(pictures, "audio-pictures", 1280, 620);
    });

    // ---- 描いた画面で ----

    private static void Draw(FrameworkElement view, string name, double width, double height)
    {
        if (Environment.GetEnvironmentVariable("MEDIASHELF_TEST_SHOTS") is not { Length: > 0 } folder)
            return;
        var encoder = new PngBitmapEncoder { Frames = { BitmapFrame.Create(SnapshotRenderer.Render(view, (int)width, (int)height, 1)) } };
        using var file = File.Create(Path.Combine(folder, name + ".png"));
        encoder.Save(file);
    }

    private static IEnumerable<T> All<T>(DependencyObject parent) where T : DependencyObject
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
        {
            var child = VisualTreeHelper.GetChild(parent, i);
            if (child is T found)
                yield return found;
            foreach (var below in All<T>(child))
                yield return below;
        }
    }

    private static Border Part(DependencyObject view, string part, string name) => All<Border>(view).First(b => b.Name == part && b.DataContext is ContentNode node && node.Name == name);

    [Fact]
    public void List_SelectsByDraggingAnArea_AndByPressing() => UiThread.Run(async () =>
    {
        await Task.Yield();
        var contents = Sample(AnyRow());
        var view = new WorkContentsView { DataContext = contents };
        UiThread.Layout(view, 1280, 560);

        // 行の、名前から外れた所から下へ引く: 囲んで選ぶ
        var (first, second) = (Part(view, "Row", "01 こんばんは.mp3"), Part(view, "Row", "02 おやすみ.mp3"));
        Point In(Border row, IInputElement of, double x, double y) => row.TranslatePoint(new Point(x, y), (UIElement)of);
        Assert.True(view.PressAt(first, of => In(first, of, 280, 10), 1, ModifierKeys.None));
        var viewer = SmoothScroll.ViewerOf((DependencyObject)view.FindName("List"))!;
        Assert.True(view.MoveTo(In(second, viewer, 200, 20), ModifierKeys.None));
        Assert.Contains(Node(contents, "01 こんばんは.mp3"), contents.Selected);
        Assert.Contains(Node(contents, "02 おやすみ.mp3"), contents.Selected);
        Assert.Equal(Visibility.Visible, ((Border)view.FindName("MarqueeBox")).Visibility);
        Draw(view, "audio-area", 1280, 560);
        view.Release(ModifierKeys.None);
        Assert.Equal(Visibility.Collapsed, ((Border)view.FindName("MarqueeBox")).Visibility);

        // 押すだけなら、その 1 つを選んで出す
        var script = Part(view, "Row", "台本.txt");
        view.PressAt(script, of => In(script, of, 100, 10), 1, ModifierKeys.None);
        view.Release(ModifierKeys.None);
        Assert.Equal([Node(contents, "台本.txt")], contents.Selected);
        await WaitUntil(() => contents.First.IsText, "台本");

        // 名前から引くと、囲まずにファイルのドラッグ
        var label = All<TextBlock>(first).First(t => t.Name == "Label");
        view.PressAt(label, of => In(first, of, 80, 10), 1, ModifierKeys.None);
        Assert.True(view.MoveTo(In(second, viewer, 80, 20), ModifierKeys.None));
        Assert.Equal(Visibility.Collapsed, ((Border)view.FindName("MarqueeBox")).Visibility);
        Assert.Equal([Node(contents, "台本.txt")], contents.Selected);
        view.Release(ModifierKeys.None);

        // ▽ で開け閉め、ダブルクリックでも
        var folder = Part(view, "Row", "本編");
        var open = Node(contents, "本編").IsExpanded;
        view.PressAt(All<TextBlock>(folder).First(t => t.Name == "Chevron"), of => In(folder, of, 20, 10), 1, ModifierKeys.None);
        Assert.Equal(!open, Node(contents, "本編").IsExpanded);
        view.PressAt(folder, of => In(folder, of, 200, 10), 2, ModifierKeys.None);
        Assert.Equal(open, Node(contents, "本編").IsExpanded);
    });

    [Fact]
    public void Reading_FollowsTheLine_MarksTheWords_AndShowsTwoSideBySide() => UiThread.Run(async () =>
    {
        await Task.Yield();
        var row = AnyRow();
        var random = new Random(3);
        string Kana(int length) => new([.. Enumerable.Range(0, length).Select(_ => (char)random.Next('あ', 'ん'))]);
        var said = Enumerable.Range(1, 400).Select(i => Kana(i % 3 == 0 ? 60 : 16)).ToList(); // 3 行に 1 行は、並べて出すと折り返す長さ
        var script = "架空の台本\n" + string.Join('\n', said.Select((text, i) => $"{text}。架空 {i + 1}"));
        var lines = said.Select((text, i) => new Core.Model.TimedLine((i + 1) * 1000, null, text)).Where((_, i) => i % 2 == 1).ToList();
        ContentEntry[] entries = [new("01 架空の耳.mp3", 1, @"X:\耳\01 架空の耳.mp3"), new("台本.txt", 1, @"X:\耳\台本.txt"), new("表紙.png", 1, @"X:\耳\表紙.png")];
        var contents = new WorkContentsViewModel(row, entries, (e, _) => e.RelativePath.EndsWith("png", StringComparison.Ordinal) ? Picture(400, 300) : Encoding.UTF8.GetBytes(script)) { Transcript = _ => lines };
        await contents.ShowAsync(Node(contents, "表紙.png"));
        await contents.ShowBesideCommand.ExecuteAsync(Node(contents, "台本.txt"));
        contents.MarkCurrent(@"X:\耳\01 架空の耳.mp3");
        await contents.Alignment;
        Assert.True(contents.Second!.CanFollow);

        var view = new WorkContentsView { DataContext = contents };
        UiThread.Layout(view, 1280, 560);
        var reading = All<ReadingText>(view).Single(r => ReferenceEquals(r.DataContext, contents.Second));
        Assert.Equal(0, reading.Offset);
        contents.Follow(200.5);
        Assert.EndsWith("架空 200", contents.Second.Lines[contents.Second.CurrentLine]);
        await WaitUntil(() => reading.Offset > 2000, "今の行へ送る");
        UiThread.Layout(view, 1280, 560);
        contents.Second.ToggleFindCommand.Execute(null);
        contents.Second.Query = "架空";
        UiThread.Layout(view, 1280, 560);
        await Task.Delay(400);
        UiThread.Layout(view, 1280, 560);
        Draw(view, "audio-split", 1280, 560);
        Assert.True(((Canvas)reading.FindName("Marks")).Children.Count > 1, $"印 {((Canvas)reading.FindName("Marks")).Children.Count} 見つかった所 {contents.Second.Matches.Count} 位置 {reading.Offset}"); // 見つかった所の印
        contents.Second.ToggleFindCommand.Execute(null);
        ((Button)reading.FindName("BackToLine")).RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent)); // 「今の行へ」
        contents.Follow(300.5);
        await Task.Delay(400);
        UiThread.Layout(view, 1280, 560);
        Draw(view, "audio-follow", 1280, 560);

        // 狭い窓でも、2 つとも読める
        UiThread.Layout(view, 1000, 400);
        Draw(view, "audio-narrow", 1000, 400);
        Assert.All(All<ContentPaneView>(view), p => Assert.True(p.ActualWidth >= 150));

        contents.Second.CloseCommand.Execute(null);
        UiThread.Layout(view, 1280, 560);
        Assert.Single(All<ContentPaneView>(view), p => p.IsVisible || p.Visibility == Visibility.Visible);
    });

    /// <summary>送ったあとに字が短くなっても落ちない（環境によっては、見えている行の番号が行の数を超える）。</summary>
    [Fact]
    public void Reading_WhenTheTextGetsShorterWhileScrolled_DrawsNoMarks() => UiThread.Run(async () =>
    {
        var script = string.Join('\n', Enumerable.Range(1, 400).Select(i => $"架空の行 {i}"));
        var contents = new WorkContentsViewModel(AnyRow(), [new("台本.txt", 1, @"X:\耳\台本.txt")], (_, _) => Encoding.UTF8.GetBytes(script));
        await contents.ShowAsync(Node(contents, "台本.txt"));
        var view = new WorkContentsView { DataContext = contents };
        UiThread.Layout(view, 1280, 560);
        var reading = All<ReadingText>(view).First(r => ((TextBox)r.FindName("Box")).LineCount > 100);
        var box = (TextBox)reading.FindName("Box");
        box.ScrollToEnd();
        UiThread.Layout(view, 1280, 560);
        reading.DrawMarks();
        Assert.True(reading.Offset > 1000, $"位置 {reading.Offset}");
        box.Text = "架空の 1 行";
        reading.DrawMarks();
        Assert.Empty(((Canvas)reading.FindName("Marks")).Children);
    });

    /// <summary>片側からしか音が出ない曲: 画面の上の知らせと、下のバーの「両方から」。押すと直り、次に開いたときも直したまま。</summary>
    [Fact]
    public void OneSidedTrack_IsToldOnTheScreen() => UiThread.Run(async () =>
    {
        await Task.Yield();
        var (_, shell, _, _) = Shell(players: new LeftOnly());
        var contents = await OpenAsync(shell, "架空の音声作品");
        await contents.ShowAsync(Node(contents, "台本.txt"));
        contents.PlayFromStartCommand.Execute(null);
        await WaitUntil(() => shell.Player is { HasOnlySide: true }, "片側の知らせ");
        shell.Player!.VolumeSlider = 150;
        var view = new ShellView { DataContext = shell };
        UiThread.Layout(view, 1500, 900);
        var notice = All<Border>(view).Single(b => b.Name == "SideNotice");
        Assert.Equal(Visibility.Visible, notice.Visibility);
        Draw(view, "audio-side", 1500, 900);
        UiThread.Layout(view, 1000, 640);
        Draw(view, "audio-side-narrow", 1000, 640);
        Assert.True(((FrameworkElement)All<WorkContentsView>(view).Single().FindName("SeekBar")).ActualWidth > 20);

        // いちばん狭い窓でも、操作は重ならず、画面の外へも出ない
        foreach (var width in new[] { 1000, 800 })
        {
            UiThread.Layout(view, width, 640);
            Draw(view, $"audio-side-{width}", width, 640);
            var screen = All<WorkContentsView>(view).Single();
            var bar = (FrameworkElement)screen.FindName("Bar");
            bool IsOut(DependencyObject part)
            {
                for (var at = part; at != bar; at = VisualTreeHelper.GetParent(at))
                {
                    if (at is UIElement { Visibility: not Visibility.Visible })
                        return false;
                }
                return true;
            }
            var spots = All<Button>(bar).Where(IsOut).Select(b => new Rect(b.TranslatePoint(default, bar), b.RenderSize)).ToList();
            Assert.True(spots.Count >= 15, $"{spots.Count}");
            Assert.All(spots, s => Assert.True(s.Left >= 0 && s.Right <= bar.ActualWidth && s.Bottom <= bar.ActualHeight, $"{width}: {s} が外に出る"));
            for (var i = 0; i < spots.Count; i++)
                Assert.DoesNotContain(spots.Skip(i + 1), other => Rect.Intersect(spots[i], other) is { IsEmpty: false, Width: > 1, Height: > 1 });
        }

        All<Button>(notice).Single().Command.Execute(null);
        Assert.True(shell.Player.BothSides);
        await WaitUntil(() => shell.Player.SideSearch.IsCompleted, "覚える");
    });

    private sealed class LeftOnly : IMediaPlayerFactory
    {
        public IMediaPlayer Create(PlayerOptions options) => new PlaybackTests.FakePlayer { Volume = options.Volume };

        public SoundSide? FindOnlySide(string path, CancellationToken cancel) => SoundSide.Left;
    }

    [Fact]
    public void WorkMenu_ActsOnThisWork() => UiThread.Run(async () =>
    {
        await Task.Yield();
        var (_, shell, _, _) = Shell();
        var contents = await OpenAsync(shell, "架空の音声作品");
        var view = new ShellView { DataContext = shell };
        UiThread.Layout(view, 1280, 800);
        var body = All<WorkContentsView>(view).Single();
        Assert.Equal(contents, body.DataContext);
        Assert.NotNull(body.TryFindResource("WorkMenu") as ContextMenu ?? view.TryFindResource("WorkMenu") as ContextMenu);
        var file = Assert.IsType<ContextMenu>(((FrameworkElement)body.FindName("List")).ContextMenu);
        contents.Pick(Node(contents, "台本.txt"));
        file.DataContext = contents;
        var headers = file.Items.OfType<MenuItem>().Where(i => i.Visibility == Visibility.Visible).Select(i => i.Header as string).ToList();
        Assert.Contains("表示", headers);
        Assert.DoesNotContain("ここから再生", headers);
    });

    // ======== 左の一覧からまとめて消す・サムネイルを変える・ほかのビューアと同じ操作（2027-01-01） ========

    private static async Task<WorkContentsViewModel> OpenTracksAsync(ShellViewModel shell, string title)
    {
        var contents = await OpenAsync(shell, title);
        contents.Tab = ContentTab.Tracks;
        return contents;
    }

    // ---- 削除 ----

    [Fact]
    public async Task DeletingAVersion_MovesItsWholeFolder_StopsItsPlayback_AndUndoBringsItBack()
    {
        var (_, shell, _, folder) = Shell();
        var contents = await OpenTracksAsync(shell, "架空の音声作品");
        Assert.Equal(["mp3", "wav"], contents.Versions.Select(v => v.Name));
        Assert.Equal("この版を削除（ごみ箱へ、2 曲）", contents.Versions[1].DeleteText);
        contents.PlayFromStartCommand.Execute(null);
        await WaitUntil(() => shell.Player is not null, "再生");
        var player = shell.Player;

        // 流していない版: 再生はそのまま、フォルダーごと消える
        contents.Versions[1].DeleteCommand.Execute(null);
        await WaitUntil(() => !Directory.Exists(Path.Combine(folder, "wav")), "wav の削除");
        await WaitUntil(() => shell.Contents is { } now && now.AllNodes.All(n => n.Name != "wav"), "一覧から消える");
        Assert.Same(player, shell.Player);
        Assert.True(Directory.Exists(Path.Combine(folder, "mp3")));
        await shell.UndoCommand.ExecuteAsync(null);
        Assert.Equal(2, Directory.GetFiles(Path.Combine(folder, "wav")).Length);
        await WaitUntil(() => shell.Contents!.Versions.Count == 2, "版が戻る");

        // 流している版: 流す曲がなくなるので止める
        shell.Contents!.Versions[0].DeleteCommand.Execute(null);
        await WaitUntil(() => !Directory.Exists(Path.Combine(folder, "mp3")), "mp3 の削除");
        await WaitUntil(() => shell.Player is null, "再生が止まる");
        await shell.UndoCommand.ExecuteAsync(null);
        Assert.Equal(2, Directory.GetFiles(Path.Combine(folder, "mp3")).Length);
    }

    [Fact]
    public void AVersion_IsDeletedWithItsSubtitles_ButNotWithOtherFiles()
    {
        var contents = Album(AnyRow(), @"SEあり\01.mp3", @"SEあり\01.lrc", @"SEなし\01.mp3", @"SEなし\説明.txt", @"SEなし\01.mp3.vtt", "台本.txt");
        List<string> Deleted(int version)
        {
            List<string> names = [];
            void Take(string action, IReadOnlyList<ContentNode> nodes) => names.AddRange(nodes.Select(n => $"{action} {n.Name}"));
            contents.FileActionRequested += Take;
            contents.Versions[version].DeleteCommand.Execute(null);
            contents.FileActionRequested -= Take;
            return [.. names.Order(StringComparer.Ordinal)];
        }
        Assert.Equal(["delete SEあり"], Deleted(0)); // 曲とその字幕だけのフォルダーは、フォルダーごと
        Assert.Equal(["delete 01.mp3", "delete 01.mp3.vtt"], Deleted(1)); // ほかのファイルがあれば、残す
    }

    [Fact]
    public void AVersionInsideAZip_CannotBeDeleted()
    {
        var contents = Sample(AnyRow(), inZip: true);
        Assert.All(contents.Versions, v => Assert.False(v.CanDelete));
    }

    [Fact]
    public void Headings_PickEverythingBelow_AndTheListHasADeleteButton() => UiThread.Run(async () =>
    {
        await Task.Yield();
        var contents = Album(AnyRow(), @"SEあり\mp3\01_はじめに.mp3", @"SEあり\mp3\02_おやすみ.mp3", @"SEなし\mp3\01_はじめに.mp3", @"SEなし\mp3\02_おやすみ.mp3", @"おまけ\雨の音.mp3");
        List<string> deleted = [];
        contents.FileActionRequested += (action, nodes) => deleted.AddRange(nodes.Select(n => $"{action} {n.Name}"));
        var view = new WorkContentsView { DataContext = contents };
        UiThread.Layout(view, 1280, 700);
        var button = (Button)view.FindName("DeleteChosen");
        Assert.False(button.IsEnabled);
        Assert.Equal("選ぶと、ここから削除できます", contents.ChosenText);

        var heading = contents.Rows.First(r => r.IsHeading);
        var part = Part(view, "Heading", heading.Name);
        void Press(ModifierKeys keys)
        {
            view.PressAt(part, of => part.TranslatePoint(new Point(20, 8), (UIElement)of), 1, keys);
            view.Release(keys);
        }
        Press(ModifierKeys.None);
        Assert.Equal(["01_はじめに.mp3", "02_おやすみ.mp3"], contents.Selected.Select(n => n.Name));
        Assert.Equal("2 件を選択中", contents.ChosenText);
        UiThread.Layout(view, 1280, 700);
        Assert.True(button.IsEnabled);
        Draw(view, "audio-heading", 1280, 700);

        // Ctrl を押しながらなら、足す・外す
        part = Part(view, "Heading", "おまけ");
        Press(ModifierKeys.Control);
        Assert.Equal(3, contents.Selected.Count);
        Press(ModifierKeys.Control);
        Assert.Equal(2, contents.Selected.Count);

        button.Command.Execute(button.CommandParameter);
        Assert.Equal(["delete 01_はじめに.mp3", "delete 02_おやすみ.mp3"], deleted);
    });

    // ---- サムネイル ----

    [Fact]
    public async Task Cover_ChosenFromTheWork_IsShownEverywhere_AndNeverWrittenToTheWorkOrTheDatabase()
    {
        var (library, shell, dialogs, folder) = Shell(root => File.WriteAllBytes(Path.Combine(root, Work, "架空の絵.png"), Picture(60, 40)));
        var data = _temp.Combine("cover-data");
        library.Covers = new WorkCovers(data);
        var original = library.ListWorks().Single(w => w.SourcePath == Work);
        var contents = await OpenAsync(shell, "架空の音声作品");
        Assert.True(contents.CanChangeCover);
        Assert.False(contents.HasOwnCover);
        Assert.False(contents.CanUseAsCover);
        var files = Directory.GetFiles(folder, "*", SearchOption.AllDirectories).Order().ToList();

        contents.Pick(Node(contents, "架空の絵.png"));
        Assert.True(contents.CanUseAsCover);
        contents.UseAsCoverCommand.Execute(null);
        await WaitUntil(() => contents.HasOwnCover, "サムネイル");
        var row = shell.Works.First(w => w.Work.Id == original.Id);
        var chosen = row.Work.ThumbnailPath!;
        Assert.StartsWith(Path.Combine(data, WorkCovers.FolderName), chosen);
        Assert.Equal(chosen, contents.Work.Work.ThumbnailPath);
        var thumbnails = new ThumbnailService(_temp.Combine("thumbs"), new NoShellThumbnails());
        Assert.Equal(1.5, thumbnails.Load(row.Work, @"X:\使わない") is { } drawn ? Math.Round(drawn.Width / drawn.Height, 1) : 0);
        Assert.Contains("架空の絵.png", shell.StatusText);

        // 作品のファイルも DB も変えない。起動し直しても残る
        Assert.Equal(files, Directory.GetFiles(folder, "*", SearchOption.AllDirectories).Order());
        library.Covers = null;
        Assert.Equal(original.ThumbnailPath, library.ListWorks().Single(w => w.Id == original.Id).ThumbnailPath);
        library.Covers = new WorkCovers(data);
        Assert.Equal(chosen, library.ListWorks().Single(w => w.Id == original.Id).ThumbnailPath);

        // PC の画像。読めないものなら、前のまま
        dialogs.Picture = _temp.Combine("壊れた絵.png");
        File.WriteAllText(dialogs.Picture, "絵ではない");
        contents.ChooseCoverFileCommand.Execute(null);
        await WaitUntil(() => shell.StatusText.Contains("変えられませんでした", StringComparison.Ordinal), "読めない知らせ");
        Assert.Equal(chosen, contents.Work.Work.ThumbnailPath);
        File.WriteAllBytes(dialogs.Picture, Picture(20, 50));
        contents.ChooseCoverFileCommand.Execute(null);
        await WaitUntil(() => contents.Work.Work.ThumbnailPath != chosen, "PC の画像");
        Assert.False(File.Exists(chosen)); // 使わなくなった写しは残さない

        contents.ResetCoverCommand.Execute(null);
        await WaitUntil(() => !contents.HasOwnCover, "元の絵");
        Assert.Equal(original.ThumbnailPath, shell.Works.First(w => w.Work.Id == original.Id).Work.ThumbnailPath);
        Assert.Empty(Directory.GetFiles(Path.Combine(data, WorkCovers.FolderName)));
    }

    private sealed class NoShellThumbnails : IShellThumbnailProvider
    {
        public RawImage? GetThumbnail(string fullPath, int size, bool iconOnly) => null;
    }

    // ---- 音声の作品に入っている動画（2027-01-02 ユーザー指摘「動画が音声ビュワーのせいで再生できない」） ----

    private sealed class LastPlayer : IMediaPlayerFactory
    {
        public PlaybackTests.FakePlayer? Player { get; private set; }

        public bool HasPicture { get; private set; }

        public IMediaPlayer Create(PlayerOptions options)
        {
            HasPicture = options.VideoEnabled;
            return Player = new PlaybackTests.FakePlayer { Volume = options.Volume };
        }
    }

    [Fact]
    public async Task VideoInsideAnAudioWork_PlaysWithThePicture_AndClosingReturnsToTheAudioScreen()
    {
        var players = new LastPlayer();
        var (_, shell, _, _) = Shell(root =>
        {
            Directory.CreateDirectory(Path.Combine(root, Work, "動画"));
            File.WriteAllBytes(Path.Combine(root, Work, "動画", "架空の動画.mp4"), [1]);
        }, players);
        var contents = await OpenAsync(shell, "架空の音声作品");
        contents.Play(Node(contents, "01 はじまり.mp3"));
        await WaitUntil(() => shell.Player is not null, "音声");
        Assert.False(players.HasPicture);

        contents.Play(Node(contents, "架空の動画.mp4"));
        await WaitUntil(() => shell.ShowVideoPlayer, "動画");
        Assert.True(players.HasPicture);
        Assert.Equal((true, false, 1), (shell.ShowVideoPlayer, shell.IsContentsOpen, shell.Player!.Items.Count));
        Assert.Equal(contents.Work.Work.Id, shell.ActionWork?.Work.Id);

        shell.ClosePlayerCommand.Execute(null);
        Assert.Null(shell.Player);
        Assert.True(shell.IsContentsOpen);
        Assert.Same(contents, shell.Contents);
        contents.Play(Node(contents, "02 おわり.mp3")); // 戻ったあとの曲は、音だけで流す
        await WaitUntil(() => shell.Player is { IsVideo: false } && shell.IsPlayingShown, "戻ったあとの曲");

        // ホームへは、音声の画面を挟まずに移る
        contents.Play(Node(contents, "架空の動画.mp4"));
        await WaitUntil(() => shell.ShowVideoPlayer, "もう一度、動画");
        await shell.GoHomeCommand.ExecuteAsync(null);
        Assert.Null(shell.Player);
        Assert.False(shell.IsContentsOpen);
    }

    /// <summary>動画が開き切らないうちに、左の一覧でほかの音声を選んだ: あとから動画が割り込まない。</summary>
    [Fact]
    public void VideoInsideAnAudioWork_StillOpening_GivesWayToTheNextChoice() => UiThread.Run(async () =>
    {
        await Task.Yield();
        var (_, shell, _, _) = Shell(root =>
        {
            Directory.CreateDirectory(Path.Combine(root, Work, "動画"));
            File.WriteAllBytes(Path.Combine(root, Work, "動画", "架空の動画.mp4"), [1]);
        });
        var contents = await OpenAsync(shell, "架空の音声作品");
        contents.Play(Node(contents, "架空の動画.mp4"));
        var other = shell.ViewerItems.First(r => r.HasContents && r.Work.Id != contents.Work.Work.Id);
        shell.ViewerCurrent = other;
        await WaitUntil(() => shell.Contents?.Work.Work.Id == other.Work.Id, "次に選んだ音声");
        for (var i = 0; i < 20; i++)
        {
            await Task.Delay(20);
            Assert.Equal((true, false), (shell.IsContentsOpen, shell.IsVideoOpen));
        }
        Assert.Null(shell.Player);
    });

    [Fact]
    public void Wheel_SeeksOverTheScene_ButNotOverTheList() => UiThread.Run(async () =>
    {
        await Task.Yield();
        var players = new LastPlayer();
        var (_, shell, _, _) = Shell(players: players);
        var view = new ShellView { DataContext = shell };
        var contents = await OpenTracksAsync(shell, "架空の音声作品");
        UiThread.Layout(view, 1280, 800);
        var screen = All<WorkContentsView>(view).Single();
        FrameworkElement Part(string name) => (FrameworkElement)screen.FindName(name);
        contents.PlayFromStartCommand.Execute(null);
        await WaitUntil(() => contents.IsNowPlaying, "再生");
        UiThread.Layout(view, 1280, 800);
        var fake = players.Player!;
        fake.Loaded(); // 60 秒
        fake.SetPosition(20);
        await WaitUntil(() => shell.Player is { Duration: 60, Position: 20 }, "長さと位置");

        MiniPlayerLayoutTests.Turn(Part("Stage"), -120); // 下へ回すと進む（動画と同じ）
        Assert.Equal(30, fake.SeekedTo);
        MiniPlayerLayoutTests.Turn(Part("SeekBar"), 120);
        Assert.Equal(20, fake.SeekedTo);
        MiniPlayerLayoutTests.Turn(Part("List"), -120); // 一覧の上では、一覧を送るだけ
        Assert.Equal(20, fake.SeekedTo);

        var (bar, before) = (Part("VolumeBar"), shell.Player!.Volume);
        MiniPlayerLayoutTests.Turn(bar, 120);
        Assert.True(shell.Player.Volume > before);
        Assert.Equal(20, fake.SeekedTo);

        // 100% を超えて数字の色が変わっても、つまみの位置は動かない
        double Left() => bar.TranslatePoint(default, view).X;
        shell.Player.Volume = 95;
        UiThread.Layout(view, 1280, 800);
        var (left, width) = (Left(), bar.ActualWidth);
        shell.Player.Volume = 130;
        UiThread.Layout(view, 1280, 800);
        Assert.Equal((left, width), (Left(), bar.ActualWidth));
    });

    // ---- ほかのビューアと同じ操作 ----

    [Fact]
    public void Screen_TakesTheKeysOfTheOtherViewers_AndRemembersTheHiddenList() => UiThread.Run(async () =>
    {
        await Task.Yield();
        var (_, shell, _, folder) = Shell();
        var view = new ShellView { DataContext = shell };
        var contents = await OpenTracksAsync(shell, "架空の音声作品");
        UiThread.Layout(view, 1280, 800);
        var screen = All<WorkContentsView>(view).Single();
        var list = (FrameworkElement)screen.FindName("ListArea");
        // 左のサイドバーに一覧の作品が並び、その横に、曲の一覧と音声
        var works = All<ListBox>(view).Single(b => b.Name == "ViewerItemList");
        Assert.True(works.IsVisible || works.ActualHeight > 300);
        Assert.Same(contents.Work, works.SelectedItem);
        Assert.Equal(shell.ViewerItems.Count, works.Items.Count);
        Assert.Contains(shell.ViewerItems, r => r.Kind == MediaKind.Video);
        Assert.Contains(shell.ViewerItems, r => r.Kind == MediaKind.Manga);
        Assert.Equal(1280 - 232, screen.ActualWidth);
        Assert.InRange(list.ActualWidth, 260, 340);

        // 右下のごみ箱は、曲の一覧の「削除」（選んだ曲）と違って作品まるごと
        var whole = All<WorkActions>(screen).Single().DeleteButton;
        Assert.Contains("まるごと", whole.ToolTip as string);

        // 見ている作品に効く
        Assert.Equal(contents.Work.Work.Id, shell.ActionWork?.Work.Id);
        Assert.True(screen.OnKey(Key.I, ModifierKeys.None, false));
        UiThread.Layout(view, 1280, 800);
        Assert.Equal(Visibility.Visible, ((FrameworkElement)screen.FindName("Info")).Visibility);
        Assert.True(shell.IsWorkInfoVisible);
        Draw(view, "audio-info", 1280, 800);
        Assert.True(screen.OnKey(Key.I, ModifierKeys.None, false));
        var was = contents.Work.Work.IsFavorite;
        shell.WorkActionCommand.Execute("favorite");
        await WaitUntil(() => contents.Work.Work.IsFavorite != was, "お気に入り");

        contents.PlayFromStartCommand.Execute(null);
        await WaitUntil(() => contents.IsNowPlaying, "再生");
        Assert.True(screen.OnKey(Key.M, ModifierKeys.None, false));
        await WaitUntil(() => shell.Player!.IsMuted, "消音");

        shell.ToggleSidebarCommand.Execute(null); // Ctrl+B は、ほかのビューアと同じくサイドバー
        UiThread.Layout(view, 1280, 800);
        Assert.Equal((1280 - 68, Visibility.Visible), ((int)screen.ActualWidth, list.Visibility));
        shell.ToggleSidebarCommand.Execute(null);

        shell.ToggleAudioListCommand.Execute(null);
        UiThread.Layout(view, 1280, 800);
        Assert.Equal(Visibility.Collapsed, list.Visibility);
        Draw(view, "audio-nolist", 1280, 800);
        var place = Directory.GetParent(folder)!.Parent!.Parent!.Parent!.FullName;
        Assert.True(new ViewSettingsStore(Path.Combine(place, "data", "settings.json")).Load().AudioListHidden);
        shell.ToggleAudioListCommand.Execute(null);
        UiThread.Layout(view, 1280, 800);
        Assert.InRange(list.ActualWidth, 260, 340);
    });

    [Fact]
    public void Keys_GoToTheTracks_UnlessWorksArePickedInTheLeftList() => UiThread.Run(async () =>
    {
        await Task.Yield();
        var (_, shell, _, folder) = Shell();
        var view = new ShellView { DataContext = shell };
        var contents = await OpenAsync(shell, "架空の音声作品");
        UiThread.Layout(view, 1280, 800);
        using var window = new System.Windows.Interop.HwndSource(new System.Windows.Interop.HwndSourceParameters("MediaShelf.Tests") { Width = 300, Height = 200, WindowStyle = unchecked((int)0x80000000) });
        bool Down(Key key)
        {
            var e = new KeyEventArgs(Keyboard.PrimaryDevice, window, 0, key) { RoutedEvent = Keyboard.PreviewKeyDownEvent };
            view.OnPreviewKeyDown(view, e);
            return e.Handled;
        }

        // 曲を選んで Delete: その曲だけ（作品は消さない）
        contents.Pick(Node(contents, "01 はじまり.mp3"));
        Assert.True(Down(Key.Delete));
        await WaitUntil(() => !File.Exists(Path.Combine(folder, "mp3", "01 はじまり.mp3")), "曲の削除");
        await WaitUntil(() => shell.Contents is { } now && now.AllNodes.All(n => n.Name != "01 はじまり.mp3"), "一覧から消える");
        Assert.True(File.Exists(Path.Combine(folder, "mp3", "02 おわり.mp3")));
        var works = shell.ViewerItems.Count;

        // 何も選んでいない Delete は、何も消さない
        shell.Contents!.ClearSelection();
        Down(Key.Delete);
        await Task.Delay(100);
        Assert.Equal((works, true), (shell.ViewerItems.Count, Directory.Exists(folder)));

        // 左の一覧で作品を選んでいる間は、選んだ作品に。Esc は、まず選択を外す
        var other = shell.ViewerItems.First(r => !ReferenceEquals(r, shell.ViewerCurrent));
        shell.TogglePickCommand.Execute(other);
        Assert.True(Down(Key.Escape));
        Assert.Equal((false, true), (shell.HasPicks, shell.IsContentsOpen));
        shell.TogglePickCommand.Execute(other);
        Assert.True(Down(Key.Delete));
        await WaitUntil(() => shell.ViewerItems.All(r => r.Work.Id != other.Work.Id), "選んだ作品の削除");
        Assert.True(Directory.Exists(folder));
        Assert.True(shell.IsContentsOpen);
        Assert.True(Down(Key.Escape));
        Assert.False(shell.IsContentsOpen);
    });

    [Fact]
    public async Task Screen_StaysInItsTab_WhileTheSoundGoesOn()
    {
        var (_, shell, _, _) = Shell();
        var contents = await OpenTracksAsync(shell, "架空の音声作品");
        contents.PlayFromStartCommand.Execute(null);
        await WaitUntil(() => shell.Player is not null, "再生");
        var (tab, player) = (shell.ActiveTab, shell.Player);
        Assert.Equal(contents.Title, tab.Title);

        shell.NewTabCommand.Execute(null);
        Assert.Equal((false, true), (shell.IsContentsOpen, shell.ShowMiniPlayerBar));
        Assert.Same(player, shell.Player);

        shell.ActiveTab = tab;
        Assert.Equal((true, false), (shell.IsContentsOpen, shell.ShowMiniPlayerBar));
        Assert.Same(contents, shell.Contents);
    }
}
