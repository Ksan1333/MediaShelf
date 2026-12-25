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

    private static string Chosen(SetupSortRow row) => row.Ways.Single(w => w.IsSelected).Label;

    private static void Choose(IEnumerable<SetupWay> ways, string label) => ways.Single(w => w.Label == label).Choose.Execute(null);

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
        Assert.Equal(["入れるフォルダー", "出さないフォルダー", "名前の付け方", "種類", "さらに分ける", "できあがり"], setup.Steps.Select(s => s.Label));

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
        Assert.Equal(("artist_○○", "作った人・出ている人", false, "3 フォルダー・4 件"), (name.Title, Chosen(name), name.IsUnsure, name.Count));
        Assert.True(name.IsLooking);
        Assert.Equal(["artist_仮名|名前は「仮名」・動画 1 本|海|作った人・出ている人", "artist_架空|名前は「架空」・動画 2 本|朝の話、夜の話|作った人・出ている人", "artist_見本|名前は「見本」・動画 1 本|山|作った人・出ている人"],
            setup.Lines.Select(l => $"{l.Name}|{l.Note}|{string.Join('、', l.Files.Split('、').Order(StringComparer.Ordinal).Reverse())}|{l.Chosen}").Order(StringComparer.Ordinal));

        // 種類の段: 今のメディアの設定から選んである
        setup.NextCommand.Execute(null);
        Assert.Equal((LibrarySetupStep.Kinds, true), (setup.Step, setup.IsKinds));
        Assert.All(setup.KindRows, r => Assert.Equal("中身で決める", Chosen(r)));

        // さらに分ける段: 何も選ばずに通り過ぎられる
        setup.NextCommand.Execute(null);
        Assert.Equal((LibrarySetupStep.Splits, true, true), (setup.Step, setup.ShowsSplits, setup.HasNoSplits));

        // できあがり: 迷った所は上に出し、選ぶと右がすぐ変わる
        setup.NextCommand.Execute(null);
        Assert.Equal("仮名 架空 見本 録りだめ", Titles(setup));
        Assert.IsType<SetupShapeRow>(setup.Parts[0]);
        var unsure = Assert.IsType<SetupQuestionRow>(setup.Parts[1]);
        Assert.Equal(("作品 › 録りだめ", true, "迷いました"), (unsure.Title, unsure.IsUnsure, unsure.Badge));
        Assert.IsType<SetupMoreRow>(setup.Parts[2]);
        unsure.Ways.Single(w => w.Label == "1 つずつ").Choose.Execute(null);
        await setup.Working;
        Assert.Same(unsure, setup.Parts[1]); // 選んだあとも、押した行は動かさない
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
        Assert.Equal("作った人・出ている人", Chosen(again.Names[0]));
        await again.Saving;
        File.WriteAllText(_temp.Combine("data", "library-setup.json"), "{ 壊れた");
        Assert.Equal(LibrarySetupStep.Folders, (await OpenAsync(Shell())).Step);
    });

    /// <summary>
    /// まとめて選んだものと違うフォルダーは、右で 1 つだけ変えられる。絵とファイルの名前も見える（2026-12-25 ユーザー「こういう時に選択できない」「中のファイル例とか見えないと」）。
    /// </summary>
    [Fact]
    public void OneFolder_CanDifferFromTheRest() => UiThread.Run(async () =>
    {
        foreach (var path in new[] { "あおい", "いつき", "うみ", "えま", "おと", "@@商業" }.SelectMany(n => new[] { $@"本\{n}\{n}の本.zip", $@"本\{n}\べつの{n}.zip" }))
            Write(_temp.Combine("E", "棚"), path);
        var shell = Shell();
        var setup = await OpenAsync(shell);
        await setup.AddAsync([_temp.Combine("E", "棚")]);
        setup.GoTo(LibrarySetupStep.Names);
        var (plain, marked) = (setup.Names.Single(n => n.Title == "「本」の中のフォルダー"), setup.Names.Single(n => n.Title == "「@@商業」"));
        Assert.Equal(("決めない", true, "そのほかの分類", false), (Chosen(plain), plain.IsUnsure, Chosen(marked), marked.IsUnsure));
        Assert.Equal("迷ったものが 1 個あります。決めないまま進んでもかまいません", setup.FootNote);
        plain.Look.Execute(null);
        Assert.Equal(("「本」の中のフォルダー", "5 個"), (setup.LinesTitle, setup.LinesCount));

        Choose(plain.Ways, "作った人・出ている人");
        await setup.Working;
        var one = setup.Lines.Single(l => l.Name == "うみ");
        Choose(one.Ways, "そのほかの分類");
        await setup.Working;
        Assert.Same(one, setup.Lines.Single(l => l.Name == "うみ")); // 選んでも、行は作り直さない
        Assert.Equal(("そのほかの分類", true, "自分で選びました。1 個は、別に選んであります。"), (one.Chosen, one.IsOwn, plain.Why));
        Assert.All(setup.Lines.Where(l => l != one), l => Assert.Equal(("作った人・出ている人", false), (l.Chosen, l.IsOwn)));
        setup.SearchText = "うみ";
        Assert.Same(one, Assert.Single(setup.Lines));
        setup.GoTo(LibrarySetupStep.Check);
        Assert.Contains("うみの本", Titles(setup), StringComparison.Ordinal); // 分類にしたものだけ、中の本が並ぶ
        Assert.Contains("あおい", Titles(setup), StringComparison.Ordinal);
        Assert.DoesNotContain("あおいの本", Titles(setup), StringComparison.Ordinal);

        // まとめて選んだものに戻す
        setup.GoTo(LibrarySetupStep.Names);
        plain.Look.Execute(null);
        one = setup.Lines.Single(l => l.Name == "うみ");
        Choose(one.Ways, "おまかせ");
        await setup.Working;
        Assert.Equal(("作った人・出ている人", false, "自分で選びました。"), (one.Chosen, one.IsOwn, plain.Why));
        Assert.DoesNotContain(one.Ways, w => w.Label == "おまかせ");

        // 絵は、左の札にも右の行にも出る
        var page = new LibrarySetupPage { DataContext = shell };
        UiThread.Layout(page, 1000, 900);
        Assert.Equal(setup.Names.Count + setup.Lines.Count, Parts<BundleArt>(page).Count(a => a.ActualWidth > 0));
    });

    /// <summary>種類: フォルダーごと・名前の言葉ごと・1 つずつ選べ、最後の画面で絞れる。選んだ種類は覚える（2026-12-25 ユーザー「漫画を同人誌とかエロ同人誌とか商業誌とかファンに分けるとき」）。</summary>
    [Fact]
    public void Kinds_AreChosenByFolder_AndNarrowTheCards() => UiThread.Run(async () =>
    {
        foreach (var path in new[] { @"同人\artist_いろは\本1.zip", @"同人\artist_いろは\fantia\絵.png", @"同人\artist_にほへ\本2.zip", @"同人\artist_とちり\本3.zip", @"ほか\あ\本4.zip", @"ほか\い\本5.zip" })
            Write(_temp.Combine("E", "棚"), path);
        var setup = await OpenAsync(Shell());
        await setup.RemoveFolderCommand.ExecuteAsync(setup.Folders[0]);
        await setup.AddAsync([_temp.Combine("E", "棚")]);
        setup.GoTo(LibrarySetupStep.Kinds);
        SetupSortRow Row(string title) => setup.KindRows.Single(r => r.Title == title);
        Assert.Equal(["棚 › ほか", "棚 › 同人", "「fantia」"], setup.KindRows.Select(r => r.Title).OrderBy(t => t[0] == '「').ThenBy(t => t, StringComparer.Ordinal));
        Assert.Equal(("同人誌", "中身で決める", "ファンサイト"), (Chosen(Row("棚 › 同人")), Chosen(Row("棚 › ほか")), Chosen(Row("「fantia」"))));
        Assert.Equal("フォルダーの名前から考えました。分け方：同人誌 3・ファンサイト 1", Row("棚 › 同人").Why);

        // 種類を足して、フォルダー 1 つだけに使う
        _dialogs.Text = "見本の棚";
        await setup.AddKindCommand.ExecuteAsync(null);
        Row("棚 › ほか").Look.Execute(null);
        Assert.Equal(("棚 › ほか の中のフォルダー", "2 個"), (setup.LinesTitle, setup.LinesCount));
        var one = setup.Lines.Single(l => l.Name == "い");
        Choose(one.Ways, "見本の棚");
        await setup.Working;
        Assert.Equal(("見本の棚", true, "中身で決める"), (one.Chosen, one.IsOwn, setup.Lines.Single(l => l.Name == "あ").Chosen));

        setup.GoTo(LibrarySetupStep.Result);
        var all = setup.Cards.Count;
        Assert.Equal($"すべて {all}", setup.KindFilters.Single(f => f.IsSelected).Label);
        setup.KindFilters.Single(f => f.Label == "ファンサイト 1").Choose.Execute(null);
        var card = Assert.Single(setup.Cards);
        Assert.Equal(("いろは", "人・画像 1 枚", "ファンサイト"), (card.Title, card.Note, setup.CardsTitle)); // 同じ人のカードでも、その種類の作品だけ
        await setup.Saving;

        var again = await OpenAsync(Shell());
        Assert.Equal(("いろは", "ファンサイト 1"), (Titles(again), again.KindFilters.Single(f => f.IsSelected).Label));
        again.KindFilters[0].Choose.Execute(null);
        Assert.Equal(all, again.Cards.Count);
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
        Assert.Equal(["入れるフォルダー", "出さないフォルダー", "種類", "さらに分ける", "できあがり"], setup.Steps.Select(s => s.Label)); // 付け方が見つからなければ、その段は出ない
        setup.NextCommand.Execute(null);
        Assert.Equal(LibrarySetupStep.Kinds, setup.Step);
        setup.NextCommand.Execute(null);
        Assert.Equal(LibrarySetupStep.Splits, setup.Step);
        setup.NextCommand.Execute(null);
        Assert.Equal((LibrarySetupStep.Check, "ひとつだけ 星の駅"), (setup.Step, Titles(setup)));
        setup.BackCommand.Execute(null);
        setup.BackCommand.Execute(null);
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

        // 1 つずつ選ぶ段でも、フォルダーの名前を残さない
        setup.GoTo(LibrarySetupStep.Names);
        Assert.NotEmpty(setup.Lines);
        setup.Forget();
        Assert.Equal((0, 0, 0, ""), (setup.Lines.Count, setup.SortRows.Count, setup.KindFilters.Count, setup.LinesTitle));
        await setup.ShowAsync();
        Assert.NotEmpty(setup.Lines);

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
        var drawn = Parts<BundleArt>(page.CardList).ToList();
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

        public string? Text { get; set; }

        public string? PromptText(string heading, string message, string initial, string confirmText, IReadOnlyList<string> suggestions, Func<string, string?> validate) =>
            Text is { } text && validate(text) is null ? text : null;

        public string? PickFolder(string title) => null;

        public IReadOnlyList<string> PickFolders(string title) => Picks;

        public string? PromptRename(string heading, string currentName, string? extension, Func<string, RenamePreview> preview) => null;

        public bool Confirm(string heading, string message, IReadOnlyList<string> details, string confirmText) => Answer;
    }
}
