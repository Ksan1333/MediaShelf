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
