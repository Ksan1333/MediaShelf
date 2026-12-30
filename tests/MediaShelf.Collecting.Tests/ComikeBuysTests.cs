namespace MediaShelf.Collecting.Tests;

/// <summary>即売会で買うものの読み方（Go の web/js/comike-data.js と同じ決まり。変えるときは tools/go-mock/check.mjs も直す）。</summary>
public class ComikeBuysTests
{
    [Theory]
    [InlineData("新刊セット 1500", "新刊セット", 1500, 1)]
    [InlineData("新刊セット　１，５００円", "新刊セット", 1500, 1)]
    [InlineData("既刊 ¥500×2", "既刊", 500, 2)]
    [InlineData("既刊 500 x 3冊", "既刊", 500, 3)]
    [InlineData("ポストカード 50円", "ポストカード", 50, 1)]
    [InlineData("新刊1000", "新刊", 1000, 1)]
    [InlineData("既刊3冊 1500", "既刊3冊", 1500, 1)]
    [InlineData("vol.2 500円", "vol.2", 500, 1)]
    [InlineData("800", "", 800, 1)]
    [InlineData("新刊 C109", "新刊 C109", null, 1)]
    [InlineData("既刊 vol 3", "既刊 vol 3", null, 1)]
    [InlineData("既刊 2冊", "既刊 2冊", null, 1)]
    [InlineData("新刊", "新刊", null, 1)]
    [InlineData("番号 123456789", "番号 123456789", null, 1)]
    public void ANumberAtTheEndOfALine_IsThePrice(string line, string name, int? price, int count) =>
        Assert.Equal([new ComikeBuy(name, price, count)], ComikeBuys.Parse(line));

    [Fact]
    public void ATickAtTheHead_MeansBought()
    {
        const string text = "✓ 新刊セット 1500\r\n既刊 500×2\n✔無料配布\n✓";
        Assert.Equal([new("新刊セット", 1500, 1) { Bought = true }, new("既刊", 500, 2), new("無料配布", null, 1) { Bought = true }], ComikeBuys.Parse(text));
        Assert.Equal((2500, 1500), (ComikeBuys.Total(text), ComikeBuys.Spent(text)));
        Assert.Equal("✓ 新刊セット 1500\n✓ 既刊 500×2\n✔無料配布", ComikeBuys.WithBought(text, 1, true));
        Assert.Equal("新刊セット 1500\n既刊 500×2\n✔無料配布", ComikeBuys.WithBought(text, 0, false));
        Assert.Equal("✓ 新刊セット 1500\n✓ 既刊 500×2\n✓ 無料配布", ComikeBuys.WithBought(text, null, true));
    }

    [Fact]
    public void ACrossAtTheHead_MeansSoldOut_AndIsNotCounted()
    {
        const string text = "✕ 新刊セット 1500\n既刊 500×2\n✓ しおり 300";
        Assert.Equal([new("新刊セット", 1500, 1) { SoldOut = true }, new("既刊", 500, 2), new("しおり", 300, 1) { Bought = true }], ComikeBuys.Parse(text));
        Assert.Equal((1300, 300), (ComikeBuys.Total(text), ComikeBuys.Spent(text)));
        Assert.Equal("新刊セット 1500\n既刊 500×2\n✓ しおり 300", ComikeBuys.WithSoldOut(text, 0, false));
        Assert.Equal("✕ 新刊セット 1500\n既刊 500×2\n✕ しおり 300", ComikeBuys.WithSoldOut(text, 2, true));
        Assert.Equal("✓ 新刊セット 1500\n既刊 500×2\n✓ しおり 300", ComikeBuys.WithBought(text, 0, true));
        Assert.Equal("✕ 新刊セット 1500\n✕ 既刊 500×2\n✓ しおり 300", ComikeBuys.WithSoldOut(text, null, true)); // 残りは完売
        Assert.Equal("✕ 新刊セット 1500\n✓ 既刊 500×2\n✓ しおり 300", ComikeBuys.WithBought(text, null, true));
    }

    [Fact]
    public void APostMarkAtTheHead_MeansBuyingByMailLater_AndIsNotPartOfTheVenueMoney()
    {
        const string text = "〒 新刊セット 1500\n✓〒 既刊 500×2\n✕ 色紙 3000\n✓ しおり 300";
        Assert.Equal([new("新刊セット", 1500, 1) { Mail = true }, new("既刊", 500, 2) { Mail = true, Ordered = true }, new("色紙", 3000, 1) { SoldOut = true }, new("しおり", 300, 1) { Bought = true }], ComikeBuys.Parse(text));
        Assert.Equal((300, 300, 2500, 1), (ComikeBuys.Total(text), ComikeBuys.Spent(text), ComikeBuys.MailTotal(text), ComikeBuys.MailLeft(text)));
        Assert.Equal("✓〒 新刊セット 1500\n✓〒 既刊 500×2\n✕ 色紙 3000\n✓ しおり 300", ComikeBuys.WithBought(text, 0, true)); // 注文した
        Assert.Equal("〒 新刊セット 1500\n〒 既刊 500×2\n✕ 色紙 3000\n✓ しおり 300", ComikeBuys.WithBought(text, 1, false));
        Assert.Equal("✕ 新刊セット 1500\n✓〒 既刊 500×2\n✕ 色紙 3000\n✓ しおり 300", ComikeBuys.WithMail(text, 0, false)); // 買えなかったことは残る
        Assert.Equal("〒 新刊セット 1500\n✓〒 既刊 500×2\n〒 色紙 3000\n✓ しおり 300", ComikeBuys.WithMail(text, null, true));
        Assert.Equal(text, ComikeBuys.WithBought(text, null, true)); // 「全部買えた」「残りは完売」は、通販のものを変えない
        Assert.Equal(text, ComikeBuys.WithSoldOut(text, null, true));
        Assert.Equal("〒 新刊", ComikeBuys.WithMail(null, null, true));
    }

    /// <summary>「✓✕」は、会場では買えなかったが、あとで手に入ったもの。会場のお金には数えず、外すと元の「完売」「通販」に戻る。</summary>
    [Fact]
    public void ATickAndACrossAtTheHead_MeansObtainedLater()
    {
        const string text = "✓✕ 新刊セット 1500\n✓✕〒 既刊 500×2\n✕ 色紙 3000\n〒 缶バッジ 400\n✓ しおり 300";
        Assert.Equal([new("新刊セット", 1500, 1) { Got = true }, new("既刊", 500, 2) { Mail = true, Ordered = true, Got = true }, new("色紙", 3000, 1) { SoldOut = true }, new("缶バッジ", 400, 1) { Mail = true }, new("しおり", 300, 1) { Bought = true }], ComikeBuys.Parse(text));
        Assert.Equal((300, 300, 1400, 1), (ComikeBuys.Total(text), ComikeBuys.Spent(text), ComikeBuys.MailTotal(text), ComikeBuys.MailLeft(text)));
        Assert.Equal("✓✕ 色紙 3000\n✓✕〒 缶バッジ 400", ComikeBuys.WithGot(ComikeBuys.WithGot("✕ 色紙 3000\n✓〒 缶バッジ 400", 0, true), 1, true));
        Assert.Equal("✕ 色紙 3000\n〒 缶バッジ 400", ComikeBuys.WithGot(ComikeBuys.WithGot("✓✕ 色紙 3000\n✓✕〒 缶バッジ 400", 0, false), 1, false));
        Assert.Equal("✕ 色紙 3000", ComikeBuys.WithBought("✓✕ 色紙 3000", 0, false)); // 左のチェックを外しても、買えなかったことは残る
        Assert.Equal("✕ 色紙 3000", ComikeBuys.WithSoldOut("✓✕ 色紙 3000", 0, true));
        Assert.Equal("✓✕ 新刊セット 1500\n✓✕〒 既刊 500×2", ComikeBuys.WithMail(ComikeBuys.WithSoldOut(ComikeBuys.WithBought("✓✕ 新刊セット 1500\n✓✕〒 既刊 500×2", null, true), null, true), null, true)); // 「全部」のボタンでは変わらない
    }

    /// <summary>行に貼った URL は委託先で、名前と値段の読み取りをじゃましない。</summary>
    [Theory]
    [InlineData("新刊セット 1500 https://example.com/item/200", "新刊セット", 1500, 1, "https://example.com/item/200")]
    [InlineData("✕ 既刊 500×2　https://example.com/a?id=300", "既刊", 500, 2, "https://example.com/a?id=300")]
    [InlineData("https://example.com/item/200 新刊 1,000円", "新刊", 1000, 1, "https://example.com/item/200")]
    [InlineData("〒 https://example.com/item/200", "example.com", null, 1, "https://example.com/item/200")]
    [InlineData("新刊 1000", "新刊", 1000, 1, null)]
    public void AUrlInTheLine_IsWhereItIsSold(string line, string name, int? price, int count, string? url)
    {
        var item = Assert.Single(ComikeBuys.Parse(line));
        Assert.Equal((name, price, count, url), (item.Name, item.Price, item.Count, item.Url));
        Assert.EndsWith(ComikeBuys.Untick(line), ComikeBuys.WithGot(line, 0, true)); // 印を付けても、文は残る
    }

    [Fact]
    public void Store_CountsWhatIsStillToBeOrderedByMail_PerEvent()
    {
        using var db = new TestDb();
        ComikeCircle Circle(long id) => new(id, 1, "west12", $"西あ1{id}a", $"架空サークル{id}", "架空の作者", "創作");
        db.Store.SaveComikeFavorites("C109", [(Circle(1), ComikePriority.Want), (Circle(2), ComikePriority.Want)]);
        db.Store.SaveComikeFavorites("C110", [(Circle(3), ComikePriority.Want)]);
        db.Store.SetComikeBuys("C109", 1, "〒 新刊 1000\n✓〒 既刊 500");
        db.Store.SetComikeBuys("C109", 2, "〒 色紙");
        db.Store.SetComikeBuys("C110", 3, "✓〒 新刊");
        Assert.Equal([new("C109", 2)], db.Store.CountComikeMail());
    }

    [Fact]
    public void DuringAnEvent_TheDayToShowIsTodayOrTheNextOne()
    {
        var e = new ComikeEvent("架空", [new(2027, 8, 13), new(2027, 8, 14), new(2027, 8, 16)]);
        int? On(int day) => e.DayFor(new(2027, 8, day));
        Assert.Equal([null, 1, 2, 3, 3, null], new[] { On(12), On(13), On(14), On(15), On(16), On(17) });
        Assert.Equal([false, true, false], new[] { 0, 1, 2 }.Select(d => e.IsPast(d, new(2027, 8, 14))));
        Assert.False(e.IsPast(1, new(2027, 8, 17))); // 終わったあとは、どの日も同じ
        Assert.Null(new ComikeEvent("架空", []).DayFor(new(2027, 8, 13)));
    }

    [Fact]
    public void Total_AddsWhatHasAPrice_AndSkipsEmptyLines()
    {
        Assert.Equal(1500 + 1000, ComikeBuys.Total("新刊セット 1500\r\n\r\n既刊 500×2\n無料配布"));
        Assert.Equal(3, ComikeBuys.Parse("新刊セット 1500\r\n\r\n既刊 500×2\n無料配布").Count);
        Assert.Equal(0, ComikeBuys.Total(null));
        Assert.Empty(ComikeBuys.Parse("  \n"));
    }

    /// <summary>買うものと「回った」は、行きたさを変えても残り、列のない前の版（4.7.0）のデータもそのまま開ける。</summary>
    [Fact]
    public void Store_KeepsBuysAndVisited_AndOpensAnOlderDatabase()
    {
        using var db = new TestDb();
        var circle = new ComikeCircle(1, 1, "west12", "西あ10a", "架空サークル", "架空の作者", "創作");
        db.Store.SaveComikeFavorites("C109", [(circle, ComikePriority.Want)]);
        db.Store.SetComikeMemo("C109", 1, "架空のメモ");
        var path = Path.Combine(db.Folder, "test.db");
        using (var c = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={path}"))
        {
            c.Open();
            using var drop = c.CreateCommand();
            drop.CommandText = "ALTER TABLE comike_circle DROP COLUMN buys; ALTER TABLE comike_circle DROP COLUMN visited_at";
            drop.ExecuteNonQuery();
        }
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        var store = new Store(path, db.Clock);
        ComikeFavorite Saved() => Assert.Single(store.GetComikeFavorites("C109"));
        Assert.Equal(("架空のメモ", null, null), (Saved().Memo, Saved().Buys, Saved().VisitedAt));

        store.SetComikeBuys("C109", 1, "新刊 1000");
        store.SetComikeVisited("C109", 1, true);
        var at = Saved().VisitedAt;
        Assert.NotNull(at);
        store.SetComikeVisited("C109", 1, true); // 2 回押されても、回った日時は初めのまま
        store.SaveComikeFavorites("C109", [(circle, ComikePriority.Must)]);
        Assert.Equal((ComikePriority.Must, "新刊 1000", at), (Saved().Priority, Saved().Buys, Saved().VisitedAt));

        store.SetComikeBuys("C109", 1, " ");
        store.SetComikeVisited("C109", 1, false);
        Assert.Equal((null, null), (Saved().Buys, Saved().VisitedAt));
    }
}
