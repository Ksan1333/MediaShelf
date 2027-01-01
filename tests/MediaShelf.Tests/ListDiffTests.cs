using System.IO;
using System.Reflection;
using MediaShelf.App.Services;
using MediaShelf.App.ViewModels;
using MediaShelf.Core.Catalog;
using MediaShelf.Core.Model;
using MediaShelf.Core.Platform;
using MediaShelf.Data;
using MediaShelf.Scanning;

namespace MediaShelf.Tests;

/// <summary>
/// 2026-11-20 フリーズ対策 #2: 保存・走査のあとの入れ替えで、今の画面の一覧を全部作り直さず、変わった作品だけを反映する。
/// 差分で直した一覧が、全部を作り直した一覧（ApplyFilter）とまったく同じになること、行をその場で差し替えたときは一覧（カード）を作り直さないことを確かめる。
/// 作品は架空の名前で DB に直接入れる（ファイルは作らない。新着の整理だけはフォルダーを作る）。
/// </summary>
public sealed class ListDiffTests : IDisposable
{
    private const BindingFlags Private = BindingFlags.NonPublic | BindingFlags.Instance;
    private static readonly DateTime At = new(2024, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    private readonly TempDirectory _temp = new();
    private readonly CatalogStore _store;
    private readonly LibraryService _library;
    private readonly string _rootId;
    private readonly List<WorkCandidate> _candidates;

    public ListDiffTests()
    {
        var root = _temp.Combine("E", "lib");
        Directory.CreateDirectory(Path.Combine(root, "05_inbox"));
        var volumes = new FakeVolumeCatalog();
        volumes.Set("vol-x", _temp.Combine("E"));
        var database = new CatalogDatabase(_temp.Combine("data", "library.db"));
        database.Migrate();
        _store = new CatalogStore(database);
        _library = new LibraryService(_store, volumes, new DirectoryWalker(new ZipInspector()));
        _rootId = _library.AddRoot(root).Root!.Id;
        _candidates = Candidates();
        _store.ApplyScan(_rootId, _candidates, [], DateTime.UtcNow);
        _library.SetFolderSetting(new FolderSetting(_rootId, "05_inbox", FolderHandling.Inbox, null));
        _library.AddMediaDefinition("架空の仕分け先", "tv", MediaKind.Video, ["mp4"], [new MediaFolder(_rootId, "10_video")], null);
        // 隠してあるメディアも出す。画面から出すと（TestShell.ShowAllMedia）そのメディアのフォルダーを裏で走査し、ディスクにない架空の作品が
        // 「見つからない」になるので、画面を作る前に DB で出しておく
        foreach (var media in _library.GetMediaDefinitions().Where(m => m.Hidden))
            _library.UpdateMediaDefinition(media.Id, media.Name, media.Icon, false);
    }

    public void Dispose() => _temp.Dispose();

    /// <summary>架空の作品（動画・まんが・音声・画像。名前の頭に日付がある作品、同じ題名の作品、大きさ・日時のばらつきを入れる）。</summary>
    private static List<WorkCandidate> Candidates()
    {
        var list = new List<WorkCandidate>();
        void Add(string path, WorkUnit unit, MediaKind kind, AssetRole role, int i)
        {
            var asset = unit == WorkUnit.Folder ? path + @"\01 架空のトラック.mp3" : path;
            list.Add(new WorkCandidate(path, unit, kind, Path.GetFileNameWithoutExtension(path), "架空", false,
                [new CandidateAsset(asset, 1_000 + (i * 7919 % 50) * 1_000L, At.AddHours(i * 37 % 300), role, 0)]));
        }
        for (var i = 0; i < 12; i++)
            Add($@"05_inbox\架空の新着 {i:D2}.mp4", WorkUnit.File, MediaKind.Video, AssetRole.Video, i);
        for (var i = 0; i < 90; i++)
        {
            var name = i % 4 == 0 ? $"2024-{i % 12 + 1:D2}-{i % 28 + 1:D2}_架空の投稿 {i}" : i % 9 == 0 ? "架空の同じ題名" : $"架空の動画 {i}";
            Add($@"10_video\架空の分類{i % 3}\架空の作者{i % 5}\{name}.mp4", WorkUnit.File, MediaKind.Video, AssetRole.Video, i + 100);
        }
        for (var i = 0; i < 50; i++)
            Add($@"30_manga\架空の作家{i % 6}\架空のまんが 第{i}巻.zip", WorkUnit.File, MediaKind.Manga, AssetRole.BookArchive, i + 300);
        for (var i = 0; i < 30; i++)
            Add($@"40_voice\RJ{i:D8} 架空の音声作品", WorkUnit.Folder, MediaKind.Audio, AssetRole.AudioTrack, i + 500);
        for (var i = 0; i < 40; i++)
            Add($@"60_picture\{2020 + i % 3}\IMG_{i:D4}.jpg", WorkUnit.File, MediaKind.Image, AssetRole.Image, i + 700);
        return list;
    }

    private ShellViewModel Shell()
    {
        var shell = TestShell.Flat(new ShellViewModel(_library, new NullOpener(), new NullDialogs()));
        shell.Reload();
        shell.BlurEnabled = true;
        shell.BlurFrom = AgeRating.R18;
        return shell;
    }

    private static Task Invoke(ShellViewModel shell, string method, params object[] args) =>
        (Task)typeof(ShellViewModel).GetMethod(method, Private)!.Invoke(shell, args)!;

    /// <summary>保存のあとの読み直し（お気に入り・タグ・年齢区分）。</summary>
    private static Task Refresh(ShellViewModel shell, IEnumerable<WorkSummary> works) =>
        Invoke(shell, "RefreshWorksAsync", (IReadOnlyCollection<string>)works.Select(w => w.Id).ToHashSet(), true);

    /// <summary>変わった作品だけの入れ替え（名前の変更・走査のあとなど）。</summary>
    private static Task Merge(ShellViewModel shell, IEnumerable<string> ids) =>
        Invoke(shell, "MergeWorksAsync", (IReadOnlyCollection<string>)ids.ToHashSet());

    private static string Describe(GalleryItem item) => item switch
    {
        WorkRow row => $"作品 {row.Work.Id} {row.Title} [{row.GroupLabel}] {row.FavoriteMark}{row.TagsText}",
        GroupCard card => $"カード {card.MediaId} {card.Label} {card.Count} {card.SizeText} {string.Join(",", card.Covers.Select(c => c.Work.Id))}",
        _ => $"{item.GetType().Name} {item.Title}",
    };

    /// <summary>今の一覧が、全部を作り直した一覧と同じか（並び・見出し・カード）。行のぼかしが年齢区分に合っているかも見る。</summary>
    private static void AssertSameAsRebuilt(ShellViewModel shell, string because)
    {
        var works = shell.Works.Select(w => $"{w.Work.Id} [{w.GroupLabel}]").ToList();
        var items = shell.Items.Select(Describe).ToList();
        var count = Count(shell);
        foreach (var row in shell.Works)
            Assert.True(row.IsBlurred == (row.Work.EffectiveAgeRating == AgeRating.R18), $"{because}: ぼかし {row.Title}");
        typeof(ShellViewModel).GetMethod("ApplyFilter", Private)!.Invoke(shell, null);
        Assert.True(works.SequenceEqual(shell.Works.Select(w => $"{w.Work.Id} [{w.GroupLabel}]")), $"{because}: 作品の並び");
        Assert.True(items.SequenceEqual(shell.Items.Select(Describe)), $"{because}: 項目\n差分: {string.Join("\n", items.Take(40))}\n作り直し: {string.Join("\n", shell.Items.Select(Describe).Take(40))}");
        Assert.Equal(count, Count(shell));
    }

    /// <summary>件数の文字（選んでいる件数は除く。作り直すと選択が外れるので）。</summary>
    private static string Count(ShellViewModel shell) => shell.CountText.Split('（')[0];

    /// <summary>
    /// 保存のあとの選択が、選び直したとき（RestoreSelection）と同じか（選択が変わらないときは選び直しを省くので）。
    /// 行の参照で探した行（ShownRowsOf）が、作品の ID で探した行と同じかも見る。
    /// </summary>
    private static void AssertSelectionIsRestored(ShellViewModel shell, IReadOnlyList<WorkSummary> saved, string because)
    {
        IReadOnlyCollection<string> ids = saved.Select(w => w.Id).ToHashSet();
        var byRefs = (List<WorkRow>)typeof(ShellViewModel).GetMethod("ShownRowsOf", Private)!.Invoke(shell, [ids])!;
        Assert.True(shell.Works.Where(w => ids.Contains(w.Work.Id)).SequenceEqual(byRefs), $"{because}: 選び直す行");
        var anchor = shell.SelectedItem;
        var selected = shell.Items.Where(i => i.IsSelected).ToList();
        typeof(ShellViewModel).GetMethod("RestoreSelection", Private)!.Invoke(shell, [ids]);
        Assert.True(ReferenceEquals(anchor, shell.SelectedItem), $"{because}: 選択の起点 {anchor?.Title} → {shell.SelectedItem?.Title}");
        Assert.True(selected.SequenceEqual(shell.Items.Where(i => i.IsSelected)), $"{because}: 選択");
    }

    /// <summary>タブの件数（足し引きした値）が、数え直した値と同じか。</summary>
    private static void AssertTabCountsMatchARecount(ShellViewModel shell, string because)
    {
        var tabs = shell.PageTabs.Select(t => t.Text).ToList();
        typeof(ShellViewModel).GetMethod("RaisePageTabs", Private)!.Invoke(shell, null);
        Assert.True(tabs.SequenceEqual(shell.PageTabs.Select(t => t.Text)), $"{because}: タブの件数 {string.Join("・", tabs)}");
    }

    [Fact]
    public async Task SavingAFavorite_ReplacesTheRowInPlace_AndKeepsTheList()
    {
        var shell = Shell();
        shell.SelectedNav = shell.NavItems.Single(n => n.Label == "動画");
        shell.GroupBy = GroupBy.Auto; // 見出しで分けた一覧（2026-11-22 からメディアの既定はフォルダーの階層なので、メディアの画面で選ぶ）
        shell.GroupDisplay = GroupDisplay.Sections;
        var items = shell.Items;
        var works = shell.Works;
        var row = shell.Works[5];
        shell.SelectedItem = row;

        await shell.ToggleFavoriteCommand.ExecuteAsync(row);

        Assert.Same(items, shell.Items); // 一覧（カード）を作り直さない
        Assert.Same(works, shell.Works);
        Assert.Same(row, shell.Works[5]); // 同じ行のまま中身だけ新しい
        Assert.True(row.Work.IsFavorite);
        Assert.Equal("★", row.FavoriteMark);
        Assert.Same(row, shell.SelectedItem);
        AssertSameAsRebuilt(shell, "お気に入り");
    }

    /// <summary>
    /// 2026-11-22 フォルダーの階層: お気に入りは行の中身だけ差し替え、今のフォルダーの一覧を作り直さない。
    /// 走査で別のフォルダーへ移ったら、フォルダーのカード（件数・大きさ・表紙）も作り直した一覧と同じになる。
    /// </summary>
    [Fact]
    public async Task FolderTree_SavingAFavoriteKeepsTheFolder_AndAMoveRecountsTheCards()
    {
        var shell = Shell();
        shell.SelectedNav = shell.NavItems.Single(n => n.Label == "動画");
        Assert.Equal((GroupBy.Tree, GroupDisplay.Folders), (shell.GroupBy, shell.GroupDisplay));
        while (!shell.Items.OfType<WorkRow>().Any())
            shell.OpenItemCommand.Execute(shell.Items.OfType<GroupCard>().First());
        var items = shell.Items;
        var row = items.OfType<WorkRow>().First();
        shell.SelectedItem = row;

        await shell.ToggleFavoriteCommand.ExecuteAsync(row);

        Assert.Same(items, shell.Items);
        Assert.True(row.Work.IsFavorite);
        Assert.Same(row, shell.SelectedItem);
        AssertSameAsRebuilt(shell, "フォルダーの階層でお気に入り");

        // いちばん上のフォルダーで、走査により別の作者のフォルダーへ移った（前の場所からなくなり、新しい場所に増えた）
        while (shell.IsInGroup)
            shell.GoUpCommand.Execute(null);
        var gone = _candidates.Single(c => c.SourcePath == row.Work.SourcePath);
        var path = @"10_video\架空の分類1\架空の別の作者\" + Path.GetFileName(gone.SourcePath);
        _candidates[_candidates.IndexOf(gone)] = gone with { SourcePath = path, Assets = [.. gone.Assets.Select(a => a with { RelativePath = path })] };
        _store.ApplyScan(_rootId, _candidates, [], DateTime.UtcNow);
        var now = _library.ListWorks().Single(w => w.SourcePath == path);
        await Merge(shell, [row.Work.Id, now.Id]);

        Assert.EndsWith(@"10_video\架空の分類1\架空の別の作者", shell.Works.Single(w => w.Work.Id == now.Id).GroupLabel);
        AssertSameAsRebuilt(shell, "フォルダーの階層で移した");
    }

    [Fact]
    public async Task SavingAFavorite_InGroupCards_KeepsTheCards()
    {
        var shell = Shell();
        shell.SelectedNav = shell.NavItems.Single(n => n.Label == "架空の仕分け先");
        shell.GroupBy = GroupBy.TopFolder;
        shell.GroupDisplay = GroupDisplay.Folders;
        var cards = shell.Items;
        Assert.All(cards, c => Assert.IsType<GroupCard>(c));

        await shell.ToggleFavoriteCommand.ExecuteAsync(shell.Works[3]);

        Assert.Same(cards, shell.Items);
        AssertSameAsRebuilt(shell, "カードのままお気に入り");
    }

    [Fact]
    public async Task FavoritesOnly_RemovingAFavorite_TakesOnlyThatWorkOut()
    {
        var shell = Shell();
        shell.SelectedNav = shell.NavItems.Single(n => n.Label == "動画");
        _library.SetFavorite([.. shell.Works.Take(6).Select(w => w.Work)], true);
        await Refresh(shell, shell.Works.Take(6).Select(w => w.Work));
        shell.FavoritesOnly = true;
        Assert.Equal(6, shell.Works.Count);
        var kept = shell.Works.Skip(1).ToList();

        _library.SetFavorite([shell.Works[0].Work], false); // 6 件を選んだままなので、コマンドではなく 1 件だけ外す
        await Refresh(shell, [shell.Works[0].Work]);

        Assert.Equal(kept, shell.Works); // 残りは同じ行
        AssertSameAsRebuilt(shell, "お気に入りのみ");
    }

    /// <summary>★評価・色ラベル（2026-11-22）: 付けると同じ行のまま変わり、絞り込み・並べ替えに効く。</summary>
    [Fact]
    public async Task RatingAndColorLabel_FilterAndSort()
    {
        var shell = Shell();
        shell.SelectedNav = shell.NavItems.Single(n => n.Label == "動画");
        shell.GroupBy = GroupBy.None;
        var total = shell.Works.Count;
        var (a, b, c) = (shell.Works[0], shell.Works[1], shell.Works[2]);
        shell.SelectedItem = a;
        await shell.SetRatingCommand.ExecuteAsync("5");
        shell.SelectedItem = b;
        await shell.SetRatingCommand.ExecuteAsync("3");
        await shell.SetColorLabelCommand.ExecuteAsync("red");
        shell.SelectedItem = c;
        await shell.SetColorLabelCommand.ExecuteAsync("blue");

        Assert.Equal(5, a.Work.Rating);
        Assert.Equal("★★★★★", a.RatingText);
        Assert.Equal(ColorLabel.Red, b.Work.ColorLabel);
        Assert.Equal("赤", b.ColorLabelText);

        shell.MinRating = 3;
        Assert.Equal([a, b], shell.Works.OrderBy(w => w.Title).ToList().Where(w => w == a || w == b).ToList());
        Assert.Equal(2, shell.Works.Count);
        Assert.True(shell.HasActiveFilter);
        Assert.Equal("★3 以上", shell.RatingFilterLabel);
        shell.MinRating = 0;
        shell.ToggleColorFilterCommand.Execute("red");
        Assert.Single(shell.Works);
        shell.ToggleColorFilterCommand.Execute("blue");
        Assert.True(shell.IsRatingFiltered, "filtered");
        Assert.Equal("赤・青", shell.RatingFilterLabel);
        Assert.Equal(ColorLabel.Blue, c.Work.ColorLabel);
        Assert.Equal(2, shell.Works.Count);
        Assert.Contains(b, shell.Works);
        Assert.Contains(c, shell.Works);
        shell.ClearFiltersCommand.Execute(null);
        Assert.Equal(total, shell.Works.Count);
        Assert.False(shell.IsRatingFiltered);

        // 2026-11-27 ユーザー希望「評価と色ラベルの概念はいらないです」: 評価の並べ替えは選べなくなり、前に覚えていても名前の順にする
        shell.SortBy = SortBy.Rating;
        Assert.Equal(SortBy.Name, shell.SortBy);
        AssertSameAsRebuilt(shell, "評価の並べ替えは名前に");

        shell.SelectedItem = a;
        await shell.SetRatingCommand.ExecuteAsync("0");
        Assert.Equal(0, a.Work.Rating);
        AssertSameAsRebuilt(shell, "評価を外した");
    }

    /// <summary>詳細ペイン（2026-11-22）: 選んだ作品の情報を出し、評価を変えると出し直す。複数選択は件数、しまうと空。</summary>
    [Fact]
    public async Task DetailsPane_FollowsTheSelection()
    {
        var shell = Shell();
        shell.SelectedNav = shell.NavItems.Single(n => n.Label == "動画");
        shell.GroupBy = GroupBy.None;
        Assert.Null(shell.DetailsWork);

        shell.DetailsPaneOn = true;
        Assert.Null(shell.DetailsWork);
        Assert.Contains("作品を選ぶ", shell.DetailsEmptyText);
        var row = shell.Works[1];
        shell.SelectedItem = row;
        await shell.WhenDetailsLoaded();
        Assert.Same(row, shell.DetailsWork);
        Assert.Contains(shell.DetailsRows, r => r.Label == "ファイル名");
        Assert.Contains(shell.DetailsRows, r => r.Label == "容量");

        await shell.SetRatingCommand.ExecuteAsync("4");
        Assert.Contains(shell.DetailsRows, r => r.Label == "年齢区分");
        Assert.Equal("★★★★☆", shell.DetailsWork!.RatingText);

        shell.SelectAllCommand.Execute(null);
        Assert.Null(shell.DetailsWork);
        Assert.Contains("件を選択中", shell.DetailsEmptyText);

        shell.DetailsPaneOn = false;
        Assert.Null(shell.DetailsWork);
        Assert.Empty(shell.DetailsRows);
    }

    [Fact]
    public async Task AgeRating_ChangesTheBlurOfTheSameRow()
    {
        var shell = Shell();
        shell.SelectedNav = shell.NavItems.Single(n => n.Label == "ドキュメント");
        var row = shell.Works[2];
        Assert.False(row.IsBlurred);

        _library.SetWorkAgeRatings([row.Work], AgeRating.R18);
        await Refresh(shell, [row.Work]);

        Assert.Same(row, shell.Works[2]);
        Assert.True(row.IsBlurred);
        AssertSameAsRebuilt(shell, "年齢区分");
    }

    [Fact]
    public async Task Inbox_TabCountsAreAdjusted_AndMatchARecount()
    {
        var shell = Shell();
        shell.SelectedNav = shell.NavItems.Single(n => n.IsInbox);
        AssertTabCountsMatchARecount(shell, "はじめ");
        var inbox = _library.ListWorks().Where(w => w.IsInInbox).Take(3).ToList();

        _library.SetFolderSetting(new FolderSetting(_rootId, "05_inbox", FolderHandling.Inbox, null));
        _store.ApplyScan(_rootId, [.. _candidates.Where(c => !inbox.Any(w => w.SourcePath == c.SourcePath))], [], DateTime.UtcNow);
        await Merge(shell, inbox.Select(w => w.Id)); // 新着の整理から 3 件なくなった

        Assert.Equal(9, shell.Works.Count);
        AssertTabCountsMatchARecount(shell, "3 件なくなったあと");
        AssertSameAsRebuilt(shell, "新着の整理");
    }

    /// <summary>
    /// 表示（左の一覧の項目・並べ替え・グループ・見せ方・絞り込み）と変更（お気に入り・タグ・年齢区分・題名の変更・作品が増える・なくなる）を
    /// でたらめに組み合わせ、変更のたびに、差分で直した一覧が全部を作り直した一覧と同じかを見る。
    /// </summary>
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    [InlineData(5)]
    [InlineData(6)]
    public async Task RandomChanges_AlwaysMatchARebuild(int seed)
    {
        var random = new Random(seed);
        var shell = Shell();
        var navs = new[] { "メディア別", "動画", "ドキュメント", "架空の仕分け先", "新着の整理" };
        var sorts = Enum.GetValues<SortBy>();
        var groups = Enum.GetValues<GroupBy>();
        var candidates = _candidates.ToList();
        var added = 0;
        for (var step = 0; step < 30; step++)
        {
            if (step % 5 == 0)
            {
                // 表示を変える（ここは全部を作り直す。そのあとの変更を差分で直す）
                var nav = navs[random.Next(navs.Length)];
                shell.MediaHubShowsCards = random.Next(2) == 0;
                shell.SelectedNav = shell.NavItems.Single(n => n.Label == nav);
                shell.SetSortByCommand.Execute(sorts[random.Next(sorts.Length)]);
                shell.SortDescending = random.Next(2) == 0;
                shell.GroupBy = groups[random.Next(groups.Length)];
                shell.GroupDisplay = random.Next(2) == 0 ? GroupDisplay.Folders : GroupDisplay.Sections;
                shell.FavoritesOnly = random.Next(4) == 0;
                shell.ClearFiltersCommand.Execute(null);
                if (random.Next(3) == 0)
                    shell.IncludeTag("架空のタグ");
                // 検索はタグ・題名も見る（タグを付ける・題名が変わると、出る・出ないが変わる）
                shell.SearchText = random.Next(4) switch { 0 => "架空のタグ", 1 => "改題", _ => "" };
                _ = shell.PageTabs; // タブの件数を覚えさせる（あとの変更で足し引きする）
            }
            var all = _library.ListWorks(includeMissing: false);
            var picked = Enumerable.Range(0, random.Next(1, 4)).Select(_ => all[random.Next(all.Count)]).DistinctBy(w => w.Id).ToList();
            var what = random.Next(5);
            if (random.Next(3) == 0 && shell.Items.Count > 0)
                shell.SelectedItem = shell.Items[random.Next(shell.Items.Count)]; // 保存する作品と別のものを選んでいることもある
            var label = $"seed {seed} step {step} {shell.SelectedNav?.Label} {shell.SortBy}{(shell.SortDescending ? "↓" : "↑")} {shell.GroupBy}/{shell.GroupDisplay} 検索「{shell.SearchText}」 変更 {what}";
            switch (what)
            {
                case 0:
                    _library.SetFavorite(picked, random.Next(2) == 0);
                    await Refresh(shell, picked);
                    AssertSelectionIsRestored(shell, picked, label);
                    break;
                case 1:
                    Assert.Null(_library.SetTagsForWorks(picked, random.Next(2) == 0 ? ["架空のタグ"] : [], []));
                    await Refresh(shell, picked);
                    AssertSelectionIsRestored(shell, picked, label);
                    break;
                case 2:
                    _library.SetWorkAgeRatings(picked, random.Next(3) switch { 0 => AgeRating.R18, 1 => AgeRating.General, _ => null });
                    await Refresh(shell, picked);
                    AssertSelectionIsRestored(shell, picked, label);
                    break;
                default:
                    // 走査で題名が変わる・なくなる・増える
                    foreach (var work in picked)
                    {
                        var at = candidates.FindIndex(c => c.SourcePath == work.SourcePath);
                        if (at >= 0)
                            candidates[at] = candidates[at] with { Title = random.Next(2) == 0 ? "架空の改題 " + random.Next(100) : "あ架空の先頭 " + step };
                    }
                    var gone = what == 4 ? candidates[random.Next(candidates.Count)] : null;
                    if (gone is not null)
                        candidates.Remove(gone);
                    var path = $@"10_video\架空の分類{added % 3}\架空の作者{added % 5}\架空の追加 {added++}.mp4";
                    candidates.Add(new WorkCandidate(path, WorkUnit.File, MediaKind.Video, "架空の追加 " + added, "架空", false,
                        [new CandidateAsset(path, 5_000 + added, At.AddDays(added), AssetRole.Video, 0)]));
                    _store.ApplyScan(_rootId, candidates, [], DateTime.UtcNow);
                    var ids = picked.Select(w => w.Id).ToList();
                    if (gone is not null && all.FirstOrDefault(w => w.SourcePath == gone.SourcePath) is { } goneWork)
                        ids.Add(goneWork.Id);
                    ids.Add(_library.ListWorks().Single(w => w.SourcePath == path).Id);
                    await Merge(shell, ids);
                    break;
            }
            if (shell.HasPageTabs)
                AssertTabCountsMatchARecount(shell, label);
            AssertSameAsRebuilt(shell, label);
        }
    }

    private sealed class NullOpener : IFileOpener
    {
        public OpenResult Open(string fullPath) => OpenResult.Opened;

        public OpenResult Reveal(string fullPath) => OpenResult.Opened;
    }

    private sealed class NullDialogs : IDialogService
    {
        public string? PickFolder(string title) => null;

        public string? PromptRename(string heading, string currentName, string? extension, Func<string, RenamePreview> preview) => null;

        public bool Confirm(string heading, string message, IReadOnlyList<string> details, string confirmText) => false;
    }
}
