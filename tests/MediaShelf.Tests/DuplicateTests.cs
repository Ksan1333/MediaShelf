using System.IO;
using System.Windows.Media;
using System.Windows.Media.Imaging;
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
/// 重複ファイル（v1.12.0。2026-11-10 ユーザー希望「重複ファイルがないか探して一覧に出す機能が欲しい」「その UI 上で削除することができるようにしたい」）。
/// 探すときはファイルを変えない。ごみ箱へ移す直前に残す方と読み比べ、組の全部・保管フォルダーのファイルは移さない。
/// </summary>
public sealed class DuplicateTests : IDisposable
{
    private readonly TempDirectory _temp = new();
    private readonly FakeVolumeCatalog _volumes = new();
    private readonly FakeRecycleBin _recycleBin = new();
    private readonly LibraryService _library;
    private readonly string _root;

    public DuplicateTests()
    {
        _volumes.Set("vol-e", _temp.Combine("E"));
        var database = new CatalogDatabase(_temp.Combine("data", "library.db"));
        database.Migrate();
        var journal = new OperationJournal(_temp.Combine("data", "journal", "operations.jsonl"));
        _library = new LibraryService(new CatalogStore(database), _volumes, new DirectoryWalker(new ZipInspector()), _recycleBin, journal);
        _root = Directory.CreateDirectory(_temp.Combine("E", "架空の写真")).FullName;
    }

    public void Dispose() => _temp.Dispose();

    private static byte[] Bytes(int length, int seed)
    {
        var bytes = new byte[length];
        new Random(seed).NextBytes(bytes);
        return bytes;
    }

    private static string Write(string path, byte[] bytes)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, bytes);
        return path;
    }

    private static DuplicateCandidate Candidate(string path) =>
        new(path, path, new FileInfo(path).Length, File.GetLastWriteTimeUtc(path).Ticks.ToString());

    // ---- 探す部品 ----

    /// <summary>大きさ・先頭と末尾が同じでも、途中が違えば別。小さいファイルも大きいファイルも中身で決める。</summary>
    [Fact]
    public void Finder_GroupsOnlyFilesWithTheSameContent()
    {
        var small = Bytes(1000, 1);
        var big = Bytes(400_000, 2);
        var middleChanged = (byte[])big.Clone();
        middleChanged[200_000] ^= 0xFF; // 先頭と末尾 64 KB は同じ
        var paths = new[]
        {
            Write(_temp.Combine("f", "a.jpg"), small),
            Write(_temp.Combine("f", "a のコピー.jpg"), small),
            Write(_temp.Combine("f", "同じ大きさ.jpg"), Bytes(1000, 3)),
            Write(_temp.Combine("f", "big.mp4"), big),
            Write(_temp.Combine("g", "big.mp4"), big),
            Write(_temp.Combine("g", "途中が違う.mp4"), middleChanged),
            Write(_temp.Combine("g", "ひとつだけ.mp4"), Bytes(5000, 4)),
            Write(_temp.Combine("g", "空.txt"), []),
            Write(_temp.Combine("g", "空2.txt"), []),
        };

        var result = DuplicateFinder.Find(paths.Select(Candidate).ToList(), new Dictionary<string, ContentHash>());

        Assert.False(result.Cancelled);
        Assert.Equal(2, result.Groups.Count);
        Assert.Equal(new[] { paths[3], paths[4] }.Order(StringComparer.Ordinal), result.Groups[0].Files.Select(f => f.FullPath).Order(StringComparer.Ordinal)); // 空く大きさの大きい順
        Assert.Equal(400_000, result.Groups[0].ReclaimableBytes);
        Assert.Equal(new[] { paths[0], paths[1] }.Order(StringComparer.Ordinal), result.Groups[1].Files.Select(f => f.FullPath).Order(StringComparer.Ordinal));
        Assert.Empty(result.Unreadable);
    }

    /// <summary>読んだ結果は覚えて、大きさと更新日時が同じ間は読み直さない（止めても続きから）。変わったら読み直す。</summary>
    [Fact]
    public void Finder_ReusesWhatItReadAndRereadsChangedFiles()
    {
        var a = Write(_temp.Combine("f", "a.jpg"), Bytes(300_000, 1));
        var b = Write(_temp.Combine("f", "b.jpg"), Bytes(300_000, 1));
        var known = new Dictionary<string, ContentHash>();
        var first = DuplicateFinder.Find([Candidate(a), Candidate(b)], known, hash => known[hash.Key] = hash);
        Assert.Single(first.Groups);
        Assert.All(known.Values, h => Assert.NotNull(h.Full));

        var reread = new List<string>();
        var second = DuplicateFinder.Find([Candidate(a), Candidate(b)], known, hash => reread.Add(hash.Key));
        Assert.Single(second.Groups);
        Assert.Empty(reread);

        // b を書き換えた（更新日時が変わる）: b だけ読み直し、もう重複ではない
        Write(b, Bytes(300_000, 9));
        File.SetLastWriteTimeUtc(b, File.GetLastWriteTimeUtc(b).AddMinutes(1));
        var third = DuplicateFinder.Find([Candidate(a), Candidate(b)], known, hash => reread.Add(hash.Key));
        Assert.Empty(third.Groups);
        Assert.Equal([b], reread.Distinct());
    }

    [Fact]
    public void Finder_StopsWhenCancelled()
    {
        var a = Write(_temp.Combine("f", "a.jpg"), Bytes(1000, 1));
        var b = Write(_temp.Combine("f", "b.jpg"), Bytes(1000, 1));
        using var cancel = new CancellationTokenSource();
        cancel.Cancel();
        var result = DuplicateFinder.Find([Candidate(a), Candidate(b)], new Dictionary<string, ContentHash>(), cancellationToken: cancel.Token);
        Assert.True(result.Cancelled);
        Assert.Empty(result.Groups);
        Assert.True(File.Exists(a) && File.Exists(b));
    }

    // ---- ライブラリ ----

    /// <summary>写真 a.jpg が「スマホの写し」と「保管」にもある。同じ大きさの別の写真は組に入れない。</summary>
    private (string Photo, string Copy, string Kept, RootStatus Root) Library()
    {
        var photo = Bytes(200_000, 7);
        var paths = (
            Write(Path.Combine(_root, "カメラ", "a.jpg"), photo),
            Write(Path.Combine(_root, "スマホの写し", "a.jpg"), photo),
            Write(Path.Combine(_root, "保管", "a.jpg"), photo));
        Write(Path.Combine(_root, "カメラ", "b.jpg"), Bytes(200_000, 8));
        var added = _library.AddRoot(_root);
        Assert.Null(added.Error);
        _library.SetFolderSetting(new FolderSetting(added.Root!.Id, "保管", FolderHandling.Keep, null));
        var root = _library.GetRoots().Single();
        _library.ScanRoot(root);
        return (paths.Item1, paths.Item2, paths.Item3, root);
    }

    [Fact]
    public void Library_FindsTheGroupAndMarksKeptFiles_WithoutChangingFiles()
    {
        var (photo, copy, kept, _) = Library();
        var before = Directory.EnumerateFiles(_root, "*", SearchOption.AllDirectories).Select(f => (f, File.GetLastWriteTimeUtc(f))).ToList();

        var scan = _library.FindDuplicates([_root]);

        var set = Assert.Single(scan.Sets);
        Assert.Equal(new[] { copy, kept, photo }.Order(), set.Files.Select(f => f.FullPath).Order());
        Assert.True(set.Files.Single(f => f.FullPath == kept).IsKept);
        Assert.False(set.Files.Single(f => f.FullPath == copy).IsKept);
        Assert.Equal(@"スマホの写し\a.jpg", set.Files.Single(f => f.FullPath == copy).RelativePath);
        Assert.Equal(before, Directory.EnumerateFiles(_root, "*", SearchOption.AllDirectories).Select(f => (f, File.GetLastWriteTimeUtc(f))).ToList());
        Assert.Empty(_recycleBin.Recycled);
    }

    /// <summary>移す直前に残す方と読み比べ、同じならごみ箱へ。ライブラリからも除き、次に探すと組から消えている。</summary>
    [Fact]
    public void Recycle_MovesTheCopyAfterComparingAndForgetsIt()
    {
        var (photo, copy, _, _) = Library();
        var set = _library.FindDuplicates([_root]).Sets.Single();
        var copyFile = set.Files.Single(f => f.FullPath == copy);

        var result = _library.RecycleDuplicates([new DuplicateRemoval(copyFile, [set.Files.Single(f => f.FullPath == photo)])]);

        Assert.Equal([copy], result.Recycled.Select(f => f.FullPath));
        Assert.Empty(result.Failed);
        Assert.Null(result.DatabaseError);
        Assert.Equal([copy], _recycleBin.Recycled);
        Assert.True(File.Exists(photo));
        Assert.Single(result.RemovedWorkIds); // 1 枚の写真の作品は作品ごと除く
        Assert.DoesNotContain(_library.ListWorks(), w => w.SourcePath.StartsWith("スマホの写し", StringComparison.Ordinal));
        Assert.Equal(2, _library.FindDuplicates([_root]).Sets.Single().Files.Count);
    }

    /// <summary>組の全部・保管フォルダーのファイル・中身が変わったものは移さない。</summary>
    [Fact]
    public void Recycle_RefusesToLoseTheLastCopy_KeptFiles_AndChangedFiles()
    {
        var (photo, copy, kept, _) = Library();
        var set = _library.FindDuplicates([_root]).Sets.Single();
        DuplicateFile At(string path) => set.Files.Single(f => f.FullPath == path);

        // 同じ回に、互いを残す側にして両方を移そうとしても、どちらも移さない
        var both = _library.RecycleDuplicates([new DuplicateRemoval(At(photo), [At(copy)]), new DuplicateRemoval(At(copy), [At(photo)])]);
        Assert.Empty(both.Recycled);
        Assert.All(both.Failed, f => Assert.StartsWith("残すファイルがないので移しません", f.Reason));

        var keptResult = _library.RecycleDuplicates([new DuplicateRemoval(At(kept), [At(photo)])]);
        Assert.Equal("保管フォルダーのファイルは移しません", Assert.Single(keptResult.Failed).Reason);

        // 探したあとで残す方が書き換わった
        var changed = File.ReadAllBytes(photo);
        changed[100_000] ^= 0xFF;
        File.WriteAllBytes(photo, changed);
        var changedResult = _library.RecycleDuplicates([new DuplicateRemoval(At(copy), [At(photo)])]);
        Assert.StartsWith("残すファイルと中身が違っていました", Assert.Single(changedResult.Failed).Reason);

        Assert.Empty(_recycleBin.Recycled);
        Assert.True(File.Exists(photo) && File.Exists(copy) && File.Exists(kept));
    }

    /// <summary>
    /// 選んだフォルダーだけを探す（2026-11-10 ユーザー希望「任意のフォルダだけを選んで探すようにしてほしい」）。
    /// ライブラリに登録していないフォルダーでもよく、フォルダーをまたいだ重複も見つける。中のフォルダーを重ねて選んでも 2 回数えない。
    /// 選んでいないフォルダーの同じファイルは組に入れない。見つからないフォルダーは知らせる。
    /// </summary>
    [Fact]
    public void Library_SearchesOnlyTheChosenFolders_EvenOutsideTheLibrary()
    {
        var photo = Bytes(5000, 11);
        var a = Write(_temp.Combine("外", "スマホ", "IMG_1.jpg"), photo);
        var b = Write(_temp.Combine("外", "スマホ", "古い", "IMG_1.jpg"), photo);
        var c = Write(_temp.Combine("外2", "IMG_1 のコピー.jpg"), photo);
        Write(_temp.Combine("選ばない", "IMG_1.jpg"), photo);
        var missing = _temp.Combine("ない");

        var scan = _library.FindDuplicates([_temp.Combine("外"), _temp.Combine("外", "スマホ"), _temp.Combine("外2"), missing]);

        var set = Assert.Single(scan.Sets);
        Assert.Equal(new[] { a, b, c }.Order(), set.Files.Select(f => f.FullPath).Order());
        Assert.All(set.Files, f => Assert.False(f.IsKept));
        Assert.Equal(@"スマホ\古い\IMG_1.jpg", set.Files.Single(f => f.FullPath == b).RelativePath);
        Assert.Equal("外", set.Files.Single(f => f.FullPath == b).BaseName);
        Assert.Equal(3, scan.Files);
        Assert.Equal([missing], scan.MissingFolders);

        // ライブラリの外のファイルも、読み比べてからごみ箱へ
        var result = _library.RecycleDuplicates([new DuplicateRemoval(set.Files.Single(f => f.FullPath == c), [set.Files.Single(f => f.FullPath == a)])]);
        Assert.Equal([c], _recycleBin.Recycled);
        Assert.Empty(result.Failed);
        Assert.Empty(result.RemovedWorkIds);
    }

    /// <summary>画面: フォルダーを足すと探せる。同じフォルダーは 2 回足さない。フォルダーを変えると前の結果は消す。</summary>
    [Fact]
    public void Page_FoldersCanBeAddedAndRemoved_AndChangingThemClearsTheResult()
    {
        var folder = _temp.Combine("外");
        Write(Path.Combine(folder, "a.jpg"), Bytes(2000, 1));
        Write(Path.Combine(folder, "b.jpg"), Bytes(2000, 1));
        var shell = new ShellViewModel(_library, new Opener(), new Dialogs());
        shell.SelectedNav = shell.NavItems.Single(n => n.Label == "重複");
        Assert.False(shell.HasDuplicateFolders);
        Assert.Contains("フォルダーを足す", shell.DuplicateDetail);

        shell.AddDuplicateFolderPath(folder);
        shell.AddDuplicateFolderPath(folder + @"\");
        Assert.Equal([folder], shell.DuplicateFolders.Select(f => f.Path));
        Assert.True(shell.CanFindDuplicates);
        shell.FindDuplicates();
        Assert.Equal("重複 1 組（2 件）", shell.DuplicateTitle);

        shell.RemoveDuplicateFolderCommand.Execute(folder);
        Assert.Empty(shell.DuplicateFolders);
        Assert.False(shell.HasDuplicateResult);
        Assert.Empty(shell.DuplicateGroups);
        Assert.False(shell.CanFindDuplicates);
    }

    [Fact]
    public void Recycle_LeavesFilesWhenTheRecycleBinIsUnavailable()
    {
        var bin = new FakeRecycleBin { Unavailable = "このドライブにはごみ箱がありません" };
        var database = new CatalogDatabase(_temp.Combine("data2", "library.db"));
        database.Migrate();
        var library = new LibraryService(new CatalogStore(database), _volumes, new DirectoryWalker(new ZipInspector()), bin,
            new OperationJournal(_temp.Combine("data2", "journal.jsonl")));
        var photo = Write(Path.Combine(_root, "a.jpg"), Bytes(1000, 1));
        var copy = Write(Path.Combine(_root, "b.jpg"), Bytes(1000, 1));
        library.AddRoot(_root);
        library.ScanRoot(library.GetRoots().Single());
        var set = library.FindDuplicates([_root]).Sets.Single();

        var result = library.RecycleDuplicates([new DuplicateRemoval(set.Files.Single(f => f.FullPath == copy), [set.Files.Single(f => f.FullPath == photo)])]);

        Assert.StartsWith("このドライブにはごみ箱がありません", Assert.Single(result.Failed).Reason);
        Assert.True(File.Exists(copy));
    }

    // ---- 画面 ----

    /// <summary>
    /// 組の最後の 1 件と保管のファイルはチェックできない。「このフォルダーの重複をすべて選ぶ」は、組のファイルが全部そのフォルダーにある組を選ばない。
    /// 「N 件をごみ箱へ移す…」は確認のあとで移し、組から消す。
    /// </summary>
    [Fact]
    public async Task Page_GuardsTheSelectionAndRecyclesAfterConfirming()
    {
        var (photo, copy, kept, _) = Library();
        // 「スマホの写し」の中だけにある 2 つの同じファイル（どちらを残すか決められない組）
        Write(Path.Combine(_root, "スマホの写し", "c.jpg"), Bytes(3000, 5));
        Write(Path.Combine(_root, "スマホの写し", "c のコピー.jpg"), Bytes(3000, 5));
        _library.ScanRoot(_library.GetRoots().Single());
        var dialogs = new Dialogs();
        var shell = new ShellViewModel(_library, new Opener(), dialogs);
        shell.SelectedNav = shell.NavItems.Single(n => n.Label == "重複");
        Assert.True(shell.IsDuplicatesPage);

        Assert.False(shell.CanFindDuplicates); // フォルダーを足すまでは探せない
        shell.AddDuplicateFolderPath(_root);
        shell.FindDuplicates();
        Assert.Equal("重複 2 組（5 件）", shell.DuplicateTitle);
        var group = shell.DuplicateGroups.Single(g => g.Files.Count == 3);
        DuplicateFileRow Row(string path) => group.Files.Single(f => f.File.FullPath == path);

        Assert.Equal("保管フォルダーのファイルはごみ箱へ移しません", Try(() => Row(kept).IsChecked = true, shell));
        Assert.False(Row(kept).IsChecked);
        Row(copy).IsChecked = true;
        Assert.True(Row(copy).IsChecked);

        // 2 件の組: 片方を選ぶと、もう片方は選べない
        var pair = shell.DuplicateGroups.Single(g => g.Set.Size == 3000);
        pair.Files[0].IsChecked = true;
        Assert.Equal("組の全部は選べません。1 件は残してください", Try(() => pair.Files[1].IsChecked = true, shell));
        Assert.False(pair.Files[1].IsChecked);
        shell.ClearDuplicateSelectionCommand.Execute(null);
        Assert.False(shell.HasDuplicateSelection);

        shell.SelectDuplicateFolderCommand.Execute(Row(copy));
        Assert.True(Row(copy).IsChecked);
        Assert.Contains("1 件選びました", shell.StatusText);
        Assert.Contains("1 組は選んでいません", shell.StatusText);
        Assert.Equal("選んだ 1 件（195.3 KB）", shell.DuplicateSelectionText);

        await shell.RecycleDuplicatesCommand.ExecuteAsync(null);
        Assert.Equal("重複ファイルをごみ箱へ移す", dialogs.Heading);
        Assert.Equal([$"－ {copy}"], dialogs.Details);
        Assert.Equal([copy], _recycleBin.Recycled);
        Assert.StartsWith("ごみ箱へ移しました: 1 件", shell.StatusText);
        Assert.Equal(2, shell.DuplicateGroups.Single(g => g.Set.Size == 200_000).Files.Count);
        Assert.False(shell.HasDuplicateSelection);
    }

    /// <summary>
    /// 行のどこを押しても選ぶ・外す（2026-11-10 ユーザー希望「チェックボックスをタップしないと選択されない」）。
    /// ダブルクリックは開くだけで、チェックは元のまま。保管のファイルは押しても選ばれない。
    /// </summary>
    [Fact]
    public void Page_ClickingARowTogglesIt_AndDoubleClickOnlyOpens()
    {
        var (_, copy, kept, _) = Library();
        var opener = new Opener();
        var shell = new ShellViewModel(_library, opener, new Dialogs());
        shell.SelectedNav = shell.NavItems.Single(n => n.Label == "重複");
        shell.AddDuplicateFolderPath(_root);
        shell.FindDuplicates();
        var group = shell.DuplicateGroups.Single(g => g.Files.Count == 3);
        DuplicateFileRow Row(string path) => group.Files.Single(f => f.File.FullPath == path);

        shell.ClickDuplicateRow(Row(copy), 1);
        Assert.True(Row(copy).IsChecked);
        shell.ClickDuplicateRow(Row(copy), 1);
        Assert.False(Row(copy).IsChecked);

        // ダブルクリック = 1 回目（切り替え）＋ 2 回目（戻して開く）
        shell.ClickDuplicateRow(Row(copy), 1);
        shell.ClickDuplicateRow(Row(copy), 2);
        Assert.False(Row(copy).IsChecked);
        Assert.Equal([copy], opener.Opened);

        shell.ClickDuplicateRow(Row(kept), 1);
        Assert.False(Row(kept).IsChecked);
    }

    /// <summary>画面: 行の名前の文字を押すと、その行のチェックが入る（チェックボックスを押さなくても）。</summary>
    [Fact]
    public void Page_PressingTheRowTextChecksIt()
    {
        var (_, copy, _, _) = Library();
        var shell = new ShellViewModel(_library, new Opener(), new Dialogs());
        shell.SelectedNav = shell.NavItems.Single(n => n.Label == "重複");
        shell.AddDuplicateFolderPath(_root);
        shell.FindDuplicates();
        var row = shell.DuplicateGroups.SelectMany(g => g.Files).Single(f => f.File.FullPath == copy);

        StaRunner.Run(() =>
        {
            var view = new MediaShelf.App.Views.ShellView { DataContext = shell };
            SnapshotRenderer.Render(view, 1280, 1600);
            var name = Descendants(view).OfType<System.Windows.Controls.TextBlock>().First(t => t.Text == row.Name && t.DataContext == row);
            var press = new System.Windows.Input.MouseButtonEventArgs(System.Windows.Input.Mouse.PrimaryDevice, 0, System.Windows.Input.MouseButton.Left)
            {
                RoutedEvent = System.Windows.Input.Mouse.MouseDownEvent, // 実際の押し方と同じく、MouseDown から各部品の MouseLeftButtonDown が起きる
            };
            typeof(System.Windows.Input.MouseButtonEventArgs).GetProperty("ClickCount")!.SetValue(press, 1);
            name.RaiseEvent(press);
            return 0;
        });
        Assert.True(row.IsChecked);
    }

    private static IEnumerable<System.Windows.DependencyObject> Descendants(System.Windows.DependencyObject node)
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(node); i++)
        {
            var child = VisualTreeHelper.GetChild(node, i);
            yield return child;
            foreach (var inner in Descendants(child))
                yield return inner;
        }
    }

    /// <summary>
    /// 進み具合（2026-11-10 ユーザー指摘「進捗率が分からないの不便」）: 手順の番号と割合を数字で出し、3 秒たってから残り時間の見込みを出す。
    /// 数える手順は全体の数が分からないので、見つけた数だけ。
    /// </summary>
    [Fact]
    public void Progress_ShowsTheStepThePercentAndTheTimeLeft()
    {
        var shell = new ShellViewModel(_library, new Opener(), new Dialogs());
        var t0 = new DateTime(2026, 11, 10, 12, 0, 0, DateTimeKind.Utc);

        shell.ShowDuplicateProgress(new DuplicateProgress("ファイルを数える", 1234, 0, 0, 0, @"E:\架空", 1), t0);
        Assert.Equal("手順 1 / 3　ファイルを数える", shell.DuplicateProgressText);
        Assert.Equal("1,234 件見つけました（数え終わるまで割合は出せません）", shell.DuplicateProgressDetail);
        Assert.True(shell.IsDuplicateProgressIndeterminate);

        shell.ShowDuplicateProgress(new DuplicateProgress("先頭と末尾を読む", 100, 400, 25 << 20, 100L << 20, @"E:\架空\a.jpg", 2), t0);
        Assert.Equal("手順 2 / 3　先頭と末尾を読む　25%", shell.DuplicateProgressText);
        Assert.False(shell.IsDuplicateProgressIndeterminate);
        Assert.Equal(25, shell.DuplicateProgressPercent);
        Assert.Equal("100 / 400 件  ・  25.0 MB / 100.0 MB", shell.DuplicateProgressDetail);

        shell.ShowDuplicateProgress(new DuplicateProgress("先頭と末尾を読む", 101, 400, 26 << 20, 100L << 20, "", 2), t0.AddSeconds(1));
        Assert.EndsWith("残り時間を計っています", shell.DuplicateProgressDetail);

        // 2 分で 25% → 50%: 残り 50% は約 4 分
        shell.ShowDuplicateProgress(new DuplicateProgress("先頭と末尾を読む", 200, 400, 50L << 20, 100L << 20, "", 2), t0.AddMinutes(2));
        Assert.Equal("手順 2 / 3　先頭と末尾を読む　50%", shell.DuplicateProgressText);
        Assert.EndsWith("残り 約 4 分", shell.DuplicateProgressDetail);

        // 次の手順は計り直す
        shell.ShowDuplicateProgress(new DuplicateProgress("全体を読む", 0, 10, 0, 1L << 30, "", 3), t0.AddMinutes(3));
        Assert.Equal("手順 3 / 3　全体を読む　0%", shell.DuplicateProgressText);
        Assert.DoesNotContain("残り", shell.DuplicateProgressDetail);

        Assert.Equal("1 分以内", ShellViewModel.FormatRemaining(TimeSpan.FromSeconds(40)));
        Assert.Equal("約 2 時間 5 分", ShellViewModel.FormatRemaining(TimeSpan.FromMinutes(125)));
    }

    private static string Try(Action action, ShellViewModel shell)
    {
        action();
        return shell.StatusText;
    }

    /// <summary>画面: 札（重複の色）、選んだカードの赤い枠、赤い「N 件をごみ箱へ移す…」、保管の札（黄色）。</summary>
    [Fact]
    public void Page_DrawsTheCardsTheSelectionAndTheRecycleButton()
    {
        var path = _temp.Combine("duplicates.png");
        var pixels = StaRunner.Run(() =>
        {
            SnapshotScenario.Run(new SnapshotOptions(path, 1280, 2600, 1.0, Demo: true) { Page = "重複" });
            using var stream = File.OpenRead(path);
            var frame = BitmapDecoder.Create(stream, BitmapCreateOptions.None, BitmapCacheOption.OnLoad).Frames[0];
            var converted = new FormatConvertedBitmap(frame, PixelFormats.Bgra32, null, 0);
            var data = new uint[converted.PixelWidth * converted.PixelHeight];
            converted.CopyPixels(data, converted.PixelWidth * 4, 0);
            return data;
        });
        int Count(int left, int right, int top, int bottom, Func<uint, bool> match) =>
            Enumerable.Range(top, bottom - top).Sum(y => Enumerable.Range(left, right - left).Count(x => match(pixels[y * 1280 + x] & 0xFFFFFF)));
        static bool Red(uint c) => ((c >> 16) & 0xFF) > 0xE0 && ((c >> 8) & 0xFF) < 0x80 && (c & 0xFF) < 0x80;

        Assert.True(Count(282, 326, 146, 190, Red) > 500, "重複の札が描かれていない");
        Assert.True(Count(1080, 1250, 244, 274, c => c == 0xFF453A) > 2000, "ごみ箱へ移すボタンが赤で描かれていない");
        Assert.True(Count(264, 1240, 285, 2490, c => c == 0xFF453A) > 1500, "選んだカードの赤い枠・札が描かれていない");
        Assert.True(Count(264, 1240, 285, 2490, c => c == 0xFFD60A) > 300, "保管の札が描かれていない");
    }

    private sealed class Opener : IFileOpener
    {
        public List<string> Opened { get; } = [];

        public OpenResult Open(string fullPath)
        {
            Opened.Add(fullPath);
            return OpenResult.Opened;
        }

        public OpenResult Reveal(string fullPath) => OpenResult.Opened;
    }

    private sealed class Dialogs : IDialogService
    {
        public string? Heading { get; private set; }
        public IReadOnlyList<string>? Details { get; private set; }

        public string? PickFolder(string title) => null;

        public string? PromptRename(string heading, string currentName, string? extension, Func<string, RenamePreview> preview) => null;

        public bool Confirm(string heading, string message, IReadOnlyList<string> details, string confirmText)
        {
            (Heading, Details) = (heading, details);
            return true;
        }
    }
}
