using System.Text;

namespace MediaShelf.Collecting.Tests;

/// <summary>コミケモード（2026-12-15）。サークル・作者・番号はすべて架空。</summary>
public class ComikeTests
{
    const string Circles = """
        {"genres":["東方Project","VTuber","男性向"],"origins":["艦隊これくしょん","ホロライブ","知らない原作"],"rows":[
          [101,"架空書房","見本の作者","東ア05ab",0,2,"900001",
            [["p","img/2026/01/02/03/04/05/777001_p0",1,null],["dlsite","https://img.example.com/a.jpg",18,"https://www.dlsite.com/maniax/work/=/product_id/RJ00000001.html"],["melon","https://img.example.com/b.jpg",0,"https://www.melonbooks.co.jp/detail/detail.php?product_id=1"],["知らない店","https://img.example.com/c.jpg",0,"https://example.com/"]],
            [["1234567890","sample_user"]],"sample_user",["RG00001","700001",1],0,0,0,0,0,[0,2]],
          [102,"二番目の店","","東ア04a",1,0,0,[],0,0,0,0,0,["https://www.dlsite.com/maniax/circle/profile/=/maker_id/RG00002.html","https://www.dmm.co.jp/dc/doujin/-/list/=/article=maker/id=700002"],0,0,0],
          [103,"短い行"],
          ["番号が文字","だめな行","","東ア01a",0,0,0,[],0,0,0,0,0,0,0,0,0]]}
        """;

    [Fact]
    public void サークルの一覧を読む_形の違う行は飛ばす()
    {
        var list = Comike.ParseCircles(Circles, "east123", 2);

        Assert.Equal([101L, 102L], list.Select(c => c.Id));
        var a = list[0];
        Assert.Equal((2, "east123", "東ア05ab", "架空書房", "見本の作者", "東方Project", true), (a.Day, a.Hall, a.Place, a.Name, a.Author, a.Genre, a.Adult));
        Assert.Equal(("900001", "sample_user", "RG00001", "700001"), (a.Pixiv, a.X, a.Dlsite, a.Fanza));
        Assert.Equal(["艦隊これくしょん", "知らない原作"], a.Originals);
        Assert.Equal(["https://x.com/sample_user/status/1234567890"], a.Menus);
        // 作品は pixiv・DLsite・メロンブックス。知らない店は出さない
        Assert.Equal([Sources.Pixiv, Sources.Dlsite, Comike.Melon], a.Works.Select(w => w.Site));
        Assert.Equal("https://www.pixiv.net/artworks/777001", a.Works[0].Url);
        Assert.Equal("https://i.pximg.net/c/360x360_70/img-master/img/2026/01/02/03/04/05/777001_p0_master1200.jpg", a.Works[0].Thumbnail);
        Assert.Equal([true, true, false], a.Works.Select(w => w.Adult));
        // 店の番号がない行は、店の URL から読む。ない項目は null
        var b = list[1];
        Assert.Equal((null, null, "RG00002", "700002", false), (b.Pixiv, b.X, b.Dlsite, b.Fanza, b.Adult));
        Assert.Throws<FormatException>(() => Comike.ParseCircles("[]", "east123", 1));
    }

    /// <summary>コミケラボの pixiv の絵の書き方は 3 つある。どれも同じ作品として読む。</summary>
    [Theory]
    [InlineData("777001_p0", "777001_p0_master1200.jpg")]
    [InlineData("777001-0123456789abcdef0123456789abcdef_p0", "777001-0123456789abcdef0123456789abcdef_p0_master1200.jpg")]
    [InlineData("777001", "777001_master1200.jpg")]
    public void pixivの作品は_絵の書き方が違っても読む(string name, string thumbnail)
    {
        var work = Assert.Single(Assert.Single(Comike.ParseCircles(Circles.Replace("777001_p0", name), "east123", 2).Take(1)).Works, w => w.Site == Sources.Pixiv);
        Assert.Equal("https://www.pixiv.net/artworks/777001", work.Url);
        Assert.EndsWith("/img/2026/01/02/03/04/05/" + thumbnail, work.Thumbnail);
    }

    [Fact]
    public void お気に入りのPDFから_回とサークルの番号を順に読む()
    {
        var pdf = Encoding.Latin1.GetBytes("""
            %PDF-1.4
            << /Type /Annot /A << /S /URI /URI (https://comicmarket-labo.com/c109/circle/102/) >> >>
            << /A << /URI (https://comicmarket-labo.com/c109/circle/101/) >> >>
            << /A << /URI (https://comicmarket-labo.com/c109/circle/102/) >> >>
            << /A << /URI (https://comicmarket-labo.com/c109/fav/) >> >>
            << /A << /URI (https://example.com/c109/circle/999/) >> >>
            """);
        var (eventId, ids) = Comike.ReadFavoritesPdf(pdf);
        Assert.Equal("C109", eventId);
        Assert.Equal([102L, 101L], ids);
        Assert.Equal((null, 0), (Comike.ReadFavoritesPdf([1, 2, 3]).Event, Comike.ReadFavoritesPdf([1, 2, 3]).Ids.Count));
    }

    [Fact]
    public void PDFの文字から行きたさを読む_次のページへ日を持ち越す()
    {
        var marks = Comike.ReadPriorities(
        [
            "東1・2・3ホール\n1日目（12/29 火）\n2 サークル\n#1\n◎\n東ア05ab\n架空書房\n見本の作者　／　東方Project\n#2\n○\n東ア04a\n二番目の店\n",
            "#10 △\n東A10b\n三番目の店\n",
            "西1・2ホール\n2日目（12/30 水）\n#1\n○\n東ア05ab\n別の店\n",
            "東\r\n\r\n7ホール\r\n\r\n3\r\n日\r\n目\r\n#\r\n1\r\n◎\r\n西\r\nあ68b\r\n五\r\n番\r\n#2\r\n△\r\n西\r\nあ70a\r\nb\r\nlue",
        ]);
        Assert.Equal(ComikePriority.Must, marks[(1, "東ア05ab")]);
        Assert.Equal(ComikePriority.Want, marks[(1, "東ア04a")]);
        Assert.Equal(ComikePriority.Maybe, marks[(1, "東A10b")]);
        Assert.Equal(ComikePriority.Want, marks[(2, "東ア05ab")]);
        // 1 文字ずつ改行されたページ。「a」のあとの名前が「b」で始まるサークル
        Assert.Equal(ComikePriority.Must, marks[(3, "西あ68b")]);
        Assert.Equal(ComikePriority.Maybe, marks[(3, "西あ70a")]);
    }

    [Theory]
    [InlineData("東ア65ab", "東", "ア", 65, "ab")]
    [InlineData("南s14b", "南", "s", 14, "b")]
    [InlineData("西め01a", "西", "め", 1, "a")]
    public void 場所を読む(string text, string area, string block, int number, string side) =>
        Assert.Equal(new(area, block, number, side), ComikePlace.Parse(text));

    [Fact]
    public void 場所の形でない文字は読まない() => Assert.Null(ComikePlace.Parse("企業ブース 1234"));

    [Theory]
    [InlineData("https://webcatalog.circle.ms/Circle/24000001", 24000001L)]
    [InlineData("https://webcatalog.circle.ms/circle/24000001/?t=1", 24000001L)]
    [InlineData("https://webcatalog.circle.ms/circle/list", null)]
    [InlineData("https://example.com/Circle/24000001", null)]
    [InlineData("http://webcatalog.circle.ms/Circle/24000001", null)]
    [InlineData(null, null)]
    public void 公式カタログのサークルのページを見分ける(string? url, long? id) => Assert.Equal(id, Comike.CatalogCircle(url));

    static ComikeCircle Circle(long id, int day, string hall, string place, string name, string author = "", string genre = "") => new(id, day, hall, place, name, author, genre);

    [Fact]
    public void ジャンルのタグは_申し込んだジャンルを先に_原作を3つまで()
    {
        IReadOnlyList<string> Of(string genre, params string[] originals) => Comike.GenreTags(Circle(1, 1, "east7", "東A01a", "店", genre: genre) with { Originals = originals });
        Assert.Equal(["東方"], Of("東方Project", "東方Project"));
        Assert.Equal(["ホロライブ"], Of("VTuber", "ホロライブ"));
        Assert.Equal(["Vtuber"], Of("VTuber"));
        Assert.Equal(["Vtuber", "原神"], Of("VTuber", "原神"));
        Assert.Equal(["ブルーアーカイブ", "アイマス", "Fate"], Of("男性向", "ブルーアーカイブ", "学園アイドルマスター", "アイドルマスター", "Fate・TYPE-MOON", "ウマ娘"));
        Assert.Equal(["オリジナル"], Of("男性向"));
        Assert.Equal(["ゲーム"], Of("ゲーム（その他）"));
        Assert.Empty(Of("評論・情報"));
    }

    [Fact]
    public void お気に入りは_日とホールと場所の順に並び_入れ直してもメモと作者を残す()
    {
        using var db = new TestDb();
        var first = Circle(1, 2, "west12", "西あ10a", "い");
        Assert.Equal(4, db.Store.SaveComikeFavorites("C109",
        [
            (first, ComikePriority.Want), (Circle(2, 1, "south12", "南a01a", "ろ"), ComikePriority.Want),
            (Circle(3, 1, "east123", "東ア10b", "は"), ComikePriority.Must), (Circle(4, 1, "east123", "東ア09a", "に"), ComikePriority.Maybe),
        ]));
        Assert.Equal([4L, 3L, 2L, 1L], db.Store.GetComikeFavorites("C109").Select(f => f.Circle.Id));

        var creator = db.Store.SaveCreator(null, new("架空の作者", null, false, [], []));
        db.Store.SetComikeMemo("C109", 1, "新刊 1 冊");
        db.Store.SetComikeCreator("C109", 1, creator);
        // もう一度入れると、行きたさと中身だけが新しくなる
        Assert.Equal(0, db.Store.SaveComikeFavorites("C109", [(first with { X = "sample_user" }, ComikePriority.Must)]));
        var saved = db.Store.GetComikeFavorites("C109").Single(f => f.Circle.Id == 1);
        Assert.Equal((ComikePriority.Must, "新刊 1 冊", (long?)creator, "sample_user"), (saved.Priority, saved.Memo, saved.CreatorId, saved.Circle.X));

        // 作者を消しても、お気に入りは残る
        db.Store.DeleteCreator(creator);
        Assert.Null(db.Store.GetComikeFavorites("C109").Single(f => f.Circle.Id == 1).CreatorId);
        db.Store.DeleteComikeFavorite("C109", 1);
        Assert.Equal(3, db.Store.GetComikeFavorites("C109").Count);
        Assert.Equal(["C109"], db.Store.GetComikeEvents());
    }

    [Fact]
    public void 作品とお品書きも覚える()
    {
        using var db = new TestDb();
        var circle = Comike.ParseCircles(Circles, "east123", 1)[0];
        db.Store.SaveComikeFavorites("C109", [(circle, ComikePriority.Want)]);
        var saved = db.Store.GetComikeFavorites("C109").Single().Circle;
        Assert.Equal(circle.Works, saved.Works);
        Assert.Equal(circle.Menus, saved.Menus);
        Assert.Equal(circle.Originals, saved.Originals);
    }

    [Fact]
    public void 作者別に登録する_いない作者は足し_前からの作者は今の内容を残す()
    {
        using var db = new TestDb();
        // 前からの作者: pixiv が同じ（名前は違う）・サークル名がかっこの中・X が同じ
        var known = db.Store.SaveCreator(null, new("前からの名前", "前からのメモ", false, ["絵師", "東方"], [CreatorAccounts.Parse("https://www.pixiv.net/users/900001")!], false));
        var booth = db.Store.SaveCreator(null, new("別の作者 (二番目の店)", null, true, [], []));
        var circles = Comike.ParseCircles(Circles, "east123", 2);
        var fresh = Circle(200, 1, "west12", "西い02b", "新しい店", "新しい作者, New Author", "VTuber") with { X = "new_user", Pixiv = "900200", Adult = true };
        db.Store.SaveComikeFavorites("C109", [(circles[0], ComikePriority.Must), (circles[1], ComikePriority.Want), (fresh, ComikePriority.Want)]);

        var result = ComikeCreators.Register(db.Store, "C109", db.Store.GetComikeFavorites("C109"));

        Assert.Equal((1, 2, 3), (result.Added, result.Updated, result.Creators.Count));
        var creators = db.Store.GetCreators().ToDictionary(c => c.Id);
        Assert.Equal(3, creators.Count);
        var a = creators[known];
        Assert.Equal(("前からの名前", false, false), (a.Name, a.Favorite, a.Adult));
        Assert.Equal("前からのメモ\nC109 2日目 東ア05ab 架空書房", a.Memo);
        Assert.Equal(["C109", "C109-2日目", "東方", "絵師", "艦これ"], a.Tags.Order(StringComparer.Ordinal));
        Assert.Equal([Sources.Pixiv, Sources.X, Sources.Dlsite, Sources.Web], a.Accounts.Select(x => x.Source)); // 足りないアカウントを足す
        Assert.True(creators[booth].Favorite); // 前からのお気に入りは外さず、新しくは付けない
        var b = creators.Values.Single(c => c.Id != known && c.Id != booth);
        Assert.Equal(("新しい作者", "C109 1日目 西い02b 新しい店", false, true), (b.Name, b.Memo, b.Favorite, b.Adult));
        Assert.Equal(["C109", "C109-1日目", "Vtuber"], b.Tags.Order(StringComparer.Ordinal));
        // お気に入りのサークルとつながる
        Assert.All(db.Store.GetComikeFavorites("C109"), f => Assert.NotNull(f.CreatorId));

        // もう一度押しても増えない
        var again = ComikeCreators.Register(db.Store, "C109", db.Store.GetComikeFavorites("C109"));
        Assert.Equal((0, 3), (again.Added, again.Updated));
        Assert.Equal(result.Creators.Order(), again.Creators.Order());
        Assert.Equal("前からのメモ\nC109 2日目 東ア05ab 架空書房", db.Store.GetCreators().Single(c => c.Id == known).Memo);
        Assert.Equal(3, db.Store.GetCreators().Count);

        // 作者を 1 人にまとめると、サークルも残すほうにつながる
        db.Store.MergeCreators(b.Id, known);
        Assert.Equal(known, db.Store.GetComikeFavorites("C109").Single(f => f.Circle.Id == 200).CreatorId);
    }

    /// <summary>2026-12-31 ユーザー指摘「作者の登録をしようとするとエラーが出て登録できない」：自己紹介から足した X が別の人に付いていると、そこで止まり、残りの人も登録できなかった。</summary>
    [Fact]
    public void サークルのXが別の人に付いていたら_本人へ移して登録し_残りの人も登録する()
    {
        using var db = new TestDb();
        // 「絵の上手な人」には、自己紹介の「@booth_owner」から、別の人の X が 2 つ目として付いている
        var stranger = db.Store.SaveCreator(null, new("絵の上手な人", "前からのメモ", false, ["絵師"], [CreatorAccounts.Parse("https://x.com/main_artist")!, CreatorAccounts.Parse("https://x.com/booth_owner")!, CreatorAccounts.Parse("https://x.com/other_one")!]));
        var mine = Circle(1, 2, "west12", "西お08b", "絵の上手な店", "絵の上手な人") with { X = "main_artist" };
        var theirs = Circle(2, 3, "east123", "東セ14a", "部屋の本屋", "せまい部屋の人") with { X = "booth_owner", Pixiv = "829" };
        var rest = Circle(3, 3, "east7", "東A01a", "最後の店", "最後の作者") with { X = "last_user" };
        db.Store.SaveComikeFavorites("C109", [(mine, ComikePriority.Want), (theirs, ComikePriority.Must), (rest, ComikePriority.Want)]);
        // 前の版で、別の人のサークルがつながり、回と日のタグとメモが付いた
        db.Store.SetComikeCreator("C109", 1, stranger);
        db.Store.SetComikeCreator("C109", 2, stranger);
        db.Store.AddToCreator(stranger, ComikeCreators.EventTags("C109", mine), ComikeCreators.MemoLine("C109", mine));
        db.Store.AddToCreator(stranger, ComikeCreators.EventTags("C109", theirs), ComikeCreators.MemoLine("C109", theirs));

        var result = ComikeCreators.Register(db.Store, "C109", db.Store.GetComikeFavorites("C109"));

        Assert.Equal((2, 1), (result.Added, result.Updated));
        var creators = db.Store.GetCreators();
        var owner = creators.Single(c => c.Name == "せまい部屋の人");
        Assert.Equal(["829", "booth_owner"], owner.Accounts.Select(a => a.AccountId).Order(StringComparer.Ordinal));
        Assert.Contains("C109-3日目", owner.Tags);
        Assert.Contains(creators, c => c.Name == "最後の作者");
        var before = creators.Single(c => c.Id == stranger);
        Assert.Equal(["main_artist", "other_one"], before.Accounts.Select(a => a.AccountId)); // 本人のものと、だれのものか分からないものは残す
        Assert.Equal(["C109", "C109-2日目", "絵師"], before.Tags.Order(StringComparer.Ordinal)); // 本人の出る 2 日目のタグは残す
        Assert.Equal("前からのメモ\nC109 2日目 西お08b 絵の上手な店", before.Memo);
        Assert.Equal([(stranger, 1L), (owner.Id, 2L)], db.Store.GetComikeFavorites("C109").Take(2).Select(f => (f.CreatorId!.Value, f.Circle.Id)));
        var move = Assert.Single(result.Moved);
        Assert.Equal(("booth_owner", "絵の上手な人", "せまい部屋の人"), (move.Account.AccountId, move.From, move.To));

        // リンクから、また足し直さない。もう一度押しても、何も移さない
        Assert.Empty(db.Store.AddFoundCreatorAccounts(stranger, [CreatorAccounts.Parse("https://x.com/booth_owner")!]));
        Assert.Empty(ComikeCreators.Register(db.Store, "C109", db.Store.GetComikeFavorites("C109")).Moved);
    }

    [Fact]
    public void ほかの作者にも付いているWebのページは_付けずに登録する()
    {
        using var db = new TestDb();
        db.Store.SaveCreator(null, new("先の作者", null, false, [], [CreatorAccounts.Parse("https://shared.example.invalid/")!]));
        db.Store.SaveComikeFavorites("C109", [(Circle(1, 1, "east7", "東A01a", "架空の店", "見本の作者") with { X = "sample_user", Url = "https://shared.example.invalid/" }, ComikePriority.Want)]);
        Assert.Equal(1, ComikeCreators.Register(db.Store, "C109", db.Store.GetComikeFavorites("C109")).Added);
        Assert.Equal([Sources.X], db.Store.GetCreators().Single(c => c.Name == "見本の作者").Accounts.Select(a => a.Source));
    }

    [Fact]
    public void 同じ名前の別の作者がいれば_サークル名を付けて登録する()
    {
        using var db = new TestDb();
        db.Store.SaveCreator(null, new("見本", null, false, [], [CreatorAccounts.Parse("https://x.com/other_user")!]));
        db.Store.SaveComikeFavorites("C109", [(Circle(1, 1, "east7", "東A01a", "架空の店", "見本") with { X = "sample_user" }, ComikePriority.Want)]);
        var added = ComikeCreators.Register(db.Store, "C109", db.Store.GetComikeFavorites("C109"));
        Assert.Equal((1, 0), (added.Added, added.Updated));
        Assert.Contains(db.Store.GetCreators(), c => c.Name == "見本 (架空の店)");
    }

    [Fact]
    public void 登録してある作者のうち_出る人を見つける()
    {
        using var db = new TestDb();
        var x = db.Store.SaveCreator(null, new("X の人", null, false, [], [CreatorAccounts.Parse("https://x.com/Sample_User")!]));
        db.Store.SaveCreator(null, new("出ない人", null, false, [], [CreatorAccounts.Parse("https://x.com/nobody")!]));
        var rg = db.Store.SaveCreator(null, new("DLsite の人", null, false, [], [CreatorAccounts.Parse("https://www.dlsite.com/maniax/circle/profile/=/maker_id/RG00002.html")!]));
        var found = ComikeCreators.Attending(db.Store.GetCreators(), Comike.ParseCircles(Circles, "east123", 3));
        Assert.Equal([(x, 101L), (rg, 102L)], found.Select(f => (f.Creator.Id, f.Circle.Id)));
    }

    [Fact]
    public void 日付は分かっている回だけ出す()
    {
        Assert.Equal("12/29 火", Comike.Event("C109").DateText(1));
        Assert.Equal("12/31 木", Comike.Event("c109").DateText(3));
        Assert.Equal(("2027/8/14〜8/15", 2), (Comike.Event("C110").DateSpan, Comike.Event("C110").DayCount));
        Assert.Null(Comike.Event("C111").DateText(1));
        Assert.Null(Comike.Event("C109").DateText(4));
    }
}
