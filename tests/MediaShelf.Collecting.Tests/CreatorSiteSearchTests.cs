using Microsoft.Data.Sqlite;

namespace MediaShelf.Collecting.Tests;

/// <summary>作者を足したときに hitomi.la・Rule34Video を名前で探す（2026-11-22 ユーザー希望）。</summary>
public class CreatorSiteSearchTests
{
    static AccountRef A(string url) => CreatorAccounts.Parse(url)!;

    static CreatorSummary Creator(string name, bool adult, params string[] urls) =>
        new(1, name, null, null, false, [], [.. urls.Select(A)], 0, 0, DateTimeOffset.UnixEpoch, Adult: adult);

    [Fact]
    public void R18の作者だけ_まだアカウントのないサイトを_名前とほかのサイトのユーザー名で探す()
    {
        Assert.Empty(CreatorSiteSearch.PagesFor(Creator("Sample Artist", adult: false)));

        var pages = CreatorSiteSearch.PagesFor(Creator("架空の作家", adult: true, "https://x.com/Sample_Artist", "https://rule34video.com/models/sample-artist/"));

        // Rule34Video はもうあるので hitomi.la だけ。名前・X のユーザー名（Rule34Video の名前は比べると同じなので 1 つ）
        Assert.All(pages, p => Assert.Equal(Sources.Hitomi, p.Source));
        Assert.Equal(["架空の作家", "sample_artist"], pages.Select(p => p.Term));
        Assert.Equal("https://hitomi.la/search.html?sample_artist", pages[1].Url);
    }

    [Fact]
    public void Rule34Videoの検索はハイフンでつなぐ() =>
        Assert.Equal("https://rule34video.com/search/sample-artist/", CreatorSiteSearch.SearchUrl(Sources.Rule34Video, "sample artist"));

    [Fact]
    public void 検索結果から名前が同じ作者だけを選び_hitomiは日本語のURLにする()
    {
        string[] links =
        [
            "https://hitomi.la/galleries/1234567.html",
            "https://hitomi.la/artist/sample%20artist-all.html",
            "https://hitomi.la/group/sample%20artist-all.html", // 作家があればサークルは足さない
            "https://hitomi.la/artist/sample%20artist%20two-all.html", // 名前が違う
            "https://hitomi.la/tag/female%3Aelf-all.html",
        ];

        var found = Assert.Single(CreatorSiteSearch.Match(Sources.Hitomi, links, "Sample_Artist"));

        Assert.Equal("artist/sample%20artist", found.AccountId);
        Assert.Equal("https://hitomi.la/artist/sample%20artist-japanese.html", found.Url);
    }

    [Fact]
    public void Rule34Videoはmodelsなどから選ぶ()
    {
        string[] links = ["https://rule34video.com/video/123/x/", "https://rule34video.com/models/sample-artist/", "https://rule34video.com/models/other/", "https://rule34video.com/tags/sample-artist/"];
        var found = Assert.Single(CreatorSiteSearch.Match(Sources.Rule34Video, links, "Sample Artist"));
        Assert.Equal("models/sample-artist", found.AccountId);
    }

    [Fact]
    public void 前に登録したhitomiのURLを日本語の一覧にそろえる()
    {
        using var db = new TestDb();
        var id = db.Store.SaveCreator(null, new("作者A", null, null, false, [], [A("https://hitomi.la/artist/sample%20artist-all.html")], Adult: true));
        // 前の版で登録した形（言語は登録したときのまま）に戻し、そろえた印を消す
        using (var c = new SqliteConnection($"Data Source={Path.Combine(db.Folder, "test.db")}"))
        {
            c.Open();
            using var cmd = c.CreateCommand();
            cmd.CommandText = "UPDATE creator_account SET url='https://hitomi.la/artist/sample%20artist-all.html'; DELETE FROM meta WHERE key='hitomi_url_rule';";
            cmd.ExecuteNonQuery();
        }

        var store = new Store(Path.Combine(db.Folder, "test.db"));

        var account = Assert.Single(store.GetCreators().Single(x => x.Id == id).Accounts);
        Assert.Equal("artist/sample%20artist", account.AccountId);
        Assert.Equal("https://hitomi.la/artist/sample%20artist-japanese.html", account.Url);
    }
}
