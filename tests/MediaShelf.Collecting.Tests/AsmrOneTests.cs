namespace MediaShelf.Collecting.Tests;

public class AsmrOneTests
{
    const string Original = """
        {"id":1000001,"title":"架空の音声作品","circle_id":1000009,"name":"架空サークル","source_id":"RJ01000001","source_type":"DLSITE",
         "vas":[{"id":"a","name":"架空の声優A"},{"id":"b","name":"架空の声優B"},{"id":"c","name":"架空の声優A"}],
         "circle":{"id":1000009,"name":"架空サークル","source_id":"RG01000009","source_type":"DLSITE"},
         "language_editions":[{"lang":"JPN","workno":"RJ01000001"},{"lang":"ENG","workno":"RJ01000002"}],
         "original_workno":null,"other_language_editions_in_db":[],
         "mainCoverUrl":"https://api.example.invalid/api/cover/1000001.jpg?type=main"}
        """;

    const string Translation = """
        {"id":1000002,"title":"【英語版】架空の音声作品","circle_id":1000010,"name":"翻訳の窓口","source_id":"RJ01000002",
         "vas":[],"circle":{"id":1000010,"name":"翻訳の窓口","source_id":"RG01000010"},
         "language_editions":[{"lang":"JPN","workno":"RJ01000001"},{"lang":"ENG","workno":"RJ01000002"}],
         "original_workno":"RJ01000001",
         "other_language_editions_in_db":[{"id":1000001,"source_id":"RJ01000001","is_original":true}],
         "translation_info":{"original_workno":"RJ01000001"}}
        """;

    [Fact]
    public void 作品の情報を読む()
    {
        var w = AsmrOne.ParseWork(Original, "RJ01000001")!;
        Assert.Equal("RJ01000001", w.Id);
        Assert.Equal("架空の音声作品", w.Title);
        Assert.Equal("RG01000009", w.CircleId);
        Assert.Equal("架空サークル", w.CircleName);
        Assert.Equal(["架空の声優A", "架空の声優B"], w.Voices);
        Assert.Equal("RJ01000001", w.JapaneseId);
        Assert.Equal("https://api.example.invalid/api/cover/1000001.jpg?type=main", w.ThumbnailUrl);
        Assert.Null(AsmrOne.ParseWork("""{"error":"見つかりません"}""", "RJ01000003"));
    }

    [Fact]
    public void 翻訳版は_ASMR_Online_に日本語版があるときだけ日本語版を選ぶ()
    {
        var t = AsmrOne.ParseWork(Translation, "RJ01000002")!;
        Assert.Equal("RJ01000001", t.JapaneseId);
        Assert.Equal("RJ01000001", t.OriginalId);
        Assert.False(t.JapaneseMissing);
        // 日本語版が ASMR Online にない（DLsite から取る）
        var missing = Translation.Replace("\"other_language_editions_in_db\":[{\"id\":1000001,\"source_id\":\"RJ01000001\",\"is_original\":true}]",
            "\"other_language_editions_in_db\":[]");
        var m = AsmrOne.ParseWork(missing, "RJ01000002")!;
        Assert.Equal("RJ01000002", m.JapaneseId);
        Assert.Equal("RJ01000001", m.OriginalId);
        Assert.True(m.JapaneseMissing);
        // 日本語版の作品
        var o = AsmrOne.ParseWork(Original, "RJ01000001")!;
        Assert.Equal("RJ01000001", o.OriginalId);
        Assert.False(o.JapaneseMissing);
    }

    [Fact]
    public void ファイルの木を_相対パスの一覧にする()
    {
        var json = """
            [{"type":"folder","title":"本編","children":[
               {"type":"audio","title":"01.wav","mediaDownloadUrl":"https://media.example.invalid/a/01.wav","size":100},
               {"type":"audio","title":"01.wav","mediaDownloadUrl":"https://media.example.invalid/a/01b.wav","size":5},
               {"type":"folder","title":"..","children":[{"type":"text","title":"台本?.txt","mediaDownloadUrl":"https://media.example.invalid/b.txt"}]}]},
             {"type":"image","title":"表紙.png","mediaStreamUrl":"https://media.example.invalid/c.png","size":3},
             {"type":"other","title":"x.pdf","mediaDownloadUrl":"http://media.example.invalid/x.pdf"}]
            """;
        var files = AsmrOne.ParseTracks(json);
        Assert.Equal(
        [
            Path.Combine("本編", "01.wav"),
            Path.Combine("本編", "01 (2).wav"),
            Path.Combine("本編", "_", "台本_.txt"),
            "表紙.png",
        ], files.Select(f => f.Path));
        Assert.Equal(100, files[0].Size);
        Assert.Equal(0, files[2].Size);
        Assert.Equal("https://media.example.invalid/c.png", files[3].Url);
    }

    [Theory]
    [InlineData("https://asmr.one/work/RJ01000001", "RJ01000001")]
    [InlineData("https://www.asmr.one/work/RJ123456/", "RJ123456")]
    [InlineData("https://asmr-200.com/work/RJ01000001", "RJ01000001")]
    [InlineData("https://asmr.one/work/123456", "RJ123456")]
    [InlineData("https://asmr.one/work/1000001", "RJ01000001")]
    public void 作品のページの_URL_から作品番号を取る(string url, string id)
    {
        Assert.True(Sources.TryParseUrl(url, out var source, out var parsed));
        Assert.Equal(Sources.AsmrOne, source);
        Assert.Equal(id, parsed);
        Assert.True(Sources.IsValidId(Sources.AsmrOne, parsed));
    }

    [Theory]
    [InlineData("https://asmr.one/works")]
    [InlineData("https://asmr.one/work/1000001/DLSITE/VJ01000001")]
    [InlineData("https://asmr-400.com/work/RJ01000001")]
    public void 作品のページでなければ取らない(string url) => Assert.False(Sources.TryParseUrl(url, out _, out _));

    [Fact]
    public void API_の番号と作品番号を相互に変える()
    {
        Assert.Equal(1000001, AsmrOne.Number("RJ01000001"));
        Assert.Equal(123456, AsmrOne.Number("RJ123456"));
        Assert.Equal("RJ01000001", AsmrOne.IdOf(1000001));
        Assert.Equal("RJ012345", AsmrOne.IdOf(12345));
        Assert.Equal("https://api.example.invalid/api/tracks/1000001?v=2", AsmrOne.TracksApi("https://api.example.invalid", "RJ01000001"));
    }
}
