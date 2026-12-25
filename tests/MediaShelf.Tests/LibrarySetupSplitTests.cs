using System.Collections.Concurrent;
using System.IO;
using System.IO.Compression;
using MediaShelf.App.Services;
using MediaShelf.App.ViewModels;
using MediaShelf.App.Views;
using MediaShelf.Core.Bundles;
using MediaShelf.Core.Catalog;
using MediaShelf.Core.Jobs;
using MediaShelf.Core.Model;
using MediaShelf.Data;
using MediaShelf.Platform;
using MediaShelf.Scanning;
using SkiaSharp;

namespace MediaShelf.Tests;

/// <summary>
/// はじめの準備 › さらに分ける（2026-12-25 ユーザー「基準をユーザーが選んで自動で分割できるように各メディア対応してほしい」「すべていれよう」）。
/// 基準ごとの分け方は KindSplitterTests、作品の読み方は TraitReaderTests。ここでは、選ぶ・入れ先・直す・読む作業・覚えることを見る。名前はすべて架空。
/// </summary>
[Collection(ViewCollection.Name)]
public sealed class LibrarySetupSplitTests : IDisposable
{
    private readonly TempDirectory _temp = new();
    private readonly FakeReader _reader = new();
    private string? _newKind;

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        _temp.Dispose();
    }

    private static WorkSummary Work(string path)
    {
        var kind = Path.GetExtension(path) switch { ".mp4" => MediaKind.Video, ".mp3" => MediaKind.Audio, ".zip" => MediaKind.Manga, _ => MediaKind.Image };
        var full = Path.Combine(@"E:\棚", path);
        return new WorkSummary(full, "test", full, WorkUnit.File, kind, Path.GetFileNameWithoutExtension(path), AgeRating.General, false, null, Availability.Online, 1_000_000, new DateTime(2026, 8, 3, 0, 0, 0, DateTimeKind.Utc));
    }

    /// <summary>同人誌 6 冊・動画 2 本のフォルダーを入れて、「さらに分ける」まで進める。</summary>
    private async Task<LibrarySetupViewModel> OpenAsync(params string[] more)
    {
        WorkSummary[] works = [.. Enumerable.Range(1, 6).Select(i => $@"漫画\架空の本{i}.zip").Concat([@"動画\朝の話.mp4", @"動画\夜の話.mp4"]).Concat(more).Select(Work)];
        var setup = new LibrarySetupViewModel(new LibrarySetupHost(new Dialogs(this), () => [], () => [], w => new WorkRow(w, "見本", RootState.Online), (_, _, _) => Task.CompletedTask,
            (_, _, _) => works, _ => { }, _temp.Combine("library-setup.json"),
            () => ([new("dojin", "同人誌", MediaKind.Manga), new("adult", "エロ同人誌", MediaKind.Manga), new("book", "商業誌", MediaKind.Manga), new("video", "動画", MediaKind.Video, true)], [new(@"E:\棚\漫画", "dojin")]), _reader));
        await setup.ShowAsync();
        if (setup.Folders.Count == 0)
            await setup.AddAsync([@"E:\棚"]);
        setup.GoTo(LibrarySetupStep.Splits);
        await setup.Working;
        return setup;
    }

    private static async Task ToggleAsync(LibrarySetupViewModel setup, string label)
    {
        setup.SplitChoices.SelectMany(g => g.Ways).Single(w => w.Label == label).Choose.Execute(null);
        await setup.Working;
    }

    private static string Kinds(LibrarySetupViewModel setup) => string.Join(" ", setup.SplitKinds.Select(k => $"{k.Title}:{k.Count}"));

    private static string Shares(SetupSplitRow row) => string.Join(" / ", row.Shares.Select(s => $"{s.Label}:{s.Count}:{s.Chosen}"));

    private static string Titles(LibrarySetupViewModel setup) => string.Join(" ", setup.Cards.Select(c => c.Title).Order(StringComparer.Ordinal));

    [Fact]
    public void Criteria_DivideTheKind_AndCanBeCorrectedOneByOne() => UiThread.Run(async () =>
    {
        foreach (var (title, age) in new[] { ("架空の本1", "R18"), ("架空の本2", "R18"), ("架空の本3", "General"), ("架空の本4", "General"), ("架空の本5", "General") })
            _reader.Known[(title, Trait.Age)] = age;
        _reader.Answers[("架空の本6", Trait.Age)] = "R15";
        var setup = await OpenAsync();
        Assert.Equal(("同人誌:本 6 冊 動画:動画 2 本", true, "「同人誌」を何で分けますか？", "本 6 冊"), (Kinds(setup), setup.HasNoSplits, setup.SplitTitle, setup.SplitCount));
        Assert.Equal(["おすすめ", "すぐ分かる", "ファイルを読む", "AI が見る"], setup.SplitChoices.Select(g => g.Label));
        Assert.Equal(["エロかどうか", "ページ数"], setup.SplitChoices[0].Ways.Select(w => w.Label));
        Assert.Empty(setup.SplitChoices.SelectMany(g => g.Ways).Select(w => w.Label).Intersect(["撮った年", "台本や字幕", "タグ"])); // 本には使えないものと、使っても分かれないもの

        // 名前が対になった種類があれば、R18 の入れ先に選んである。まだ見ていない 1 冊は、すぐ終わるので聞かずに見る
        var chips = setup.SplitChoices;
        await ToggleAsync(setup, "エロかどうか");
        Assert.Same(chips, setup.SplitChoices); // 札は並べ直さない
        Assert.True(setup.SplitChoices[0].Ways[0].IsSelected);
        var row = Assert.Single(setup.SplitRows);
        Assert.Equal("R18:本 2 冊:「エロ同人誌」へ入れる / 一般:本 3 冊:「同人誌」のまま", Shares(row));
        Assert.Equal("同人誌:本 4 冊 エロ同人誌:本 2 冊 動画:動画 2 本", Kinds(setup));
        Assert.Equal("分け方：エロかどうか。2 件は、ほかの種類へ入れます", setup.SplitKinds[0].Why);
        Assert.Equal((true, "架空の本6"), (row.IsReading, Assert.Single(_reader.Asked)));
        Assert.StartsWith("AI が見ています… あと 本 1 冊・残り 1 分ほど", row.Status, StringComparison.Ordinal);
        var general = row.Shares[1];
        _reader.Finish();
        await setup.Reading;
        Assert.Equal((false, "", "R18:本 2 冊:「エロ同人誌」へ入れる / R15:本 1 冊:「同人誌」のまま / 一般:本 3 冊:「同人誌」のまま"), (row.IsReading, row.Status, Shares(row)));
        Assert.Same(general, row.Shares[2]);

        // 入れ先を変える。新しい種類も作れる
        Assert.Equal(["「同人誌」のまま", "「エロ同人誌」へ入れる", "「商業誌」へ入れる", "新しい種類を作る…"], row.Shares[1].Ways.Where(w => w.Label != "「本」へ入れる").Select(w => w.Label));
        _newKind = "中くらいの本";
        row.Shares[1].Ways[^1].Choose.Execute(null);
        await setup.Working;
        Assert.Equal(("「中くらいの本」へ入れる", true), (setup.SplitRows[0].Shares[1].Chosen, setup.SplitRows[0].Shares[1].IsMoved));
        Assert.Contains("中くらいの本:本 1 冊", Kinds(setup), StringComparison.Ordinal);

        // 中を見て、違うものを直す。直したカードは戻るまで動かさず、戻ると分け直す
        row.Shares[2].Look.Execute(null);
        Assert.Equal((false, true, true, "エロかどうか：一般", "架空の本3 架空の本4 架空の本5"), (setup.ShowsSplits, setup.ShowsCards, setup.IsNarrowed, setup.CardsTitle, Titles(setup)));
        var fix = setup.Cards.Single(c => c.Title == "架空の本4").Fix!;
        Assert.Equal(("一般", false, "R18 R15 一般"), (fix.Label, fix.IsOwn, string.Join(' ', fix.Ways.Select(w => w.Label))));
        fix.Ways[0].Choose.Execute(null);
        Assert.Equal(("R18", true, 3, "おまかせ"), (fix.Label, fix.IsOwn, setup.Cards.Count, fix.Ways[^1].Label));
        setup.WidenCommand.Execute(null);
        await setup.Working;
        Assert.Equal((true, "R18:本 3 冊 R15:本 1 冊 一般:本 2 冊"), (setup.ShowsSplits, string.Join(' ', row.Shares.Select(s => $"{s.Label}:{s.Count}"))));
        await setup.Saving;

        // 次に開いても同じ（読み直さない）
        var again = await OpenAsync();
        Assert.Equal((LibrarySetupStep.Splits, Shares(row)), (again.Step, Shares(Assert.Single(again.SplitRows))));
        Assert.Single(_reader.Asked);
        again.SplitRows[0].Shares[0].Look.Execute(null);
        fix = again.Cards.Single(c => c.Title == "架空の本4").Fix!;
        Assert.True(fix.IsOwn);
        fix.Ways[^1].Choose.Execute(null); // おまかせに戻す
        again.GoTo(LibrarySetupStep.Splits); // 段の番号を押しても、中から戻る
        await again.Working;
        Assert.Equal("R18:本 2 冊 R15:本 1 冊 一般:本 3 冊", string.Join(' ', again.SplitRows[0].Shares.Select(s => $"{s.Label}:{s.Count}")));

        // やめると、元の 1 つに戻る
        again.SplitRows[0].Remove.Execute(null);
        await again.Working;
        Assert.Equal((true, "同人誌:本 6 冊 動画:動画 2 本", "分けていません"), (again.HasNoSplits, Kinds(again), again.SplitKinds[0].Why));
    });

    /// <summary>時間のかかるものは、見込みを書いたボタンを押すまで見ない。止めたら勝手に始めず、読めなかったものは数を出す。</summary>
    [Fact]
    public void LongReading_WaitsForTheButton_AndCanBeStopped() => UiThread.Run(async () =>
    {
        _reader.Seconds = 600;
        for (var i = 1; i <= 5; i++)
            _reader.Answers[($"架空の本{i}", Trait.Age)] = i == 1 ? "R18" : "General";
        var setup = await OpenAsync();
        await ToggleAsync(setup, "エロかどうか");
        var row = setup.SplitRows[0];
        Assert.Equal((0, false, "まだ見ていないもの：本 6 冊", "残りを見る（およそ 1 時間）"), (_reader.Asked.Count, row.IsReading, row.Status, row.ReadLabel));
        row.Read.Execute(null);
        Assert.Equal((1, true, ""), (_reader.Asked.Count, row.IsReading, row.ReadLabel));
        Assert.StartsWith("裏で見ています…", setup.FootNote, StringComparison.Ordinal);
        row.Stop.Execute(null);
        await setup.Reading;
        Assert.Equal((false, "まだ見ていないもの：本 6 冊", "残りを見る（およそ 1 時間）"), (row.IsReading, row.Status, row.ReadLabel));

        _reader.Seconds = 1; // すぐ終わるようになっても、止めたものは勝手に始めない
        await ToggleAsync(setup, "お気に入り");
        Assert.Single(_reader.Asked);
        Assert.Equal("それ以外:本 6 冊:「同人誌」のまま", Shares(setup.SplitRows[1]));
        row.Read.Execute(null);
        _reader.Finish();
        await setup.Reading;
        Assert.Equal((2, "読めなかったもの：本 1 冊（使っている途中か、ディスクがつながっていません）", "もう一度見る"), (_reader.Asked.Count, row.Status, row.ReadLabel));
        await ToggleAsync(setup, "お気に入り");
        Assert.Equal(2, _reader.Asked.Count); // 読めなかったものを、分け直すたびに読まない
        row.Read.Execute(null);
        Assert.Equal((3, "架空の本6"), (_reader.Asked.Count, _reader.Asked[^1]));

        // 見ている途中でやめたら、作業も止める
        row.Remove.Execute(null);
        await setup.Reading;
        await setup.Working;
        Assert.Null(_reader.Progress);
    });

    /// <summary>AI のモデルがなければ、入れるボタンを出す。切ってある機能の基準は出さない。</summary>
    [Fact]
    public void MissingModel_IsOffered_AndHiddenCriteriaStayAway() => UiThread.Run(async () =>
    {
        var installs = 0;
        _reader.Block = new("AI のモデルを入れると、残りも見て分けます", "入れる（約 1 MB）", new CommunityToolkit.Mvvm.Input.RelayCommand(() => installs++));
        _reader.Hidden.Add(SplitBy.Photo);
        var setup = await OpenAsync();
        Assert.DoesNotContain("写真か絵か", setup.SplitChoices.SelectMany(g => g.Ways).Select(w => w.Label));
        await ToggleAsync(setup, "エロかどうか");
        var row = setup.SplitRows[0];
        Assert.Equal(("まだ見ていないもの：本 6 冊。AI のモデルを入れると、残りも見て分けます", "", "入れる（約 1 MB）", 0), (row.Status, row.ReadLabel, row.FixLabel, _reader.Asked.Count));
        row.FixAction!.Execute(null);
        Assert.Equal(1, installs);
        _reader.Block = null;
        _reader.Notify();
        Assert.Equal(("", "残りを見る（1 分ほど）"), (row.FixLabel, row.ReadLabel));
    });

    /// <summary>境目と言葉は、自分で決められる。できあがりの画面では、種類の中を基準ごとに絞れる。</summary>
    [Fact]
    public void EdgesAndWords_CanBeChanged_AndTheResultCanBeNarrowed() => UiThread.Run(async () =>
    {
        for (var i = 1; i <= 6; i++)
            _reader.Known[($"架空の本{i}", Trait.Pages)] = $"{i * 40}";
        foreach (var i in new[] { "あ", "い", "う" })
            _reader.Known[($"{i} [DL版]", Trait.Pages)] = "20";
        var setup = await OpenAsync(@"漫画\あ [DL版].zip", @"漫画\い [DL版].zip", @"漫画\う [DL版].zip");
        await ToggleAsync(setup, "ページ数");
        var pages = setup.SplitRows[0];
        Assert.Equal(("150", "150 ページ以上（商業誌らしい）:本 3 冊:「商業誌」へ入れる / それより薄いか、同人誌の印がある:本 6 冊:「同人誌」のまま"), (pages.EdgeText, Shares(pages)));
        pages.EdgeText = "2";
        pages.EdgeText = "20x"; // 打っている途中の、数でない字は使わない
        pages.EdgeText = "200";
        await setup.Working;
        Assert.Equal(("200", "200 ページ以上（商業誌らしい）:本 2 冊"), (pages.EdgeText, Shares(pages).Split(":「")[0]));

        await ToggleAsync(setup, "名前の言葉");
        var words = setup.SplitRows[1];
        Assert.Equal([("DL版", false)], words.Suggestions.Select(w => (w.Label, w.IsSelected)));
        Assert.Equal("どれもない:本 7 冊:「同人誌」のまま", Shares(words));
        for (var i = 0; i < 3; i++) // 押すと足し、もう一度押すと外す
        {
            words.Suggestions[0].Choose.Execute(null);
            await setup.Working;
            Assert.Equal((i != 1, i == 1 ? 0 : 1), (words.Suggestions[0].IsSelected, words.Words.Count));
        }
        words.NewWord = " 本1 ";
        words.AddWord.Execute(null);
        await setup.Working;
        Assert.Equal(("DL版 本1", "", "DL版:本 3 冊 本1:本 1 冊 どれもない:本 3 冊"), (string.Join(' ', words.Words.Select(w => w.Label)), words.NewWord, string.Join(' ', words.Shares.Select(s => $"{s.Label}:{s.Count}"))));

        setup.GoTo(LibrarySetupStep.Result);
        setup.KindFilters.Single(f => f.Label.StartsWith("同人誌", StringComparison.Ordinal)).Choose.Execute(null);
        var group = Assert.Single(setup.PartFilters); // ページ数は、厚い本が別の種類へ行って 1 つしか残らないので出さない
        Assert.Equal("名前の言葉", group.Label);
        group.Ways.Single(w => w.Label.StartsWith("DL版", StringComparison.Ordinal)).Choose.Execute(null);
        Assert.Equal(3, setup.Cards.Sum(c => c.Bundle?.Items.Count ?? 1));
        Assert.True(setup.PartFilters[0].Ways.Single(w => w.Label.StartsWith("DL版", StringComparison.Ordinal)).IsSelected);
        setup.KindFilters[0].Choose.Execute(null);
        Assert.Empty(setup.PartFilters);

        setup.GoTo(LibrarySetupStep.Splits);
        words.Shares.Single(s => s.Label == "どれもない").Look.Execute(null);
        setup.Cards.Single(c => c.Title == "架空の本2").Fix!.Ways.Single(w => w.Label == "DL版").Choose.Execute(null);
        setup.WidenCommand.Execute(null);
        await setup.Working;
        Assert.Equal("DL版:本 4 冊 本1:本 1 冊 どれもない:本 2 冊", string.Join(' ', words.Shares.Select(s => $"{s.Label}:{s.Count}")));
        words.Words[0].Choose.Execute(null); // 言葉を外すと、その言葉に直したものも元に戻る
        await setup.Working;
        Assert.Equal(("本1", "本1:本 1 冊 どれもない:本 6 冊"), (Assert.Single(words.Words).Label, string.Join(' ', words.Shares.Select(s => $"{s.Label}:{s.Count}"))));

        // 空にして離れたら、使っている境目に戻す
        pages.EdgeText = "";
        pages.RestoreEdge();
        Assert.Equal("200", pages.EdgeText);
    });

    /// <summary>本 3 冊（1 冊は、登録したあとで消えたもの）の、本物のライブラリ。</summary>
    private LibraryService Library()
    {
        var volumes = new FakeVolumeCatalog();
        volumes.Set("vol-e", _temp.Combine("E"));
        var folder = _temp.Combine("E", "本の棚");
        Directory.CreateDirectory(folder);
        foreach (var (name, color) in new[] { ("青い本", new SKColor(20, 40, 220)), ("白い本", new SKColor(250, 250, 250)), ("消える本", new SKColor(20, 40, 220)) })
            File.WriteAllBytes(Path.Combine(folder, name + ".zip"), Book(color));
        var database = new CatalogDatabase(_temp.Combine("data", "library.db"));
        database.Migrate();
        var library = new LibraryService(new CatalogStore(database), volumes, new DirectoryWalker(new ZipInspector()));
        library.AddRoot(folder);
        library.ScanRoot(library.GetRoots().Single());
        File.Delete(Path.Combine(folder, "消える本.zip"));
        return library;
    }

    private async Task<(ShellViewModel Shell, LibrarySetupViewModel Setup)> StartAsync(LibraryService library)
    {
        var shell = new ShellViewModel(library, new ShellFileOpener(_ => null), new Dialogs(this), settings: new ViewSettingsStore(_temp.Combine("data", "settings.json")), dataDirectory: _temp.Combine("data"));
        shell.Reload();
        shell.SelectedNav = shell.NavItems.Single(n => n.IsLibrarySetup);
        await shell.LibrarySetupLoading;
        shell.LibrarySetup.GoTo(LibrarySetupStep.Splits);
        await shell.LibrarySetup.Working;
        return (shell, shell.LibrarySetup);
    }

    /// <summary>本物の作業を待つ（止まったら、作業の様子を出して失敗にする）。</summary>
    private static async Task ReadAsync(ShellViewModel shell)
    {
        var reading = shell.LibrarySetup.Reading;
        Assert.True(await Task.WhenAny(reading, Task.Delay(TimeSpan.FromMinutes(1))) == reading, string.Join(" / ", shell.Jobs.Queue.Jobs.Select(j => $"{j.Name}・{j.State}・{j.Reason}・{j.Detail}")));
        await reading;
    }

    [Fact]
    public void Page_ShowsTheCriteria_AndTheirMenus() => UiThread.Run(async () =>
    {
        var (shell, setup) = await StartAsync(Library());
        await ToggleAsync(setup, "お気に入り");
        await ToggleAsync(setup, "容量");
        var page = new LibrarySetupPage { DataContext = shell };
        UiThread.Layout(page, 1100, 900);
        Assert.Equal((1, 2, 0), (page.SplitKindList.Items.Count, page.SplitList.Items.Count, page.CardList.Items.Count));
        setup.SplitRows[0].Shares[0].Look.Execute(null);
        UiThread.Layout(page, 1100, 900);
        Assert.NotEmpty(page.CardList.Items);
        Assert.Equal(["それ以外", "それ以外", "それ以外"], setup.Cards.Select(c => c.Fix!.Label));
    });

    /// <summary>本物の作業: 裏の作業 1 つで読み、覚え、次に開いたときは読み直さない。なくなったファイルは、読めなかったものとして出す。</summary>
    [Fact]
    public void Reading_RunsAsOneJob_AndIsRemembered() => UiThread.Run(async () =>
    {
        var library = Library();
        var (shell, setup) = await StartAsync(library);
        await ToggleAsync(setup, "カラーか白黒か");
        await ReadAsync(shell);
        var row = setup.SplitRows[0];
        Assert.Equal("カラー:本 1 冊 白黒:本 1 冊", string.Join(' ', row.Shares.Select(s => $"{s.Label}:{s.Count}")));
        Assert.Equal(("読めなかったもの：本 1 冊（使っている途中か、ディスクがつながっていません）", "もう一度見る"), (row.Status, row.ReadLabel));
        await setup.Saving;

        (shell, setup) = await StartAsync(library);
        Assert.Equal("カラー:本 1 冊 白黒:本 1 冊", string.Join(' ', setup.SplitRows[0].Shares.Select(s => $"{s.Label}:{s.Count}")));
        await ReadAsync(shell); // なくなったファイルだけを、もう一度試す
    });

    /// <summary>読んでいる途中でやめた基準は、ほかの基準を読み続けていても、もう読まない。</summary>
    [Fact]
    public void RemovedCriterion_IsNoLongerRead() => UiThread.Run(async () =>
    {
        var (shell, setup) = await StartAsync(Library());
        shell.Jobs.Queue.RestAll(TimeSpan.FromHours(1));
        await ToggleAsync(setup, "ページ数");
        await ToggleAsync(setup, "カラーか白黒か");
        Assert.All(setup.SplitRows, r => Assert.True(r.IsReading));
        for (var i = 0; i < 3000 && !setup.SplitRows.All(r => r.Status.StartsWith("あと 本 3 冊・すべて休んでいます", StringComparison.Ordinal)); i++)
            await Task.Delay(20);
        Assert.All(setup.SplitRows, r => Assert.StartsWith("あと 本 3 冊・すべて休んでいます", r.Status, StringComparison.Ordinal)); // 休んでいる間は、その理由を出す
        await ToggleAsync(setup, "ページ数");
        shell.Jobs.Queue.ResumeAll();
        await ReadAsync(shell);
        Assert.Equal("カラー:本 1 冊 白黒:本 1 冊", string.Join(' ', Assert.Single(setup.SplitRows).Shares.Select(s => $"{s.Label}:{s.Count}")));
        Assert.Single(new IndexStore(_temp.Combine("data", IndexStore.FileName)).GetTraits().Select(t => t.What).Distinct());
    });

    private static byte[] Book(SKColor color)
    {
        using var bitmap = new SKBitmap(40, 60);
        bitmap.Erase(color);
        using var data = bitmap.Encode(SKEncodedImageFormat.Png, 100);
        using var stream = new MemoryStream();
        using (var zip = new ZipArchive(stream, ZipArchiveMode.Create, true))
            for (var i = 0; i < 6; i++)
                using (var entry = zip.CreateEntry($"{i:000}.png").Open())
                    entry.Write(data.AsSpan());
        return stream.ToArray();
    }

    /// <summary>作品を読む所の偽物。Finish を呼ぶまで、読み終わらない。</summary>
    private sealed class FakeReader : ISplitReader
    {
        private TaskCompletionSource<bool>? _reading;
        private IReadOnlyCollection<(WorkSummary Work, Trait Trait)> _due = [];

        public ConcurrentDictionary<(string Title, Trait Trait), string> Known { get; } = [];

        /// <summary>読むと分かること（ないものは、読めない）。</summary>
        public Dictionary<(string Title, Trait Trait), string> Answers { get; } = [];

        public List<string> Asked { get; } = [];

        public HashSet<SplitBy> Hidden { get; } = [];

        public double Seconds { get; set; } = 1;

        public SplitBlock? Block { get; set; }

        public event Action? Changed;

        public SplitProgress? Progress => _reading is null ? null : new(0, _due.Count, _due.Count * Seconds, null);

        public string? Trait(WorkSummary work, Trait trait) => Known.GetValueOrDefault((work.Title, trait));

        public SeenState Seen(WorkSummary work) => SeenState.New;

        public bool Offers(SplitBy by) => !Hidden.Contains(by);

        public Task LoadAsync(IReadOnlyList<WorkSummary> works) => Task.CompletedTask;

        public Task FillAsync(Trait trait, IReadOnlyList<WorkSummary> works) => Task.CompletedTask;

        public SplitBlock? BlockOf(Trait trait) => Block;

        public double SecondsOf(Trait trait, MediaKind kind) => Seconds;

        public void Notify() => Changed?.Invoke();

        public async Task<bool> ReadAsync(IReadOnlyCollection<(WorkSummary Work, Trait Trait)> due)
        {
            Asked.Add(string.Join(' ', due.Select(d => d.Work.Title)));
            (_due, _reading) = (due, new(TaskCreationOptions.RunContinuationsAsynchronously));
            var isDone = await _reading.Task;
            _reading = null;
            return isDone;
        }

        public void Finish()
        {
            foreach (var (work, trait) in _due)
                if (Answers.TryGetValue((work.Title, trait), out var value))
                    Known[(work.Title, trait)] = value;
            _reading!.SetResult(true);
        }

        public void Drop(IReadOnlyCollection<(WorkSummary Work, Trait Trait)> due)
        {
        }

        public void Stop() => _reading?.TrySetResult(false);
    }

    private sealed class Dialogs(LibrarySetupSplitTests test) : IDialogService
    {
        public string? PromptText(string heading, string message, string initial, string confirmText, IReadOnlyList<string> suggestions, Func<string, string?> validate) =>
            test._newKind is { } text && validate(text) is null ? text : null;

        public string? PickFolder(string title) => null;

        public string? PromptRename(string heading, string currentName, string? extension, Func<string, RenamePreview> preview) => null;

        public bool Confirm(string heading, string message, IReadOnlyList<string> details, string confirmText) => true;
    }
}
