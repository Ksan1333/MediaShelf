using System.IO;
using MediaShelf.Core.Bundles;
using MediaShelf.Core.Model;

namespace MediaShelf.Tests;

/// <summary>
/// まとまりの分け方（2026-12-25 ユーザー「使う人が誰でもどんな整理の仕方をしていてもこの法則に則ってまとめられる？」「フォルダ分けすらしてない人がいる可能性も」
/// 「人によってグループ分けの方法が違うかもしれない…見つけた規則からユーザーに選ばせる」）。名前はすべて架空。
/// </summary>
public sealed class BundlePlannerTests
{
    private const string Root = @"E:\架空の倉庫";

    private static BundleItem Item(string path, DateTime? date = null, bool shot = false)
    {
        var parts = path.Split('\\');
        var kind = Path.GetExtension(path) switch
        {
            ".mp4" or ".mkv" => MediaKind.Video,
            ".mp3" or ".wav" => MediaKind.Audio,
            ".zip" or ".pdf" => MediaKind.Manga,
            _ => MediaKind.Image,
        };
        return new(0, parts[..^1], Path.GetFileNameWithoutExtension(parts[^1]), kind, WorkUnit.File, date ?? new DateTime(2026, 8, 3), shot);
    }

    private static (BundlePlan Plan, NameRules Rules, BundlePlanner Planner) Plan(IEnumerable<string> paths, BundleChoices? choices = null, string[]? people = null) =>
        Plan(paths.Select(p => Item(p)), choices, people);

    private static (BundlePlan Plan, NameRules Rules, BundlePlanner Planner) Plan(IEnumerable<BundleItem> items, BundleChoices? choices = null, string[]? people = null)
    {
        var all = items.ToList();
        var roots = BundleTree.Build([Root], all);
        var rules = NameRules.Find(roots, (people ?? []).ToHashSet());
        var planner = new BundlePlanner(roots, rules, choices ?? BundleChoices.None);
        var plan = planner.Plan();
        Assert.Equal(all.Count, plan.Bundles.Sum(b => b.Items.Count)); // 1 作品も落とさず、二重にも入れない
        Assert.Equal(plan.Bundles.Count, plan.Bundles.Select(b => b.Key).Distinct().Count());
        return (plan, rules, planner);
    }

    private static BundleChoices Choose(string folder, FolderChoice choice) => BundleChoices.None with { Folders = new Dictionary<string, FolderChoice> { [Path.Combine(Root, folder)] = choice } };

    private static IEnumerable<string> Each(string letters, Func<char, IEnumerable<string>> of) => letters.SelectMany(of);

    private static IEnumerable<string> Numbers(int from, int to, Func<int, string> of) => Enumerable.Range(from, to - from + 1).Select(of);

    /// <summary>整理の仕方が違う 11 通り。どれも、決まりを教えずに狙った数のまとまりになる。</summary>
    public static TheoryData<string, int, string[]> Layouts() => new()
    {
        { "作者 → 作品", 8, [.. Each("ABCDEFGH", a => Numbers(1, 4, i => $@"漫画\作者{a}\作品{a}{i}.zip"))] },
        { "ジャンル → 作者 → 作品", 20, [.. new[] { "冒険", "恋愛", "料理", "歴史", "推理" }.SelectMany(g => Each("ABCD", a => Numbers(1, 3, i => $@"コミック\{g}\{g}の作者{a}\題{a}{i}.zip")))] },
        { "1 か所に全部", 7, [.. Numbers(1, 12, i => $@"ダウンロード\架空の番組 {i:00}.mp4"), .. Numbers(1, 7, i => $@"ダウンロード\見本の漫画 第{i}巻.zip"), .. "あいうえお".Select(c => $@"ダウンロード\ばらばら{c}.pdf")] },
        { "写真 年 → できごと", 15, [.. Numbers(2023, 2025, y => y.ToString()).SelectMany(y => Numbers(1, 5, m => $@"写真\{y}\{y}-0{m}-03 旅行{m}")).SelectMany(f => Numbers(1, 20, i => $@"{f}\IMG_{i}.jpg"))] },
        { "写真 年だけ", 8, [.. Numbers(2018, 2025, y => $@"写真\{y}").SelectMany(f => Numbers(1, 40, i => $@"{f}\IMG_{i}.jpg"))] },
        { "アニメ シリーズ → 期 → 話", 6, [.. new[] { "星の駅", "海の塔", "森の市", "空の井戸", "雪の橋", "砂の舟" }.SelectMany(s => Numbers(1, 2, k => $@"アニメ\{s}\Season {k}\{s} S0{k}E").SelectMany(f => Numbers(1, 4, i => $"{f}{i:00}.mkv")))] },
        { "音楽 歌手 → アルバム → 曲", 6, [.. new[] { "Aoba", "Birch", "Cedar", "Dune", "Elm", "Fern" }.SelectMany(a => new[] { "First", "Second" }.SelectMany(b => Numbers(1, 8, i => $@"Music\{a}\{a} {b}\{i:00} song.mp3")))] },
        { "英語・サイト別", 5, [.. new[] { "mika", "noel", "oto", "pim", "quill" }.SelectMany(a => new[] { "patreon", "fanbox" }.SelectMany(s => Numbers(1, 10, i => $@"art\{a}\{s}\{a}_{i}.png")))] },
        { "年 → 月 → 写真", 24, [.. Numbers(2024, 2025, y => y.ToString()).SelectMany(y => Numbers(1, 12, m => $@"{y}\{m:00}")).SelectMany(f => Numbers(1, 9, i => $@"{f}\P{i}.jpg"))] },
        { "種類で分けて直下", 6, [.. "アイウエオ".Select(c => $@"動画\短編{c}.mp4"), .. Numbers(1, 5, i => $@"音声\朗読 {i}.mp3")] },
        { "番組の入れ物に直接", 2, [.. "アイウエオ".Select(c => $@"録りだめ\番組{c}.mp4"), .. "カキクケコ".Select(c => $@"朗読会\朗読{c}.mp3")] },
    };

    [Theory]
    [MemberData(nameof(Layouts))]
    public void AnyLayout_BecomesBundles_WithoutBeingTold(string name, int bundles, string[] paths)
    {
        var plan = Plan(paths).Plan;
        Assert.True(bundles == plan.Bundles.Count, $"{name}: {plan.Bundles.Count} {string.Join(" / ", plan.Bundles.Take(12).Select(b => b.Title))}");
    }

    /// <summary>名前の付け方 → 見つける規則の形と、先に選んでおく意味。</summary>
    public static TheoryData<string, string[], string[]> Names()
    {
        string[] people = ["mika", "noel", "oto", "ren", "sora", "yuki"];
        string[] Two(Func<string, string> name) => [.. people.Select(name)];
        return new()
        {
            { "artist_○○", Two(p => "artist_" + p), ["artist_○○=Person"] },
            { "Artist - ○○", Two(p => "Artist - " + p), ["Artist - ○○=Person"] },
            { "全角", Two(p => "作者：" + p), ["作者:○○=Person"] },
            { "作者^", Two(p => "作者^" + p), ["作者^○○=Person"] },
            { "[artist] ○○", Two(p => "[artist] " + p), ["[artist] ○○=Person"] },
            { "by ○○", Two(p => "by " + p), ["by ○○=Person"] },
            { "○○さん", Two(p => p + "さん"), ["○○さん=Person"] },
            { "@○○", Two(p => "@" + p), ["@○○=None"] },
            { "[○○] 題名", [.. people.SelectMany(p => new[] { $"[{p}] 題名ア", $"[{p}] 題名イ" })], ["[○○] 題名=None"] },
            { "○○ - 題名", [.. people.SelectMany(p => new[] { $"{p} - 題名ア", $"{p} - 題名イ" })], ["○○ - 題名=None"] },
            { "題名 (○○)", Two(p => $"題名の{p} ({p})"), ["題名 (○○)=None"] },
            { "混在", [.. Two(p => "artist=" + p), "genre=sf", "genre=comedy", "genre=horror", "genre=drama"], ["artist=○○=Person", "genre=○○=Tag"] },
            { "知っている言葉は 2 つから", ["artist_mika", "artist_noel", "推し_oto", "推し_ren"], ["artist_○○=Person"] },
            { "自分の言葉", Two(p => "推し_" + p), ["推し_○○=None"] },
            { "二重の印", ["@ジャンル^sf", "@ジャンル^comedy", "@ジャンル^horror"], ["@ジャンル^○○=Tag"] },
            { "印なし", people, [] },
            { "カメラ", [.. Numbers(1, 9, i => $"dsc_{i:0000}")], [] },
            { "日付のできごと", [.. Numbers(1, 8, i => $"2026-0{i}-03 旅行{i}")], [] },
            { "番号の棚", ["1_anime", "2_manga", "3_game", "4_voice", "5_photo"], [] },
            { "ハイフンの入る題名", ["black-cat", "sea-side", "re-start", "x-day", "non-stop"], [] },
        };
    }

    [Theory]
    [MemberData(nameof(Names))]
    public void NamingHabits_AreFound_AndOnlyKnownWordsAreGuessed(string name, string[] folders, string[] expected)
    {
        var rules = Plan(folders.Select(f => $@"{f}\中身.zip")).Rules;
        Assert.True(expected.Order().SequenceEqual(rules.Rules.Select(r => $"{r.Label}={r.Guess}").Order()), $"{name}: {string.Join(" / ", rules.Rules.Select(r => $"{r.Label}={r.Guess}"))}");
    }

    [Fact]
    public void KnownAuthors_MakeTheMarkAPerson()
    {
        string[] folders = ["[mika] 題名ア", "[noel] 題名イ", "[oto] 題名ウ", "[ren] 題名エ"];
        var (plan, rules, planner) = Plan(folders.Select(f => $@"{f}\1.zip"), people: ["mika", "noel"]);
        var rule = Assert.Single(rules.Rules);
        Assert.Equal((NameMeaning.Person, 4, 4), (rule.Guess, rule.Folders.Count, rule.Works));
        Assert.Equal(["mika", "noel", "oto", "ren"], rule.Folders.Select(f => planner.MeaningOf(f).Reading!.Value));
        Assert.Equal(4, plan.Bundles.Count);
        Assert.Equal(["例の会", "例の絵師"], NameRules.PeopleOf("(架空市) [例の会 (例の絵師)] 題名.zip"));
        Assert.Empty(NameRules.PeopleOf("[2024] 題名"));
    }

    /// <summary>意味を選び直すと、題名・人・分け方が変わる。分類にしたフォルダーはカードにせず、中を並べる。</summary>
    [Fact]
    public void ChosenMeaning_ChangesTitlesPeopleAndGrouping()
    {
        string[] paths = [.. new[] { "mika", "noel", "oto" }.SelectMany(p => new[] { $@"推し_{p}\本 一.zip", $@"推し_{p}\絵の話.zip", $@"推し_{p}\空…？\動画.mp4" })];
        Assert.Equal(["推し_mika", "推し_noel", "推し_oto"], Plan(paths).Plan.Bundles.Select(b => b.Title));

        Assert.All(As(NameMeaning.Person), b => Assert.Equal((b.Title, NameMeaning.Person), (b.Person, b.Meaning)));
        Assert.Equal(["mika", "noel", "oto"], As(NameMeaning.Person).Select(b => b.Title));
        var tagged = As(NameMeaning.Tag);
        Assert.DoesNotContain(tagged, b => b.Title.StartsWith("推し", StringComparison.Ordinal));
        Assert.Equal(["空…？（推し_mika）", "空…？（推し_noel）", "空…？（推し_oto）"], tagged.Select(b => b.Title).Where(t => t[0] == '空')); // 題名の記号は変えず、同じ題名にはフォルダーの名前を添える

        IReadOnlyList<Bundle> As(NameMeaning meaning) => Plan(paths, BundleChoices.None with { Meanings = new Dictionary<string, NameMeaning> { ["推し_"] = meaning } }).Plan.Bundles;
    }

    /// <summary>「漫画」の中に印のない名前が並ぶ所は、場所ごとに聞く。</summary>
    [Fact]
    public void PlainFolders_AreAskedByPlace()
    {
        string[] paths = [.. new[] { "mika", "noel", "oto", "ren", "sora" }.SelectMany(p => Numbers(1, 3, i => $@"漫画\{p}\題{i}.zip"))];
        var place = Assert.Single(Plan(paths).Planner.PlainPlaces(new HashSet<string> { "mika", "noel" }));
        Assert.Equal(("漫画", NameMeaning.Person, 5, 15), (place.Folder.Name, place.Guess, place.Folders.Count, place.Works));

        var chosen = Plan(paths, BundleChoices.None with { Meanings = new Dictionary<string, NameMeaning> { [BundleChoices.PlaceKey(place.Folder)] = NameMeaning.Person } }).Plan;
        Assert.Equal(["mika", "noel", "oto", "ren", "sora"], chosen.Bundles.Select(b => b.Person));
    }

    /// <summary>
    /// 作者の並びに混ざった「@@商業」は、記号ごとに別に聞く（2026-12-25 ユーザー「こういう時に選択できない」）。
    /// 1 つずつ選んだ意味は、付け方や所の意味より勝つ。
    /// </summary>
    [Fact]
    public void MarkedFolderAmongPeople_IsAskedApart_AndEachFolderCanDiffer()
    {
        string[] paths = [.. new[] { "mika", "noel", "oto", "ren", "sora", "商業", "@@商業", "作者^aki", "作者^ume" }.SelectMany(p => Numbers(1, 3, i => $@"漫画\{p}\題{p}{i}.zip"))];
        var (_, rules, planner) = Plan(paths);
        Assert.Equal(["作者^aki", "作者^ume"], Assert.Single(rules.Rules).Folders.Select(f => f.Name));
        var places = planner.PlainPlaces(new HashSet<string> { "mika", "noel" });
        Assert.Equal([("", NameMeaning.Person, 6), ("@@", NameMeaning.Tag, 1)], places.Select(p => (p.Symbol, p.Guess, p.Folders.Count)));

        BundlePlan With(params (string Key, NameMeaning Meaning)[] chosen) => Plan(paths, BundleChoices.None with { Meanings = chosen.ToDictionary(x => x.Key, x => x.Meaning) }).Plan;
        string[] People(BundlePlan plan) => [.. plan.Bundles.Select(b => b.Person ?? "-").Distinct().Order(StringComparer.Ordinal)];
        // 印のない「商業」は、並びを人にしても分類のまま
        Assert.Equal(["-", "aki", "mika", "noel", "oto", "ren", "sora", "ume"], People(With((places[0].Key, NameMeaning.Person))));
        Assert.Contains("@@商業", People(With((places[1].Key, NameMeaning.Person))));
        var own = With((places[0].Key, NameMeaning.Person), (BundleChoices.FolderKey(Path.Combine(Root, "漫画", "oto")), NameMeaning.Tag), (BundleChoices.FolderKey(Path.Combine(Root, "漫画", "作者^aki")), NameMeaning.Work));
        Assert.Equal(["-", "mika", "noel", "ren", "sora", "ume"], People(own));
        Assert.Contains(own.Bundles, x => x.Title == "aki" && x.Meaning == NameMeaning.Work);
    }

    private static readonly BundleKind[] Shelves =
    [
        new("book", "漫画", MediaKind.Manga, true), new("dojin", "架空の同人誌", MediaKind.Manga), new("fan", "ファンサイト", null), new("picture", "画像", MediaKind.Image, true), new("show", "番組", MediaKind.Video),
    ];

    private static string Counts(KindSorter sorter, IReadOnlyList<BundleFolder> roots) =>
        string.Join("・", roots.SelectMany(r => r.AllItems()).CountBy(i => sorter.Find(sorter.KindOf(i))!.Name).OrderBy(c => c.Key, StringComparer.Ordinal).Select(c => $"{c.Key} {c.Value}"));

    /// <summary>種類は 1 作品ごと。近いフォルダーの決まりが勝ち、入れられない中身は外の決まりか中身に従う。</summary>
    [Fact]
    public void Kinds_FollowTheNearestFolder_AndTheContents()
    {
        string[] paths =
        [
            @"本棚\作者A\本1.zip", @"本棚\作者A\絵1.png", @"本棚\作者A\動く絵.mp4", @"本棚\作者A\fantia\絵2.png", @"本棚\作者A\fantia\動く絵2.mp4", @"本棚\作者B\fan\絵3.png", @"本棚\@@商業\本2.zip",
            @"番組\あ.mp4", @"番組\い.zip", @"未整理\う.mp4", @"未整理\え.zip", @"未整理\ファンタジー\お.zip",
        ];
        (string, string)[] places = [("本棚", "dojin"), ("番組", "show")];
        var tree = BundleTree.Build([Root], [.. paths.Select(p => Item(p))]);
        KindSorter New(params (string Key, string Kind)[] choices) =>
            new(tree, Shelves, [.. places.Select(p => new KindPlace(Path.Combine(Root, p.Item1), p.Item2)), new(Path.Combine(Root, "商業誌"), "book")], choices.ToDictionary(c => c.Key, c => c.Kind));
        string At(string folder) => Path.Combine(Root, folder);

        var plain = New();
        // 「商業」は、商業誌のフォルダーを対象にしている「漫画」へ。「ファンタジー」は言葉とみなさない
        Assert.Equal("ファンサイト 3・動画 2・架空の同人誌 2・漫画 4・番組 1", Counts(plain, tree));
        Assert.Equal(["未整理:Contents:", "本棚:Media:架空の同人誌", "番組:Media:番組", "ファンサイト:Word:ファンサイト", "商業誌:Word:漫画"],
            plain.Spots().Select(s => $"{s.Word ?? s.Folders[0].Name}:{s.Reason}:{s.Kind?.Name}"));
        Assert.Equal([2, 1], plain.Spots().Where(s => s.Word is not null).Select(s => s.Folders.Count));
        Assert.Equal("漫画・架空の同人誌・ファンサイト", string.Join("・", plain.Spots()[^1].Kinds.Select(k => k.Name))); // 入れられない種類は選ばせない

        // 選ぶ: 言葉ごと・フォルダーごと・1 つだけ・中身で決める
        Assert.Equal("ファンサイト 1・動画 3・架空の同人誌 3・漫画 4・番組 1", Counts(New((KindSorter.FolderKey(At(@"本棚\作者A\fantia")), "dojin")), tree));
        Assert.Equal("ファンサイト 3・動画 2・架空の同人誌 1・漫画 5・番組 1", Counts(New((KindSorter.FolderKey(At(@"本棚\作者B")), "book"), (KindSorter.FolderKey(At(@"本棚\作者A")), "book"), (KindSorter.WordKey("商業誌"), "dojin")), tree));
        Assert.Equal("ファンサイト 3・動画 3・漫画 5・画像 1", Counts(New((KindSorter.FolderKey(At("本棚")), KindSorter.ByContents), (KindSorter.FolderKey(At("番組")), KindSorter.ByContents)), tree));
    }

    /// <summary>写真ばかりのフォルダーが「番組」の対象にもなっているだけなら、「番組」とは出さない。メディアのフォルダーの中だけを入れても、外の決まりが効く。</summary>
    [Fact]
    public void Kinds_IgnoreMediaThatHoldsAlmostNothing_AndLookAboveTheRoot()
    {
        var tree = BundleTree.Build([Root], [.. Numbers(1, 20, i => $@"写真\{i}.jpg").Append(@"写真\動く写真.mp4").Append(@"絵\{x}.png").Select(p => Item(p))]);
        var sorter = new KindSorter(tree, Shelves, [new(Path.Combine(Root, "写真"), "show"), new(@"E:\", "dojin"), new(Path.Combine(Root, "写真", "外す"), "show", true)], new Dictionary<string, string>());
        Assert.Equal((null, KindReason.Contents), sorter.Of(tree[0].Folders["写真"]));
        Assert.Equal("架空の同人誌 21・番組 1", Counts(sorter, tree)); // 絵は、上の E: 全体の決まり
        Assert.Equal("架空の同人誌", sorter.Of(tree[0].Folders["絵"]).Kind!.Name);
    }

    /// <summary>メディアを決めていなくても、名前の言葉から種類を足す。使わない種類は並べない。</summary>
    [Fact]
    public void Kinds_AreSuggestedFromWords_WithoutAnyMedia()
    {
        string[] paths = [@"同人誌\あ.zip", @"商業\い.zip", @"作者A\fanbox\う.png", @"絵\え.png", "お.mp3"];
        var tree = BundleTree.Build([Root], [.. paths.Select(p => Item(p))]);
        var sorter = new KindSorter(tree, [], [], new Dictionary<string, string>());
        Assert.Equal("ファンサイト 1・同人誌 1・商業誌 1・画像 1・音声 1", Counts(sorter, tree));
        Assert.Equal(["ファンサイト", "同人誌", "商業誌", "画像", "音声"], sorter.Kinds.Select(k => k.Name).Order(StringComparer.Ordinal));
        Assert.Equal(6, sorter.Spots().Count); // すぐ下の 4 つと、じかの作品がある入れたフォルダー自身と、「fanbox」
    }

    /// <summary>形だけでは決められない所は「迷いました」にして聞き、選んだとおりに分ける。</summary>
    [Fact]
    public void UnsureFolder_IsAsked_AndFollowsTheChoice()
    {
        string[] paths = [.. "アイウエオ".Select(c => $@"録りだめ\番組{c}.mp4"), .. Numbers(1, 5, i => $@"続きもの\星の駅 {i}.mp4")];
        var plan = Plan(paths).Plan;
        Assert.Equal(["続きもの", "録りだめ"], plan.Bundles.Select(b => b.Title).Order());
        var unsure = Assert.Single(plan.Questions, q => q.IsUnsure);
        Assert.Equal(("録りだめ", FolderDepth.One), (unsure.Folder.Name, unsure.Depth));

        var each = Plan(paths, Choose("録りだめ", new(FolderDepth.Children, LooseMode.Each))).Plan;
        Assert.Equal(6, each.Bundles.Count);
        Assert.DoesNotContain(each.Questions, q => q.IsUnsure);
        Assert.Contains(each.Questions, q => q.Folder.Name == "録りだめ" && q is { IsChosen: true, Loose: LooseMode.Each, Bundles: 5 });
    }

    /// <summary>年のフォルダーが並ぶ所は 1 回だけ聞き、「年ごと」「その中のできごとごと」を選べる。</summary>
    [Fact]
    public void YearFolders_AreAskedOnce()
    {
        string[] paths = [.. Numbers(2024, 2026, y => y.ToString()).SelectMany(y => Numbers(1, 4, m => $@"写真\{y}\{y}-0{m}-03 旅行{m}\IMG_1.jpg"))];
        var plan = Plan(paths).Plan;
        Assert.Equal(12, plan.Bundles.Count);
        Assert.All(plan.Bundles, b => Assert.Equal(b.Title[..4], b.Period));
        var question = Assert.Single(plan.Questions);
        Assert.Equal(("写真", FolderDepth.Grandchildren), (question.Folder.Name, question.Depth));
        Assert.Equal([FolderDepth.One, FolderDepth.Children, FolderDepth.Grandchildren], question.Depths);

        Assert.Equal(["2024", "2025", "2026"], Plan(paths, Choose("写真", new(FolderDepth.Children))).Plan.Bundles.Select(b => b.Title));
        Assert.Equal(["写真"], Plan(paths, Choose("写真", new(FolderDepth.One))).Plan.Bundles.Select(b => b.Title));
    }

    /// <summary>フォルダーに分けていない: 続き番号・作者・投稿の番号でまとめ、残りは種類と月。</summary>
    [Fact]
    public void NoFoldersAtAll_IsGroupedByNamesAndDates()
    {
        var items = new List<BundleItem>();
        items.AddRange(Numbers(1, 12, i => $"星の駅 {i:00}.mp4").Select(p => Item(p)));
        items.AddRange(new[] { "[例の会 (例の絵師)] 朝の話.zip", "[例の会 (例の絵師)] 夜の話.zip" }.Select(p => Item(p)));
        items.AddRange(Numbers(0, 4, i => $"12345678_p{i}.png").Select(p => Item(p)));
        items.AddRange(Numbers(1, 40, i => $"IMG_{i:0000}.jpg").Select(p => Item(p, new DateTime(2026, 7, 9), shot: true)));
        items.AddRange(Numbers(1, 400, i => $"photo{i}.jpg").Select((p, i) => Item(p, new DateTime(2026, 6, 1 + i % 2), shot: true)));
        items.Add(Item("ひとつだけ.mp4"));
        var bundles = Plan(items).Plan.Bundles;
        Assert.Equal(["12345678 5 Post", "2026年6月の画像 400 Month", "2026年7月の画像 40 Month", "ひとつだけ 1 Single", "例の会 (例の絵師) 2 Person", "星の駅 12 Series"],
            bundles.Select(b => $"{b.Title} {b.Items.Count} {b.Origin}").Order(StringComparer.Ordinal));
        Assert.Equal("例の会 (例の絵師)", bundles.Single(b => b.Origin == BundleOrigin.Person).Person);

        string[] modes = [.. new[] { LooseMode.Each, LooseMode.Kinds, LooseMode.Months }.Select(m => $"{m} {Plan(items, new BundleChoices(new Dictionary<string, NameMeaning>(), new Dictionary<string, FolderChoice> { [Root] = new(null, m) })).Plan.Bundles.Count}")];
        Assert.Equal(["Each 460", "Kinds 3", "Months 3"], modes);
    }

    private static BundleChoices Shaped(Func<BundleShape, BundleShape>? change = null) =>
        BundleChoices.None with { Shape = (change ?? (s => s))(new() { Most = 20, Least = 3 }) };

    private static IEnumerable<BundleItem> Photos(string folder, params (int Year, int Month, int Day, int Count)[] days) =>
        days.SelectMany((d, k) => Numbers(1, d.Count, i => $@"{folder}\IMG_{k}{i:000}.jpg").Select(p => Item(p, new DateTime(d.Year, d.Month, d.Day), shot: true)));

    private static string Sizes(BundlePlan plan) => string.Join(" / ", plan.Bundles.Select(b => $"{b.Title} {b.Items.Count}"));

    /// <summary>
    /// 多すぎるカードは年に、多い年だけ月に分け、少なすぎるものは 1 枚にまとめる（2026-12-25 ユーザー「4つとも全部いれよう」）。
    /// </summary>
    [Fact]
    public void LargeCard_IsSplitByDate_AndSmallPartsAreGathered()
    {
        BundleItem[] items = [.. Photos(@"旅のカメラ", (2025, 1, 5, 12), (2025, 2, 5, 9), (2025, 2, 6, 15), (2025, 3, 1, 2), (2024, 5, 5, 8), (2023, 1, 1, 1)), .. Photos("猫", (2025, 1, 1, 20))];
        var plan = Plan(items, Shaped()).Plan;
        Assert.Equal("2025年2月（旅のカメラ） 24 / 2025年1月（旅のカメラ） 12 / 2024年（旅のカメラ） 8 / 2023〜2025年のほか（旅のカメラ） 3 / 猫 20",
            string.Join(" / ", plan.Bundles.OrderBy(b => b.Whole is null).Select(b => $"{b.Title} {b.Items.Count}")));
        var large = Assert.Single(plan.Large);
        Assert.Equal((47, (BundleSpan?)null, 4), (large.Whole.Items.Count, large.Span, large.Cards));
        Assert.All(plan.Bundles.Where(b => b.Title != "猫"), b => Assert.Equal(large.Whole.Key, b.Whole));

        // 選び直す・そろえない・「1 つにまとめる」を選んだフォルダー
        Assert.Equal("2025年（旅のカメラ） 38 / 2024年（旅のカメラ） 8 / 2023年（旅のカメラ） 1", Sizes(Only(s => s with { Spans = Span(BundleSpan.Years) })));
        Assert.Equal("2025年2月（旅のカメラ） 24 / 2025年1月（旅のカメラ） 12 / 2024年5月（旅のカメラ） 8 / 2023〜2025年のほか（旅のカメラ） 3", Sizes(Only(s => s with { Spans = Span(BundleSpan.Months) })));
        Assert.Equal("旅のカメラ 47", Sizes(Only(s => s with { Spans = Span(BundleSpan.Whole) })));
        Assert.Equal("旅のカメラ 47", Sizes(Only(s => s with { EvensSizes = false })));
        var kept = Plan(items, Shaped() with { Folders = Choose("旅のカメラ", new(FolderDepth.One)).Folders }).Plan;
        Assert.Contains(kept.Bundles, b => b.Title == "旅のカメラ" && b.Items.Count == 47);
        Assert.Equal(1, Assert.Single(kept.Large).Cards);

        BundlePlan Only(Func<BundleShape, BundleShape> change) => Plan(items.Take(47), Shaped(change)).Plan;
        Dictionary<string, BundleSpan> Span(BundleSpan span) => new() { [large.Whole.Key] = span };
    }

    /// <summary>本や音声は、ファイルの日付に意味がないことが多いので、選んだときだけ日付で分ける。同じ日のものばかりなら分けられない。</summary>
    [Fact]
    public void LargeCard_OfBooksOrOfOneDay_StaysWhole()
    {
        var books = Numbers(1, 30, i => $@"架空の文庫\題{(char)('あ' + i)}.zip").Select((p, i) => Item(p, new DateTime(2020 + i % 3, 1, 1))).ToList();
        var plan = Plan(books, Shaped() with { Folders = Choose("架空の文庫", new(FolderDepth.One)).Folders }).Plan;
        Assert.Equal(("架空の文庫 30", 1), (Sizes(plan), Assert.Single(plan.Large).Cards));
        var years = Plan(books, Shaped(s => s with { Spans = new Dictionary<string, BundleSpan> { [plan.Large[0].Whole.Key] = BundleSpan.Years } }) with { Folders = Choose("架空の文庫", new(FolderDepth.One)).Folders }).Plan;
        Assert.Equal("2022年（架空の文庫） 10 / 2021年（架空の文庫） 10 / 2020年（架空の文庫） 10", Sizes(years));

        Assert.Equal("同じ日 40", Sizes(Plan(Photos("同じ日", (2025, 1, 1, 40)), Shaped()).Plan));
    }

    /// <summary>フォルダーに分けていないものも、少ない月は年に、それでも少なければ 1 枚にまとめる。2 件までなら、作品の名前で出す。</summary>
    [Fact]
    public void SmallMonths_AreGathered()
    {
        var items = Photos("ダウンロード", (2025, 4, 1, 5), (2025, 3, 1, 1), (2025, 2, 1, 2), (2024, 9, 1, 2), (2024, 8, 1, 2), (2022, 1, 1, 1), (2021, 1, 1, 2)).ToList();
        Assert.Equal("2025年4月の画像 5 / 2025年のほかの画像 3 / 2024年の画像 4 / 2021〜2022年の画像 3", Sizes(Plan(items, Shaped()).Plan));
        Assert.Equal(7, Plan(items, Shaped(s => s with { EvensSizes = false })).Plan.Bundles.Count);
        Assert.Equal("2025年4月の画像 5 / 2025年のほかの画像 3 / 2024年の画像 4 / IMG_5001 1", Sizes(Plan(items.Take(13), Shaped()).Plan));
    }

    /// <summary>別々のフォルダーにある同じ人は 1 枚にまとめる。違う人なら、1 人ずつ分けられる。</summary>
    [Fact]
    public void SamePerson_InTwoFolders_BecomesOneCard()
    {
        string[] paths = [.. new[] { "架空", "仮名", "見本" }.SelectMany(p => new[] { $@"漫画\作者^{p}\本.zip", $@"漫画\作者^{p}\本 二.zip" }), @"絵\作者^架空\1.png", @"絵\作者^例\1.png", @"絵\作者^例え\1.png"];
        var plan = Plan(paths).Plan;
        Assert.Equal(["例 1", "例え 1", "仮名 2", "架空 3", "見本 2"], plan.Bundles.Select(b => $"{b.Title} {b.Items.Count}").Order(StringComparer.Ordinal).OrderBy(t => t[^1] != '1').ThenBy(t => t, StringComparer.Ordinal));
        var one = plan.Bundles.Single(b => b.Title == "架空");
        Assert.Equal((2, "架空", NameMeaning.Person), (one.Places.Count, one.Person, one.Meaning));
        Assert.Equal(("架空", 3, true), (plan.Shared.Single().Name, plan.Shared[0].Items, plan.Shared[0].IsJoined));
        Assert.All(plan.Questions.Where(q => q.Folder.Name is "漫画" or "絵"), q => Assert.Equal(3, q.Bundles)); // 両方のフォルダーで数える

        var apart = Plan(paths, BundleChoices.None with { Shape = new() { Apart = [plan.Shared[0].Key] } }).Plan;
        Assert.Equal(["架空（漫画） 2", "架空（絵） 1"], apart.Bundles.Where(b => b.Person == "架空").Select(b => $"{b.Title} {b.Items.Count}").OrderByDescending(t => t[^1]));
        Assert.False(Assert.Single(apart.Shared).IsJoined);
        Assert.Equal(6, Plan(paths, BundleChoices.None with { Shape = new() { JoinsPeople = false } }).Plan.Bundles.Count);
    }

    /// <summary>同じ題名のカードには、違いの分かるフォルダーの名前を添える。1 か所にしかなければ添えない。</summary>
    [Fact]
    public void SameTitles_ShowWhereTheyAre()
    {
        BundleItem[] items = [.. Photos(@"スマホ\画像", (2025, 4, 1, 5)), .. Photos(@"カメラ\画像", (2025, 4, 1, 5)), .. Photos(@"ダウンロード", (2025, 3, 1, 4)),
            .. new[] { @"動画\夏祭り\1.mp4", @"動画\海\1.mp4", @"動画\山\1.mp4", @"写真集\夏祭り\1.zip", @"写真集\川\1.zip", @"写真集\森\1.zip" }.Select(p => Item(p))];
        Assert.Equal(["2025年3月の画像（ダウンロード）", "2025年4月の画像（カメラ › 画像）", "2025年4月の画像（スマホ › 画像）", "夏祭り（写真集）", "夏祭り（動画）", "山", "川", "森", "海"],
            Plan(items, Shaped()).Plan.Bundles.Select(b => b.Title).Order(StringComparer.Ordinal));
        Assert.Equal("2025年4月の画像 5", Sizes(Plan(items.Take(5), Shaped()).Plan));

        // 入れたフォルダーの名前まで同じなら、場所を全部出す
        var twins = BundleTree.Build([@"D:\控え帳", @"E:\控え帳"], [.. new[] { 0, 1 }.SelectMany(s => Photos("", (2025, 4, 1, 5)).Select(i => i with { Source = s, Folder = [] }))]);
        Assert.Equal([@"2025年4月の画像（D:\控え帳）", @"2025年4月の画像（E:\控え帳）"], new BundlePlanner(twins, NameRules.Find(twins, new HashSet<string>()), Shaped()).Plan().Bundles.Select(b => b.Title));
    }

    /// <summary>1 か月が多すぎれば日ごと。少ない日と少ない月の残りは、同じ年なら 1 枚にまとめる。</summary>
    [Fact]
    public void CrowdedMonth_IsSplitByDay()
    {
        var items = Photos("ダウンロード", (2025, 3, 1, 15), (2025, 3, 2, 10), (2025, 3, 3, 1), (2025, 3, 4, 1), (2025, 5, 1, 2), (2025, 6, 1, 2)).ToList(); // 残りは、月が 4 枚と日が 2 枚
        Assert.Equal("2025年3月2日の画像 10 / 2025年3月1日の画像 15 / 2025年のほかの画像 6", Sizes(Plan(items, Shaped()).Plan));
    }

    /// <summary>出さないフォルダー: 縮小版や隠しフォルダーには先に印を付け、「tmp」「控え」は候補に挙げるだけ。外すと、中の作品も数えない。</summary>
    [Fact]
    public void SkippedFolders_AreSuggested_AndLeftOut()
    {
        var items = new[] { @"写真\.thumbnails\1.jpg", @"写真\.thumbnails\2.jpg", @"写真\海.jpg", @"@tmp\新しい.zip", @"書類の控え\紙.jpg", @"控え\紙.jpg" }.Select(p => Item(p)).ToList();
        var roots = BundleTree.Build([Root], items);
        Assert.Equal([(".thumbnails", true, 2), ("@tmp", false, 1), ("控え", false, 1)],
            SkipSuggestions.Find(roots).OrderByDescending(s => s.IsSure).ThenBy(s => s.Folder.Name, StringComparer.Ordinal).Select(s => (s.Folder.Name, s.IsSure, s.Folder.Total)));

        var left = BundleTree.Build([Root], items, new HashSet<string>(StringComparer.OrdinalIgnoreCase) { Path.Combine(Root, "写真", ".thumbnails") });
        Assert.Equal((4, 1), (left[0].Total, left[0].Folders["写真"].Total));
        Assert.Empty(left[0].Folders["写真"].Folders);
    }
}
