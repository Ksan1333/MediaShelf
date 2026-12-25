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
        var rule = Assert.Single(Plan(folders.Select(f => $@"{f}\1.zip"), people: ["mika", "noel"]).Rules.Rules);
        Assert.Equal((NameMeaning.Person, 4, 4), (rule.Guess, rule.Folders, rule.Works));
        Assert.Equal(["mika", "noel", "oto", "ren"], rule.Values);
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
        Assert.DoesNotContain(tagged, b => b.Title.Contains("推し", StringComparison.Ordinal));
        Assert.Equal(3, tagged.Count(b => b.Title == "空…？")); // 題名の記号は変えない

        IReadOnlyList<Bundle> As(NameMeaning meaning) => Plan(paths, BundleChoices.None with { Meanings = new Dictionary<string, NameMeaning> { ["推し_"] = meaning } }).Plan.Bundles;
    }

    /// <summary>「漫画」の中に印のない名前が並ぶ所は、場所ごとに聞く。</summary>
    [Fact]
    public void PlainFolders_AreAskedByPlace()
    {
        string[] paths = [.. new[] { "mika", "noel", "oto", "ren", "sora" }.SelectMany(p => Numbers(1, 3, i => $@"漫画\{p}\題{i}.zip"))];
        var place = Assert.Single(Plan(paths).Planner.PlainPlaces(new HashSet<string> { "mika", "noel" }));
        Assert.Equal(("漫画", NameMeaning.Person, 5, 15), (place.Folder.Name, place.Guess, place.Folders, place.Works));

        var chosen = Plan(paths, BundleChoices.None with { Meanings = new Dictionary<string, NameMeaning> { [BundleChoices.PlaceKey(place.Folder)] = NameMeaning.Person } }).Plan;
        Assert.Equal(["mika", "noel", "oto", "ren", "sora"], chosen.Bundles.Select(b => b.Person));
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

    /// <summary>フォルダーに分けていない: 続き番号・作者・投稿の番号でまとめ、残りは種類と月。多すぎる月は日ごと。</summary>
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
        Assert.Equal(["12345678 5 Post", "2026年6月1日の画像 200 Month", "2026年6月2日の画像 200 Month", "2026年7月の画像 40 Month", "ひとつだけ 1 Single", "例の会 (例の絵師) 2 Person", "星の駅 12 Series"],
            bundles.Select(b => $"{b.Title} {b.Items.Count} {b.Origin}").Order(StringComparer.Ordinal));
        Assert.Equal("例の会 (例の絵師)", bundles.Single(b => b.Origin == BundleOrigin.Person).Person);

        string[] modes = [.. new[] { LooseMode.Each, LooseMode.Kinds, LooseMode.Months }.Select(m => $"{m} {Plan(items, new BundleChoices(new Dictionary<string, NameMeaning>(), new Dictionary<string, FolderChoice> { [Root] = new(null, m) })).Plan.Bundles.Count}")];
        Assert.Equal(["Each 460", "Kinds 3", "Months 4"], modes);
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
