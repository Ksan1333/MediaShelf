namespace MediaShelf.Collecting.Tests;

/// <summary>買うもの・メモを、PC とスマホの両方で書いたときの合わせ方（2026-12-27）。</summary>
public class ComikeTextMergeTests
{
    [Theory]
    // ほかの画面で書いていなければ、書いたとおり
    [InlineData("新刊 500", "新刊 500", "既刊 300", "既刊 300")]
    [InlineData("新刊 500", "新刊 500", "", "")]
    [InlineData(null, "", "新刊 500", "新刊 500")]
    // 自分は変えていなければ、今の文のまま
    [InlineData("新刊 500\n既刊 300", "新刊 500", "新刊 500", "新刊 500\n既刊 300")]
    // 片方で「買えた」、もう片方で行を足した
    [InlineData("新刊 500\n既刊 300", "新刊 500", "✓ 新刊 500", "✓ 新刊 500\n既刊 300")]
    [InlineData("✓ 新刊 500", "新刊 500", "新刊 500\n既刊 300", "✓ 新刊 500\n既刊 300")]
    // 別々の品物に「買えた」
    [InlineData("✓ 新刊 500\n既刊 300", "新刊 500\n既刊 300", "新刊 500\n✓ 既刊 300", "✓ 新刊 500\n✓ 既刊 300")]
    // 自分で外した「買えた」は外れる
    [InlineData("✓ 新刊 500\n既刊 300", "✓ 新刊 500", "新刊 500", "新刊 500\n既刊 300")]
    // 自分で消した行は消え、ほかの画面で足した行は残る
    [InlineData("新刊 500\n既刊 300\nしおり 50円", "新刊 500\n既刊 300", "新刊 500", "新刊 500\nしおり 50円")]
    // ほかの画面で消した行は、戻さない
    [InlineData("既刊 300", "新刊 500\n既刊 300", "新刊 500\n既刊 300\nしおり 50円", "既刊 300\nしおり 50円")]
    // 同じ行を両方で書き換えたら、両方残す
    [InlineData("新刊 600", "新刊 500", "新刊 700", "新刊 700\n新刊 600")]
    // 消そうとした行に「買えた」が付いていたら、消さない
    [InlineData("✓ 新刊 500\n既刊 300", "新刊 500\n既刊 300", "既刊 300", "✓ 新刊 500\n既刊 300")]
    // 「完売」も「買えた」と同じに合わせる
    [InlineData("✕ 新刊 500\n既刊 300", "新刊 500\n既刊 300", "新刊 500\n✓ 既刊 300", "✕ 新刊 500\n✓ 既刊 300")]
    [InlineData("✓ 新刊 500\n既刊 300", "✓ 新刊 500", "✕ 新刊 500", "✕ 新刊 500\n既刊 300")]
    [InlineData("✕ 新刊 500\n既刊 300", "新刊 500\n既刊 300", "既刊 300", "✕ 新刊 500\n既刊 300")]
    // 「通販」と、その「注文した」も
    [InlineData("✕ 新刊 500\n既刊 300", "✕ 新刊 500", "〒 新刊 500", "〒 新刊 500\n既刊 300")]
    [InlineData("✓〒 新刊 500\n既刊 300", "〒 新刊 500\n既刊 300", "〒 新刊 500\n✓ 既刊 300", "✓〒 新刊 500\n✓ 既刊 300")]
    // 「入手できた」も
    [InlineData("✕ 新刊 500\n既刊 300", "✕ 新刊 500\n既刊 300", "✓✕ 新刊 500\n既刊 300", "✓✕ 新刊 500\n既刊 300")]
    [InlineData("✓✕ 新刊 500\n〒 既刊 300", "✕ 新刊 500\n〒 既刊 300", "✕ 新刊 500\n✓✕〒 既刊 300", "✓✕ 新刊 500\n✓✕〒 既刊 300")]
    // 同じ名前の行が 2 つ
    [InlineData("新刊 500\n✓ 新刊 500", "新刊 500\n新刊 500", "新刊 500\n新刊 500\n既刊 300", "新刊 500\n✓ 新刊 500\n既刊 300")]
    // 改行の違い（PC の欄は \r\n）では、変わったことにしない
    [InlineData("新刊 500\n既刊 300", "新刊 500\r\n既刊 300", "✓ 新刊 500\r\n既刊 300", "✓ 新刊 500\n既刊 300")]
    public void OnlyWhatYouChanged_IsApplied(string? saved, string seen, string mine, string expected) =>
        Assert.Equal(expected, ComikeTextMerge.Of(saved, seen, mine));

    [Fact]
    public void Store_MergesWithTheTextInTheDatabase()
    {
        using var db = new TestDb();
        db.Store.SaveComikeFavorites("C109", [(new ComikeCircle(1, 1, "west12", "西あ10a", "架空サークル", "架空の作者", "創作"), ComikePriority.Want)]);
        ComikeFavorite Saved() => Assert.Single(db.Store.GetComikeFavorites("C109"));
        db.Store.SetComikeBuys("C109", 1, "新刊 500\n既刊 300");
        Assert.Equal("✓ 新刊 500\n既刊 300", db.Store.EditComikeBuys("C109", 1, "新刊 500", "✓ 新刊 500"));
        Assert.Equal("✓ 新刊 500\n既刊 300", Saved().Buys);
        db.Store.SetComikeMemo("C109", 1, "架空のメモ");
        Assert.Equal("入口で待つ\n架空のメモ", db.Store.EditComikeMemo("C109", 1, null, "入口で待つ")); // メモのないときに書き始めた
        Assert.Equal("", db.Store.EditComikeMemo("C109", 1, Saved().Memo, ""));
        Assert.Null(Saved().Memo);
    }

    /// <summary>持ち物を全部消したら、はじめの一覧に戻さない。軍資金は空なら行ごと消す。</summary>
    [Fact]
    public void Plan_RemembersThatTheItemsWereCleared()
    {
        using var db = new TestDb();
        db.Store.SetComikePlan("C109", ComikePlan.Items, "");
        db.Store.SetComikePlan("C109", ComikePlan.Budget(1), "10000");
        db.Store.SetComikePlan("C109", ComikePlan.Budget(1), "");
        Assert.Equal([new(ComikePlan.Items, "")], db.Store.GetComikePlan("C109"));
    }

    [Theory]
    [InlineData(500, "しおり 500")]
    [InlineData(50, "しおり 50円")]
    [InlineData(0, "しおり 0円")]
    public void AWrittenPrice_IsReadBack(int price, string line)
    {
        Assert.Equal(line, ComikeMenuText.Line("しおり", price));
        Assert.Equal([new ComikeBuy("しおり", price, 1)], ComikeBuys.Parse(line));
    }

    /// <summary>消した絵の番号は、次の絵に使わない（ごみ箱から戻す場所と、元の投稿の記録をふさがない）。</summary>
    [Fact]
    public void ANumberOfARemovedPicture_IsNotReused()
    {
        using var db = new TestDb();
        var files = new ComikeFiles(db.Folder, "C109");
        string Add(string? source)
        {
            var path = files.NextPicturePath(ComikePictureKind.Menu, 7);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllBytes(path, [1]);
            if (source is not null)
                files.SetSource(path, source);
            return path;
        }
        var fromTweet = Add("https://x.com/kakuu/status/1");
        File.Delete(fromTweet);
        var pasted = Add(null);
        Assert.EndsWith("7-2.jpg", pasted);
        files.KeepNumber(pasted);
        File.Delete(pasted);
        Assert.EndsWith("7-3.jpg", Add(null));
        Assert.Null(files.SourceOf(pasted));
        Assert.Equal("https://x.com/kakuu/status/1", files.SourceOf(fromTweet));
    }
}
