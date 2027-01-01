namespace MediaShelf.Collecting.Tests;

/// <summary>コミケの告知の文から、場所・日・サークル名を読む（名前・場所は架空）。</summary>
public class ComikeNoticeTests
{
    static readonly ComikeEvent C110 = new("C110", [new(2027, 8, 14), new(2027, 8, 15)]); // 土・日

    static string Show(string text) => string.Join(" ／ ", ComikeNotices.Read(text, C110).Select(n => $"{n.Day}:{n.Place}:{n.Name}{(n.Author.Length > 0 ? "・" + n.Author : "")}{(n.Accounts?.X is { } x ? " @" + x : "")}"));

    [Theory]
    [InlineData("C110 土曜日 東ア-12a「架空サークル」で参加します！", "1:東ア12a:架空サークル")]
    [InlineData("【C110】2日目 西2ホール け－４４ｂ サークル名：架空の海", "2:西け44b:架空の海")]
    [InlineData("土曜 東P22a ／ 日曜 西い08b の両日参加です", "1:東P22a: ／ 2:西い08b:")]
    [InlineData("12日（土）はお休み。14日 (土) 東メ 07 b です。", "1:東メ07b:")]
    [InlineData("東京ビッグサイト 南2ホール「k」01a", "0:南k01a:東京ビッグサイト")]
    [InlineData("通販は東京と大阪、東12時着です", "")]
    [InlineData("コミケ当選しました！！ 8/15(日) 西地区 \"あ\" ブロック 65ab です", "2:西あ65ab:")]
    [InlineData("夏コミは日曜日、場所は東7ホール Ａ－０５ａ になります。", "2:東A05a:")]
    [InlineData("8月14日 東1・2・3ホール ア70ab 「架空の店」と「別の店」", "1:東ア70ab:架空の店")]
    [InlineData("土 東ア12a 架空サークル　架空の人 @fic_kaku", "1:東ア12a:架空サークル・架空の人 @fic_kaku")]
    [InlineData("日\t西け44b\t架空の海\t架空の絵師\thttps://x.com/fic_umi", "2:西け44b:架空の海・架空の絵師 @fic_umi")]
    [InlineData("東パ33b　Ｆｉｃ！工房", "0:東パ33b:Ｆｉｃ！工房")]
    [InlineData("1日目：東シ 20a　2日目：南b 15b", "1:東シ20a: ／ 2:南b15b:")]
    [InlineData("関東ア12a社の前で", "")]
    public void OneLine(string text, string expected) => Assert.Equal(expected, Show(text));

    [Fact]
    public void LinesAfterThePlace_BelongToIt_UntilTheNextPlace()
    {
        Assert.Equal("2:西け44b:架空の海 @fic_umi", Show("【C110 お知らせ】\n日曜日 西け44b\nサークル『架空の海』で出ます。\n新刊は2冊です！\nhttps://twitter.com/fic_umi/status/1"));
        Assert.Equal("1:東ア12a:いち ／ 2:東イ34b:に ／ 0:西う56a:さん", Show("土 東ア12a いち\n日 東イ34b に\n\n西う56a さん\n西う56a さん"));
    }

    [Fact]
    public void Circle_HasTheSameNumber_EveryTime()
    {
        var (a, b) = (ComikeNotices.Read("土 東ア12a 架空サークル", C110)[0].ToCircle("C110"), ComikeNotices.Read("8/14 東ア-12a 名前が違う @fic_kaku", C110)[0].ToCircle("C110"));
        Assert.Equal(a.Id, b.Id);
        Assert.Equal((1, "東ア12a", "架空サークル"), (a.Day, a.Place, a.Name));
        Assert.Equal("fic_kaku", b.X);
        Assert.Equal("@fic_kaku", ComikeNotices.Read("土 東ア12a です @fic_kaku", C110)[0].ToCircle("C110").Name); // 名前が分からなければ、X の名前
    }
}

/// <summary>カタログの「お気に入りデータ」（公式の仕様書の列の順で作った、架空の行）。</summary>
/// <summary>X の投稿とプロフィールのページから（押したときに、1 サークルで入れる）。</summary>
public class ComikePostNoticeTests
{
    static readonly ComikeEvent C110 = new("C110", [new(2027, 8, 14), new(2027, 8, 15)]);

    static string Show(IReadOnlyList<ComikeNotice> found) => string.Join(" / ", found.Select(n => $"{n.Day} {n.Place} {n.Name} {n.Author} {n.Accounts?.X}"));

    [Theory]
    [InlineData("架空の作者@土曜東ア12a", "新刊の表紙です！", "1 東ア12a 架空の作者 架空の作者 fic_kaku")]
    [InlineData("架空の作者＠夏コミ土曜東ア12a", "C110 土曜日 東ア-12a「架空サークル」で参加します！", "1 東ア12a 架空サークル 架空の作者 fic_kaku")]
    [InlineData("架空の作者 東ア12a", "14日（土）に参加します。スペースは東ア12aです", "1 東ア12a 架空の作者 架空の作者 fic_kaku")] // 日は、文のほうにだけある
    [InlineData("【土曜東ア１２ａ】架空の作者", "", "1 東ア12a 架空の作者 架空の作者 fic_kaku")]
    [InlineData("架空の作者", "土曜 東P22a ／ 日曜 西い08b の両日参加です", "1 東P22a 架空の作者 架空の作者 fic_kaku / 2 西い08b 架空の作者 架空の作者 fic_kaku")]
    [InlineData("架空の作者", "通販は東京と大阪、東12時着です", "")]
    public void Post_TellsThePlace_FromTheTextOrTheName(string shown, string text, string expected) => Assert.Equal(expected, Show(ComikeNotices.OfPost(shown, new(X: "fic_kaku"), text, C110)));

    [Theory]
    [InlineData("https://x.com/fic_kaku", "(3) 架空の作者@土曜東ア12a（@fic_kaku）さん / X", "架空の作者@土曜東ア12a")]
    [InlineData("https://x.com/Fic_Kaku/media", "架空（仮）（@fic_kaku）さんのメディアポスト / X", "架空（仮）")]
    [InlineData("https://x.com/fic_kaku", "Fic (@fic_kaku) / X", "Fic")]
    [InlineData("https://x.com/fic_umi", "架空の作者（@fic_kaku）さん / X", null)] // 移っている途中で、まだ前の人の題
    [InlineData("https://x.com/home", "ホーム / X", null)]
    [InlineData("https://example.com/fic_kaku", "架空の作者（@fic_kaku）さん / X", null)]
    [InlineData(null, null, null)]
    public void Profile_IsReadFromTheTitleOnly(string? url, string? title, string? shown) => Assert.Equal(shown, ComikeNotices.ProfileOf(url, title)?.Shown);
}

public class ComikeCatalogCsvTests
{
    static readonly ComikeEvent C110 = new("C110", [new(2027, 8, 14), new(2027, 8, 15)]);

    static string Row(int color, string day, string area, string block, string number, string name, string author, string url = "", string memo = "", int side = 0) =>
        $"Circle,12345,{color},100,1,{day},{area},{block},{number},111,\"{name}\",よみ,{author},架空の本,{url},,補足,\"{memo.Replace("\"", "\"\"")}\",0,0,0,{side},,,,";

    static string Csv(string charset, params string[] rows) => string.Join("\r\n", [$"Header,ComicMarketCD-ROMCatalog,ComicMarket110,{charset},架空のカタログ", "Color,1,4a94ff,4a94ff,先に行く", .. rows, "UnKnown,知らない行", ""]);

    [Theory]
    [InlineData("Shift_JIS", false)]
    [InlineData("UTF-8", false)]
    [InlineData("UTF-8", true)]
    public void Favorites_AreReadWithTheirColors(string charset, bool bom)
    {
        System.Text.Encoding.RegisterProvider(System.Text.CodePagesEncodingProvider.Instance);
        var text = Csv(charset, Row(1, "土", "東", "ア", "12", "架空, サークル", "架空の人", "https://x.com/fic_kaku", "新刊 \"2\" 冊\r\n既刊も"), Row(3, "日", "西", "け", "4", "架空の海", "", "https://example.com/umi", side: 1), "Circle,短い行");
        byte[] bytes = [.. bom ? System.Text.Encoding.UTF8.Preamble : [], .. System.Text.Encoding.GetEncoding(charset).GetBytes(text)];
        var (eventId, favorites) = ComikeCatalogCsv.Read(bytes, C110);
        Assert.Equal("C110", eventId);
        Assert.Equal([(1, 1, "東ア12a", "架空, サークル", "架空の人", "fic_kaku", null), (3, 2, "西け04b", "架空の海", "", null, "https://example.com/umi")],
            favorites.Select(f => (f.Color, f.Circle.Day, f.Circle.Place, f.Circle.Name, f.Circle.Author, f.Circle.X, f.Circle.Url)));
        Assert.Equal("新刊 \"2\" 冊\r\n既刊も", favorites[0].Memo);
        // 告知の文から入れたものと、同じ番号になる
        Assert.Equal(ComikeNotices.Read("土 東ア12a 架空サークル", C110)[0].ToCircle("C110").Id, favorites[0].Circle.Id);
    }

    /// <summary>書き出したものを、そのまま読み戻せる（列の位置が合っている）。</summary>
    [Fact]
    public void Written_ReadsBackTheSame()
    {
        ComikeCircle[] circles =
        [
            new(18000001, 1, "east123", "東ア12a", "架空, サークル", "架空の人", "") { X = "fic_kaku", Pixiv = "123" },
            new(1234567890123, 2, "west12", "西け04b", "架空の\"海\"", "", "") { Url = "https://example.com/umi" },
        ];
        var bytes = ComikeCatalogCsv.Write(C110, [(circles[0], ComikePriority.Must, "新刊 2 冊\r\n既刊も"), (circles[1], ComikePriority.Maybe, "")]);
        var (eventId, favorites) = ComikeCatalogCsv.Read(bytes, C110);
        Assert.Equal("C110", eventId);
        Assert.Equal([(1, 1, "東ア12a", "架空, サークル", "架空の人", "fic_kaku", "123", null, "新刊 2 冊\r\n既刊も"), (3, 2, "西け04b", "架空の\"海\"", "", null, null, "https://example.com/umi", "")],
            favorites.Select(f => (f.Color, f.Circle.Day, f.Circle.Place, f.Circle.Name, f.Circle.Author, f.Circle.X, f.Circle.Pixiv, f.Circle.Url, f.Memo)));
        var rows = System.Text.Encoding.UTF8.GetString(bytes).Split("\r\n");
        Assert.StartsWith("Circle,18000001,1,", rows[5], StringComparison.Ordinal);
        Assert.Contains("Circle,0,3,", string.Join('\n', rows), StringComparison.Ordinal); // 自分で入れたサークルの番号は、カタログのものではない
    }

    [Fact]
    public void List_OpensInASpreadsheet_AndNamesAreNotFormulas()
    {
        ComikeCircle circle = new(1, 1, "east123", "東ア12a", "=架空", "架空の人", "") { X = "fic_kaku" };
        var bytes = ComikeListCsv.Write(C110, [new(3, "東1・2・3ホール", circle, ComikePriority.Must, "500円\n2 冊", false), new(null, "東1・2・3ホール", circle with { X = null, Name = "海" }, ComikePriority.Want, "", true)]);
        Assert.Equal([0xEF, 0xBB, 0xBF], bytes[..3]); // 表計算が文字コードを間違えない
        Assert.Equal("順,日,ホール,場所,印,サークル名,作者,X,メモ,回った\r\n3,1日目,東1・2・3ホール,東ア12a,◎, =架空,架空の人,https://x.com/fic_kaku,\"500円\n2 冊\",\r\n,1日目,東1・2・3ホール,東ア12a,○,海,架空の人,,,回った\r\n",
            System.Text.Encoding.UTF8.GetString(bytes[3..]));
    }

    [Fact]
    public void OtherFiles_AreRefused() =>
        Assert.All(["", "名前,場所\r\n架空,東ア12a", "<html>"], t => Assert.Throws<FormatException>(() => ComikeCatalogCsv.Read(System.Text.Encoding.UTF8.GetBytes(t), C110)));
}
