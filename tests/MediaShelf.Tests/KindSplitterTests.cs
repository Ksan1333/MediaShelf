using System.IO;
using MediaShelf.Core.Bundles;
using MediaShelf.Core.Catalog;
using MediaShelf.Core.Model;

namespace MediaShelf.Tests;

/// <summary>
/// 種類をさらに分ける決まり（2026-12-25 ユーザー「基準をユーザーが選んで自動で分割できるように各メディア対応してほしい」「すべていれよう」）。
/// 名前はすべて架空。
/// </summary>
public sealed class KindSplitterTests
{
    private const string Root = @"E:\架空の倉庫";

    private static readonly DateTime Today = new(2026, 12, 25);

    private static readonly BundleKind[] Shelves =
    [
        new("dojin", "同人誌", MediaKind.Manga), new("adult", "エロ同人誌", MediaKind.Manga), new("book", "商業誌", MediaKind.Manga), new("picture", "画像", MediaKind.Image, true),
        new("show", "動画", MediaKind.Video, true),
    ];

    /// <summary>読んだことにする値。「作品の ID:読むこと」→ 値。</summary>
    private sealed class Source(params (string Id, Trait Trait, string Value)[] read) : ISplitSource
    {
        public HashSet<string> Finished { get; } = [];

        public string? Trait(WorkSummary work, Trait trait) => read.FirstOrDefault(r => r.Id == work.Id && r.Trait == trait).Value;

        public SeenState Seen(WorkSummary work) => Finished.Contains(work.Id) ? SeenState.Finished : SeenState.New;
    }

    private static BundleItem Item(string path, Func<WorkSummary, WorkSummary>? with = null, DateTime? shot = null, long size = 1)
    {
        var parts = path.Split('\\');
        var kind = Path.GetExtension(path) switch { ".mp4" => MediaKind.Video, ".mp3" => MediaKind.Audio, ".zip" => MediaKind.Manga, ".exe" => MediaKind.Game, _ => MediaKind.Image };
        var name = Path.GetFileNameWithoutExtension(parts[^1]);
        var work = new WorkSummary(name, "r", path, WorkUnit.File, kind, name, AgeRating.Unrated, false, null, Availability.Online, size, Today) { CreatedAt = Today };
        return new(0, parts[..^1], name, kind, WorkUnit.File, shot ?? Today, shot is not null, size, with?.Invoke(work) ?? work);
    }

    private static KindSplitter Split(IReadOnlyList<BundleItem> items, Dictionary<string, IReadOnlyList<SplitRule>> rules, ISplitSource? source = null,
        Dictionary<string, IReadOnlyDictionary<SplitBy, string>>? fixes = null, Func<BundleItem, string?>? person = null)
    {
        var tree = BundleTree.Build([Root], items);
        var sorter = new KindSorter(tree, Shelves, [], new Dictionary<string, string> { [KindSorter.FolderKey(Root)] = KindSorter.ByContents, [KindSorter.FolderKey(Path.Combine(Root, "同人"))] = "dojin" });
        var split = new KindSplitter(items, sorter, rules, new(source ?? new Source(), person ?? (_ => null), fixes ?? [], Today));
        Assert.All(items, i => Assert.Contains(i, split.Entered(split.KindOf(i)))); // どの作品も、分けたあとの種類に入っている
        return split;
    }

    private static string Text(KindSplitter split, string kind) => string.Join(" / ", split.Of(kind).Select(o =>
        string.Join("・", o.Shares.Select(s => $"{Splits.LabelOf(o.Rule.By, s.Part, o.Edge)} {s.Items.Count}")) + (o.Unread.Count > 0 ? $"・まだ {o.Unread.Count}" : "") + (o.Outside > 0 ? $"・対象外 {o.Outside}" : "")));

    private static string One(SplitRule rule, IReadOnlyList<BundleItem> items, ISplitSource? source = null, string kind = "dojin") => Text(Split(items, new() { [kind] = [rule] }, source), kind);

    /// <summary>R18 は「エロ同人誌」へ、厚い本は「商業誌」へ。移した先の基準も続けて使い、直したものが優先する。</summary>
    [Fact]
    public void Parts_MoveToAnotherKind_AndUseItsRulesToo()
    {
        BundleItem[] items =
        [
            Item(@"同人\あ.zip"), Item(@"同人\い.zip"), Item(@"同人\う.zip"), Item(@"同人\え.zip"), Item(@"同人\お.zip", w => w with { AgeRating = AgeRating.General, AgeRatingIsManual = true }), Item(@"同人\絵.png"),
        ];
        var source = new Source(("あ", Trait.Age, "R18"), ("あ", Trait.Color, SplitParts.Mono), ("い", Trait.Age, "General"), ("い", Trait.Pages, "180"), ("う", Trait.Age, "General"), ("う", Trait.Pages, "40"),
            ("お", Trait.Age, "R18"), ("お", Trait.Pages, "150"));
        var kinds = Shelves.ToList();
        Dictionary<string, IReadOnlyList<SplitRule>> rules = new()
        {
            ["dojin"] = [new(SplitBy.Age) { Goes = Splits.Suggest(SplitBy.Age, kinds[0], kinds) }, new(SplitBy.Pages) { Goes = Splits.Suggest(SplitBy.Pages, kinds[0], kinds) }],
            ["adult"] = [new(SplitBy.Color), new(SplitBy.Age) { Goes = Splits.Suggest(SplitBy.Age, kinds[1], kinds) }],
        };

        var split = Split(items, rules, source);
        Assert.Equal("R18 1・一般 3・まだ 2 / 150 ページ以上（商業誌らしい） 2・それより薄いか、同人誌の印がある 1・まだ 1・対象外 1", Text(split, "dojin")); // 本のフォルダーの絵に、ページ数はない
        Assert.Equal("白黒 1 / R18 1", Text(split, "adult"));
        Assert.Equal(["adult", "book", "dojin", "dojin", "book", "dojin"], items.Select(split.KindOf));

        // 使う人が直したもの: 「あ」は一般。「え」は R18 → エロ同人誌（一般に直した「あ」は、戻す決まりがあってもひと回りで止まる）
        var fixes = new Dictionary<string, IReadOnlyDictionary<SplitBy, string>> { ["あ"] = new Dictionary<SplitBy, string> { [SplitBy.Age] = "General" }, ["え"] = new Dictionary<SplitBy, string> { [SplitBy.Age] = "R18" } };
        Assert.Equal(["dojin", "book", "dojin", "adult", "book", "dojin"], items.Select(Split(items, rules, source, fixes).KindOf));
    }

    /// <summary>「A の一般は B、B の一般は A」でも止まり、作品は 1 つの種類にだけ残る。入れられない種類は選んであっても使わない。</summary>
    [Fact]
    public void Loops_AndKindsThatCannotHoldTheWork_AreIgnored()
    {
        BundleItem[] items = [Item(@"同人\あ.zip"), Item(@"同人\い.mp4")];
        var always = new Dictionary<string, string> { [SplitParts.No] = "adult" };
        var split = Split(items, new() { ["dojin"] = [new(SplitBy.Favorite) { Goes = always }], ["adult"] = [new(SplitBy.Favorite) { Goes = new Dictionary<string, string> { [SplitParts.No] = "dojin" } }], ["show"] = [new(SplitBy.Favorite) { Goes = always }] });
        Assert.Equal("dojin", split.KindOf(items[0]));
        Assert.Equal("show", split.KindOf(items[1])); // 動画は「エロ同人誌」に入れない
    }

    /// <summary>自分で決めた区分 → DLsite → 中まで見た結果。表紙だけを見た「一般」は、本ならまだ決めない。</summary>
    [Fact]
    public void Age_PrefersWhatThePersonAndTheShopSaid()
    {
        BundleItem[] items =
        [
            Item(@"同人\手.zip", w => w with { AgeRating = AgeRating.R15, AgeRatingIsManual = true, SiteAgeRating = AgeRating.R18 }), Item(@"同人\店.zip", w => w with { SiteAgeRating = AgeRating.R18, AiAgeRating = AgeRating.General }),
            Item(@"同人\表紙.zip", w => w with { AiAgeRating = AgeRating.General }), Item(@"同人\表紙だけで R18.zip", w => w with { AiAgeRating = AgeRating.R18 }), Item(@"同人\中.zip", w => w with { AiAgeRating = AgeRating.General }),
            Item(@"同人\読めない.zip"),
        ];
        Assert.Equal("R18 3・R15 1・分からない 1・まだ 1", One(new(SplitBy.Age), items, new Source(("中", Trait.Age, "R18"), ("読めない", Trait.Age, SplitParts.Unknown))));
        Assert.Equal("一般 1", One(new(SplitBy.Age), [Item("絵.png", w => w with { AiAgeRating = AgeRating.General })], kind: "picture")); // 1 枚の絵は、それが全部
    }

    /// <summary>ページ数は、即売会や総集編の印がある本なら読まずに分かる。境目は変えられる。</summary>
    [Fact]
    public void Pages_TreatMarkedBooksAsDoujin()
    {
        BundleItem[] items = [Item(@"同人\(C99) [架空] 厚い本.zip"), Item(@"同人\[架空] 総集編.zip"), Item(@"同人\厚い.zip"), Item(@"同人\薄い.zip"), Item(@"同人\絵本 (3).zip")];
        var source = new Source(("厚い", Trait.Pages, "200"), ("薄い", Trait.Pages, "60"), ("絵本 (3)", Trait.Pages, "170"));
        Assert.Equal("150 ページ以上（商業誌らしい） 2・それより薄いか、同人誌の印がある 3", One(new(SplitBy.Pages), items, source));
        Assert.Equal("50 ページ以上（商業誌らしい） 3・それより薄いか、同人誌の印がある 2", One(new(SplitBy.Pages) { Edge = 50 }, items, source));
    }

    /// <summary>もう分かっていることで分ける基準（ファイルは読まない）。</summary>
    [Fact]
    public void KnownFacts_SplitWithoutReadingFiles()
    {
        static WorkSummary Fact(WorkSummary w, string field, string value) => w with { Facts = [.. w.Facts, new(field, value, "")] };
        var source = new Source();
        source.Finished.Add("あ");
        BundleItem[] books =
        [
            Item(@"同人\あ.zip", w => w with { IsFavorite = true, CreatedAt = new(2026, 12, 2) }), Item(@"同人\星の駅 1.zip", w => w with { CreatedAt = new(2026, 5, 2), Tags = ["色:赤", "色:青"] }),
            Item(@"同人\星の駅 2.zip", w => w with { CreatedAt = new(2025, 12, 24) }), Item(@"同人\DL版\海の塔 7.zip", w => Fact(w, NameFields.Volume, "7")), Item(@"同人\[架空の人] 森.zip", w => w with { Tags = ["色:青"] }),
        ];
        Assert.Equal("まだ 4・終わりまで 1", One(new(SplitBy.Seen), books, source));
        Assert.Equal("お気に入り 1・それ以外 4", One(new(SplitBy.Favorite), books));
        Assert.Equal("今月 3・今年 1・それより前 1", One(new(SplitBy.Added), books));
        Assert.Equal("作者が分かる 1・作者が分からない 4", One(new(SplitBy.Author), books));
        Assert.Equal("続き物 3・番号のないもの 2", One(new(SplitBy.Series), books));
        Assert.Equal("dl版 1・星の 2・どれもない 2", One(new(SplitBy.Words) { Words = ["dl版", "星の"] }, books)); // フォルダーの名前も見る
        Assert.Equal("色:青 2・どれもない 3", One(new(SplitBy.Tags) { Words = ["色:青", "色:赤"] }, books)); // 先に書いたものから
        Assert.Equal("400 MB 以上 1・それより小さい 1", One(new(SplitBy.FileSize) { Edge = 400 }, [Item(@"同人\大.zip", size: 500L << 20), Item(@"同人\小.zip", size: 3L << 20)]));

        BundleItem[] photos = [Item("a.jpg", shot: new(2024, 3, 3, 10, 0, 1)), Item("b.jpg", shot: new(2024, 3, 3, 10, 0, 1)), Item("c.jpg", shot: new(2025, 3, 3)), Item("d.png")];
        Assert.Equal("2025年 1・2024年 2・撮った日が分からない 1", One(new(SplitBy.ShotYear), photos, kind: "picture"));
        Assert.Equal("連写 2・1 枚だけ 2", One(new(SplitBy.Burst), photos, kind: "picture"));
        Assert.Equal("止まった絵 3・まだ 1", One(new(SplitBy.Motion), photos, kind: "picture")); // JPEG は動かない
    }

    /// <summary>即売会・原作は数の多い 20 まで。残りは「そのほか」にまとめ、印のないものを最後に出す。</summary>
    [Fact]
    public void ManyValues_KeepTheBiggest()
    {
        var items = Enumerable.Range(80, 25).SelectMany(n => Enumerable.Range(0, n == 104 ? 3 : 1).Select(i => Item($@"同人\(C{n}) [架空] 本{n}の{i}.zip"))).Append(Item(@"同人\本.zip")).ToList();
        var shares = Split(items, new() { ["dojin"] = [new(SplitBy.Event)] }).Of("dojin")[0].Shares;
        Assert.Equal(KindSplitter.MostParts + 2, shares.Count);
        Assert.Equal(("C104", 3), (shares[0].Part, shares[0].Items.Count));
        Assert.Equal([(SplitParts.Others, 5), (SplitParts.No, 1)], shares.TakeLast(2).Select(s => (s.Part, s.Items.Count)));
    }

    [Fact]
    public void Origin_UsesTheName_ThenTags_ThenTheAi()
    {
        BundleItem[] items =
        [
            Item(@"同人\[架空] 本 (架空の冒険) [DL版].zip"), Item(@"同人\い.zip", w => w with { Tags = ["原作:架空の冒険"] }), Item(@"同人\う.zip", w => w with { Tags = ["ミカ (架空の学園)", "屋外"], HasAiTags = true }),
            Item(@"同人\え.zip"), Item(@"同人\お.zip"), Item(@"同人\か.zip"),
        ];
        Assert.Equal("架空の冒険 3・架空の学園 1・原作が分からない 1・まだ 1", One(new(SplitBy.Origin), items, new Source(("え", Trait.Origin, "架空の冒険"), ("お", Trait.Origin, ""))));
    }

    /// <summary>絵の大きさから、向きと画質。動画の名前に「1080p」とあれば、読む前でも画質が分かる。</summary>
    [Fact]
    public void Size_GivesShapeAndQuality()
    {
        BundleItem[] items = [Item("a.mp4"), Item("b.mp4"), Item("c.mp4"), Item("d.mp4", w => w with { Facts = [new(NameFields.Resolution, "1080p", "")] }), Item("e.mp4")];
        var source = new Source(("a", Trait.Size, "3840x2160"), ("b", Trait.Size, "1080x1920"), ("c", Trait.Size, "640x640"));
        Assert.Equal("縦長 1・横長 1・正方形 1・まだ 2", One(new(SplitBy.Shape), items, source, "show"));
        Assert.Equal("4K 1・フル HD 2・それより小さい 1・まだ 1", One(new(SplitBy.Quality), items, source, "show"));
    }

    [Theory]
    [InlineData("(C99) [架空の円 (架空の人)] 本 (架空の作品)", "C99")]
    [InlineData("(コミケ 85) [架空] 本", "C85")]
    [InlineData("［架空］ 本 （Ｃ１０３）", "C103")]
    [InlineData("(例大祭 8) [架空] 本", "例大祭")]
    [InlineData("(COMIC1☆15) [架空] 本", "COMIC1")]
    [InlineData("(同人誌) [架空] 本", null)]
    [InlineData("(成年コミック) [架空] 本", null)]
    [InlineData("[架空] 本 (架空の作品)", null)]
    [InlineData("本 C言語 99", null)]
    public void Events_AreReadFromTheName(string name, string? expected) => Assert.Equal(expected, SplitNames.EventOf(name));

    [Theory]
    [InlineData("(C99) [架空] 本 (架空の作品)", "架空の作品")]
    [InlineData("[架空] 本 (東方  風神録) [DL版]", "東方Project")]
    [InlineData("[架空] 本 (2)", null)]
    [InlineData("[架空] 本 (フルカラー版)", null)]
    [InlineData("本 (架空の作品)", null)] // 作者の印がない名前の ( ) は、原作とは限らない
    public void Origins_AreReadFromTheName(string name, string? expected) => Assert.Equal(expected, SplitNames.OriginOf(name));

    [Theory]
    [InlineData("RJ01234567 架空の音声", "DLsite")]
    [InlineData("d_123456", "FANZA")]
    [InlineData("fanbox", "FANBOX")]
    [InlineData("pixivFANBOX", "FANBOX")]
    [InlineData("pixiv_1234", "pixiv")]
    [InlineData("Boothill", null)]
    [InlineData("架空の本", null)]
    public void Shops_AreReadFromNames(string name, string? expected) => Assert.Equal(expected, SplitNames.ShopOf(name));

    /// <summary>先に選ぶ入れ先は、名前が対になった種類か「商業誌」があるときだけ。</summary>
    [Fact]
    public void Destinations_AreSuggestedFromNames()
    {
        static BundleKind Kind(string name) => new(name, name, MediaKind.Manga);
        BundleKind[] kinds = [Kind("同人誌"), Kind("エロ同人誌"), Kind("商業誌"), Kind("画集"), Kind("動画"), Kind("動画 (R18)")];
        string Go(SplitBy by, int from) => string.Join("・", Splits.Suggest(by, kinds[from], kinds).Select(g => $"{g.Key}→{g.Value}"));
        Assert.Equal("R18→エロ同人誌", Go(SplitBy.Age, 0));
        Assert.Equal("General→同人誌", Go(SplitBy.Age, 1));
        Assert.Equal("R18→動画 (R18)", Go(SplitBy.Age, 4));
        Assert.Equal("", Go(SplitBy.Age, 3));
        Assert.Equal("LongX→商業誌".Replace("LongX", SplitParts.Long, StringComparison.Ordinal), Go(SplitBy.Pages, 0));
        Assert.Equal("", Go(SplitBy.Pages, 2));
    }

    /// <summary>24 個の基準は、どれも画面に出す言葉と、分けられる中身を持つ。</summary>
    [Fact]
    public void EveryCriterion_IsDescribed()
    {
        Assert.Equal(Enum.GetValues<SplitBy>().Order(), Splits.All.Select(a => a.By).Order());
        Assert.Equal(24, Splits.All.Select(a => a.Label).Distinct().Count());
        Assert.All(Splits.All, a => Assert.Equal(a.Cost != SplitCost.Known, a.Needs is not null));
        foreach (var kind in Enum.GetValues<MediaKind>())
            Assert.All(Splits.Recommended(kind), by => Assert.True(Splits.Of(by).Fits(kind)));
    }

    /// <summary>名前によくある言葉: 即売会・作者・原作・番号は出さない。</summary>
    [Fact]
    public void CommonWords_LeaveOutPeopleEventsAndNumbers()
    {
        string[] names = [.. Enumerable.Range(1, 4).SelectMany(i => new[] { $"(C10{i}) [架空の人] 題名{i} (架空の物語) [DL版]", $"[仮の工房 (仮の人)] まとめ {i} 総集編 [2026-0{i}-01] [中国翻訳]", $"動画{i}【4K】[RJ0000000{i}]" }), "ひとつだけ [めずらしい]"];
        Assert.Equal(["DL版", "中国翻訳", "総集編"], SplitNames.CommonWords(names, 10));
        Assert.Equal(["DL版"], SplitNames.CommonWords(names, 1));
    }
}
