using System.IO;
using System.Runtime.InteropServices;
using MediaShelf.App.Services;
using MediaShelf.App.ViewModels;
using MediaShelf.Core.Catalog;
using MediaShelf.Core.Model;
using MediaShelf.Core.Platform;
using MediaShelf.Data;
using MediaShelf.Organizing;
using MediaShelf.Platform;
using MediaShelf.Scanning;
using MediaShelf.Scanning.Naming;

namespace MediaShelf.Tests;

/// <summary>ファイルのメモ（ADR 0026）: 作者・タグなどをファイルにも書いておき、MediaShelf のデータが消えても読み戻す。名前はすべて架空。</summary>
public sealed class FileMemoTests : IDisposable
{
    private readonly TempDirectory _temp = new();
    private readonly FakeFileMemos _memos = new();
    private readonly FakeVolumeCatalog _volumes = new();
    private readonly string _root;

    public FileMemoTests()
    {
        _root = _temp.Combine("E", "棚");
        Directory.CreateDirectory(_root);
        _volumes.Set("vol-e", _temp.Combine("E"));
    }

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        _temp.Dispose();
    }

    private string Full(string relative) => Path.Combine(_root, relative);

    private void Put(string relative)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Full(relative))!);
        File.WriteAllBytes(Full(relative), [1, 2, 3]);
    }

    /// <summary>data のフォルダーにデータを置くライブラリ（別の名前にすると、データのない始まり）。</summary>
    private LibraryService Library(string data, IFileMemos? memos = null, string? root = null)
    {
        var database = new CatalogDatabase(_temp.Combine(data, "library.db"));
        database.Migrate();
        var library = new LibraryService(new CatalogStore(database), _volumes, new DirectoryWalker(new ZipInspector()), new FakeRecycleBin(), new OperationJournal(_temp.Combine(data, "journal", "operations.jsonl")))
        {
            Memos = memos ?? _memos,
        };
        library.AddRoot(root ?? _root);
        return library;
    }

    private static LibraryService Scanned(LibraryService library)
    {
        library.ScanRoot(library.GetRoots().Single());
        return library;
    }

    /// <summary>アプリを開いて、フォルダーを読む。</summary>
    private ShellViewModel Shell(LibraryService library, string data)
    {
        var shell = TestShell.Flat(new ShellViewModel(library, new NullOpener(), new NullDialogs(),
            settings: new ViewSettingsStore(_temp.Combine(data, "settings.json")), dataDirectory: _temp.Combine(data)));
        Scanned(library);
        shell.Reload();
        return shell;
    }

    private static WorkSummary Work(LibraryService library, string path) => library.ListWorks().Single(w => w.SourcePath == path);

    private static string[] Authors(WorkSummary work) => [.. work.Facts.Where(f => f.Field == NameFields.Author).Select(f => f.Value)];

    private static readonly DateTime LongAgo = new(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    // ---- メモの中身 ----

    [Fact]
    public void Text_KeepsEverything_AndCanBeReadByPeople()
    {
        var memo = new FileMemo
        {
            Authors = ["架空の投稿者"], Tags = ["長い髪"], Age = AgeRating.R18, Favorite = true, Rating = 4,
            Page = "https://www.pixiv.net/artworks/123", AuthorPages = ["https://www.pixiv.net/users/45"],
        };

        var text = memo.ToText();
        var read = FileMemo.FromText(text)!;

        Assert.Contains("架空の投稿者", text); // \u で書かない
        Assert.DoesNotContain("stamp", text, StringComparison.OrdinalIgnoreCase);
        Assert.Equal((memo.Authors, memo.Tags, memo.AuthorPages), (read.Authors, read.Tags, read.AuthorPages), new Lists());
        Assert.Equal((AgeRating.R18, true, 4, memo.Page), (read.Age, read.Favorite, read.Rating, read.Page));
        Assert.Equal(memo.Stamp, read.Stamp);
        Assert.Equal(memo.Stamp, (memo with { Page = null }).Stamp); // ページは、ライブラリの側では変わらない
        Assert.NotEqual(memo.Stamp, (memo with { Tags = [] }).Stamp);
        Assert.True(new FileMemo().IsEmpty);
        Assert.Null(FileMemo.FromText("メモではない"));
        Assert.Null(FileMemo.FromText("""{ "authors": null }"""));
        Assert.Null(FileMemo.FromText(null));
    }

    private sealed class Lists : IEqualityComparer<(IReadOnlyList<string>, IReadOnlyList<string>, IReadOnlyList<string>)>
    {
        public bool Equals((IReadOnlyList<string>, IReadOnlyList<string>, IReadOnlyList<string>) a, (IReadOnlyList<string>, IReadOnlyList<string>, IReadOnlyList<string>) b) =>
            a.Item1.SequenceEqual(b.Item1) && a.Item2.SequenceEqual(b.Item2) && a.Item3.SequenceEqual(b.Item3);

        public int GetHashCode((IReadOnlyList<string>, IReadOnlyList<string>, IReadOnlyList<string>) value) => 0;
    }

    /// <summary>メモを書いても、ファイルの中身・大きさ・更新日時・読み取り専用の印は変わらない。短く書き直しても、前の字が残らない。</summary>
    [Fact]
    public void WritingAMemo_LeavesTheFileAsItWas()
    {
        var file = _temp.WriteFile("架空の絵.png", "中身");
        File.SetLastWriteTimeUtc(file, LongAgo);
        File.SetAttributes(file, FileAttributes.ReadOnly);
        var memos = new StreamFileMemos();
        try
        {
            Assert.Null(memos.Read(file));
            memos.Write(file, new string('長', 500));
            memos.Write(file, "短い");

            Assert.Equal("短い", memos.Read(file));
            Assert.Equal("中身", File.ReadAllText(file));
            Assert.Equal((LongAgo, true), (File.GetLastWriteTimeUtc(file), File.GetAttributes(file).HasFlag(FileAttributes.ReadOnly)));
        }
        finally
        {
            File.SetAttributes(file, FileAttributes.Normal);
        }
        Assert.Null(memos.Read(_temp.Combine("無いファイル.png")));
    }

    /// <summary>ほかのアプリが開いているファイルにも書ける（書き込みを断っていても、ひとり占めにしていても）。開いている側の読み書きも、更新日時も変わらない。</summary>
    [Theory]
    [InlineData(FileAccess.Read, FileShare.Read)]
    [InlineData(FileAccess.Read, FileShare.None)]
    [InlineData(FileAccess.ReadWrite, FileShare.None)]
    public void AFileOpenInAnotherApp_TakesAMemo(FileAccess access, FileShare share)
    {
        var file = _temp.WriteFile("見ている動画.mp4", "中身");
        File.SetLastWriteTimeUtc(file, LongAgo);
        var memos = new StreamFileMemos();
        using (var app = new FileStream(file, FileMode.Open, access, share)) // 断り方はファイルを開いたもの（ハンドル）ごとに決まるので、同じプロセスで開いても、ほかのアプリと同じ
        {
            Assert.Throws<IOException>(() => File.WriteAllText(file, "中身には書けない"));
            memos.Write(file, "はじめのメモ");
            memos.Write(file, "開いている間のメモ");
            Assert.Equal("開いている間のメモ", memos.Read(file));
            Assert.Equal("中身", new StreamReader(app).ReadToEnd());
        }
        Assert.Equal(("開いている間のメモ", "中身", LongAgo), (memos.Read(file), File.ReadAllText(file), File.GetLastWriteTimeUtc(file)));
    }

    /// <summary>名前を変えても、移しても、写しても、メモは付いていく。エクスプローラーでも、MediaShelf が別のドライブへ写すときも。</summary>
    [Fact]
    public void RenamingMovingAndCopying_KeepTheMemo()
    {
        var memos = new StreamFileMemos();
        Put(@"元\架空の動画.mp4");
        Put(@"元\架空の本\001.png");
        memos.Write(Full(@"元\架空の動画.mp4"), "動画");
        memos.Write(Full(@"元\架空の本"), "本");
        memos.Write(Full(@"元\架空の本\001.png"), "ページ");
        (string?, string?, string?) At(string folder, string video = "架空の動画.mp4", string book = "架空の本") =>
            (memos.Read(Full(Path.Combine(folder, video))), memos.Read(Full(Path.Combine(folder, book))), memos.Read(Full(Path.Combine(folder, book, "001.png"))));

        // 名前を変えて、別のフォルダーへ
        Directory.CreateDirectory(Full("棚"));
        File.Move(Full(@"元\架空の動画.mp4"), Full(@"元\新しい名前.mp4"));
        Directory.Move(Full(@"元\架空の本"), Full(@"元\新しい本"));
        Assert.Equal(("動画", "本", "ページ"), At("元", "新しい名前.mp4", "新しい本"));
        File.Move(Full(@"元\新しい名前.mp4"), Full(@"棚\架空の動画.mp4"));
        Directory.Move(Full(@"元\新しい本"), Full(@"棚\架空の本"));
        Assert.Equal(("動画", "本", "ページ"), At("棚"));

        // エクスプローラーと同じ道具で写す（フォルダーのメモは、Windows が写さない。中のファイルの控えから読む。下の AFolderCopiedInExplorer_BringsItsMemo）
        Directory.CreateDirectory(Full("写し"));
        ShellCopy([Full(@"棚\架空の動画.mp4"), Full(@"棚\架空の本")], Full("写し"));
        var (video, _, page) = At("写し");
        Assert.Equal(("動画", "ページ"), (video, page));

        // MediaShelf が別のドライブへ写す・移す
        var executor = new MoveExecutor(new OperationJournal(_temp.Combine("journal", "operations.jsonl")), new OtherDrive()) { Memos = memos };
        Directory.CreateDirectory(Full(@"別のドライブ\控え"));
        Assert.True(executor.Execute([new PlannedMove(Full(@"棚\架空の本"), Full(@"別のドライブ\架空の本"))]).Succeeded);
        Assert.True(executor.Execute([new PlannedMove(Full(@"棚\架空の動画.mp4"), Full(@"別のドライブ\架空の動画.mp4"))]).Succeeded);
        Assert.Equal(("動画", "本", "ページ"), At("別のドライブ"));
        Assert.All(executor.CopyFiles([new PlannedMove(Full(@"別のドライブ\架空の動画.mp4"), Full(@"別のドライブ\控え\架空の動画.mp4"))]).Outcomes, o => Assert.True(o.Copied, o.Error));
        Assert.Equal("動画", memos.Read(Full(@"別のドライブ\控え\架空の動画.mp4")));
    }

    /// <summary>エクスプローラーと同じ道具（シェル）で、窓を出さずに写す。</summary>
    private static void ShellCopy(string[] from, string to)
    {
        var operation = new ShellOperation { Function = 2, From = string.Join('\0', from) + "\0\0", To = to + "\0\0", Flags = 0x0614 }; // FO_COPY、FOF_NO_UI
        Assert.Equal(0, SHFileOperationW(ref operation));
        Assert.False(operation.Aborted);
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct ShellOperation
    {
        public IntPtr Window;
        public uint Function;
        public string From;
        public string To;
        public ushort Flags;
        [MarshalAs(UnmanagedType.Bool)]
        public bool Aborted;
        public IntPtr Names;
        public string? Title;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SHFileOperationW(ref ShellOperation operation);

    // ---- 作品のメモ ----

    /// <summary>データが全部消えても、ファイルのメモから作者・タグ・お気に入り・★・年齢区分が戻る。</summary>
    [Fact]
    public async Task WhenTheDataIsLost_TheMemosBringItBack()
    {
        Put("架空の動画.mp4");
        Put("ほかの動画.mp4");
        var library = Library("data");
        var shell = Shell(library, "data");
        var work = Work(library, "架空の動画.mp4");
        library.KeepAuthors(new Dictionary<string, IReadOnlyList<string>> { [work.Id] = ["架空の投稿者"] });
        library.SetWorkTags(work, ["長い髪", "青い空"]);
        library.SetFavorite([work], true);
        library.SetRating([work], 4);
        library.SetWorkAgeRating(work, AgeRating.R15);
        shell.Reload();
        await shell.SyncMemosAsync(); // 初めて見る作品のメモを読んでから、書く
        Assert.Equal(1, _memos.Writes); // 何も付いていない作品には書かない

        // データのフォルダーがない所から始める
        var again = Library("新しいデータ");
        var fresh = Shell(again, "新しいデータ");
        Assert.Empty(Authors(Work(again, "架空の動画.mp4")));
        await fresh.SyncMemosAsync();

        var restored = Work(again, "架空の動画.mp4");
        Assert.Equal(["架空の投稿者"], Authors(restored));
        Assert.Equal(["長い髪", "青い空"], restored.Tags.Order(StringComparer.Ordinal).OrderByDescending(t => t == "長い髪"));
        Assert.Equal((true, 4, AgeRating.R15), (restored.IsFavorite, restored.Rating, restored.EffectiveAgeRating));
        Assert.Equal(1, _memos.Writes); // 同じ中身なので、書き直さない
        Assert.Contains(fresh.Works, w => w.Work.Id == restored.Id && w.Author == "架空の投稿者"); // 一覧にも出す
    }

    /// <summary>
    /// フォルダーの作品（音声作品など）を、エクスプローラーで新しいドライブへ写して、データもない所から始めても、作者・タグが戻る。
    /// Windows はフォルダーのメモを写さないので、中のはじめのファイルに書いた控えから読む。
    /// </summary>
    [Fact]
    public void AFolderCopiedInExplorer_BringsItsMemo()
    {
        const string album = @"Dlsite\[架空サークル] 架空の音声作品";
        Put(album + @"\本編\01_はじめ.mp3");
        Put(album + @"\本編\02_おわり.mp3");
        var memos = new StreamFileMemos();
        var library = Scanned(Library("data", memos));
        var work = Work(library, album);
        Assert.Equal(WorkUnit.Folder, work.Unit);
        library.KeepAuthors(new Dictionary<string, IReadOnlyList<string>> { [work.Id] = ["架空の声優"] });
        library.SetWorkTags(work, ["耳かき"]);
        Assert.Equal(1, library.WriteMemos(library.ListWorks(), library.GetRoots()).Written);
        Assert.Equal(0, library.WriteMemos(library.ListWorks(), library.GetRoots()).Written); // 同じ中身なので、書き直さない

        var next = _temp.Combine("E", "新しい棚");
        Directory.CreateDirectory(next);
        ShellCopy([Full("Dlsite")], next);
        Assert.Null(memos.Read(Path.Combine(next, album))); // Windows が写すようになったら、控えは要らない
        var again = Scanned(Library("新しいデータ", memos, next));
        again.ReadMemos(again.ListWorks(), again.GetRoots(), new List<string>());

        var copied = Work(again, album);
        Assert.Contains("架空の声優", Authors(copied));
        Assert.Equal(["耳かき"], copied.Tags);
        Assert.Empty(again.PendingMemos(again.ListWorks(), again.GetRoots(), LongAgo).Write); // 読んだばかりのものは、書き直さない
    }

    /// <summary>中のファイルの控えは、フォルダーの作品だけが使う。中のファイルに、そのファイルのメモがあれば、控えで消さない。</summary>
    [Fact]
    public void TheFoldersCopy_IsNotTakenAsAFilesMemo()
    {
        const string album = @"Dlsite\[架空サークル] 架空の音声作品";
        Put(album + @"\01_はじめ.mp3");
        Put(album + @"\02_おわり.mp3");
        Put("架空の動画.mp4");
        var library = Scanned(Library("data"));
        var roots = library.GetRoots();
        var first = Full(album + @"\01_はじめ.mp3");
        _memos.Texts[Full("架空の動画.mp4")] = new FileMemo { Tags = ["長い髪"], ForFolder = true }.ToText();
        _memos.Texts[first] = new FileMemo { Tags = ["この曲だけ"] }.ToText();

        library.ReadMemos(library.ListWorks(), roots, new List<string>());
        Assert.All(library.ListWorks(), w => Assert.Empty(w.Tags));

        library.SetWorkTags(Work(library, album), ["耳かき"]);
        library.WriteMemos([Work(library, album)], roots);
        Assert.Equal(["耳かき"], FileMemo.FromText(_memos.Read(Full(album)))!.Tags);
        Assert.Equal(["この曲だけ"], FileMemo.FromText(_memos.Read(first))!.Tags);
    }

    /// <summary>設定のボタン: 前からある作品にもまとめて書き、データが消えたあとでも、押せば読み戻す。どちらも裏の作業の列に並ぶ。</summary>
    [Fact]
    public async Task Buttons_WriteAndReadEverything()
    {
        Put("架空の動画.mp4");
        Put("ほかの動画.mp4");
        var library = Scanned(Library("data"));
        library.KeepAuthors(new Dictionary<string, IReadOnlyList<string>> { [Work(library, "架空の動画.mp4").Id] = ["架空の投稿者"] });
        var shell = Shell(library, "data");
        await shell.SyncMemosAsync();
        Assert.Equal(0, _memos.Writes); // 開く前からあった作品は、押すまで書かない

        await shell.WriteAllMemosCommand.ExecuteAsync(null);
        Assert.Equal((1, "1 件の作品のメモを書きました"), (_memos.Writes, shell.StatusText));
        await shell.WriteAllMemosCommand.ExecuteAsync(null);
        Assert.Equal((1, "新しく書くメモはありませんでした"), (_memos.Writes, shell.StatusText));

        var again = Scanned(Library("新しいデータ"));
        var fresh = Shell(again, "新しいデータ");
        await fresh.ReadAllMemosCommand.ExecuteAsync(null);
        Assert.Equal("メモのあった 1 件の、作者・タグなどを読み戻しました", fresh.StatusText);
        Assert.Equal(["架空の投稿者"], Authors(Work(again, "架空の動画.mp4")));

        // 新しく入った作品が多ければ、自動でも列に並べる
        Put("新しい動画.mp4");
        _memos.Texts[Full("新しい動画.mp4")] = new FileMemo { Tags = ["長い髪"] }.ToText();
        fresh.QuietMemoCount = 0;
        Scanned(again);
        fresh.Reload();
        await fresh.SyncMemosAsync();
        Assert.Equal(["長い髪"], Work(again, "新しい動画.mp4").Tags);
    }

    /// <summary>変えたら書き直し、全部外したら、メモも空にする（消えたあとに、外したものが戻らないように）。保存したページは残す。</summary>
    [Fact]
    public void Pending_FollowsChanges()
    {
        Put("架空の動画.mp4");
        var library = Scanned(Library("data"));
        var roots = library.GetRoots();
        (int Read, int Write) Pending(DateTime since)
        {
            var (read, write) = library.PendingMemos(library.ListWorks(), roots, since);
            return (read.Count, write.Count);
        }
        void Write() => library.WriteMemos(library.PendingMemos(library.ListWorks(), roots, LongAgo).Write, roots);
        FileMemo Memo() => FileMemo.FromText(_memos.Read(Full("架空の動画.mp4")))!;

        Assert.Equal((0, 0), Pending(DateTime.UtcNow.AddHours(1))); // 前からある作品は、頼まれるまで触らない
        Assert.Equal((1, 0), Pending(LongAgo));
        library.ReadMemos(library.ListWorks(), roots, new List<string>());
        Assert.Equal((0, 0), Pending(LongAgo)); // メモがなくて、付けたものもない

        library.SetWorkTags(Work(library, "架空の動画.mp4"), ["長い髪"]);
        Assert.Equal((0, 1), Pending(LongAgo));
        library.WriteMemos(library.ListWorks(), roots, new Dictionary<string, MediaShelf.Collecting.SavedOrigin> { [Work(library, "架空の動画.mp4").Id] = new("https://example.com/1", [], []) });
        Assert.Equal((0, 0), Pending(LongAgo));
        Assert.Equal("長い髪", Memo().Tags.Single());

        library.SetWorkTags(Work(library, "架空の動画.mp4"), []);
        Assert.Equal((0, 1), Pending(LongAgo));
        Write();
        Assert.Equal((0, "https://example.com/1"), (Memo().Tags.Count, Memo().Page));
        Assert.Equal((0, 0), Pending(LongAgo));
    }

    /// <summary>メモを書けないドライブ（exFAT など）の作品は数えて知らせ、書けるルートへ移したら書く。</summary>
    [Fact]
    public void UnsupportedDrives_AreCounted()
    {
        Put("架空の動画.mp4");
        var library = Scanned(Library("data"));
        var roots = library.GetRoots();
        library.SetWorkTags(Work(library, "架空の動画.mp4"), ["長い髪"]);
        _memos.Unsupported = _root;

        Assert.Equal((0, 0), library.PendingMemos(library.ListWorks(), roots, LongAgo) is var (read, write) ? (read.Count, write.Count) : default);
        Assert.Equal(new MemoResult(0, 1, 0), library.WriteMemos(library.ListWorks(), roots));
        Assert.Empty(_memos.Texts);
    }

    // ---- 写すとき ----

    /// <summary>別のドライブへは中身だけを写すので、移しても、完全バックアップでも、メモを付け直す。</summary>
    [Fact]
    public void Copies_CarryTheMemos()
    {
        var environment = new OtherDrive();
        var journal = new OperationJournal(_temp.Combine("journal", "operations.jsonl"));
        var executor = new MoveExecutor(journal, environment) { Memos = _memos };
        Put(@"元\本\001.png");
        Put(@"元\絵.png");
        _memos.Texts[Full(@"元\本")] = "本のメモ";
        _memos.Texts[Full(@"元\本\001.png")] = "ページのメモ";
        _memos.Texts[Full(@"元\絵.png")] = "絵のメモ";
        Directory.CreateDirectory(Full("先"));

        Assert.True(executor.Execute([new PlannedMove(Full(@"元\本"), Full(@"先\本"))]).Succeeded);
        Assert.False(executor.CopyFiles([new PlannedMove(Full(@"元\絵.png"), Full(@"先\絵.png"))]).Cancelled);

        Assert.Equal(("本のメモ", "ページのメモ", "絵のメモ"), (_memos.Read(Full(@"先\本")), _memos.Read(Full(@"先\本\001.png")), _memos.Read(Full(@"先\絵.png"))));
    }

    /// <summary>同じ名前のものがあれば番号を付ける。付属ファイルも同じ番号。名前を渡せば、その名前で移す（元に戻すとき）。</summary>
    [Fact]
    public void Plan_NumbersTheWholeWork()
    {
        Put(@"届いた\架空の動画.mp4");
        Put(@"届いた\架空の動画.ja.srt");
        Put(@"棚\架空の動画.mp4");
        Put(@"棚\架空の動画 (2).ja.srt"); // 本体はなくても、付属ファイルが重なる番号は使わない
        string[] assets = [@"届いた\架空の動画.mp4", @"届いた\架空の動画.ja.srt"];
        MovePreview Plan(bool numbered, string? name = null, string source = @"届いた\架空の動画.mp4") =>
            MovePlanner.Plan(_root, source, WorkUnit.File, assets, Full("棚"), null, new HashSet<string>(StringComparer.OrdinalIgnoreCase), numbered, name);

        Assert.False(Plan(numbered: false).IsValid);
        Assert.Equal([Full(@"棚\架空の動画 (3).mp4"), Full(@"棚\架空の動画 (3).ja.srt")], Plan(numbered: true).Moves.Select(m => m.To));
        Assert.Equal([Full(@"棚\元の名前.mp4"), Full(@"棚\元の名前.ja.srt")], Plan(numbered: false, "元の名前.mp4").Moves.Select(m => m.To));
    }

    /// <summary>メモを書いている間も、ほかのファイルの変更は見張りが拾う。</summary>
    [Fact]
    public void ChangingOneFile_IsOnlyAboutThatFile()
    {
        var clock = new Clock();
        var own = new OwnFileChanges(clock);

        own.ChangeOnly(@"E:\架空\1.png", () => Assert.True(own.IsChangedOnly(@"e:\架空\1.PNG", ShellViewModel.OwnChangeGrace)));

        Assert.True(own.IsChangedOnly(@"E:\架空\1.png", ShellViewModel.OwnChangeGrace));
        Assert.False(own.IsChangedOnly(@"E:\架空\2.png", ShellViewModel.OwnChangeGrace));
        Assert.False(own.IsActiveOrRecent(ShellViewModel.OwnChangeGrace));
        clock.Now += TimeSpan.FromSeconds(5);
        Assert.False(own.IsChangedOnly(@"E:\架空\1.png", ShellViewModel.OwnChangeGrace));
    }

    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = new(2026, 12, 31, 0, 0, 0, TimeSpan.Zero);

        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class OtherDrive : IMoveEnvironment
    {
        public bool SameVolume(string a, string b) => false;

        public long? FreeSpace(string path) => null;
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

        public string? PromptText(string heading, string message, string initial, string confirmText, IReadOnlyList<string> suggestions, Func<string, string?> validate) => null;
    }
}
