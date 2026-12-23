using MediaShelf.Collecting;
using Xunit;

namespace MediaShelf.Collecting.Tests;

/// <summary>作者の店を自動で探して登録する（2026-12-23 ユーザー希望）。同じ名前の別の人の店は登録しない。名前はすべて架空。</summary>
public sealed class ShopFinderTests
{
    private readonly List<ShopPage> _asked = [];

    private static string BoothRow(string shop, string name) =>
        $"<li class=\"item-card \" data-product-id=\"1\" data-product-name=\"架空の栞\"><a href=\"https://{shop}.booth.pm/\"><div><img alt=\"{name}\"></div></a></li>";

    private static string MelonRow(int item, int circle, string name, string author) =>
        $"<a href=\"/detail/detail.php?product_id={item}\" title=\"架空の本\"></a><a href=\"/circle/index.php?circle_id={circle}\">{name}</a><a href=\"/s?text_type=author&name=x\">{author}</a>";

    /// <summary>URL の一部 → ページ。どれにも当たらなければ、品のないページ。</summary>
    private ShopFinder Finder(params (string Part, string? Html)[] pages) => new((page, _) =>
    {
        lock (_asked)
            _asked.Add(page);
        return Task.FromResult(pages.FirstOrDefault(p => page.Url.Contains(p.Part, StringComparison.Ordinal)) is { Part: not null } hit ? hit.Html : "<html></html>");
    });

    private static ShopSeeker Who(string[] names, params string[] urls) => new(names, [.. urls.Select(u => CreatorAccounts.Parse(u)!)]);

    private static async Task<(ShopVerdict, string)> Ask(ShopFinder finder, ShopSeeker who, string shop)
    {
        var answer = await finder.FindAsync(who, shop, adult: false, CancellationToken.None);
        return (answer.Verdict, string.Join(" ", answer.Circles.Select(c => c.Url)));
    }

    [Fact]
    public void Names_ComeFromTheNameTheCirclesAndTheAliases()
    {
        Assert.Equal(["架空の人", "架空の工房", "架空堂"], ShopSeeker.NamesOf("架空の人（架空の工房）", ["架空の 工房"], ["架空堂"]));
        Assert.Equal(["架空の人"], ShopSeeker.NamesOf("架空の人＠お仕事募集中", [], []));
        Assert.True(ShopFinder.IsCommon("架空") && ShopFinder.IsCommon("みほん") && ShopFinder.IsCommon("abcd"));
        Assert.False(ShopFinder.IsCommon("架空堂") || ShopFinder.IsCommon("みほんや") || ShopFinder.IsCommon("abcde"));
    }

    /// <summary>BOOTH は、店のページにある pixiv・X へのリンクで本人かを確かめる。</summary>
    [Fact]
    public async Task Booth_IsMatchedByTheOwnersLinks()
    {
        const string pixiv = "<a href=\"https://www.pixiv.net/users/77\">", share = "<a href=\"https://twitter.com/intent/tweet?x\"><a href=\"https://x.com/booth_pm\">";
        var finder = Finder(("/search/", BoothRow("kakuu", "架空の人のお店")), ("kakuu.booth.pm", pixiv + share));
        Assert.Equal((ShopVerdict.Found, "https://kakuu.booth.pm/"), await Ask(finder, Who(["架空の人"], "https://www.pixiv.net/users/77"), Shops.Booth));
        Assert.Equal((ShopVerdict.Nothing, ""), await Ask(finder, Who(["架空の人"], "https://www.pixiv.net/users/88"), Shops.Booth));

        // 名前が同じでも、持ち主の pixiv が違えば別の人
        finder = Finder(("/search/", BoothRow("kakuu", "架空の人")), ("kakuu.booth.pm", pixiv));
        Assert.Equal((ShopVerdict.Nothing, ""), await Ask(finder, Who(["架空の人"], "https://www.pixiv.net/users/88"), Shops.Booth));
        Assert.Equal((ShopVerdict.Found, "https://kakuu.booth.pm/"), await Ask(finder, Who(["架空の人"]), Shops.Booth));

        // 店の名前（URL）が X の名前と同じ
        finder = Finder(("/search/", BoothRow("kakuu-ya", "ぜんぜん違う名前")));
        Assert.Equal((ShopVerdict.Found, "https://kakuu-ya.booth.pm/"), await Ask(finder, Who(["架空"], "https://x.com/kakuu_ya"), Shops.Booth));

        // 短い名前だけが同じ・同じ名前の店が 2 つ
        Assert.Equal((ShopVerdict.Unsure, ""), await Ask(Finder(("/search/", BoothRow("a", "架空"))), Who(["架空"]), Shops.Booth));
        Assert.Equal((ShopVerdict.Unsure, ""), await Ask(Finder(("/search/", BoothRow("a", "架空の人") + BoothRow("b", "架空の人"))), Who(["架空の人"]), Shops.Booth));
    }

    [Fact]
    public async Task Circles_AreMatchedOnlyWhenThereIsNoDoubt()
    {
        const string circle12 = "https://www.melonbooks.co.jp/circle/index.php?circle_id=12";
        // サークル名が同じものが 1 つ
        Assert.Equal((ShopVerdict.Found, circle12), await Ask(Finder(("search.php", MelonRow(1, 12, "架空の工房", ""))), Who(["架空の工房"]), Shops.Melonbooks));
        // 2 つあり、どちらか分からない。サークル名と作家名の両方が合うものがあれば、それ
        var two = MelonRow(1, 12, "架空の工房", "架空の人") + MelonRow(2, 13, "架空の工房", "別の架空の人");
        Assert.Equal((ShopVerdict.Unsure, ""), await Ask(Finder(("search.php", two)), Who(["架空の工房"]), Shops.Melonbooks));
        Assert.Equal((ShopVerdict.Found, circle12), await Ask(Finder(("search.php", two)), Who(["架空の人", "架空の工房"]), Shops.Melonbooks));
        // 作家名だけが同じ: サークルの品のほとんどがその人のものなら、その人のサークル。合同誌のサークルや出版社なら、登録しない
        var search = MelonRow(1, 12, "架空堂", "架空の人");
        Assert.Equal((ShopVerdict.Found, circle12), await Ask(Finder(("search.php", search), ("circle_id=12", search + MelonRow(2, 12, "架空堂", "架空の人"))), Who(["架空の人"]), Shops.Melonbooks));
        Assert.Equal((ShopVerdict.Unsure, ""), await Ask(Finder(("search.php", search), ("circle_id=12", search + MelonRow(2, 12, "架空堂", "別の架空の人"))), Who(["架空の人"]), Shops.Melonbooks));
        // 短い名前 1 つだけなら、店に聞かない
        _asked.Clear();
        Assert.Equal((ShopVerdict.Unsure, ""), await Ask(Finder(), Who(["架空"]), Shops.Melonbooks));
        Assert.Empty(_asked);
        Assert.Equal((ShopVerdict.Unread, ""), await Ask(Finder(("search.php", null)), Who(["架空の人"]), Shops.Melonbooks));
    }

    /// <summary>新しい作者から 1 回だけ探し、名前を直した・R-18 も見るようにしたら探し直す。前に外した店は足さない。</summary>
    [Fact]
    public async Task Fill_RegistersOnce_AndRemembersWhatWasSearched()
    {
        using var db = new TestDb();
        var id = db.Store.SaveCreator(null, new("架空の人", null, null, false, [], []));
        var finder = Finder(("search.php", MelonRow(1, 12, "架空の人", "")), ("booth.pm", null));
        var told = new List<string>();
        Task<ShopFill> Fill(bool adult = false)
        {
            _asked.Clear();
            return finder.FillAsync(db.Store, adult, _ => false, (c, added) => { lock (told) told.Add(c.Name + " " + added.Single().Url); }, CancellationToken.None);
        }

        var first = await Fill();
        Assert.Equal((1, 2, 0, 1), (first.Added, first.Nothing, first.Unsure, first.Unread));
        Assert.Equal(["架空の人 https://www.melonbooks.co.jp/circle/index.php?circle_id=12"], told);
        Assert.Contains(db.Store.GetCreators().Single().Accounts, a => Shops.Find(a.Url) == (Shops.Melonbooks, "12"));

        Assert.Equal(0, (await Fill()).Searched);
        Assert.Equal([Shops.Booth], _asked.Select(p => p.Shop)); // 読めなかった店だけ、もう一度

        db.Store.SaveCreator(id, new("架空の人", null, null, false, [], [], Circles: ["架空の工房"])); // メロンブックスは外した
        Assert.Equal(0, (await Fill()).Added);
        Assert.Contains(_asked, p => p.Shop == Shops.Dlsite && p.Url.Contains(Uri.EscapeDataString("架空の工房"), StringComparison.Ordinal));
        Assert.Empty(db.Store.GetCreators().Single().Accounts);

        Assert.Equal(3, (await Fill(adult: true)).Searched);
        Assert.Equal(0, (await Fill()).Searched); // R-18 も含めて探してあるので、オフに戻しても探し直さない
    }

    /// <summary>サークル名と別名義（2026-12-23 ユーザー希望「作者名とサークル名と別名義があれば登録できるようにしよう」）。</summary>
    [Fact]
    public void CirclesAndAliases_AreKept_AndMerged()
    {
        using var db = new TestDb();
        var a = db.Store.SaveCreator(null, new("架空の人", null, null, false, [], [], Circles: Store.SplitNames("架空の工房、架空 の工房, Kakuu Works"), Aliases: ["架空の人", "架空堂"]));
        CreatorSummary Read(long id) => db.Store.GetCreators().Single(c => c.Id == id);
        Assert.Equal(["架空の工房", "Kakuu Works"], Read(a).Circles);
        Assert.Equal(["架空堂"], Read(a).Aliases);
        Assert.Equal("サークル：架空の工房、Kakuu Works　別名義：架空堂", Read(a).OtherNamesText);
        db.Store.SaveCreator(a, new("架空の人", null, "メモ", false, [], [])); // 名前の一覧を渡さなければ、変えない
        Assert.Equal(2, Read(a).Circles.Count);

        var b = db.Store.SaveCreator(null, new("もう一人の架空", null, null, false, [], [], Circles: ["架空の工房", "見本亭"]));
        db.Store.MergeCreators(b, a);
        Assert.Equal(["架空の工房", "Kakuu Works", "見本亭"], Read(a).Circles);
        Assert.Equal(["架空堂", "もう一人の架空"], Read(a).Aliases);
        db.Store.AddCreatorCircles(a, ["架空堂", "見本亭", "新しい架空"]);
        Assert.Equal(["架空の工房", "Kakuu Works", "見本亭", "新しい架空"], Read(a).Circles);
        db.Store.SaveCreator(a, new("架空の人", null, null, false, [], [], Circles: [], Aliases: []));
        Assert.Equal("", Read(a).OtherNamesText);
    }
}
