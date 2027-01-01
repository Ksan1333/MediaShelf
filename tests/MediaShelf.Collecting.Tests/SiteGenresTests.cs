namespace MediaShelf.Collecting.Tests;

/// <summary>サイトのジャンルの一覧の読み方と、覚え方（ページもジャンルも架空）。</summary>
public sealed class SiteGenresTests : IDisposable
{
    readonly string folder = Path.Combine(Path.GetTempPath(), "MediaShelfSiteGenres", Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(folder)) Directory.Delete(folder, recursive: true);
    }

    static string DlsitePage(int extra = 0) => """
        <ul class="menu"><li><a href="https://www.dlsite.com/home/works/genre/=/genre/999">上のメニュー</a></li></ul>
        <h2 class="versatility_linklist_title">架空の見せ場</h2>
        <ul class="versatility_linklist">
          <li class="versatility_linklist_item"> <a href="https://www.dlsite.com/home/works/genre/=/genre/056">海<span class="number">(14,604)</span></a> </li>
          <li class="versatility_linklist_item"> <a href="https://www.dlsite.com/home/works/genre/=/genre/442">雨の音 &amp; 風<span class="number">(4,819)</span></a> </li>
        </ul>
        <h2 class="versatility_linklist_title">架空の場面</h2>
        <ul class="versatility_linklist">
          <li class="versatility_linklist_item"> <a href="https://www.dlsite.com/home/works/genre/=/genre/013">旅(おでかけ)<span class="number">(12)</span></a> </li>
          <li class="versatility_linklist_item"> <a href="https://www.dlsite.com/home/works/genre/=/genre/056">海<span class="number">(14,604)</span></a> </li>
        """ + string.Concat(Enumerable.Range(0, extra).Select(i => $"<li><a href=\"/home/works/genre/=/genre/{600 + i}\">架空{i}<span>({i})</span></a></li>")) + """
        </ul>
        <div class="footer"><a href="https://www.dlsite.com/home/works/genre/=/genre/240">おすすめ <span>(1121)</span></a></div>
        """;

    [Fact]
    public void Dlsite_ReadsNumberNameAndGroup() => Assert.Equal(
        [new("056", "海", "架空の見せ場"), new("442", "雨の音 & 風", "架空の見せ場"), new("013", "旅(おでかけ)", "架空の場面")],
        SiteGenres.Read(Sources.Dlsite, DlsitePage()));

    [Fact]
    public void Booth_ReadsTheKinds_ButNotTheKindsOnItems()
    {
        const string page = """
            <div class="item-card__category"><a class="nav-reverse" href="https://booth.pm/ja/browse/%E6%9E%B6%E7%A9%BA">架空</a></div>
            <div class="container categories"><div class="top-categories-heading">カテゴリごとの検索結果</div><nav>
              <a class="nav-reverse" href="https://booth.pm/ja/browse/%E3%83%9C%E3%82%A4%E3%82%B9?sort=new">ボイス(13,399)</a>
              <a class="nav-reverse" href="https://booth.pm/ja/browse/%E7%B4%A0%E6%9D%90%EF%BC%88%E3%81%9D%E3%81%AE%E4%BB%96%EF%BC%89?sort=new">素材（その他）(168,787)</a>
            </nav></div>
            """;
        Assert.Equal([new("ボイス", "ボイス"), new("素材（その他）", "素材（その他）")], SiteGenres.Read(Sources.Booth, page));
    }

    [Fact]
    public void AList_IsKeptForThirtyDays_PerFloor_AndABrokenPageDoesNotReplaceIt()
    {
        var now = new DateTimeOffset(2027, 1, 1, 9, 0, 0, TimeSpan.FromHours(9));
        var genres = new SiteGenres(folder, () => now);
        Assert.Empty(genres.Load(Sources.Dlsite, "home"));
        Assert.True(genres.IsOld(Sources.Dlsite, "home"));

        var read = SiteGenres.Read(Sources.Dlsite, DlsitePage(extra: 30));
        Assert.True(genres.Save(Sources.Dlsite, "home", read));
        Assert.Equal(read, genres.Load(Sources.Dlsite, "home"));
        Assert.Empty(genres.Load(Sources.Dlsite, "maniax")); // 売り場ごとに違う
        Assert.False(genres.Save(Sources.Dlsite, "home", SiteGenres.Read(Sources.Dlsite, DlsitePage()))); // 少なすぎる：形が変わったか、途中で切れた
        Assert.Equal(33, genres.Load(Sources.Dlsite, "home").Count);

        now = now.AddDays(29);
        Assert.False(genres.IsOld(Sources.Dlsite, "home"));
        now = now.AddDays(2);
        Assert.True(genres.IsOld(Sources.Dlsite, "home"));
        File.WriteAllText(Directory.GetFiles(folder).Single(), "{こわれた");
        Assert.Empty(genres.Load(Sources.Dlsite, "home"));
    }

    [Fact]
    public void OnlyTheTwoShops_HaveAPageToRead()
    {
        Assert.Equal("https://www.dlsite.com/maniax/genre/list", SiteGenres.PageOf(Sources.Dlsite, "maniax")!.Url);
        Assert.Equal((Shops.Booth, "https://booth.pm/ja/items"), SiteGenres.PageOf(Sources.Booth, "") is { } page ? (page.Shop, page.Url) : default);
        Assert.Null(SiteGenres.PageOf(Sources.Pixiv, ""));
        Assert.NotEmpty(SiteGenres.Fixed(SiteQueries.Civitai));
        Assert.DoesNotContain(SiteGenres.Fixed(SiteQueries.Civitai), g => g.Id == "celebrity"); // 実在の人の札は出さない
        Assert.NotEmpty(SiteGenres.FixedKinds(SiteQueries.HuggingFace));
        Assert.Empty(SiteGenres.Fixed(Sources.Dlsite));
    }

    [Fact]
    public void RecentGenres_AreTenAtMost_NewestFirst_WithoutRepeats()
    {
        var old = Enumerable.Range(0, 10).Select(i => new RecentGenre($"{i}", $"架空{i}")).ToList();
        var now = RecentGenre.Add(old, [new("3", "架空3"), new("442", "雨", IsAdult: true)]);
        Assert.Equal(["3", "442", "0", "1", "2", "4", "5", "6", "7", "8"], now.Select(g => g.Id));
        Assert.Equal(now, RecentGenre.Read(RecentGenre.Write(now)));
        Assert.Contains("雨", RecentGenre.Write(now)); // 読める字のまま
        Assert.Null(RecentGenre.Write([]));
        Assert.Empty(RecentGenre.Read(null));
        Assert.Empty(RecentGenre.Read("[{\"Id\":\"1\"}, null]"));
        Assert.Empty(RecentGenre.Read("こわれた"));
    }
}
