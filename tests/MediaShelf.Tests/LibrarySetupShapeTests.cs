using System.Globalization;
using System.IO;
using MediaShelf.App.Services;
using MediaShelf.App.ViewModels;
using MediaShelf.Core.Catalog;
using MediaShelf.Core.Model;
using MediaShelf.Data;

namespace MediaShelf.Tests;

/// <summary>
/// はじめの準備 › できあがり（2026-12-25 ユーザー「4つとも全部いれよう」）: カードのそろえ方・増えた分の知らせ・足した種類の直し方。
/// 分け方そのものは BundlePlannerTests。名前はすべて架空で、作品のファイルは作らない。
/// </summary>
[Collection(ViewCollection.Name)]
public sealed class LibrarySetupShapeTests : IDisposable
{
    private static readonly RootStatus Root = new(new RootRecord("r", "v", "", "棚", null, null), RootState.Online, @"E:\棚");

    private readonly TempDirectory _temp = new();
    private IReadOnlyList<WorkSummary> _works = [];
    private string? _text;
    private bool _answer = true;
    private string _asked = "";

    public void Dispose() => _temp.Dispose();

    /// <param name="day">12 月の何日に登録したか。</param>
    private static WorkSummary Work(string path, DateTime? shot = null, int day = 1)
    {
        var kind = Path.GetExtension(path) switch { ".mp4" => MediaKind.Video, ".zip" => MediaKind.Manga, _ => MediaKind.Image };
        return new WorkSummary("r|" + path, "r", path, WorkUnit.File, kind, Path.GetFileNameWithoutExtension(path), AgeRating.General, false, null, Availability.Online, 1_000, new DateTime(2026, 8, 3, 0, 0, 0, DateTimeKind.Utc))
        {
            CreatedAt = new DateTime(2026, 12, day, 0, 0, 0, DateTimeKind.Utc),
            Facts = shot is { } at ? [new NameFact(NameFields.ShotAt, at.ToString("s", CultureInfo.InvariantCulture), "test")] : [],
        };
    }

    private static IEnumerable<WorkSummary> Photos(string folder, int year, int month, int count, int day = 1) =>
        Enumerable.Range(0, count).Select(i => Work($@"{folder}\IMG_{year}{month:00}{i:0000}.jpg", new DateTime(year, month, 1 + i % 28), day));

    private async Task<LibrarySetupViewModel> OpenAsync(LibrarySetupStep? step = null)
    {
        var setup = new LibrarySetupViewModel(new LibrarySetupHost(new Dialogs(this), () => [Root], () => _works, w => new WorkRow(w, "見本", RootState.Online), (_, _, _) => Task.CompletedTask,
            (_, _, _) => [], _ => { }, _temp.Combine("library-setup.json")));
        await setup.ShowAsync();
        if (step is { } to)
            setup.GoTo(to);
        await setup.Working;
        return setup;
    }

    private static string Titles(LibrarySetupViewModel setup) => string.Join(" ", setup.Cards.Select(c => c.Title));

    private static string Cards(LibrarySetupViewModel setup) => string.Join(" ", setup.Cards.Select(c => $"{c.Title}:{c.Note}:{c.Badge}").Order(StringComparer.Ordinal));

    private static async Task ChooseAsync(LibrarySetupViewModel setup, IEnumerable<SetupWay> ways, string label)
    {
        ways.Single(w => w.Label == label).Choose.Execute(null);
        await setup.Working;
    }

    private static SetupQuestionRow OpenGroup(LibrarySetupViewModel setup, string text, string title)
    {
        var more = setup.Parts.OfType<SetupMoreRow>().Single(m => m.Text == text);
        if (!more.IsOpen)
            more.Toggle.Execute(null);
        return setup.Parts.OfType<SetupQuestionRow>().Single(r => r.Title == title);
    }

    /// <summary>大きいカードは日付で分ける。1 枚ずつ分け方を選べ、全部をやめることもできる。どちらも覚える。</summary>
    [Fact]
    public void LargeCards_AreSplitByDate_AndCanBeChosenOneByOne() => UiThread.Run(async () =>
    {
        _works = [.. Photos("島の記録", 2025, 3, 500), .. Photos("島の記録", 2025, 2, 500), .. Photos("島の記録", 2025, 1, 500), .. Photos("島の記録", 2024, 5, 30), .. Photos("島の記録", 2023, 1, 2), .. Photos("旅", 2025, 1, 20)];
        var setup = await OpenAsync(LibrarySetupStep.Check);
        Assert.Equal("2025年3月（島の記録） 2025年2月（島の記録） 2025年1月（島の記録） 2024年（島の記録） 2023年（島の記録） 旅", Titles(setup));
        var (sizes, people) = (Assert.IsType<SetupShapeRow>(setup.Parts[0]).Switches[0], ((SetupShapeRow)setup.Parts[0]).Switches[1]);
        Assert.Equal((true, "1,000 件より多い 1 枚を、年や月で 5 枚に分けました。数件しかない月は、年に 1 枚にまとめます。", false), (sizes.IsOn, sizes.Note, people.IsShown)); // 同じ人がいなければ、そのスイッチは出さない

        var row = OpenGroup(setup, "1,000 件より多いカード 1 枚の分け方", "棚 › 島の記録");
        Assert.Equal(("カード 5 枚", "", "画像 1,532 枚。おまかせでは、年や月で 5 枚に分けました。", "おまかせ"), (row.Count, row.Badge, row.Note, row.Ways.Single(w => w.IsSelected).Label));
        await ChooseAsync(setup, row.Ways, "年ごと");
        Assert.Equal(("2025年（島の記録） 2024年（島の記録） 2023年（島の記録）", "島の記録", true), (Titles(setup), setup.CardsTitle, setup.IsNarrowed)); // 変えたカードの分だけを出す
        Assert.Equal((true, "カード 3 枚", "自分で選びました", "年ごと"), (row.IsLooking, row.Count, row.Badge, row.Ways.Single(w => w.IsSelected).Label));
        await ChooseAsync(setup, row.Ways, "1 枚のまま");
        Assert.Equal("島の記録", Titles(setup));
        await ChooseAsync(setup, row.Ways, "おまかせ");
        Assert.Equal(5, setup.Cards.Count);
        row.Look.Execute(null); // もう一度押すと、全部に戻る
        Assert.Equal((6, false), (setup.Cards.Count, row.IsLooking));

        sizes.Toggle.Execute(null);
        await setup.Working;
        Assert.Equal(("島の記録 旅", false, "多いカードも分けず、数件しかない月もまとめません。"), (Titles(setup), sizes.IsOn, sizes.Note));
        await ChooseAsync(setup, row.Ways, "年ごと"); // 全部をやめても、1 枚だけ分けられる
        setup.WidenCommand.Execute(null);
        await setup.Saving;
        Assert.Equal("2025年（島の記録） 2024年（島の記録） 2023年（島の記録） 旅", Titles(await OpenAsync()));
    });

    /// <summary>2 か所のフォルダーにいる同じ人は 1 枚。名前が同じだけの別の人なら、1 人だけ別々に戻せる。</summary>
    [Fact]
    public void SamePerson_IsOneCard_UntilSeparated() => UiThread.Run(async () =>
    {
        _works = [.. new[] { @"漫画\作者^架空\本1.zip", @"漫画\作者^架空\本2.zip", @"漫画\作者^仮名\本1.zip", @"漫画\作者^見本\本1.zip", @"絵\作者^架空\1.png", @"絵\作者^例\1.png", @"絵\作者^例え\1.png" }.Select(p => Work(p))];
        var setup = await OpenAsync(LibrarySetupStep.Check);
        var card = setup.Cards.Single(c => c.Title == "架空");
        Assert.Equal(("人・本 2 冊・画像 1 枚", "架空\nE:\\棚\\漫画\\作者^架空\nE:\\棚\\絵\\作者^架空"), (card.Note, card.Tip));
        var people = ((SetupShapeRow)setup.Parts[0]).Switches[1];
        Assert.Equal((true, true, "別々のフォルダーにあった 1 人を、1 人 1 枚にまとめました。"), (people.IsShown, people.IsOn, people.Note));

        var row = OpenGroup(setup, "フォルダーが 2 つ以上ある人 1 人", "架空");
        Assert.Equal(("カード 1 枚", "「棚 › 漫画 › 作者^架空」と「棚 › 絵 › 作者^架空」の 2 か所に、作品が 3 件あります。"), (row.Count, row.Note));
        await ChooseAsync(setup, row.Ways, "別々のまま");
        Assert.Equal(("架空（漫画） 架空（絵）", "カード 2 枚", "自分で選びました"), (Titles(setup), row.Count, row.Badge));
        await setup.Saving;
        var again = await OpenAsync(LibrarySetupStep.Check);
        Assert.Equal(6, again.Cards.Count);
        await ChooseAsync(again, OpenGroup(again, "フォルダーが 2 つ以上ある人 1 人", "架空").Ways, "1 枚にまとめる");
        again.WidenCommand.Execute(null);
        Assert.Equal(5, again.Cards.Count);

        ((SetupShapeRow)again.Parts[0]).Switches[1].Toggle.Execute(null);
        await again.Working;
        Assert.Equal(6, again.Cards.Count);
        Assert.DoesNotContain(again.Parts.OfType<SetupMoreRow>(), m => m.Text.StartsWith("フォルダーが 2 つ以上", StringComparison.Ordinal)); // 全部をやめたら、1 人ずつの行は出さない
    });

    /// <summary>増えた作品は同じ決まりで入れ、どこに入ったかと、新しく迷った所だけを知らせる。確かめると消える。</summary>
    [Fact]
    public void NewWorks_ArePlacedByTheSameRules_AndReported() => UiThread.Run(async () =>
    {
        string[] first = [@"作家\作者^架空\本1.zip", @"作家\作者^架空\本2.zip", @"作家\作者^仮名\本1.zip", @"作家\作者^見本\本1.zip", @"録りだめ\あさ.mp4", @"録りだめ\ひる.mp4", @"録りだめ\よる.mp4"];
        _works = [.. first.Select(p => Work(p))];
        var setup = await OpenAsync(LibrarySetupStep.Result);
        Assert.Equal(("", 4), (setup.GrownText, setup.Cards.Count)); // 初めて見たときは、知らせない
        Assert.All(setup.Cards, c => Assert.Equal("", c.Badge));

        // 今までの人に 2 冊・新しい人・前から迷っている所に 1 本・新しく迷う所
        _works = [.. _works, .. new[] { @"作家\作者^架空\本3.zip", @"作家\作者^架空\絵.png", @"作家\作者^例\本1.zip", @"録りだめ\ゆう.mp4", @"もらいもの\うみ.mp4", @"もらいもの\やま.mp4", @"もらいもの\かわ.mp4" }.Select(p => Work(p, day: 9))];
        await setup.ShowAsync();
        Assert.Equal(("前に確かめてから、7 件増えました", "今までのカード 2 枚に 3 件、新しいカード 2 枚に 4 件を、同じ決まりで入れました。どう分けるか迷った所が 1 か所あります。", true), (setup.GrownText, setup.GrownNote, setup.HasNewAsks));
        Assert.Equal("もらいもの:動画 3 本:新しい 仮名:人・本 1 冊: 例:人・本 1 冊:新しい 架空:人・本 3 冊・画像 1 枚:＋2 見本:人・本 1 冊: 録りだめ:動画 4 本:＋1", Cards(setup));

        setup.ToggleNewCommand.Execute(null);
        Assert.Equal(("増えた分", "全部に戻す"), (setup.CardsTitle, setup.NewLabelNow));
        Assert.Equal("もらいもの:動画 3 本:新しい 例:人・本 1 冊:新しい 架空:人・本 1 冊・画像 1 枚:＋2 録りだめ:動画 1 本:＋1", Cards(setup));
        Assert.Equal(["すべて 4", "動画 2", "本 2", "画像 1"], setup.KindFilters.Select(f => f.Label).OrderBy(f => f[0] != 'す').ThenBy(f => f, StringComparer.Ordinal).Select(f => f.Replace("漫画", "本", StringComparison.Ordinal)));
        await setup.OpenCardCommand.ExecuteAsync(setup.Cards.Single(c => c.Title == "架空"));
        Assert.Equal("本3 絵", string.Join(" ", setup.Cards.Select(c => c.Title).Order(StringComparer.Ordinal))); // 中も、増えた分だけ
        setup.WidenCommand.Execute(null);

        // 迷った所を選ぶ。前から迷っている「録りだめ」は、増えても聞き直さない
        setup.AskNewCommand.Execute(null);
        Assert.Equal((LibrarySetupStep.Check, "「もらいもの」の中", false), (setup.Step, setup.CardsTitle, setup.OnlyNew));
        await ChooseAsync(setup, setup.Parts.OfType<SetupQuestionRow>().First().Ways, "1 つずつ");
        setup.GoTo(LibrarySetupStep.Result);
        Assert.Equal(("今までのカード 2 枚に 3 件、新しいカード 4 枚に 4 件を、同じ決まりで入れました。", false), (setup.GrownNote, setup.HasNewAsks));

        setup.ConfirmGrownCommand.Execute(null);
        Assert.Equal(("", 8), (setup.GrownText, setup.Cards.Count));
        Assert.All(setup.Cards, c => Assert.Equal("", c.Badge));
        await setup.Saving;
        Assert.Equal("", (await OpenAsync()).GrownText);
        _works = [.. _works, Work(@"作家\作者^仮名\本2.zip", day: 10)];
        Assert.Equal("前に確かめてから、1 件増えました", (await OpenAsync()).GrownText);
    });

    /// <summary>新しく迷った名前の付け方があれば、その段へ戻る。増えていない種類を選んでいたら、「すべて」にする。</summary>
    [Fact]
    public void NewNames_AreAskedToo() => UiThread.Run(async () =>
    {
        _works = [.. new[] { @"動画\山\1.mp4", @"動画\海\1.mp4" }.Select(p => Work(p))];
        var setup = await OpenAsync(LibrarySetupStep.Result);
        await ChooseAsync(setup, setup.KindFilters, "動画 " + setup.Cards.Count);
        _works = [.. _works, .. "あいうえおか".SelectMany(c => new[] { $@"棚の本\{c}の人\{c}の本.zip", $@"棚の本\{c}の人\べつの{c}.zip" }).Select(p => Work(p, day: 9))];
        await setup.ShowAsync();
        Assert.True(setup.HasNewAsks);
        setup.ToggleNewCommand.Execute(null);
        Assert.StartsWith("すべて", setup.KindFilters.Single(f => f.IsSelected).Label, StringComparison.Ordinal);
        Assert.NotEmpty(setup.Cards);
        setup.AskNewCommand.Execute(null);
        Assert.Equal((LibrarySetupStep.Names, "「棚の本」の中のフォルダー"), (setup.Step, setup.LinesTitle));
    });

    /// <summary>足した種類は、名前を変えても中身と分け方がそのまま。消すと、入れたものはおまかせに戻る。</summary>
    [Fact]
    public void OwnKinds_CanBeRenamedAndRemoved() => UiThread.Run(async () =>
    {
        _works = [.. new[] { @"写真\夏の海\1.jpg", @"写真\夏の海\2.jpg", @"写真\冬の山\1.jpg", @"ほか\夏の話.mp4", @"ほか\冬の話.mp4" }.Select(p => Work(p))];
        var setup = await OpenAsync(LibrarySetupStep.Kinds);
        _text = "見本の種類";
        await setup.AddKindCommand.ExecuteAsync(null);
        await ChooseAsync(setup, setup.KindRows.Single(r => r.Title == "棚 › 写真").Ways, "見本の種類");
        setup.GoTo(LibrarySetupStep.Splits);
        await setup.Working;
        setup.SplitKinds.Single(k => k.Title == "動画").Look.Execute(null);
        await ChooseAsync(setup, setup.SplitChoices.SelectMany(g => g.Ways), "名前の言葉");
        (setup.SplitRows[0].NewWord, _asked) = ("夏", "");
        setup.SplitRows[0].AddWord.Execute(null);
        await setup.Working;
        await ChooseAsync(setup, setup.SplitRows[0].Shares[0].Ways, "「見本の種類」へ入れる");
        setup.GoTo(LibrarySetupStep.Result);
        await ChooseAsync(setup, setup.KindFilters, "見本の種類 3");
        Assert.Equal("ほか:動画 1 本: 冬の山:画像 1 枚: 夏の海:画像 2 枚:", Cards(setup));

        // 名前を変える（同じ名前の種類があれば変えない）
        setup.GoTo(LibrarySetupStep.Kinds);
        var own = Assert.Single(setup.OwnKinds);
        Assert.Equal(("見本の種類", "名前を変える…、消す…"), (own.Name, string.Join('、', own.Ways.Select(w => w.Label))));
        _text = "動画";
        await ChooseAsync(setup, own.Ways, "名前を変える…");
        Assert.Equal("見本の種類", Assert.Single(setup.OwnKinds).Name);
        _text = "思い出";
        await ChooseAsync(setup, own.Ways, "名前を変える…");
        Assert.Equal("思い出", Assert.Single(setup.OwnKinds).Name);
        setup.GoTo(LibrarySetupStep.Splits);
        await setup.Working;
        setup.SplitKinds.Single(k => k.Title == "動画").Look.Execute(null);
        Assert.Equal("「思い出」へ入れる", setup.SplitRows[0].Shares[0].Chosen);
        Assert.Equal(["名前を変える…", "消す…"], setup.SplitKinds.Single(k => k.Title == "思い出").Ways.Select(w => w.Label)); // この段からも直せる
        Assert.Empty(setup.SplitKinds.Single(k => k.Title == "動画").Ways);
        setup.GoTo(LibrarySetupStep.Result);
        Assert.Equal(("思い出 3", 3), (setup.KindFilters.Single(f => f.IsSelected).Label, setup.Cards.Count));

        // 前の名前で、もう 1 つ足せる（中身は混ざらない）
        setup.GoTo(LibrarySetupStep.Kinds);
        _text = "見本の種類";
        await setup.AddKindCommand.ExecuteAsync(null);
        Assert.Equal(["思い出", "見本の種類"], setup.OwnKinds.Select(k => k.Name));

        // 消す
        _answer = false;
        await ChooseAsync(setup, setup.OwnKinds[0].Ways, "消す…");
        Assert.Equal(2, setup.OwnKinds.Count);
        _answer = true;
        await ChooseAsync(setup, setup.OwnKinds[0].Ways, "消す…");
        Assert.Equal("種類「思い出」を消しますか？|入っている 4 件は、おまかせの種類に戻ります。この種類で選んだ分け方も忘れます。作品のファイルは消えません。", _asked);
        Assert.Equal("見本の種類", Assert.Single(setup.OwnKinds).Name);
        Assert.Equal("中身で決める", setup.KindRows.Single(r => r.Title == "棚 › 写真").Ways.Single(w => w.IsSelected).Label);
        setup.GoTo(LibrarySetupStep.Result);
        Assert.StartsWith("すべて", setup.KindFilters.Single(f => f.IsSelected).Label, StringComparison.Ordinal);
        await setup.Saving;
        var saved = LibrarySetupChoices.Load(_temp.Combine("library-setup.json"));
        Assert.Equal((0, "見本の種類 2", null), (saved.Kinds.Count, Assert.Single(saved.AddedKinds), saved.ShownKind));
        Assert.All(saved.Splits.Values.SelectMany(r => r), r => Assert.Empty(r.Goes));
    });

    private sealed class Dialogs(LibrarySetupShapeTests test) : IDialogService
    {
        public string? PromptText(string heading, string message, string initial, string confirmText, IReadOnlyList<string> suggestions, Func<string, string?> validate) =>
            test._text is { } text && validate(text) is null ? text : null;

        public string? PickFolder(string title) => null;

        public string? PromptRename(string heading, string currentName, string? extension, Func<string, RenamePreview> preview) => null;

        public bool Confirm(string heading, string message, IReadOnlyList<string> details, string confirmText)
        {
            test._asked = $"{heading}|{message}";
            return test._answer;
        }
    }
}
