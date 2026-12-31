using System.Text.Json;
using System.Text.RegularExpressions;

namespace MediaShelf.Collecting.Tests;

/// <summary>Misskey のノートの画像と動画（名前・ID・サーバーは、misskey.io のほかは架空のもの）。</summary>
public class MisskeyTests
{
    const string Note = "a1b2c3d4e5";

    [Theory]
    [InlineData("https://misskey.io/notes/a1b2c3d4e5", "a1b2c3d4e5@misskey.io")]
    [InlineData("https://misskey.io/notes/a1b2c3d4e5/reactions", "a1b2c3d4e5@misskey.io")]
    [InlineData("https://my-misskey.example.com/notes/a1b2c3d4e5", "a1b2c3d4e5@my-misskey.example.com")]
    [InlineData("https://nijimiss.moe/notes/01h0000000000000000000000a", "01h0000000000000000000000a@nijimiss.moe")]
    public void ノートのページから作品IDを取り出す(string url, string expected)
    {
        Assert.True(Sources.TryParseUrl(url, out var source, out var id));
        Assert.Equal((Sources.Misskey, expected), (source, id));
        Assert.True(Sources.IsValidId(Sources.Misskey, id));
        Assert.Equal(url.Replace("/reactions", ""), Sources.CanonicalUrl(Sources.Misskey, id));
    }

    [Theory]
    [InlineData("https://misskey.io/@sample")]
    [InlineData("https://misskey.io/")]
    [InlineData("https://not-known.example.com/notes/a1b2c3d4e5")]
    [InlineData("https://misskey/notes/a1b2c3d4e5")]
    [InlineData("https://example.com/misskey.io/notes/a1b2c3d4e5")]
    public void ノート以外と_知らないサーバーは作品にしない(string url) => Assert.False(Sources.TryParseUrl(url, out _, out _));

    [Fact]
    public void 確かめたサーバーを覚えると_そのノートと作者も扱える()
    {
        const string url = "https://learned-server.example.com/notes/a1b2c3d4e5";
        Assert.True(Misskey.LooksLikePage(url));
        Assert.False(Misskey.IsHost("learned-server.example.com"));
        Misskey.Know(["Learned-Server.example.com", "", "正しくない名前"]);
        Assert.True(Misskey.IsHost("learned-server.example.com"));
        Assert.True(Sources.TryParseUrl(url, out var source, out _));
        Assert.Equal(Sources.Misskey, source);
        Assert.Equal(Sources.Misskey, CreatorAccounts.Parse("https://learned-server.example.com/@sample")!.Source);
        // ページのスクリプトに渡す正規表現も同じ
        Assert.Matches(new Regex(Misskey.HostPattern, RegexOptions.IgnoreCase), "learned-server.example.com");
        Assert.Matches(new Regex(Misskey.HostPattern, RegexOptions.IgnoreCase), "misskey.io");
        Assert.DoesNotMatch(new Regex(Misskey.HostPattern, RegexOptions.IgnoreCase), "example.com");
        Assert.DoesNotMatch(new Regex(Misskey.HostPattern, RegexOptions.IgnoreCase), "xlearned-server.example.com");
    }

    [Fact]
    public void ほかのサイトとして登録していたアカウントを_Misskeyのアカウントにする()
    {
        const string host = "upgraded-server.example.com";
        using var db = new TestDb();
        // Misskey と分かる前は「Web」。確かめたサーバーの分だけ替わる
        var id = db.Store.SaveCreator(null, new CreatorDraft("サンプル作者", null, false, [],
            [CreatorAccounts.Parse($"https://{host}/@Sample")!, CreatorAccounts.Parse("https://www.tiktok.com/@sample")!, CreatorAccounts.Parse("https://x.com/sample")!]));
        Assert.Equal([Sources.Web, Sources.Web, Sources.X], db.Store.GetCreators().Single().Accounts.Select(a => a.Source));
        db.Store.KnowMisskey(host);
        db.Store.KnowMisskey(host);
        var accounts = db.Store.GetCreators().Single().Accounts;
        Assert.Equal([(Sources.Misskey, "sample@" + host), (Sources.Web, "tiktok.com/@sample"), (Sources.X, "sample")], accounts.Select(a => (a.Source, a.AccountId)));
        Assert.Equal(host, db.Store.GetSetting(SettingKeys.MisskeyHosts));
        // 外したアカウントは、リンクからまた見つかっても足さない
        db.Store.SaveCreator(id, new CreatorDraft("サンプル作者", null, false, [], [.. accounts.Skip(1)]));
        Assert.Empty(db.Store.AddFoundCreatorAccounts(id, [accounts[0]]));
    }

    [Theory]
    [InlineData("https://misskey.io/@sample", "https://misskey.io/@sample")]
    [InlineData("https://nijimiss.moe/@sample/files", "https://nijimiss.moe/@sample")]
    [InlineData("https://misskey.io/notes/a1b2c3d4e5", null)]
    public void プロフィールのリンクから_Misskeyの作者のページを見つける(string link, string? page) => Assert.Equal(page, CreatorLinks.ToAccount(link)?.Url);

    [Theory]
    [InlineData("https://example.com/@sample", true)]
    [InlineData("https://example.com/@sample/files", true)]
    [InlineData("https://example.com/notes/a1b2c3d4e5", true)]
    [InlineData("http://example.com/@sample", false)]
    [InlineData("https://example.com/users/sample", false)]
    [InlineData("https://example.com/", false)]
    [InlineData(null, false)]
    public void 知らないサーバーでも_Misskeyらしいページは分かる(string? url, bool looks) => Assert.Equal(looks, Misskey.LooksLikePage(url));

    [Theory]
    [InlineData("misskey", true)]
    [InlineData("sharkey", true)]
    [InlineData("mastodon", false)]
    public void サーバーの種類を_公開のファイルで確かめる(string software, bool expected) =>
        Assert.Equal(expected, Misskey.IsMisskey($$$"""{"version":"2.0","software":{"name":"{{{software}}}","version":"1"}}"""));

    [Fact]
    public void 種類の書いていないページは_Misskeyではない() => Assert.False(Misskey.IsMisskey("<html></html>") || Misskey.IsMisskey("{}") || Misskey.IsMisskey("[]"));

    [Theory]
    [InlineData("https://misskey.io/@Sample", "sample@misskey.io", "https://misskey.io/@Sample")]
    [InlineData("https://misskey.io/@Sample/files", "sample@misskey.io", "https://misskey.io/@Sample")]
    [InlineData("https://misskey.io/@Sample@misskey.io", "sample@misskey.io", "https://misskey.io/@Sample")]
    [InlineData("https://misskey.io/@sample@other.example.com/notes", "sample@other.example.com", "https://misskey.io/@sample@other.example.com")]
    public void 作者のページから_名前とサーバーを読む(string url, string account, string page)
    {
        var parsed = CreatorAccounts.Parse(url)!;
        Assert.Equal((Sources.Misskey, account, page), (parsed.Source, parsed.AccountId, parsed.Url));
        Assert.True(BulkCollect.IsUserUrl(Sources.Misskey, url));
        Assert.Equal("sample", BulkCollect.UserName(Sources.Misskey, url, "ページの見出し"));
    }

    [Theory]
    [InlineData("sample@misskey.io", "https://misskey.io/@sample")]
    [InlineData("sample@nijimiss.moe", "https://nijimiss.moe/@sample")]
    [InlineData("sample@other.example.com", "https://misskey.io/@sample@other.example.com")] // Misskey か分からないサーバーの人は、misskey.io から見る
    public void 覚えた識別子から_同じ識別子に戻るページを開く(string account, string page) =>
        Assert.Equal((account, page), (CreatorAccounts.FromId(Sources.Misskey, account)!.AccountId, CreatorAccounts.FromId(Sources.Misskey, account)!.Url));

    [Fact]
    public void ノートのページは_作者のページにしない() => Assert.False(BulkCollect.IsUserUrl(Sources.Misskey, "https://misskey.io/notes/" + Note));

    static string NoteJson(string id, string files, string user = """{"username":"Sample","host":null,"name":"架空の絵描き"}""", string more = "") =>
        $$"""{"id":"{{id}}","createdAt":"2026-12-30T23:10:00.000Z","user":{{user}},"text":"新しい絵です","cw":null,"files":[{{files}}]{{more}}}""";

    const string Picture = """{"id":"f1","type":"image/webp","url":"https://media.example.com/files/one.webp","thumbnailUrl":"https://media.example.com/files/thumb.webp"}""";

    [Fact]
    public void 画像と動画のあるノートを読み_続きの場所も返す()
    {
        var (posts, last, hidden) = Misskey.ParseNotes("[" + string.Join(',',
            NoteJson("note00000001", Picture + """,{"id":"f2","type":"video/mp4","url":"https://media.example.com/files/two"},{"id":"f3","type":"audio/mpeg","url":"https://media.example.com/files/three.mp3"}"""),
            NoteJson("note00000002", """{"id":"f4","type":"image/png","url":"https://media.example.com/files/four"}""", """{"username":"other","host":"other.example.com","name":""}"""),
            NoteJson("note00000003", ""),
            NoteJson("note00000004", "", more: ",\"isHidden\":true")) + "]", "misskey.io");

        Assert.Equal(("note00000004", 1), (last, hidden));
        Assert.Equal(["note00000001@misskey.io", "note00000002@misskey.io"], posts.Select(p => p.Id));
        var post = posts[0];
        Assert.Equal((Sources.Misskey, "sample@misskey.io", "架空の絵描き", "https://misskey.io/notes/note00000001"), (post.Source, post.Account, post.Name, post.Url));
        Assert.Equal("@sample@misskey.io 新しい絵です", post.Title);
        Assert.Equal([(".webp", false), (".mp4", true)], post.Files.Select(f => (f.Extension, f.IsVideo))); // 音声は取らない
        Assert.Equal("https://media.example.com/files/thumb.webp", post.Thumb);
        // ファイルの名前には、サーバーを入れない（日付は X と同じ世界時）
        Assert.Equal(["20261230-note00000001_1.webp", "20261230-note00000001_2.mp4"], [post.FileName(0), post.FileName(1)]);
        // ほかのサーバーの人は、その人のサーバーの名前。表示名がなければユーザー名
        Assert.Equal(("other@other.example.com", "other", ".png"), (posts[1].Account, posts[1].Name, posts[1].Files[0].Extension));
    }

    [Fact]
    public void ノートがなければ_続きもない()
    {
        var (posts, last, hidden) = Misskey.ParseNotes("[]", "misskey.io");
        Assert.Empty(posts);
        Assert.Null(last);
        Assert.Equal(0, hidden);
    }

    [Fact]
    public void 正しくないファイルのURLは_取らない() =>
        Assert.Empty(Misskey.ParseNotes(NoteJson(Note, """{"id":"f1","type":"image/png","url":"file:///C:/a.png"},{"id":"f2","type":"image/png","url":"http://example.com/a.png"}"""), "misskey.io").Posts);

    [Fact]
    public void APIに_ほかの条件を混ぜない()
    {
        // withReplies と withFiles を一緒に頼むと、エラーになる
        var (path, body) = Misskey.NotesApi("u1", null);
        Assert.Equal("users/notes", path);
        Assert.Equal("""{"userId":"u1","withFiles":true,"withRenotes":false,"withReplies":false,"withChannelNotes":false,"limit":100}""", JsonSerializer.Serialize(body));
        Assert.EndsWith(",\"untilId\":\"n1\"}", JsonSerializer.Serialize(Misskey.NotesApi("u1", "n1").Body));
        var user = Misskey.UserFromUrl(new Uri("https://misskey.io/@sample@other.example.com"))!;
        Assert.Equal("""{"username":"sample","host":"other.example.com"}""", JsonSerializer.Serialize(Misskey.UserApi(user).Body));
    }

    [Fact]
    public void スクリプトに入れる文字は_抜け出せない()
    {
        var script = Misskey.FetchScript("notes/show", new { noteId = "\"});alert(1);//</script>" });
        Assert.DoesNotContain("\"});alert(1)", script);
        Assert.DoesNotContain("</script>", script);
    }

    [Theory]
    [InlineData(400, "NO_SUCH_NOTE", true, true, false)]
    [InlineData(400, "NO_SUCH_NOTE", false, false, true)] // ログインすれば見えるかもしれない
    [InlineData(403, "CONTENT_RESTRICTED_BY_USER", false, false, true)]
    [InlineData(401, "CREDENTIAL_REQUIRED", false, false, true)]
    [InlineData(500, "INTERNAL_ERROR", false, false, false)]
    [InlineData(0, "", false, false, false)]
    public void エラーを_もう取れないものと_ログインすれば見られるものに分ける(int status, string code, bool signedIn, bool unavailable, bool login)
    {
        var failure = Misskey.Failure(status, $$$"""{"error":{"code":"{{{code}}}"}}""", signedIn);
        Assert.Equal((unavailable, login), (failure.Unavailable, failure.LoginRequired));
        Assert.NotEmpty(failure.Message);
    }

    [Fact]
    public void ユーザーの情報を読む()
    {
        Assert.Equal(("u1", "架空の絵描き"), Misskey.ParseUser("""{"id":"u1","name":"架空の絵描き","username":"sample"}"""));
        Assert.Equal(("u1", "sample"), Misskey.ParseUser("""{"id":"u1","name":null,"username":"sample"}"""));
        Assert.Throws<MisskeyException>(() => Misskey.ParseUser("{}"));
    }
}
