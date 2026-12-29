using System.IO;
using MediaShelf.App.Collect;
using MediaShelf.App.Collect.Creators;
using MediaShelf.App.Services;
using MediaShelf.App.ViewModels;
using MediaShelf.Collecting;
using MediaShelf.Core.Platform;
using MediaShelf.Data;
using MediaShelf.Scanning;

namespace MediaShelf.Tests;

/// <summary>作者の一覧のテストの元: 架空の作品の入ったライブラリと、集めるの記録。作品の中身は空（置き場所・数・日時だけを使う）。</summary>
internal sealed class CreatorLibrary : IDisposable
{
    private readonly TempDirectory _temp = new();
    private readonly FakeVolumeCatalog _volumes = new();
    private readonly Clock _clock = new();
    private int _saved;

    public CreatorLibrary()
    {
        Directory.CreateDirectory(Root);
        Directory.CreateDirectory(Data);
        _volumes.Set("vol-e", _temp.Combine("E"));
        Store = new Store(Path.Combine(Data, CollectImport.FileName), _clock);
    }

    public string Root => _temp.Combine("E", "Library");

    public string Data => _temp.Combine("data");

    public Store Store { get; }

    /// <summary>これから入れる記録の日時。</summary>
    public DateTimeOffset Now { get => _clock.Now; set => _clock.Now = value; }

    /// <summary>フォルダーに、架空の絵を置く（置いたファイルを返す）。at はファイルの日時。</summary>
    public List<string> Put(string folder, int count, DateTime? at = null)
    {
        var files = Enumerable.Range(1, count).Select(i => Path.Combine(Root, folder, $"架空の絵 {i}.jpg")).ToList();
        Directory.CreateDirectory(Path.GetDirectoryName(files[0])!);
        foreach (var file in files)
        {
            File.WriteAllBytes(file, [1, 2, 3]);
            if (at is { } time)
                File.SetLastWriteTimeUtc(file, time);
        }
        return files;
    }

    /// <summary>フォルダーに、名前と日時を決めた架空の絵を 1 つ置く。</summary>
    public void Put(string folder, string name, DateTime at)
    {
        var file = Path.Combine(Root, folder, name);
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllBytes(file, [1, 2, 3]);
        File.SetLastWriteTimeUtc(file, at);
    }

    public long Register(string name, string tags = "", bool isFavorite = false, bool isAdult = false, string? memo = null, params string[] urls) =>
        Store.SaveCreator(null, new CreatorDraft(name, memo, isFavorite, tags.Split(' ', StringSplitOptions.RemoveEmptyEntries), [.. urls.Select(u => CreatorAccounts.Parse(u)!)], isAdult));

    /// <summary>そのアカウントの作品として、ファイルを保存した記録を入れる。</summary>
    public void Save(string source, string accountId, IEnumerable<string> files)
    {
        foreach (var file in files)
        {
            var id = $"{90_000_000 + ++_saved}";
            Store.RecordItemAccounts(source, [(id, accountId, null, null, null)]);
            Store.RecordSaved(source, id, null, Path.GetFileNameWithoutExtension(file), file);
        }
    }

    /// <summary>走査して、画面の元を作る。</summary>
    /// <param name="owned">集めるを引き継いでいるか（引き継ぐ前は、作者のカードの画面）。</param>
    public ShellViewModel Open(bool owned = true)
    {
        if (owned)
            CollectImport.MarkOwned(Store);
        var database = new CatalogDatabase(Path.Combine(Data, "library.db"));
        database.Migrate();
        var library = new LibraryService(new CatalogStore(database), _volumes, new DirectoryWalker(new ZipInspector()));
        library.AddRoot(Root);
        library.ScanRoot(library.GetRoots().Single());
        var shell = new ShellViewModel(library, new NullOpener(), new Dialogs(), dataDirectory: Data);
        TestShell.Flat(shell);
        shell.Reload();
        shell.SelectedNav = shell.NavItems.Single(n => n.IsAuthors);
        return shell;
    }

    public CreatorBook Book(Func<long, bool>? hasAvatar = null) => Book(Open(), hasAvatar);

    public CreatorBook Book(ShellViewModel shell, Func<long, bool>? hasAvatar = null)
    {
        var book = new CreatorBook(hasAvatar ?? (_ => true));
        book.Fill(CreatorBook.Read(Store), shell);
        return book;
    }

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        _temp.Dispose();
    }

    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = new(2026, 12, 1, 12, 0, 0, TimeSpan.Zero);

        public override DateTimeOffset GetUtcNow() => Now;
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

/// <summary>作者別の人の一覧（2026-12-16）: 登録した作者・手元のフォルダー・保存の記録をつなぎ、絞り込んで並べる。名前・アカウントはすべて架空。</summary>
public sealed class CreatorBookTests : IDisposable
{
    private readonly CreatorLibrary _library = new();

    public void Dispose() => _library.Dispose();

    private static List<string> Names(IEnumerable<ArtistRow> rows) => [.. rows.Select(r => r.Name)];

    private static List<string> Show(CreatorBook book, CreatorFilter filter)
    {
        book.Filter = filter;
        book.Arrange();
        return Names(book.Shown);
    }

    // ───────────── つなぐ ─────────────

    /// <summary>名前が同じなら（全角と半角が違っても）1 人。作品がまだ「@tmp\名前」にある人も、登録してあればその人の作品として数える。</summary>
    [Fact]
    public void People_AreRegisteredCreatorsAndFolders_JoinedByName()
    {
        _library.Put(@"60_picture\作者^架空作家A", 3);
        _library.Put(@"30_manga\作者^架空作家A", 1);
        _library.Put(@"60_picture\作者^架空作家B", 2);
        _library.Put(@"60_picture\@tmp\架空作家C", 2);
        _library.Put(@"60_picture\@tmp\架空の投稿者", 3);
        _library.Register("架空作家Ａ");
        _library.Register("架空作家C");
        _library.Register("架空作家D");

        var book = _library.Book();

        Assert.Equal([("架空作家B", false, 2), ("架空作家C", true, 2), ("架空作家D", true, 0), ("架空作家Ａ", true, 4)],
            book.People.Select(p => (p.Name, p.IsRegistered, p.LocalCount)).OrderBy(p => p.Name, StringComparer.Ordinal));
        Assert.Equal(["架空の投稿者", "架空作家B"], Names(book.Unregistered)); // 作品の多い順。登録した人は出ない
        Assert.Equal((4, 3, 1, 2), (book.CountOf(CreatorScope.All), book.CountOf(CreatorScope.WithWorks), book.CountOf(CreatorScope.WithoutWorks), book.CountOf(CreatorScope.Unregistered)));
        Assert.Equal("60_picture 3・30_manga 1", book.FindByName("架空作家A")!.SubText);
        Assert.Equal("アカウントなし", book.FindByName("架空作家D")!.SubText);
    }

    /// <summary>フォルダーに使えない字のある名前は、直した名前のフォルダーとつなぐ。作者のページの作品も同じ。</summary>
    [Fact]
    public void NamesThatCannotBeAFolder_StillFindTheirFolder()
    {
        const string name = "架空/作家?A";
        var folder = CreatorFolders.Name(name);
        Assert.NotEqual(name, folder);
        _library.Put(@"60_picture\作者^" + folder, 2);
        _library.Put(@"60_picture\@tmp\" + folder, 1);
        _library.Register(name);
        var shell = _library.Open();

        var person = Assert.Single(_library.Book(shell).People);

        Assert.Equal((name, 3), (person.Name, person.LocalCount));
        Assert.Equal(name, _library.Book(shell).FindByName(folder)!.Name);
        shell.OpenAuthorByName(name);
        Assert.Equal(3, shell.Items.Count);
        Assert.True(shell.IsAuthorPageOf(folder));
    }

    /// <summary>
    /// 「サークル名 (作者名)」「作者名 (サークル名)」のフォルダーの作品は、名前とサークル名の両方が合う登録した作者の作品にする
    /// （2026-12-29 ユーザー指摘「作者の作品が出てないのがある」）。片方だけ・同じ名前の人が 2 人いるときは、つながない。
    /// </summary>
    [Fact]
    public void CircleFolders_BelongToTheRegisteredAuthor_WhenBothNamesMatch()
    {
        _library.Put(@"30_manga\架空の工房 (架空作家A)", 2);
        _library.Put(@"30_manga\架空作家A (架空の工房)", 1);
        _library.Put(@"30_manga\ほかの工房 (架空作家A)", 4); // 名前だけ同じ
        _library.Put(@"30_manga\架空の合同 (架空作家B)", 1); // 同じ名前・同じサークルの人が 2 人
        void Add(string name, string circle) => _library.Store.SaveCreator(null, new CreatorDraft(name, null, false, [], [], Circles: [circle]));
        Add("架空作家A", "架空の工房");
        Add("架空作家B", "架空の合同");
        Add("架空作家Ｂ（架空の合同）", "架空の合同");
        var shell = _library.Open();
        Assert.Equal(0, _library.Book(shell).FindByName("架空作家A")!.LocalCount);

        shell.UseRegisteredAuthors(_library.Store.GetCreators());
        Assert.Equal((3, 0), (_library.Book(shell).FindByName("架空作家A")!.LocalCount, _library.Book(shell).FindByName("架空作家B")!.LocalCount));
        shell.OpenAuthorByName("架空作家A");
        Assert.Equal(3, shell.Items.Count);
    }

    /// <summary>
    /// 登録していない人のアカウントは、保存した作品の入っているフォルダーから分かる。同じフォルダーに入っている別のアカウントは同じ人として数える。
    /// 手元に作品が 1 つも残っていない人は、知らせない。
    /// </summary>
    [Fact]
    public void Unregistered_AreLinkedToTheAccountsTheyWereSavedFrom()
    {
        var poster = _library.Put(@"60_picture\@tmp\架空の投稿者", 5);
        _library.Put(@"60_picture\@tmp\架空の一見さん", 9); // 保存の記録がない
        var folderOnly = _library.Put(@"60_picture\作者^架空作家B", 3);
        _library.Now = new(2026, 12, 8, 3, 0, 0, TimeSpan.Zero);
        _library.Save(Sources.Pixiv, "900", poster[..3]);
        _library.Now = new(2026, 12, 10, 3, 0, 0, TimeSpan.Zero);
        _library.Save(Sources.X, "fic_poster", poster[3..]);
        _library.Save(Sources.Pixiv, "902", folderOnly);
        _library.Save(Sources.Pixiv, "903", Enumerable.Range(1, 8).Select(i => $@"X:\なくした棚\@tmp\架空のいない人\{i}.jpg"));

        var book = _library.Book();

        Assert.Equal(["架空の投稿者", "架空作家B", "架空の一見さん"], Names(book.Unregistered)); // 3 回以上保存した人 → ほかの人
        var first = book.Unregistered[0];
        Assert.Equal((Sources.Pixiv, "900", 5), (first.Found!.Source, first.Found.AccountId, first.Found.SavedCount)); // アカウントは、保存の多いほう
        Assert.Equal(_library.Now, first.Found.LastSavedAt);
        Assert.Equal("5回保存・" + ArtistRow.DayText(_library.Now.LocalDateTime), first.SubText);
        Assert.Equal([Sources.Pixiv], first.Sites);
        Assert.Equal([true, true, false], book.Unregistered.Select(p => p.IsOftenSaved));
        Show(book, new CreatorFilter(CreatorScope.Unregistered));
        Assert.Equal([("3回以上保存している人", 2), ("ほかの人", 1)], book.Sections.Select(s => (s.Title, s.Rows.Count)));
        Assert.All(book.Sections, s => Assert.Equal(CardShape.Found, s.Shape));

        // 分かったアカウントで登録すると、出なくなる
        _library.Register("架空の投稿者", urls: CreatorAccounts.FromId(first.Found.Source, first.Found.AccountId)!.Url);
        Assert.Equal(["架空作家B", "架空の一見さん"], Names(_library.Book().Unregistered));
    }

    // ───────────── 絞り込みと並べ方 ─────────────

    /// <summary>作品のある 2 人（A はお気に入り・R-18）と、登録しただけの C、フォルダーだけの D。</summary>
    private CreatorBook People()
    {
        _library.Put(@"60_picture\作者^架空作家A", 3, new DateTime(2026, 12, 3, 0, 0, 0, DateTimeKind.Utc));
        _library.Put(@"60_picture\作者^架空作家B", 1, new DateTime(2026, 12, 9, 0, 0, 0, DateTimeKind.Utc));
        _library.Put(@"60_picture\作者^架空作家D", 5, new DateTime(2025, 1, 1, 0, 0, 0, DateTimeKind.Utc));
        var a = _library.Register("架空作家A", "漫画 C109", isFavorite: true, isAdult: true, memo: "新刊は冬だけ", urls: ["https://www.pixiv.net/users/900", "https://x.com/fic_a"]);
        _library.Now = _library.Now.AddHours(1);
        _library.Register("架空作家B", "漫画", urls: "https://x.com/fic_b");
        _library.Now = _library.Now.AddHours(1);
        _library.Register("架空作家C", "風景");
        return _library.Book(hasAvatar: id => id == a);
    }

    [Fact]
    public void Filters_NarrowThePeople()
    {
        var book = People();
        Assert.Equal([("漫画", 2), ("C109", 1), ("風景", 1)], book.Tags);

        Assert.Equal(["架空作家A", "架空作家B", "架空作家D", "架空作家C"], Show(book, new())); // 作品のある人 → まだない人
        Assert.Equal(["架空作家A"], Show(book, new(CreatorScope.Favorite)));
        Assert.Equal(["架空作家A", "架空作家B", "架空作家D"], Show(book, new(CreatorScope.WithWorks)));
        Assert.Equal(["架空作家C"], Show(book, new(CreatorScope.WithoutWorks)));
        Assert.Equal(["架空作家A", "架空作家B"], Show(book, new(Tag: "漫画")));
        Assert.Equal(["架空作家A"], Show(book, new(Tag: "c109")));
        // 登録の内容での絞り込みには、フォルダーだけの人は入らない
        Assert.Equal(["架空作家B", "架空作家C"], Show(book, new(Age: CreatorAge.General)));
        Assert.Equal(["架空作家A"], Show(book, new(Age: CreatorAge.Adult)));
        Assert.Equal(["架空作家B", "架空作家C"], Show(book, new(Review: CreatorReviewFilter.NoAvatar)));
        Assert.Equal(["架空作家B", "架空作家C"], Show(book, new(Review: CreatorReviewFilter.FewAccounts)));
        // 組み合わせ
        Assert.Equal(["架空作家B"], Show(book, new(CreatorScope.WithWorks, "漫画", CreatorAge.General)));
        Assert.Empty(Show(book, new(CreatorScope.Favorite, "風景")));
    }

    /// <summary>名前（全角と半角・大文字と小文字は同じ）・種類・メモ・タグ・アカウントの URL から探せる。</summary>
    [Theory]
    [InlineData("作家Ａ", "架空作家A")]
    [InlineData("作家a", "架空作家A")]
    [InlineData("冬だけ", "架空作家A")]
    [InlineData("新刊", "架空作家A")]
    [InlineData("#風景", "架空作家C")]
    [InlineData("users/900", "架空作家A")]
    [InlineData("FIC_B", "架空作家B")]
    [InlineData("どこにもない言葉", "")]
    public void Search_LooksAtTheNameTagsMemoAndAccounts(string text, string expected) =>
        Assert.Equal(expected, string.Join('・', Show(People(), new(Text: text))));

    [Fact]
    public void Sorts_PutThePeopleInOrder()
    {
        var book = People();
        Assert.Equal(["架空作家D", "架空作家A", "架空作家B", "架空作家C"], Show(book, new(Sort: CreatorSort.MostSaved)));
        Assert.Equal(["架空作家B", "架空作家A", "架空作家D", "架空作家C"], Show(book, new(Sort: CreatorSort.RecentlySaved)));
        Assert.Equal(["架空作家B", "架空作家A", "架空作家D", "架空作家C"], Show(book, new(Sort: CreatorSort.Newest))); // 登録していない人は後ろ
    }

    /// <summary>名前順は、お気に入りが先。番号は数の順（2 の次に 10）。</summary>
    [Fact]
    public void SortByName_PutsFavoritesFirst_AndReadsNumbers()
    {
        foreach (var (name, favorite) in new[] { ("架空作家10", false), ("架空作家2", false), ("架空作家30", true) })
        {
            _library.Put(@"60_picture\作者^" + name, 1);
            _library.Register(name, isFavorite: favorite);
        }
        Assert.Equal(["架空作家30", "架空作家2", "架空作家10"], Names(_library.Book().Shown));
    }

    /// <summary>「同じ人かもしれない」では、似ている人どうしを隣に並べる（手元の作品があるかどうかで分けない）。</summary>
    [Fact]
    public void MaybeSame_PutsSimilarPeopleNextToEachOther()
    {
        _library.Put(@"60_picture\作者^架空のアルファ", 1);
        _library.Put(@"60_picture\作者^架空のベータ", 1);
        _library.Register("架空のアルファ");
        _library.Register("架空のベータ");
        _library.Register("架空のアルファ（予備）");
        _library.Register("架空のガンマ");
        var book = _library.Book();
        Assert.Equal(["架空のアルファ", "架空のアルファ（予備）"], Show(book, new(Review: CreatorReviewFilter.MaybeSame)));
        Assert.Equal(CardShape.Picture, Assert.Single(book.Sections).Shape);
    }

    /// <summary>探しているときは、まだ登録していない人も下に出す（ほかの絞り込みをかけていれば出さない）。</summary>
    [Fact]
    public void Search_AlsoFindsPeopleNotRegisteredYet()
    {
        _library.Put(@"60_picture\作者^架空の絵師A", 1);
        _library.Put(@"60_picture\@tmp\架空の絵師B", 1);
        _library.Register("架空の絵師A");
        _library.Register("架空の絵師C");
        var book = _library.Book();
        Assert.Equal(["架空の絵師A", "架空の絵師C"], Show(book, new()));

        Assert.Equal(["架空の絵師A", "架空の絵師C", "架空の絵師B"], Show(book, new(Text: "絵師")));
        Assert.Equal([("", CardShape.Picture), ("手元にまだ作品がない人", CardShape.Slim), ("まだ登録していない人", CardShape.Found)], book.Sections.Select(s => (s.Title, s.Shape)));
        Assert.Equal(["架空の絵師A"], Show(book, new(CreatorScope.WithWorks, Text: "絵師")));
        Assert.Equal(["架空の絵師B"], Show(book, new(CreatorScope.Unregistered, Text: "絵師b")));
    }

    /// <summary>
    /// お気に入りが増えたら、最近動いた人・久しぶりの人（日替わりで 6 人）・ほかに分ける。作者のページか作品を見た人は「最近の人」に上がり、ほかの人は入れ替わらない。
    /// </summary>
    [Fact]
    public void Favorites_AreSplitIntoRecentForgottenAndOthers()
    {
        var old = new DateTime(2025, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        _library.Put(@"60_picture\作者^架空の新着", 1, new DateTime(2026, 11, 25, 0, 0, 0, DateTimeKind.Utc));
        _library.Register("架空の新着", isFavorite: true);
        for (var i = 1; i <= 14; i++)
        {
            _library.Put($@"60_picture\作者^架空作家{i}", 1, old);
            _library.Register($"架空作家{i}", isFavorite: true);
        }
        _library.Register("架空の作品なし", isFavorite: true);
        _library.Register("架空のふつうの人");
        var now = _library.Now;
        var shell = _library.Open();
        var book = new CreatorBook(_ => true) { Now = () => now, Filter = new(CreatorScope.Favorite) };
        void Read(params (string, DateTime)[] opened) => book.Fill(CreatorBook.Read(_library.Store, opened), shell);
        List<string> In(string title) => Names(book.Sections.Single(s => s.Title == title).Rows);

        Read((@"60_picture\作者^架空作家3\架空の絵 1.jpg", now.UtcDateTime.AddDays(-2)), (@"60_picture\作者^架空作家4\架空の絵 1.jpg", now.UtcDateTime.AddDays(-40)));
        Assert.True(book.IsGroupedByUse);
        Assert.Equal(["架空作家3", "架空の新着"], In("最近の人")); // 新しく動いた順。40 日前に開いた人は入らない
        var forgotten = In("久しぶりの人");
        Assert.Equal(CreatorBook.ForgottenCount, forgotten.Count);
        var others = book.Sections[^1];
        Assert.Equal(("ほかのお気に入り", true, 8, ShelfAction.Open), (others.Title, others.IsClosed, others.Rows.Count, others.Action)); // 13 − 6 ＋ 作品なし
        Assert.Equal(16, book.Shown.Distinct().Count()); // 畳んだ人も、前・次の人とサイドバーには出る
        Assert.False(book.IsDrawn(others.Rows[0]));

        // 見た人だけが上がる
        _library.Store.RecordCreatorViewed(book.FindByName(forgotten[0])!.Data!.Id);
        Read();
        Assert.Contains(forgotten[0], In("最近の人"));
        Assert.Equal(forgotten[1..], In("久しぶりの人")[..5]);

        // ほかの人に入れ替える・次の日は別の並び
        var before = In("久しぶりの人");
        book.Press(ShelfAction.ShowNext);
        Assert.Empty(before.Intersect(In("久しぶりの人")));
        now = now.AddDays(1);
        book.Arrange();
        Assert.NotEqual(before, In("久しぶりの人"));

        book.Press(ShelfAction.Open);
        Assert.Equal([("ほかのお気に入り", CardShape.Picture), ("手元にまだ作品がない人", CardShape.Slim)], book.Sections.Skip(2).Select(s => (s.Title, s.Shape)));
        Assert.All(book.Shown, p => Assert.True(book.IsDrawn(p)));

        // 探しているときと、ほかの札では分けない
        Show(book, new(CreatorScope.Favorite, Text: "架空作家1"));
        Assert.False(book.IsGroupedByUse);
        Show(book, new(CreatorScope.WithWorks));
        Assert.False(book.IsGroupedByUse);
    }

    /// <summary>一覧を読み直しても、絞り込みはそのまま。絞っていたタグが誰にも付かなくなったら、そのタグだけをやめる。</summary>
    [Fact]
    public void Rereading_KeepsTheFilter_UnlessItsTagIsGone()
    {
        var book = People();
        var shell = _library.Open();
        book.Filter = new(CreatorScope.WithWorks, "C109");
        book.Fill(CreatorBook.Read(_library.Store), shell);
        Assert.Equal(new(CreatorScope.WithWorks, "C109"), book.Filter);
        Assert.Equal(["架空作家A"], Names(book.Shown));

        var a = book.FindByName("架空作家A")!.Data!;
        _library.Store.SaveCreator(a.Id, new CreatorDraft(a.Name, a.Memo, a.Favorite, ["漫画"], a.Accounts, a.Adult));
        book.Fill(CreatorBook.Read(_library.Store), shell);
        Assert.Equal(new(CreatorScope.WithWorks), book.Filter);
        Assert.Equal(["架空作家A", "架空作家B", "架空作家D"], Names(book.Shown));
    }

    /// <summary>乗せたときの説明には、名前・手元の作品・最後に届いた日・タグ・サイト・メモ。</summary>
    [Fact]
    public void ToolTip_TellsWhoThePersonIs()
    {
        var person = People().FindByName("架空作家A")!;
        Assert.Equal($"架空作家A\n60_picture 3　{WorkRow.FormatSize(9)}\n最後に届いたのは {ArtistRow.DayText(person.LastArrived!.Value.ToLocalTime())}\n#C109 #漫画\npixiv・X\n新刊は冬だけ",
            CreatorTile.TipOf(person));
    }
}
