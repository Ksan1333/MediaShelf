namespace MediaShelf.Collecting.Tests;

public class PlaylistTests
{
    static PlaylistEntry E(string id, int pos, string status = "public") => new(id, "動画" + id, pos, status);

    [Theory]
    [InlineData("PLabcdefghij", "PLabcdefghij")]
    [InlineData("https://www.youtube.com/playlist?list=PLabcdefghij", "PLabcdefghij")]
    [InlineData("https://www.youtube.com/watch?v=xyz123456&list=PLabcdefghij&index=2", "PLabcdefghij")]
    public void 再生リストのIDとURLを読む(string input, string expected)
    {
        Assert.True(PlaylistInput.TryParse(input, out var id, out _));
        Assert.Equal(expected, id);
    }

    [Fact]
    public async Task 再生リストの動画はarchive済みも含めて並び順で取れる()
    {
        using var db = new TestDb();
        db.Store.SetPlaylists([("PLaaaaaaaa", "A"), ("PLbbbbbbbb", "B")]);
        var data = new Dictionary<string, IReadOnlyList<PlaylistEntry>>
        {
            ["PLaaaaaaaa"] = [E("a", 0), E("b", 1, "private"), E("c", 2)],
            ["PLbbbbbbbb"] = [E("c", 0), E("d", 1)],
        };
        await PlaylistSync.RunAsync(db.Store, (id, _) => Task.FromResult(data[id]), new HashSet<string> { "a" });

        var videos = db.Store.GetPlaylistVideos("PLaaaaaaaa");
        Assert.Equal(["a", "b", "c"], videos.Select(v => v.VideoId));
        Assert.Equal("動画a", videos[0].Title);
        Assert.False(videos[1].IsAvailable);
        Assert.Empty(db.Store.GetPlaylistVideos("PLzzzzzzzz"));
    }

    [Theory]
    [InlineData("dQw4w9WgXcQ")]
    [InlineData("https://www.youtube.com/watch?v=dQw4w9WgXcQ")]
    [InlineData("https://www.youtube.com/watch?v=dQw4w9WgXcQ&t=42s")]
    [InlineData("https://m.youtube.com/watch?feature=share&v=dQw4w9WgXcQ")]
    [InlineData("https://music.youtube.com/watch?v=dQw4w9WgXcQ")]
    [InlineData("https://youtu.be/dQw4w9WgXcQ?si=abc")]
    [InlineData("https://www.youtube.com/shorts/dQw4w9WgXcQ")]
    [InlineData("https://www.youtube.com/live/dQw4w9WgXcQ?feature=share")]
    [InlineData("https://www.youtube-nocookie.com/embed/dQw4w9WgXcQ")]
    public void 動画のIDとURLを読む(string input)
    {
        Assert.True(VideoInput.TryParse(input, out var id));
        Assert.Equal("dQw4w9WgXcQ", id);
    }

    [Theory]
    [InlineData("https://www.youtube.com/watch?v=dQw4w9WgXcQ&list=PLabcdefghij")]
    [InlineData("https://www.youtube.com/playlist?list=PLabcdefghij")]
    [InlineData("PLabcdefghij")]
    [InlineData("https://example.com/watch?v=dQw4w9WgXcQ")]
    [InlineData("https://www.youtube.com/watch?v=short")]
    [InlineData("https://www.youtube.com/@channel")]
    public void 再生リストや他のサイトは動画として読まない(string input) => Assert.False(VideoInput.TryParse(input, out _));

    [Theory]
    [InlineData("a1B2c3D4e5F", true)]
    [InlineData("abcdeFghijk", true)]
    [InlineData("PLabcdefghijklmnop_123 a1B2c3D4e5F", true)]
    [InlineData("programming", false)] // 11 文字の単語
    [InlineData("Programming", false)]
    [InlineData("fictional2027song", false)]
    [InlineData("架空の歌", false)]
    [InlineData("a1B2c3D4e5F 架空の歌", false)]
    [InlineData("  ", false)]
    public void 英語の単語は_IDとみなさずに探す(string text, bool isIds) => Assert.Equal(isIds, VideoInput.IsIds(text));

    [Fact]
    public void listパラメータのないURLはその行だけエラーになる()
    {
        Assert.False(PlaylistInput.TryParse("https://www.youtube.com/watch?v=xyz123456", out _, out var error));
        Assert.NotNull(error);
    }

    [Fact]
    public async Task 二回同期_途中挿入を検出し共通動画は一件_非公開は状態表示_失敗リストがあっても完走()
    {
        using var db = new TestDb();
        db.Store.SetPlaylists([("PLaaaaaaaa", "A"), ("PLbbbbbbbb", "B"), ("PLcccccccc", "C")]);
        var data = new Dictionary<string, IReadOnlyList<PlaylistEntry>>
        {
            ["PLaaaaaaaa"] = [E("a", 0), E("b", 1), E("c", 2)],
            ["PLbbbbbbbb"] = [E("c", 0), E("d", 1, "private")],
        };
        Task<IReadOnlyList<PlaylistEntry>> Fetch(string id, CancellationToken _) =>
            data.TryGetValue(id, out var v) ? Task.FromResult(v) : throw new YouTubeApiException(404, "再生リストが見つからないか、非公開です。");
        var archive = new HashSet<string> { "a" };

        var first = await PlaylistSync.RunAsync(db.Store, Fetch, archive);
        Assert.Equal("partial", first.Result);
        Assert.Equal(["b", "c", "d"], first.Candidates.Select(c => c.VideoId));
        Assert.Equal(["PLaaaaaaaa", "PLbbbbbbbb"], first.Candidates.Single(c => c.VideoId == "c").Playlists);
        Assert.False(first.Candidates.Single(c => c.VideoId == "d").IsAvailable);
        Assert.Equal(new PlaylistOutcome("PLaaaaaaaa", true, 3, 2, null), first.Lists[0]);
        Assert.False(first.Lists[2].Success);

        data["PLaaaaaaaa"] = [E("a", 0), E("x", 1), E("b", 2), E("c", 3)]; // 中間に挿入
        var second = await PlaylistSync.RunAsync(db.Store, Fetch, archive);
        Assert.Equal(1, second.Lists[0].NewCount);
        Assert.Equal(0, second.Lists[1].NewCount);
        Assert.Equal(["x", "b", "c", "d"], second.Candidates.Select(c => c.VideoId));

        var lists = db.Store.GetPlaylists();
        Assert.Equal(3, lists[0].InitialCount);
        Assert.NotNull(lists[0].LastSuccessAt);
        Assert.Null(lists[2].LastSuccessAt);
        Assert.Equal("再生リストが見つからないか、非公開です。", lists[2].LastError);
    }

    [Fact]
    public async Task リストを指定すれば_そのリストだけ取得し_ほかの候補はそのまま残る()
    {
        using var db = new TestDb();
        db.Store.SetPlaylists([("PLaaaaaaaa", "A"), ("PLbbbbbbbb", "B")]);
        var data = new Dictionary<string, IReadOnlyList<PlaylistEntry>>
        {
            ["PLaaaaaaaa"] = [E("a", 0)],
            ["PLbbbbbbbb"] = [E("b", 0)],
        };
        var fetched = new List<string>();
        Task<IReadOnlyList<PlaylistEntry>> Fetch(string id, CancellationToken _) { fetched.Add(id); return Task.FromResult(data[id]); }
        var archive = new HashSet<string>();
        await PlaylistSync.RunAsync(db.Store, Fetch, archive);

        fetched.Clear();
        data["PLbbbbbbbb"] = [E("b", 0), E("c", 1)];
        var one = await PlaylistSync.RunAsync(db.Store, Fetch, archive, only: ["PLbbbbbbbb"]);
        Assert.Equal(["PLbbbbbbbb"], fetched);
        Assert.Equal(new PlaylistOutcome("PLbbbbbbbb", true, 1, 2, null), Assert.Single(one.Lists));
        Assert.Equal(["a", "b", "c"], one.Candidates.Select(c => c.VideoId));
    }

    [Fact]
    public void APIの応答ページを読む()
    {
        var json = """
            {"nextPageToken":"T2","items":[
              {"snippet":{"title":"通常","position":0,"resourceId":{"videoId":"v1"}},"status":{"privacyStatus":"public"}},
              {"snippet":{"title":"Deleted video","position":1,"resourceId":{"videoId":"v2"}},"status":{"privacyStatus":"private"}},
              {"snippet":{"title":"Private video","position":2,"resourceId":{"videoId":"v3"}},"status":{"privacyStatus":"private"}}
            ]}
            """;
        var list = new List<PlaylistEntry>();
        Assert.Equal("T2", YouTubeClient.ParsePage(json, list));
        Assert.Equal(["public", "deleted", "private"], list.Select(e => e.Status));
        Assert.Null(YouTubeClient.ParsePage("""{"items":[]}""", list));
    }

    [Fact]
    public void archiveはyoutubeの行だけを読み_無いファイルは分かるエラーにする()
    {
        using var db = new TestDb();
        var path = Path.Combine(db.Folder, "archive.txt");
        File.WriteAllText(path, "youtube abc123\nniconico sm9\nYouTube def456\n\n");
        Assert.Equal(["abc123", "def456"], ArchiveFile.ReadYouTubeIds(path).Order());
        Assert.Throws<FileNotFoundException>(() => ArchiveFile.ReadYouTubeIds(path + ".missing"));
    }

    [Fact]
    public void 旧設定を一度だけ移行する()
    {
        using var db = new TestDb();
        var legacy = Path.Combine(db.Folder, "settings.json");
        File.WriteAllText(legacy, """{"Archive":"C:\\a\\archive.txt","Playlists":"PLaaaaaaaa\nhttps://example.com/","Reviewed":["123","bad"]}""");
        Assert.NotNull(LegacyMigration.Run(db.Store, legacy));
        Assert.Null(LegacyMigration.Run(db.Store, legacy));
        Assert.Equal(@"C:\a\archive.txt", db.Store.GetSetting(SettingKeys.ArchivePath));
        Assert.Equal("PLaaaaaaaa", Assert.Single(db.Store.GetPlaylists()).Id);
        Assert.NotNull(db.Store.GetItem(Sources.Rule34Video, "123")!.ReviewedAt);
        Assert.True(File.Exists(legacy));
    }
}

public class PlaylistMetaTests
{
    [Fact]
    public void playlists応答からタイトル_サムネイル_件数を読み保存できる()
    {
        const string json = """
            {"items":[{"id":"PL1","snippet":{"title":"お気に入り","channelTitle":"ch","thumbnails":{"default":{"url":"d.jpg"},"medium":{"url":"m.jpg"}}},
              "contentDetails":{"itemCount":42}}, {"id":"PL2","snippet":{"title":"空"}}]}
            """;
        var metas = YouTubeClient.ParsePlaylists(json).ToList();
        Assert.Equal(new PlaylistMeta("PL1", "お気に入り", "ch", "m.jpg", 42), metas[0]);
        Assert.Null(metas[1].ItemCount);

        using var db = new TestDb();
        db.Store.SavePlaylistMeta(metas);
        db.Store.SavePlaylistMeta([metas[0] with { ItemCount = 43 }]);
        var map = db.Store.GetPlaylistMeta();
        Assert.Equal(2, map.Count);
        Assert.Equal(43, map["PL1"].ItemCount);
    }
}

public class YtDlpParseTests
{
    [Fact]
    public void flat_playlistの出力から動画と情報を読む()
    {
        const string json = """
            {"id":"PL1","title":"作業用","channel":"ch","playlist_count":3,
             "thumbnails":[{"url":"s.jpg","width":168},{"url":"m.jpg","width":336},{"url":"l.jpg","width":1280}],
             "entries":[{"id":"aaaaaaaaaaa","title":"動画A"},{"id":"bbbbbbbbbbb","title":"[Private video]"},
                        {"id":"ccccccccccc","title":"[Deleted video]"},{"id":"ddddddddddd","title":"限定","availability":"unlisted"}]}
            """;
        var (meta, entries) = YtDlpPlaylistClient.ParseFlatPlaylist(json, "PL1");
        Assert.Equal(new PlaylistMeta("PL1", "作業用", "ch", "m.jpg", 3), meta);
        Assert.Equal(["public", "private", "deleted", "unlisted"], entries.Select(e => e.Status));
        Assert.Equal([0, 1, 2, 3], entries.Select(e => e.Position ?? -1));
    }
}

public class YtDlpPrintLineTests
{
    [Theory]
    [InlineData("aaaaaaaaaaa\tNA\t動画A", "public")]
    [InlineData("aaaaaaaaaaa\tunlisted\t限定", "unlisted")]
    [InlineData("aaaaaaaaaaa\tNA\t[Private video]", "private")]
    [InlineData("aaaaaaaaaaa\tNA\t[Deleted video]", "deleted")]
    public void print行から動画を読む(string line, string status)
    {
        var e = YtDlpPlaylistClient.ParsePrintLine(line, 5)!;
        Assert.Equal("aaaaaaaaaaa", e.VideoId);
        Assert.Equal(status, e.Status);
        Assert.Equal(5, e.Position);
    }

    [Theory]
    [InlineData("aaaaaaaaaaa	NA	213.0	動画A", 213, "動画A")]
    [InlineData("aaaaaaaaaaa	NA	NA	動画A", null, "動画A")]
    [InlineData("aaaaaaaaaaa	NA	3723	タブ	を含む", 3723, "タブ	を含む")]
    public void print行から長さを読む(string line, int? seconds, string title)
    {
        var e = YtDlpPlaylistClient.ParsePrintLine(line, 0)!;
        Assert.Equal(seconds, e.DurationSec);
        Assert.Equal(title, e.Title);
    }

    [Fact]
    public void 動画以外の行は無視する() => Assert.Null(YtDlpPlaylistClient.ParsePrintLine("[youtube:tab] Downloading", 0));
}
