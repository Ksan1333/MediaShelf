using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json.Nodes;
using MediaShelf.App.Diagnostics;
using MediaShelf.App.Services;
using MediaShelf.App.ViewModels;
using MediaShelf.Core.Platform;
using MediaShelf.Data;
using MediaShelf.Organizing;
using MediaShelf.Scanning;

namespace MediaShelf.Tests;

/// <summary>
/// 外国語のタイトルの翻訳（v0.26.0）と、命名規則の書き間違いの警告・同じ名前になる案。
/// AI は偽のサーバー（HttpMessageHandler）で確かめ、本物の Ollama / LM Studio にはつながない。
/// </summary>
public sealed class TranslationTests : IDisposable
{
    private readonly TempDirectory _temp = new();
    private readonly FakeVolumeCatalog _volumes = new();
    private readonly CatalogDatabase _database;
    private readonly LibraryService _library;
    private readonly string _rootPath;

    public TranslationTests()
    {
        _volumes.Set("vol-e", _temp.Combine("E"));
        _database = new CatalogDatabase(_temp.Combine("data", "library.db"));
        _database.Migrate();
        var journal = new OperationJournal(_temp.Combine("data", "journal", "operations.jsonl"));
        _library = new LibraryService(new CatalogStore(_database), _volumes, new DirectoryWalker(new ZipInspector()), new FakeRecycleBin(), journal);
        _rootPath = DemoLibrary.Create(_temp.Combine("E"));
        // 架空の外国語のタイトル
        File.WriteAllBytes(Path.Combine(_rootPath, "10_video", "Star Circle; Morning Light.mp4"), new byte[1000]);
        File.WriteAllBytes(Path.Combine(_rootPath, "10_video", "Star Circle; Silent Forest.mp4"), new byte[1000]);
        _library.AddRoot(_rootPath);
        _library.ScanRoot(_library.GetRoots().Single());
    }

    public void Dispose() => _temp.Dispose();

    // ---- 翻訳辞書 ----

    [Fact]
    public void Dictionary_ParsesLines_AndWarnsAboutMistakes()
    {
        var dictionary = TranslationDictionary.Parse(
            "# メモ\nMorning = 朝\nmorning light ＝ 朝の光\nno equal sign\n = 空\nForest =\nA = B = C\nMorning = 二回目\nBad = a/b\n");

        Assert.Equal(["morning light", "Morning", "Forest", "Bad", "A"], dictionary.Entries.Select(e => e.From));
        Assert.Collection(dictionary.Warnings,
            w => Assert.StartsWith("4 行目: 「=」がありません", w),
            w => Assert.StartsWith("5 行目: 「=」の左", w),
            w => Assert.StartsWith("6 行目: 「Forest」の訳が空です", w),
            w => Assert.StartsWith("7 行目: 「=」が 2 つ以上あります", w),
            w => Assert.StartsWith("8 行目: 「Morning」は 2 行目にもあります", w),
            w => Assert.StartsWith("9 行目: 訳にファイル名に使えない文字", w));
        Assert.Empty(TranslationDictionary.Parse("").Warnings);
    }

    [Fact]
    public void Dictionary_ReplacesLongestFirst_IgnoringCase()
    {
        var dictionary = TranslationDictionary.Parse("Morning = 朝\nMorning Light = 朝の光\n光 = ひかり");

        Assert.Equal("朝の光 と 朝", dictionary.Apply("MORNING LIGHT と morning"));
        Assert.Equal("そのまま", dictionary.Apply("そのまま"));
    }

    [Theory]
    [InlineData("Silent Forest", true)]
    [InlineData("별빛 이야기", true)]
    [InlineData("Звезда", true)]
    [InlineData("架空のRPG", false)]   // かながあるので日本語
    [InlineData("Touhou 架空の弾幕", false)]
    [InlineData("架空作品", false)]    // 漢字だけは訳さない
    [InlineData("第1話 v1", false)]
    public void ForeignText_IsDetected(string text, bool foreign) => Assert.Equal(foreign, ForeignText.IsForeign(text));

    [Fact]
    public void TitleTranslator_UsesTheDictionaryThenRememberedTranslations()
    {
        var translator = new TitleTranslator(TranslationDictionary.Parse("Morning Light = 朝の光"),
            new Dictionary<string, string> { ["Silent Forest"] = "静かな森" });

        Assert.Equal("朝の光", translator.Translate("Morning Light"));
        Assert.Equal("静かな森", translator.Translate("Silent Forest"));
        Assert.Null(translator.Translate("Unknown Song"));
        Assert.Null(translator.Translate("架空の回"));
        Assert.Null(translator.PendingSource("Morning Light"));
        Assert.Null(translator.PendingSource("Silent Forest"));
        Assert.Equal("Unknown Song", translator.PendingSource("Unknown Song"));
    }

    // ---- ローカル AI（偽のサーバー） ----

    [Fact]
    public async Task Ollama_RequestAndReplyShapes()
    {
        var server = new FakeServer(request => request.RequestUri!.AbsolutePath switch
        {
            "/api/tags" => """{"models":[{"name":"qwen3:8b"},{"name":"gemma3:4b"}]}""",
            "/api/chat" => """{"message":{"role":"assistant","content":"<think>考え中</think>\n「静かな森」\n説明"}}""",
            _ => null,
        });
        var ai = new LocalAiTranslator(new HttpClient(server), LocalAiKind.Ollama, "http://localhost:11434/", "qwen3:8b");

        Assert.Equal(["qwen3:8b", "gemma3:4b"], await ai.ListModelsAsync());
        Assert.Equal("静かな森", await ai.TranslateAsync("Silent Forest"));

        var body = JsonNode.Parse(server.Bodies.Last())!;
        Assert.Equal("qwen3:8b", body["model"]!.GetValue<string>());
        Assert.False(body["stream"]!.GetValue<bool>());
        Assert.Equal("Silent Forest", body["messages"]![1]!["content"]!.GetValue<string>());
        Assert.All(server.Uris, uri => Assert.Equal("localhost", uri.Host));
        Assert.Equal("Ollama: qwen3:8b", ai.Engine);
    }

    [Fact]
    public async Task LmStudio_RequestAndReplyShapes()
    {
        var server = new FakeServer(request => request.RequestUri!.AbsolutePath switch
        {
            "/v1/models" => """{"data":[{"id":"local-model"}]}""",
            "/v1/chat/completions" => """{"choices":[{"message":{"content":"\"朝の光\""}}]}""",
            _ => null,
        });
        var ai = new LocalAiTranslator(new HttpClient(server), LocalAiKind.LmStudio, "http://127.0.0.1:1234", "local-model");

        Assert.Equal(["local-model"], await ai.ListModelsAsync());
        Assert.Equal("朝の光", await ai.TranslateAsync("Morning Light"));
        Assert.Equal("local-model", JsonNode.Parse(server.Bodies.Last())!["model"]!.GetValue<string>());
    }

    [Theory]
    [InlineData("http://localhost:11434", true)]
    [InlineData("http://127.0.0.1:1234", true)]
    [InlineData("http://[::1]:1234", true)]
    [InlineData("http://192.168.0.10:11434", false)]
    [InlineData("https://example.com/v1", false)]
    [InlineData("localhost:11434", false)]
    public void Endpoint_IsOnlyThisPc(string url, bool allowed) => Assert.Equal(allowed, LocalAiTranslator.ValidateEndpoint(url) is null);

    [Fact]
    public async Task OutsideEndpoint_IsNeverContacted()
    {
        var server = new FakeServer(_ => "{}");
        var ai = new LocalAiTranslator(new HttpClient(server), LocalAiKind.Ollama, "https://example.com", "m");

        await Assert.ThrowsAsync<LocalAiException>(() => ai.TranslateAsync("Silent Forest"));
        await Assert.ThrowsAsync<LocalAiException>(() => ai.ListModelsAsync());
        Assert.Empty(server.Uris);
    }

    [Fact]
    public async Task ServerErrors_BecomeReadableMessages()
    {
        var down = new LocalAiTranslator(new HttpClient(new FakeServer(_ => throw new HttpRequestException("refused"))), LocalAiKind.Ollama, "http://localhost:11434", "m");
        Assert.StartsWith("AI のサーバーにつなげません", (await Assert.ThrowsAsync<LocalAiException>(() => down.ListModelsAsync())).Message);

        var notFound = new LocalAiTranslator(new HttpClient(new FakeServer(_ => null)), LocalAiKind.Ollama, "http://localhost:11434", "m");
        Assert.Contains("404", (await Assert.ThrowsAsync<LocalAiException>(() => notFound.TranslateAsync("x"))).Message);

        var empty = new LocalAiTranslator(new HttpClient(new FakeServer(_ => """{"message":{"content":"<think>…</think>"}}""")), LocalAiKind.Ollama, "http://localhost:11434", "m");
        Assert.Equal("AI の返事が空でした", (await Assert.ThrowsAsync<LocalAiException>(() => empty.TranslateAsync("x"))).Message);
    }

    // ---- 一括命名で訳す ----

    [Fact]
    public void Naming_TranslatesTheTitle_AndKeepsTheOriginalInItsOwnToken()
    {
        var work = _library.ListWorks().Single(w => w.SourcePath == @"10_video\Star Circle; Morning Light.mp4");
        var translator = new TitleTranslator(TranslationDictionary.Parse("Morning Light = 朝の光"), new Dictionary<string, string>());

        Assert.Equal("Star Circle - Morning Light", NamingTemplates.Propose(work).ProposedName);
        var rules = NamingRules.Default.WithTranslator(translator);
        var translated = NamingTemplates.Propose(work, rules);
        Assert.Equal("Star Circle - 朝の光", translated.ProposedName);
        Assert.Equal("タイトルを訳した案（原題: Morning Light）", translated.Note);
        Assert.Equal("朝の光 (Morning Light)", NamingTemplates.Propose(work, rules.With(NamingRuleKind.Video, "{タイトル} <({原題})>")).ProposedName);
        // 日本語の題は訳さない
        var japanese = _library.ListWorks().Single(w => w.SourcePath == @"10_video\星見サークル; 夜明けの記録.mp4");
        Assert.Null(NamingTemplates.Propose(japanese, rules).Note);
    }

    [Fact]
    public async Task NamingPage_TranslatesWithTheDictionary_ThenWithTheLocalAi()
    {
        var settings = new ViewSettingsStore(_temp.Combine("data", "settings.json"));
        var server = new FakeServer(request => request.RequestUri!.AbsolutePath == "/api/chat"
            ? """{"message":{"content":"静かな森"}}""" : null);
        var shell = new ShellViewModel(_library, new Opener(), new Dialogs(), settings: settings)
        {
            AiTranslatorFactory = (kind, url, model) => new LocalAiTranslator(new HttpClient(server), kind, url, model),
        };
        shell.Reload();
        shell.SelectedNav = shell.NavItems.Single(n => n.IsNaming);
        await shell.NamingLoadTask;
        Assert.False(shell.HasPendingTranslations);

        shell.TranslateTitles = true;
        shell.TranslationDictionaryText = "Morning Light = 朝の光";
        await shell.NamingLoadTask;
        Assert.Contains(shell.NamingRows, r => r.TargetName == "Star Circle - 朝の光");
        Assert.Equal(1, shell.PendingTranslationCount); // Silent Forest
        Assert.False(shell.TranslateWithAiCommand.CanExecute(null) && shell.AiModel.Length > 0);

        shell.AiModel = "qwen3:8b";
        await shell.TranslateWithAiCommand.ExecuteAsync(null);
        await shell.NamingLoadTask;

        Assert.Contains(shell.NamingRows, r => r.TargetName == "Star Circle - 静かな森");
        Assert.Equal(0, shell.PendingTranslationCount);
        Assert.Equal(1, shell.RememberedTranslationCount);
        Assert.Equal("静かな森", _library.GetTranslations()["Silent Forest"]);
        Assert.Single(server.Bodies); // 辞書で訳せたものは送らない
        Assert.DoesNotContain("Morning", server.Bodies.Single());

        var saved = settings.Load();
        Assert.True(saved.TranslateTitles);
        Assert.Equal("Morning Light = 朝の光", saved.TranslationDictionary);
        Assert.Equal("qwen3:8b", saved.AiModel);

        // 覚えた訳を消すと、また訳していないものになる
        await shell.ClearTranslationsCommand.ExecuteAsync(null);
        await shell.NamingLoadTask;
        Assert.Empty(_library.GetTranslations());
        Assert.Equal(1, shell.PendingTranslationCount);
    }

    [Fact]
    public async Task NamingPage_AiFailure_StopsAndSaysWhy()
    {
        var shell = new ShellViewModel(_library, new Opener(), new Dialogs())
        {
            AiTranslatorFactory = (kind, url, model) => new LocalAiTranslator(new HttpClient(new FakeServer(_ => throw new HttpRequestException("refused"))), kind, url, model),
        };
        shell.Reload();
        shell.SelectedNav = shell.NavItems.Single(n => n.IsNaming);
        await shell.NamingLoadTask;
        shell.TranslateTitles = true;
        await shell.NamingLoadTask;
        Assert.Equal(2, shell.PendingTranslationCount);

        shell.AiModel = "m";
        await shell.TranslateWithAiCommand.ExecuteAsync(null);

        Assert.StartsWith("AI の翻訳を止めました（0 件は訳しました）", shell.StatusText);
        Assert.False(shell.IsTranslating);
        Assert.Empty(_library.GetTranslations());
    }

    [Fact]
    public void AiKind_SwitchesTheDefaultUrl_ButKeepsAnEditedOne()
    {
        var shell = new ShellViewModel(_library, new Opener(), new Dialogs());
        Assert.Equal("http://localhost:11434", shell.AiUrl);

        shell.SetAiKindCommand.Execute("LmStudio");
        Assert.Equal("http://localhost:1234", shell.AiUrl);
        Assert.True(shell.IsAiLmStudio);

        shell.AiUrl = "http://127.0.0.1:5000";
        shell.SetAiKindCommand.Execute("Ollama");
        Assert.Equal("http://127.0.0.1:5000", shell.AiUrl);

        shell.AiUrl = "http://192.168.0.2:11434";
        Assert.True(shell.HasAiUrlError);
    }

    [Fact]
    public void Translations_AreStoredInTheCatalog()
    {
        _library.SetTranslation("Silent Forest", "静かな森", "Ollama: m");
        _library.SetTranslation("Silent Forest", "しずかな森", "Ollama: m");
        Assert.Equal("しずかな森", Assert.Single(_library.GetTranslations()).Value);
        _library.ClearTranslations();
        Assert.Empty(_library.GetTranslations());
    }

    // ---- 命名規則の書き間違いの警告 ----

    [Fact]
    public void DefaultTemplates_HaveNoWarnings()
    {
        foreach (var kind in Enum.GetValues<NamingRuleKind>())
            Assert.Empty(NamingTemplates.Warn(NamingRules.Default[kind]));
    }

    [Theory]
    [InlineData("｛作者｝ - {タイトル}", "全角の「｛ ｝」")]
    [InlineData("作者 - {タイトル}", "「作者」が { } で囲まれていません")]
    [InlineData("{作者}{タイトル}", "部分が区切りなしで続いています")]
    [InlineData("{作者} - {日付}", "{タイトル} など作品ごとに違う部分がない")]
    [InlineData("{タイトル} (体験版", "「(」と「)」の数が合いません")]
    [InlineData("{作者}  -  {タイトル}", "空白が 2 つ続いています")]
    [InlineData("{タイトル} ", "先頭・末尾の空白")]
    public void TemplateMistakes_AreWarned(string template, string expected) =>
        Assert.Contains(NamingTemplates.Warn(template), w => w.Contains(expected, StringComparison.Ordinal));

    [Fact]
    public void BrokenTemplates_AreErrorsNotWarnings() => Assert.Empty(NamingTemplates.Warn("{作者 - {タイトル}"));

    [Theory]
    [InlineData("{作者}{タイトル}", "部分が区切りなしで続いています")]
    [InlineData("作者_{タイトル}", "「作者」が { } で囲まれていません")]
    [InlineData("録画_最新", "部分も {_} もない")]
    public void PatternMistakes_AreWarned(string pattern, string expected) =>
        Assert.Contains(NamingTemplates.WarnPattern(pattern), w => w.Contains(expected, StringComparison.Ordinal));

    [Fact]
    public void PatternWithAnyPart_IsFine() => Assert.Empty(NamingTemplates.WarnPattern("{作者}_{タイトル}_{_}"));

    [Fact]
    public void CustomRuleMistakes_AreWarned()
    {
        var broad = new CustomNamingRule("広い", "Video", "", "", "", "", "{作者} - {タイトル}");
        var narrow = new CustomNamingRule("狭い", "Video", "mp4", "録画", "", "", "{タイトル}");
        Assert.Contains(NamingTemplates.WarnCustom(narrow, [broad]), w => w.Contains("上の規則「広い」が先に当たる", StringComparison.Ordinal));
        Assert.DoesNotContain(NamingTemplates.WarnCustom(broad, [narrow]), w => w.Contains("上の規則", StringComparison.Ordinal));

        var unused = new CustomNamingRule("未使用", "Video", "*.mp4", "", "", "{作者}_{_}", "{元の名前}");
        var warnings = NamingTemplates.WarnCustom(unused, []);
        Assert.Contains(warnings, w => w.Contains("「*」は要りません", StringComparison.Ordinal));
        Assert.Contains(warnings, w => w.Contains("{作者}）を、新しい名前の形で使っていません", StringComparison.Ordinal));
        Assert.Contains(NamingTemplates.WarnCustom(new("全角", "Video", Template: "｛タイトル｝ {作者}"), []), w => w.StartsWith("新しい名前の形: 全角", StringComparison.Ordinal));
    }

    [Fact]
    public async Task CustomRuleRows_ShowWarningsAndMatchCounts()
    {
        var shell = new ShellViewModel(_library, new Opener(), new Dialogs(), settings: new ViewSettingsStore(_temp.Combine("data", "settings.json")));
        shell.Reload();
        shell.AddCustomNamingRuleCommand.Execute(null);
        var row = shell.CustomNamingRuleRows.Single();
        row.Media = "Video";
        row.NameContains = "Star Circle";
        row.Template = "{タイトル}";
        await shell.CustomNamingMatchTask;
        Assert.Equal("今のライブラリでこの規則で決まる作品: 2 件", row.MatchText);
        Assert.False(row.HasWarning);

        row.NameContains = "存在しない名前";
        await shell.CustomNamingMatchTask;
        Assert.True(row.HasWarning);
        Assert.Contains("この規則で決まる作品はありません", row.Warning);

        shell.NamingRuleRows.Single(r => r.Info.Kind == NamingRuleKind.Video).Template = "作者 - {タイトル}";
        Assert.True(shell.NamingRuleRows.Single(r => r.Info.Kind == NamingRuleKind.Video).HasWarning);
    }

    // ---- 同じ名前になる案 ----

    [Fact]
    public void ProposalsWithTheSameName_NeedReview()
    {
        var works = _library.ListWorks().Where(w => w.SourcePath.StartsWith(@"10_video\Star Circle", StringComparison.Ordinal)).ToList();
        var rules = NamingRules.Default.With(NamingRuleKind.Video, "{作者}");
        var proposals = NamingTemplates.MarkCollisions(works.Select(w => NamingTemplates.Propose(w, rules)).ToList());

        Assert.Equal(2, proposals.Count);
        Assert.All(proposals, p =>
        {
            Assert.Equal(NamingStatus.NeedsReview, p.Status);
            Assert.Null(p.ProposedName);
            Assert.Equal("ほかの作品と同じ名前「Star Circle」になります（2 件。手で名前を入れてください）", p.Note);
        });
        var distinct = works.Select(w => NamingTemplates.Propose(w)).ToList();
        Assert.Same(distinct, NamingTemplates.MarkCollisions(distinct));
    }

    private sealed class FakeServer(Func<HttpRequestMessage, string?> reply) : HttpMessageHandler
    {
        public List<Uri> Uris { get; } = [];

        public List<string> Bodies { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Uris.Add(request.RequestUri!);
            if (request.Content is not null)
                Bodies.Add(await request.Content.ReadAsStringAsync(cancellationToken));
            return reply(request) is { } json
                ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") }
                : new HttpResponseMessage(HttpStatusCode.NotFound);
        }
    }

    private sealed class Opener : IFileOpener
    {
        public OpenResult Open(string fullPath) => OpenResult.Opened;

        public OpenResult Reveal(string fullPath) => OpenResult.Opened;
    }

    private sealed class Dialogs : IDialogService
    {
        public string? PickFolder(string title) => null;

        public string? PromptRename(string heading, string currentName, string? extension, Func<string, RenamePreview> preview) => null;

        public bool Confirm(string heading, string message, IReadOnlyList<string> details, string confirmText) => true;

        public string? PromptText(string heading, string message, string initial, string confirmText,
            IReadOnlyList<string> suggestions, Func<string, string?> validate) => null;
    }
}
