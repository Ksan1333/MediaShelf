using System.IO;
using MediaShelf.App.Diagnostics;
using MediaShelf.App.Services;
using MediaShelf.App.ViewModels;
using MediaShelf.Core.Catalog;
using MediaShelf.Core.Model;
using MediaShelf.Core.Platform;
using MediaShelf.Data;
using MediaShelf.Organizing;
using MediaShelf.Scanning;

namespace MediaShelf.Tests;

/// <summary>一括命名画面（§5.16。P4-3）。架空ライブラリで、媒体別のテンプレート（§2.4）の改名案と、一覧・1 件ずつの実行を確かめる。</summary>
public sealed class NamingTests : IDisposable
{
    private readonly TempDirectory _temp = new();
    private readonly FakeVolumeCatalog _volumes = new();
    private readonly CatalogDatabase _database;
    private readonly OperationJournal _journal;
    private readonly LibraryService _library;
    private readonly string _rootPath;
    private readonly string _rootId;

    public NamingTests()
    {
        _volumes.Set("vol-e", _temp.Combine("E"));
        _database = new CatalogDatabase(_temp.Combine("data", "library.db"));
        _database.Migrate();
        _journal = new OperationJournal(_temp.Combine("data", "journal", "operations.jsonl"));
        _library = new LibraryService(new CatalogStore(_database), _volumes, new DirectoryWalker(new ZipInspector()), new FakeRecycleBin(), _journal);
        _rootPath = DemoLibrary.Create(_temp.Combine("E"));
        _rootId = _library.AddRoot(_rootPath).Root!.Id;
        _library.ScanRoot(_library.GetRoots().Single());
    }

    public void Dispose() => _temp.Dispose();

    private NamingProposal Propose(string sourcePath) =>
        NamingTemplates.Propose(_library.ListWorks().Single(w => w.SourcePath == sourcePath));

    private string Full(string relative) => Path.Combine(_rootPath, relative);

    [Theory]
    [InlineData(@"70_youtube\27 旅行\20240105 - 架空の旅行記 [abcDEF12345].mp4", NamingRuleKind.YouTube)]
    [InlineData(@"20_anime\架空アニメ\架空アニメ - 01.mkv", NamingRuleKind.Anime)]
    [InlineData(@"30_manga\架空作者 (架空サークル)\202401 架空のまんが 第1巻.zip", NamingRuleKind.Manga)]
    [InlineData(@"40_voice\[RJ00000001] 架空の音声作品", NamingRuleKind.VoiceFolder)]
    [InlineData(@"40_voice\単体\架空サークル - 20240301 - 架空の朗読 [V0001].mp3", NamingRuleKind.VoiceFile)]
    [InlineData(@"50_game\架空のゲーム [RJ00000002] v1.0", NamingRuleKind.Game)]
    [InlineData(@"50_game\架空の体験版.zip", NamingRuleKind.Game)] // 題の一部の「体験版」は外さず、重ねて付けない
    public void AlreadyFollowingTheRule_IsConforming(string sourcePath, NamingRuleKind rule)
    {
        var proposal = Propose(sourcePath);

        Assert.Equal(NamingStatus.Conforming, proposal.Status);
        Assert.Equal(rule, proposal.RuleKind);
        Assert.Equal(proposal.CurrentName, proposal.ProposedName);
    }

    [Fact]
    public void SingleVideo_ProposesAuthorDashTitle_WithColoredParts()
    {
        var proposal = Propose(@"10_video\星見サークル; 夜明けの記録.mp4");

        Assert.Equal(NamingStatus.Proposed, proposal.Status);
        Assert.Equal("星見サークル - 夜明けの記録", proposal.ProposedName);
        Assert.Equal([NamePart.Author, NamePart.Literal, NamePart.Title], proposal.Segments.Select(s => s.Part));
    }

    [Fact]
    public void TrialGame_KeepsTheTitleAndMarksTheTrial()
    {
        var proposal = Propose(@"50_game\架空のRPG 体験版");

        Assert.Equal(NamingStatus.Proposed, proposal.Status);
        Assert.Equal("架空のRPG (体験版)", proposal.ProposedName);
    }

    [Theory]
    [InlineData(@"10_video\ABC-123 架空の品番作品 (1).mp4", "作者がわかりません")]
    [InlineData(@"30_manga\架空作者 (架空サークル)\架空の画集.pdf", "年月がわかりません")]
    public void MissingParts_NeedReview_WithoutAGuessedName(string sourcePath, string note)
    {
        var proposal = Propose(sourcePath);

        Assert.Equal(NamingStatus.NeedsReview, proposal.Status);
        Assert.Null(proposal.ProposedName);
        Assert.Equal(note, proposal.Note);
    }

    [Fact]
    public void RjZipAudio_KeepsItsName_ByDefault()
    {
        // 2026-10-29 ユーザー決定: RJ 番号の ZIP の音声作品は名前を変えない
        var proposal = Propose(@"40_voice\RJ00000004.zip");

        Assert.Equal(NamingStatus.Excluded, proposal.Status);
        Assert.Equal(NamingRuleKind.VoiceZip, proposal.RuleKind);
        Assert.Null(proposal.ProposedName);
    }

    [Fact]
    public void CustomTemplate_IsUsed_AndOptionalGroupsDropWhenMissing()
    {
        var work = _library.ListWorks().Single(w => w.SourcePath == @"10_video\星見サークル; 夜明けの記録.mp4");
        var rules = NamingRules.Default.With(NamingRuleKind.Video, "{タイトル}（{作者}）< [{ID}]>");

        var proposal = NamingTemplates.Propose(work, rules);

        Assert.Equal(NamingStatus.Proposed, proposal.Status);
        Assert.Equal("夜明けの記録（星見サークル）", proposal.ProposedName);
        Assert.Equal("動画: {タイトル}（{作者}）< [{ID}]>", proposal.Rule);
    }

    [Fact]
    public void CustomTemplate_RequiredPartMissing_NeedsReview()
    {
        var work = _library.ListWorks().Single(w => w.SourcePath == @"10_video\星見サークル; 夜明けの記録.mp4");

        var proposal = NamingTemplates.Propose(work, NamingRules.Default.With(NamingRuleKind.Video, "{日付} {タイトル}"));

        Assert.Equal(NamingStatus.NeedsReview, proposal.Status);
        Assert.Equal("日付がわかりません", proposal.Note);
    }

    [Fact]
    public void EmptyTemplate_KeepsTheName()
    {
        var work = _library.ListWorks().Single(w => w.SourcePath == @"10_video\星見サークル; 夜明けの記録.mp4");

        var proposal = NamingTemplates.Propose(work, NamingRules.Default.With(NamingRuleKind.Video, ""));

        Assert.Equal(NamingStatus.Excluded, proposal.Status);
    }

    [Theory]
    [InlineData("{作者} - {タイトル}", null)]
    [InlineData("", null)]
    [InlineData("{作者 - {タイトル}", "「{作者 - {タイトル}」は使えません")]
    [InlineData("{作者} - {題名}", "「{題名}」は使えません")]
    [InlineData("{作者}: {タイトル}", "「:」はファイル名に使えません")]
    [InlineData("{タイトル}< [{ID}]", "「<」に対応する「>」がありません")]
    [InlineData("{タイトル}<<{ID}>>", "「<」の中に「<」は入れられません")]
    [InlineData("タイトル", "{タイトル} などの部分を 1 つ以上入れてください")]
    public void Validate_ExplainsWhatIsWrong(string template, string? error)
    {
        var result = NamingTemplates.Validate(template);

        if (error is null)
            Assert.Null(result);
        else
            Assert.StartsWith(error, result);
    }

    [Fact]
    public void Rules_RoundTripThroughSettings_AndIgnoreBrokenValues()
    {
        var rules = NamingRules.Default.With(NamingRuleKind.Manga, "{タイトル} {年月}");

        var saved = rules.ToSaved();
        var restored = NamingRules.From(new Dictionary<string, string>(saved) { ["Game"] = "{壊れた", ["Unknown"] = "{タイトル}" });

        Assert.Equal(["Manga"], saved.Keys);
        Assert.Equal("{タイトル} {年月}", restored[NamingRuleKind.Manga]);
        Assert.Equal(NamingRules.Default[NamingRuleKind.Game], restored[NamingRuleKind.Game]);
    }

    [Fact]
    public void Example_UsesFictionalValues()
    {
        Assert.Equal("架空作者 - 架空のタイトル", NamingTemplates.Example(NamingRuleKind.Video, "{作者} - {タイトル}"));
        Assert.Equal("架空のタイトル [RJ01234567] v1.0", NamingTemplates.Example(NamingRuleKind.Game, NamingRules.Default[NamingRuleKind.Game]));
    }

    [Fact]
    public void SettingsRow_SavesValidTemplates_AndRefreshesTheProposals()
    {
        var settings = new ViewSettingsStore(_temp.Combine("data", "settings.json"));
        var shell = new ShellViewModel(_library, new Opener(), new Dialogs(), settings: settings);
        shell.Reload();
        var row = shell.NamingRuleRows.Single(r => r.Info.Kind == NamingRuleKind.Video);

        row.Template = "{作者}: {タイトル}"; // 使えない文字
        Assert.True(row.HasError);
        Assert.Null(settings.Load().NamingTemplates);

        row.Template = "{タイトル} - {作者}";
        Assert.False(row.HasError);
        Assert.Equal("架空のタイトル - 架空作者", row.Example);
        Assert.Equal("{タイトル} - {作者}", settings.Load().NamingTemplates!["Video"]);
        shell.LoadNaming();
        Assert.Contains(shell.NamingRows, r => r.TargetName == "夜明けの記録 - 星見サークル");

        row.ResetCommand.Execute(null);
        Assert.True(row.IsDefault);
        Assert.Null(settings.Load().NamingTemplates);
        Assert.Equal("{作者} - {タイトル}", new ShellViewModel(_library, new Opener(), new Dialogs(), settings: settings).NamingRuleRows.Single(r => r.Info.Kind == NamingRuleKind.Video).Template);
    }

    [Fact]
    public void Pictures_AreExcluded()
    {
        var picture = _library.ListWorks().First(w => w.Kind is MediaKind.Image or MediaKind.Photo);

        Assert.Equal(NamingStatus.Excluded, NamingTemplates.Propose(picture).Status);
    }

    [Fact]
    public async Task List_AppliesTheCheckedProposals_WithTheSubtitle_AndDropsThemFromTheList()
    {
        var dialogs = new Dialogs();
        var shell = Shell(dialogs);
        Assert.True(shell.IsNamingPage);
        Assert.Contains("規則どおり", shell.NamingSummary);
        var video = shell.NamingRows.Single(r => r.CurrentName == "星見サークル; 夜明けの記録");
        foreach (var other in shell.NamingRows.Where(r => r != video))
            other.IsChecked = false;

        await shell.ApplyCheckedNamingCommand.ExecuteAsync(null);

        Assert.True(File.Exists(Full(@"10_video\星見サークル - 夜明けの記録.mp4")));
        Assert.True(File.Exists(Full(@"10_video\星見サークル - 夜明けの記録.ja.srt")));
        Assert.False(File.Exists(Full(@"10_video\星見サークル; 夜明けの記録.mp4")));
        Assert.Equal(1, dialogs.Confirmed);
        Assert.DoesNotContain(shell.NamingRows, r => r.Work.Id == video.Work.Id); // 規則どおりになった
        Assert.True(File.Exists(Full(@"50_game\架空のRPG 体験版\RPG.exe"))); // チェックしていないものは変えない
        Assert.Contains(_journal.ReadAll(), e => e.Operation == "rename" && e.State == "done");
    }

    [Fact]
    public async Task List_ReviewRow_CanBeNamedByHand()
    {
        var dialogs = new Dialogs { Prompt = "架空作者 - 架空の品番作品" };
        var shell = Shell(dialogs);
        foreach (var row in shell.NamingRows)
            row.IsChecked = false;
        var review = shell.NamingReviewRows.Single(r => r.CurrentName == "ABC-123 架空の品番作品 (1)");
        Assert.False(review.HasTarget);

        shell.EditNamingCommand.Execute(review);
        Assert.True(review.IsChecked);
        await shell.ApplyCheckedNamingCommand.ExecuteAsync(null);

        Assert.True(File.Exists(Full(@"10_video\架空作者 - 架空の品番作品.mp4")));
    }

    [Fact]
    public async Task OneByOne_OkSkipAndEdit()
    {
        var dialogs = new Dialogs { Prompt = "手で決めた名前" };
        var shell = Shell(dialogs);
        shell.IsNamingOneByOne = true;
        var total = shell.NamingRows.Count + shell.NamingReviewRows.Count;
        Assert.Equal($"1 / {total}", shell.NamingProgressText);

        var first = shell.CurrentNaming!;
        shell.NamingSkipCommand.Execute(null);
        Assert.True(File.Exists(Path.Combine(_rootPath, first.Work.SourcePath))); // スキップは変えない
        var second = shell.CurrentNaming!;
        await shell.NamingOkCommand.ExecuteAsync(null);
        Assert.False(File.Exists(Path.Combine(_rootPath, second.Work.SourcePath)));
        Assert.Equal($"3 / {total}", shell.NamingProgressText);

        var third = shell.CurrentNaming!;
        await shell.NamingEditCommand.ExecuteAsync(null);
        var parent = Path.GetDirectoryName(third.Work.SourcePath)!;
        Assert.True(Path.Exists(Path.Combine(_rootPath, parent, "手で決めた名前" + third.Extension)));
    }

    [Fact]
    public async Task KeptFolders_OnlyShowProposals()
    {
        _library.SetFolderSetting(new FolderSetting(_rootId, "50_game", FolderHandling.Keep, null));
        var shell = Shell(new Dialogs());
        var game = shell.NamingRows.Single(r => r.CurrentName == "架空のRPG 体験版");
        Assert.True(game.IsKept);
        Assert.False(game.IsChecked);
        Assert.Contains("保管", game.StatusText);
        game.IsChecked = true; // 画面ではチェックできないが、付いていても実行しない
        foreach (var row in shell.NamingRows.Where(r => r != game))
            row.IsChecked = false;

        Assert.False(shell.ApplyCheckedNamingCommand.CanExecute(null));
        shell.IsNamingOneByOne = true;
        while (shell.CurrentNaming is { } current && current != game)
            shell.NamingSkipCommand.Execute(null);
        await shell.NamingOkCommand.ExecuteAsync(null);

        Assert.True(Directory.Exists(Full(@"50_game\架空のRPG 体験版")));
    }

    [Fact]
    public async Task Targets_FolderAndSelection_AndKind()
    {
        var shell = Shell(new Dialogs());
        shell.SelectedNav = shell.NavItems.Single(n => n.IsFolderBrowser);
        var folder = new FolderItem(new FolderLocation(_rootId, "50_game"), "50_game", 0, 0);

        shell.OpenNamingForFolderCommand.Execute(folder);
        await shell.NamingLoadTask;

        Assert.Equal("対象: フォルダー「50_game」", shell.NamingTargetText);
        Assert.All(shell.NamingRows.Concat(shell.NamingReviewRows), r => Assert.StartsWith(@"50_game\", r.Work.SourcePath));

        shell.SetNamingKindCommand.Execute("マンガ");
        await shell.NamingLoadTask;
        Assert.Empty(shell.NamingRows);

        shell.NamingKind = null;
        shell.SelectedNav = shell.NavItems.First(n => n.IsGallery);
        shell.OpenNamingForWorksCommand.Execute(shell.Works.Single(w => w.Work.SourcePath == @"10_video\星見サークル; 夜明けの記録.mp4"));
        await shell.NamingLoadTask;
        Assert.Equal("対象: 「夜明けの記録」", shell.NamingTargetText);
        Assert.Single(shell.NamingRows);
    }

    [Fact]
    public async Task Rename_IsMirroredOnTheBackup()
    {
        var backup = _temp.Combine("D", "写し");
        Directory.CreateDirectory(Path.Combine(backup, "10_video"));
        File.Copy(Full(@"10_video\星見サークル; 夜明けの記録.mp4"), Path.Combine(backup, @"10_video\星見サークル; 夜明けの記録.mp4"));
        _volumes.Set("vol-d", _temp.Combine("D"));
        Assert.Null(_library.SetBackupPair(_library.GetRoots().Single().Root, backup));
        var shell = Shell(new Dialogs());
        foreach (var row in shell.NamingRows.Where(r => r.CurrentName != "星見サークル; 夜明けの記録"))
            row.IsChecked = false;

        await shell.ApplyCheckedNamingCommand.ExecuteAsync(null);

        Assert.True(File.Exists(Path.Combine(backup, @"10_video\星見サークル - 夜明けの記録.mp4")));
    }

    private ShellViewModel Shell(Dialogs dialogs)
    {
        var shell = new ShellViewModel(_library, new Opener(), dialogs);
        shell.Reload();
        shell.SelectedNav = shell.NavItems.Single(n => n.IsNaming);
        shell.NamingLoadTask.GetAwaiter().GetResult();
        return shell;
    }

    private sealed class Opener : IFileOpener
    {
        public OpenResult Open(string fullPath) => OpenResult.Opened;

        public OpenResult Reveal(string fullPath) => OpenResult.Opened;
    }

    private sealed class Dialogs : IDialogService
    {
        public string? Prompt { get; init; }

        public int Confirmed { get; private set; }

        public string? PickFolder(string title) => null;

        public string? PromptRename(string heading, string currentName, string? extension, Func<string, RenamePreview> preview) => null;

        public bool Confirm(string heading, string message, IReadOnlyList<string> details, string confirmText)
        {
            Confirmed++;
            return true;
        }

        public string? PromptText(string heading, string message, string initial, string confirmText,
            IReadOnlyList<string> suggestions, Func<string, string?> validate) =>
            Prompt is { } text && validate(text) is null ? text : null;
    }
}
