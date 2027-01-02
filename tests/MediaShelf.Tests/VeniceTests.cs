using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json.Nodes;
using MediaShelf.App.Create;
using MediaShelf.Creating;
using Xunit;

namespace MediaShelf.Tests;

/// <summary>Venice（外部の AI）とのやりとり。本物へはつながない。</summary>
public sealed class VeniceTests
{
    private sealed class Fake(Func<HttpRequestMessage, string, (HttpStatusCode, string)> answer) : HttpMessageHandler
    {
        public List<(HttpRequestMessage Request, string Body)> Sent { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancel)
        {
            var body = request.Content is null ? "" : await request.Content.ReadAsStringAsync(cancel);
            Sent.Add((request, body));
            var (status, text) = answer(request, body);
            return new HttpResponseMessage(status) { Content = new StringContent(text, Encoding.UTF8, "application/json") };
        }
    }

    private static readonly PromptSetting Setting = new("illustrious", "架空の絵柄モデル", ["架空の水彩（使うときの語: watercolor）"], "28 ステップ・CFG 5.5・euler");

    private static string Says(string content, string finish = "stop") => new JsonObject
    {
        ["choices"] = new JsonArray(new JsonObject { ["finish_reason"] = finish, ["message"] = new JsonObject { ["role"] = "assistant", ["content"] = content } }),
    }.ToJsonString();

    private static (PromptHelper Helper, Fake Web) Make(string content, bool schema = true, bool models = true)
    {
        var web = new Fake((_, _) => (HttpStatusCode.OK, Says(content)));
        return (new PromptHelper(new VeniceClient(() => "test-key", web), new VeniceSettings { IsOn = true, Model = "fake-model", HasSchema = schema, SendsModels = models }), web);
    }

    private const string Three = """
        {"ideas":[{"title":"夜の灯台","body":"lighthouse, night sky","note":"静かな案","orientation":"portrait"},
        {"title":"","body":"harbor at dawn","note":"","orientation":"wide"},{"title":"空","body":"  ","note":"","orientation":""}]}
        """;

    [Fact]
    public async Task Ideas_AreAskedForAndRead()
    {
        var (helper, web) = Make("考えました。\n```json\n" + Three + "\n```");
        var ideas = await helper.IdeasAsync("夜の灯台", Setting);
        Assert.Equal([new PromptIdea("夜の灯台", "lighthouse, night sky", "静かな案", "portrait"), new PromptIdea("harbor at dawn", "harbor at dawn", "", "")], ideas); // 本文のないものは捨てる
        var (request, body) = Assert.Single(web.Sent);
        Assert.Equal("https://api.venice.ai/api/v1/chat/completions", request.RequestUri!.ToString());
        Assert.Equal("Bearer test-key", request.Headers.Authorization!.ToString());
        var json = JsonNode.Parse(body)!;
        Assert.Equal("fake-model", (string?)json["model"]);
        Assert.False((bool)json["venice_parameters"]!["include_venice_system_prompt"]!);
        Assert.Equal("json_schema", (string?)json["response_format"]!["type"]);
        var user = (string)json["messages"]![1]!["content"]!;
        Assert.Contains("夜の灯台", user);
        Assert.Contains("架空の絵柄モデル", user);
        Assert.Contains("watercolor", user);
        Assert.Contains("adult", (string)json["messages"]![0]!["content"]!);
    }

    [Fact]
    public async Task ModelsAreNotSent_WhenTurnedOff()
    {
        var (helper, web) = Make(Three, schema: false, models: false);
        await helper.IdeasAsync("夜の灯台", Setting);
        Assert.DoesNotContain("架空の絵柄モデル", (string)JsonNode.Parse(web.Sent[0].Body)!["messages"]![1]!["content"]!);
        Assert.Null(JsonNode.Parse(web.Sent[0].Body)!["response_format"]); // 形を決められないモデルには、付けない
    }

    /// <summary>18 歳未満を示す言葉は、送らない・受け取っても使わない。</summary>
    [Fact]
    public async Task WordsForMinors_AreNeitherSentNorUsed()
    {
        var (helper, web) = Make(Three);
        await Assert.ThrowsAsync<VeniceException>(() => helper.IdeasAsync("17歳の人の肖像", Setting));
        await Assert.ThrowsAsync<VeniceException>(() => helper.ReviseAsync("portrait, 15 years old", "背景を海に", Setting));
        await Assert.ThrowsAsync<VeniceException>(() => helper.TitleAsync("portrait, 15 years old"));
        await Assert.ThrowsAsync<VeniceException>(() => helper.WildcardAsync("who", ["16歳の人"], "増やして"));
        Assert.Empty(web.Sent);

        (helper, _) = Make("""{"ideas":[{"title":"肖像","body":"portrait, 16 years old","note":"","orientation":""},{"title":"灯台","body":"lighthouse","note":"","orientation":""}]}""");
        Assert.Equal("灯台", Assert.Single(await helper.IdeasAsync("肖像", Setting)).Title);
        (helper, _) = Make("""{"title":"肖像","body":"portrait, 16 years old","note":"","orientation":""}""");
        await Assert.ThrowsAsync<VeniceException>(() => helper.ReviseAsync("portrait", "若くして", Setting));
        (helper, _) = Make("""{"add":["person, 16 years old","gardener"],"remove":[],"note":""}""");
        Assert.Equal(["gardener"], (await helper.WildcardAsync("who", ["baker"], "増やして")).Add);
    }

    [Fact]
    public async Task Wildcards_OnlyChangeWhatIsReallyThere()
    {
        var (helper, _) = Make("""{"add":["scarf","COAT","mittens","scarf"],"remove":["hat","知らない語"],"note":"冬らしくしました"}""");
        var plan = await helper.WildcardAsync("clothes", ["coat", "hat", "boots"], "冬の服に");
        Assert.Equal(["scarf", "mittens"], plan.Add);
        Assert.Equal(["hat"], plan.Remove);
        Assert.Equal("冬らしくしました", plan.Note);
        Assert.Equal(["coat", "boots", "scarf", "mittens"], plan.Apply(["coat", "hat", "boots"]));
        (helper, _) = Make("""{"add":["coat"],"remove":[],"note":""}""");
        await Assert.ThrowsAsync<VeniceException>(() => helper.WildcardAsync("clothes", ["coat"], "増やして"));
    }

    [Theory]
    [InlineData(401, """{"error":"Authentication failed"}""", "鍵が違います")]
    [InlineData(402, """{"error":"Insufficient balance"}""", "残高")]
    [InlineData(404, """{"error":{"message":"model not found"}}""", "モデルが")]
    [InlineData(422, """{"error":"CONTENT_POLICY_VIOLATION"}""", "断りました")]
    [InlineData(400, """{"error":{"message":"架空の理由"}}""", "架空の理由")]
    [InlineData(503, "<html>", "Venice の側")]
    public async Task Refusals_AreExplained(int status, string body, string expected)
    {
        using var client = new VeniceClient(() => "test-key", new Fake((_, _) => ((HttpStatusCode)status, body)));
        var e = await Assert.ThrowsAsync<VeniceException>(() => client.CheckAsync());
        Assert.Contains(expected, e.Message);
        Assert.DoesNotContain("test-key", e.Message);
    }

    [Fact]
    public async Task NoKey_SendsNothing()
    {
        var web = new Fake((_, _) => (HttpStatusCode.OK, "{}"));
        foreach (var key in new[] { null, "", "鍵 です", "a\nb" })
        {
            using var client = new VeniceClient(() => key, web);
            await Assert.ThrowsAsync<VeniceException>(() => client.ModelsAsync());
        }
        Assert.Empty(web.Sent);
    }

    [Fact]
    public async Task BrokenAnswers_AreNotUsed()
    {
        foreach (var (content, finish) in new[] { ("", "stop"), ("できません", "stop"), ("{\"ideas\":[", "stop"), (Three, "length"), ("{}", "stop") })
        {
            using var client = new VeniceClient(() => "test-key", new Fake((_, _) => (HttpStatusCode.OK, Says(content, finish))));
            await Assert.ThrowsAsync<VeniceException>(() => new PromptHelper(client, new VeniceSettings { Model = "fake-model" }).IdeasAsync("灯台", Setting));
        }
    }

    [Fact]
    public async Task Models_ListPrivateOnesFirst()
    {
        using var client = new VeniceClient(() => "test-key", new Fake((r, _) => (HttpStatusCode.OK, r.RequestUri!.AbsolutePath.EndsWith("traits", StringComparison.Ordinal) ? """{"data":{"default":"b"}}""" : """
            {"data":[{"id":"a","model_spec":{"name":"A","privacy":"anonymized","pricing":{"output":{"usd":0.5}}}},
            {"id":"b","model_spec":{"name":"B","privacy":"private","uncensored":true,"capabilities":{"supportsResponseSchema":true},"pricing":{"input":{"usd":0.2},"output":{"usd":0.9}}}},
            {"id":"c","model_spec":{"name":"C","privacy":"private","offline":true}},{"id":"d","model_spec":{"privacy":"private","pricing":{"output":{"usd":0.3}}}}]}
            """)));
        var models = await client.ModelsAsync();
        Assert.Equal(["d", "b", "a"], models.Select(m => m.Id));
        Assert.Equal("B・内容を残さない・制限が少ない・$0.9・Veniceのおすすめ", CreateSettings.Describe(models[1]));
        Assert.True(models[1].HasSchema);
    }

    [Fact]
    public async Task Check_TellsWhatIsLeft()
    {
        using var client = new VeniceClient(() => "test-key", new Fake((_, _) => (HttpStatusCode.OK, """{"data":{"accessPermitted":true,"balances":{"USD":12.345,"DIEM":"0"}}}""")));
        Assert.Equal("使えます（残高 USD 12.35・DIEM 0）", await client.CheckAsync());
    }
}
