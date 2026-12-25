using System.IO;
using MediaShelf.App.Services;
using MediaShelf.App.ViewModels;
using MediaShelf.App.Views;
using MediaShelf.Core.Bundles;
using MediaShelf.Data;
using MediaShelf.Platform;
using MediaShelf.Scanning;

namespace MediaShelf.Tests;

/// <summary>
/// ツール › はじめの準備（試し）（2026-12-25 ユーザー決定「今はテスト用にツールにウィザードを入れて、そこで試せる形に」）。
/// 分け方そのものは BundlePlannerTests。ここでは、段の進み方・選び直し・覚えること・ファイルとライブラリを変えないことを見る。
/// </summary>
[Collection(ViewCollection.Name)]
public sealed class LibrarySetupTests : IDisposable
{
    private readonly TempDirectory _temp = new();
    private readonly FakeVolumeCatalog _volumes = new();
    private readonly Dialogs _dialogs = new();
    private readonly LibraryService _library;

    public LibrarySetupTests()
    {
        _volumes.Set("vol-e", _temp.Combine("E"));
        var database = new CatalogDatabase(_temp.Combine("data", "library.db"));
        database.Migrate();
        _library = new LibraryService(new CatalogStore(database), _volumes, new DirectoryWalker(new ZipInspector()));
        foreach (var path in new[]
        {
            @"動画\artist_架空\朝の話.mp4", @"動画\artist_架空\夜の話.mp4", @"動画\artist_仮名\海.mp4", @"動画\artist_見本\山.mp4",
            @"録りだめ\あさ.mp4", @"録りだめ\ひる.mp4", @"録りだめ\よる.mp4", @"@tmp\試し.mp4",
        })
            Write(_temp.Combine("E", "作品"), path);
        _library.AddRoot(_temp.Combine("E", "作品"));
        _library.ScanRoot(_library.GetRoots().Single());
    }

    public void Dispose() => _temp.Dispose();

    private static void Write(string folder, string path)
    {
        var full = Path.Combine(folder, path);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllBytes(full, [1, 2, 3, 4]);
    }

    private ShellViewModel Shell()
    {
        var shell = new ShellViewModel(_library, new ShellFileOpener(_ => null), _dialogs, settings: new ViewSettingsStore(_temp.Combine("data", "settings.json")), dataDirectory: _temp.Combine("data"));
        shell.Reload();
        return shell;
    }

    private static async Task<LibrarySetupViewModel> OpenAsync(ShellViewModel shell)
    {
        shell.SelectedNav = shell.NavItems.Single(n => n.IsLibrarySetup);
        Assert.True(shell.IsLibrarySetupPage);
        Assert.False(shell.IsPlaceholderPage);
        await shell.LibrarySetupLoading;
        return shell.LibrarySetup;
    }

    private static string Titles(LibrarySetupViewModel setup) => string.Join(" ", setup.Cards.Select(c => c.Title).Order(StringComparer.Ordinal));

    private string FilesNow() => string.Join("\n", Directory.EnumerateFiles(_temp.Combine("E"), "*", SearchOption.AllDirectories).Order().Select(f => $"{f} {File.GetLastWriteTimeUtc(f):O}"));

    private string WorksNow() => string.Join("\n", _library.ListWorks().OrderBy(w => w.Id).Select(w => $"{w.Id} {w.SourcePath} {w.Title} {w.UpdatedAt:O}"));

    [Fact]
    public void Wizard_GoesThroughTheSteps_AndChangesNothing() => UiThread.Run(async () =>
    {
        var (files, works) = (FilesNow(), WorksNow());
        var setup = await OpenAsync(Shell());

        // 1 段目: 登録したフォルダーから始まる
        Assert.Equal([_temp.Combine("E", "作品")], setup.Folders.Select(f => f.Path));
        Assert.Equal("動画 8 本", setup.Folders[0].Note);
        Assert.Equal(["入れるフォルダー", "出さないフォルダー", "名前の付け方", "できあがり"], setup.Steps.Select(s => s.Label));

        // 2 段目: 「@tmp」は候補に挙げるだけで、印は自分で付ける
        setup.NextCommand.Execute(null);
        var skip = Assert.Single(setup.Skips);
        Assert.Equal((_temp.Combine("E", "作品", "@tmp"), false, "1 件"), (skip.Path, skip.IsOn, skip.Count));
        skip.IsOn = true;
        await setup.Working;
        Assert.Same(skip, setup.Skips[0]); // 印を付けただけなら、行はそのまま
        Assert.Equal("動画 8 本", setup.Folders[0].Note);

        // 3 段目: 見つけた付け方の意味
        setup.NextCommand.Execute(null);
        var name = Assert.Single(setup.Names);
        Assert.Equal(("artist_○○", NameMeaning.Person, false), (name.Title, name.Meaning, name.IsUnsure));
        Assert.Equal(["仮名", "架空", "見本"], setup.Readings.Single().Names.Order(StringComparer.Ordinal));

        // 4 段目: 迷った所は上に出し、選ぶと右がすぐ変わる
        setup.NextCommand.Execute(null);
        Assert.Equal("仮名 架空 見本 録りだめ", Titles(setup));
        var unsure = Assert.IsType<SetupQuestionRow>(setup.Parts[0]);
        Assert.Equal(("作品 › 録りだめ", true, "迷いました"), (unsure.Title, unsure.IsUnsure, unsure.Badge));
        Assert.IsType<SetupMoreRow>(setup.Parts[1]);
        unsure.Ways.Single(w => w.Label == "1 つずつ").Choose.Execute(null);
        await setup.Working;
        Assert.Same(unsure, setup.Parts[0]); // 選んだあとも、押した行は動かさない
        Assert.Equal((false, "自分で選びました", true), (unsure.IsUnsure, unsure.Badge, unsure.IsLooking));
        Assert.Equal(("あさ ひる よる", "「録りだめ」の中", true), (Titles(setup), setup.CardsTitle, setup.IsNarrowed));
        setup.WidenCommand.Execute(null);
        Assert.Equal("あさ ひる よる 仮名 架空 見本", Titles(setup));

        // 全部を見る画面: 探す・中を見る・戻る
        setup.NextCommand.Execute(null);
        Assert.Equal((LibrarySetupStep.Result, true, false), (setup.Step, setup.IsResult, setup.NextCommand.CanExecute(null)));
        setup.SearchText = "架";
        await setup.OpenCardCommand.ExecuteAsync(Assert.Single(setup.Cards));
        Assert.Equal(("夜の話 朝の話", "架空"), (Titles(setup), setup.CardsTitle));
        setup.WidenCommand.Execute(null);
        Assert.Equal(6, setup.Cards.Count);

        // 候補になかったフォルダーも、出さないほうに選べる
        await setup.SkipAsync([_temp.Combine("E", "作品", "動画", "artist_仮名"), _temp.Combine("ほか")]);
        Assert.Equal((_temp.Combine("E", "作品", "動画", "artist_仮名"), "自分で選びました", "1 件", true), setup.Skips.Skip(1).Select(s => (s.Path, s.Why, s.Count, s.IsOn)).Single());
        Assert.Equal("あさ ひる よる 架空 見本", Titles(setup));

        await setup.Saving;
        Assert.Equal(files, FilesNow());
        Assert.Equal(works, WorksNow());
        Assert.Single(_library.GetRoots());
    });

    /// <summary>決めたことと段は library-setup.json に残り、次に開いたときも同じ。やり直すと初めに戻る。</summary>
    [Fact]
    public void Choices_AreKept_UntilRestarted() => UiThread.Run(async () =>
    {
        var setup = await OpenAsync(Shell());
        setup.GoTo(LibrarySetupStep.Names);
        setup.Names[0].Ways.Single(w => w.Label == "そのほかの分類").Choose.Execute(null);
        await setup.Working;
        setup.GoTo(LibrarySetupStep.Check);
        Assert.Equal("夜の話 山 朝の話 海 試し 録りだめ", Titles(setup)); // 分類のフォルダーはカードにせず、中を並べる
        await setup.Saving;
        Assert.True(File.Exists(_temp.Combine("data", "library-setup.json")));

        var again = await OpenAsync(Shell());
        Assert.Equal((LibrarySetupStep.Check, "夜の話 山 朝の話 海 試し 録りだめ"), (again.Step, Titles(again)));

        _dialogs.Answer = false;
        await again.RestartCommand.ExecuteAsync(null);
        Assert.Equal(LibrarySetupStep.Check, again.Step);
        _dialogs.Answer = true;
        await again.RestartCommand.ExecuteAsync(null);
        Assert.Equal(LibrarySetupStep.Folders, again.Step);
        Assert.Equal(NameMeaning.Person, again.Names[0].Meaning);
        await again.Saving;
        File.WriteAllText(_temp.Combine("data", "library-setup.json"), "{ 壊れた");
        Assert.Equal(LibrarySetupStep.Folders, (await OpenAsync(Shell())).Step);
    });

    /// <summary>登録していないフォルダーも、登録せずに試せる。中のフォルダーと外のフォルダーを両方入れても、二重に数えない。</summary>
    [Fact]
    public void UnregisteredFolder_CanBeTried_WithoutRegistering() => UiThread.Run(async () =>
    {
        foreach (var path in new[] { "星の駅 01.mp4", "星の駅 02.mp4", "星の駅 03.mp4", "ひとつだけ.mp4", @".thumbnails\1.jpg" })
            Write(_temp.Combine("E", "置き場"), path);
        var setup = await OpenAsync(Shell());
        await setup.RemoveFolderCommand.ExecuteAsync(setup.Folders[0]);
        Assert.False(setup.NextCommand.CanExecute(null)); // 1 つもなければ進めない

        _dialogs.Picks = [_temp.Combine("E", "置き場")];
        await setup.AddFoldersCommand.ExecuteAsync(null);
        Assert.StartsWith("動画 4 本・画像 1 枚（ライブラリには登録していません", setup.Folders[0].Note, StringComparison.Ordinal);
        Assert.True(Assert.Single(setup.Skips).IsOn); // 縮小した写しには、先に印
        setup.NextCommand.Execute(null);
        Assert.Equal(["入れるフォルダー", "出さないフォルダー", "できあがり"], setup.Steps.Select(s => s.Label)); // 付け方が見つからなければ、その段は出ない
        setup.NextCommand.Execute(null);
        Assert.Equal((LibrarySetupStep.Check, "ひとつだけ 星の駅"), (setup.Step, Titles(setup)));
        setup.BackCommand.Execute(null);
        Assert.Equal(LibrarySetupStep.Skips, setup.Step);
        Assert.Single(_library.GetRoots());

        _dialogs.Picks = [_temp.Combine("E", "置き場", ".thumbnails")];
        await setup.AddFoldersCommand.ExecuteAsync(null);
        Assert.Single(setup.Folders); // もう入っているフォルダーの中
        _dialogs.Picks = [_temp.Combine("E")];
        await setup.AddFoldersCommand.ExecuteAsync(null);
        Assert.Equal([_temp.Combine("E")], setup.Folders.Select(f => f.Path)); // 外のフォルダーを入れたら、中のものはそこに含める
        Assert.StartsWith("動画 12 本", setup.Folders[0].Note, StringComparison.Ordinal);
    });

    /// <summary>作品を隠したとき（コレクションの鍵）は、前のカードを残さない。切ると、サイドバーから消える。</summary>
    [Fact]
    public void HiddenWorks_AreForgotten_AndTheFeatureCanBeTurnedOff() => UiThread.Run(async () =>
    {
        var shell = Shell();
        var setup = await OpenAsync(shell);
        setup.GoTo(LibrarySetupStep.Result);
        Assert.NotEmpty(setup.Cards);
        setup.Forget();
        Assert.Equal((0, 0), (setup.Cards.Count, setup.Parts.Count));
        await setup.ShowAsync();
        Assert.NotEmpty(setup.Cards);

        Assert.True(shell.SetFeature(MediaShelf.Core.Features.Feature.LibrarySetup, false));
        Assert.DoesNotContain(shell.NavView.Cast<NavItem>(), n => n.IsLibrarySetup);
    });

    /// <summary>画面を描く: 見えている段のカードだけを作り、どの段でもボタンが同じ所にある。</summary>
    [Fact]
    public void Page_DrawsOnlyTheVisibleCards() => UiThread.Run(async () =>
    {
        for (var i = 0; i < 400; i++)
            Write(_temp.Combine("E", "たくさん"), $@"{i:000} 番\{(char)('あ' + i % 40)}{i}.mp4");
        var shell = Shell();
        var setup = await OpenAsync(shell);
        await setup.AddAsync([_temp.Combine("E", "たくさん")]);
        setup.GoTo(LibrarySetupStep.Result);
        Assert.True(setup.Cards.Count > 400);
        var page = new LibrarySetupPage { DataContext = shell };
        UiThread.Layout(page, 1100, 700);
        var drawn = Parts<BundleArt>(page).ToList();
        Assert.InRange(drawn.Count, 12, 80);
        Assert.All(drawn, a => Assert.True(a.ActualWidth > 100 && a.ActualHeight > 60));
    });

    private static IEnumerable<T> Parts<T>(System.Windows.DependencyObject root) where T : System.Windows.DependencyObject
    {
        for (var i = 0; i < System.Windows.Media.VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = System.Windows.Media.VisualTreeHelper.GetChild(root, i);
            if (child is T found)
                yield return found;
            foreach (var inner in Parts<T>(child))
                yield return inner;
        }
    }

    private sealed class Dialogs : IDialogService
    {
        public IReadOnlyList<string> Picks { get; set; } = [];

        public bool Answer { get; set; } = true;

        public string? PickFolder(string title) => null;

        public IReadOnlyList<string> PickFolders(string title) => Picks;

        public string? PromptRename(string heading, string currentName, string? extension, Func<string, RenamePreview> preview) => null;

        public bool Confirm(string heading, string message, IReadOnlyList<string> details, string confirmText) => Answer;
    }
}
