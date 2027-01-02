using MediaShelf.Platform;
using MediaShelf.App.Diagnostics;
using MediaShelf.App.Services;
using MediaShelf.App.ViewModels;
using MediaShelf.App.Views;
using MediaShelf.Core.Catalog;
using MediaShelf.Core.Model;
using MediaShelf.Core.Platform;
using MediaShelf.Data;
using MediaShelf.Organizing;
using MediaShelf.Playback;
using MediaShelf.Scanning;
using System.IO;
using System.Text;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media.Imaging;
using System.Windows.Media;
using System.Windows;

namespace MediaShelf.Tests;

/// <summary>1 曲ずつの音声の作品が並ぶフォルダーを、1 枚のカードにする（2026-12-24 ユーザー決定）。</summary>
public sealed class AudioAlbumTests : IDisposable
{
    private readonly TempDirectory _temp = new();
    private readonly List<PlaybackTests.FakePlayer> _players = [];
    private readonly RenameTo _dialogs = new();
    private LibraryService _library = null!;
    private string _root = "";
    private Func<string>? Trace;

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        _temp.Dispose();
    }

    private sealed class RenameTo : IDialogService
    {
        public string? Name { get; set; }
        public string? PickFolder(string title) => null;
        public string? PromptRename(string heading, string currentName, string? extension, Func<string, RenamePreview> preview) => Name;
        public bool Confirm(string heading, string message, IReadOnlyList<string> details, string confirmText) => true;
        public string? PromptText(string heading, string message, string initial, string confirmText, IReadOnlyList<string> suggestions, Func<string, string?> validate) => null;
    }

    private sealed class Players(List<PlaybackTests.FakePlayer> made) : IMediaPlayerFactory
    {
        public IMediaPlayer Create(PlayerOptions options)
        {
            made.Add(new PlaybackTests.FakePlayer { Volume = options.Volume });
            return made[^1];
        }
    }

    private void Put(string relative, string text = "x")
    {
        var path = Path.Combine(_root, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text + relative);
    }

    /// <summary>棚: 曲 3 つの「海辺の町」（「音声」の下。走査が 1 作品にまとめないように、番号と「本編」は付けない）、曲 2 つの「雪の駅」、曲 1 つの「ひとり」、作者のフォルダーの直下の曲 2 つ、ふつうの動画。</summary>
    private ShellViewModel Shell()
    {
        var volumes = new FakeVolumeCatalog();
        volumes.Set("vol-e", _temp.Combine("E"));
        _root = _temp.Combine("E", "棚");
        foreach (var name in new[] { "あ はじまり", "い 波の音", "う おわり" })
            Put($@"音\海辺の町\音声\{name}.mp3");
        Put(@"音\海辺の町\台本.txt", "架空の台本");
        Put(@"音\海辺の町\表紙.jpg");
        Put(@"音\海辺の町\え.jpg");
        Put(@"音\雪の駅\か 雪.mp3");
        Put(@"音\雪の駅\き 汽車.mp3");
        Put(@"音\ひとり\ひとりの夜.mp3");
        Put(@"音\作者^架空\朝の歌.mp3");
        Put(@"音\作者^架空\夜の歌.mp3");
        Put(@"動画\架空.mp4");
        var database = new CatalogDatabase(_temp.Combine("data", "library.db"));
        database.Migrate();
        _library = new LibraryService(new CatalogStore(database), volumes, new DirectoryWalker(new ZipInspector()), new FakeRecycleBin { Holding = _temp.Combine("ごみ箱") },
            new OperationJournal(_temp.Combine("data", "journal", "operations.jsonl")));
        _library.AddRoot(_root);
        _library.ScanRoot(_library.GetRoots().Single());
        Assert.All(_library.ListWorks().Where(w => w.Kind == MediaKind.Audio), w => Assert.Equal(WorkUnit.File, w.Unit));
        var shell = TestShell.Flat(new ShellViewModel(_library, new ShellFileOpener(_ => null), _dialogs, settings: new ViewSettingsStore(_temp.Combine("data", "settings.json")), players: new Players(_players)));
        shell.Reload();
        TestShell.ShowAllMedia(shell);
        shell.GroupBy = GroupBy.None;
        Trace = () => $"{shell.StatusText} {shell.IsContentsOpen} {string.Join(",", shell.Contents?.AllNodes.Select(n => n.Name) ?? [])}";
        return shell;
    }

    private static GroupCard Card(ShellViewModel shell, string title) => shell.Items.OfType<GroupCard>().Single(c => c.Title == title);

    private async Task WaitUntil(Func<bool> condition, string what)
    {
        for (var i = 0; i < 400 && !condition(); i++)
            await Task.Delay(20);
        Assert.True(condition(), what + " " + Trace?.Invoke());
    }

    [Fact]
    public async Task FlatList_ShowsOneCardForEachFolder()
    {
        var shell = Shell();
        var card = Card(shell, "海辺の町");
        Assert.Equal((true, 3, "3 曲", "音声"), (card.IsAlbum, card.Count, card.Reason, card.KindLabel));
        Assert.Equal(["海辺の町", "雪の駅"], shell.Items.OfType<GroupCard>().Select(c => c.Title).Order());
        // 1 曲だけのフォルダー・作者のフォルダーの直下の曲は、そのまま
        Assert.Contains(shell.Items.OfType<WorkRow>(), r => r.Title.Contains("ひとりの夜", StringComparison.Ordinal));
        Assert.Equal(2, shell.Items.OfType<WorkRow>().Count(r => r.Work.SourcePath.Contains("作者^架空", StringComparison.Ordinal)));
        Assert.Contains("1 曲ずつ数えると", shell.CountText);
        // 表紙は、フォルダーの中の表紙らしい画像
        await shell.AlbumCoversLoading;
        Assert.EndsWith("表紙.jpg", card.Cover!.Work.SourcePath);

        // まとめて選んだら、中の曲とふつうの作品が相手
        shell.SelectCommand.Execute(card);
        shell.ToggleSelectCommand.Execute(shell.Items.OfType<WorkRow>().First(r => r.Title.Contains("ひとりの夜", StringComparison.Ordinal)));
        await shell.ToggleFavoriteCommand.ExecuteAsync(null);
        Assert.Equal(4, _library.ListWorks().Count(w => w.IsFavorite));
        Assert.True(Card(shell, "海辺の町").IsSelected);

        // 検索で 1 曲だけ合ったら、その曲
        shell.SearchText = "波の音";
        await WaitUntil(() => shell.Items.Count == 1, "絞り込み");
        Assert.IsType<WorkRow>(shell.Items[0]);
    }

    [Fact]
    public async Task Card_OpensTheTracks_AndEachTrackKeepsItsPlace()
    {
        var shell = Shell();
        await shell.OpenItemCommand.ExecuteAsync(Card(shell, "海辺の町"));
        var contents = Assert.IsType<WorkContentsViewModel>(shell.Contents);
        Assert.Equal(("海辺の町", "3 曲", false), (contents.Title, contents.TrackCountText, contents.CanResume));
        Assert.Contains(contents.AllNodes, n => n.Name == "台本.txt");
        Assert.Empty(contents.Selected);

        contents.Play(contents.AllNodes.Single(n => n.Name == "い 波の音.mp3"));
        await WaitUntil(() => shell.Player is not null, "再生");
        Assert.Equal((3, 1, "海辺の町"), (shell.Player!.Items.Count, shell.Player.Index, shell.Player.Title));
        Assert.True(contents.IsNowPlaying);
        _players[^1].Loaded();
        shell.Player.Seek(42);
        shell.ClosePlayerCommand.Execute(null);

        // 位置は、流した曲の作品に残る
        WorkSummary Track(string name) => _library.ListWorks().Single(w => w.SourcePath.EndsWith(name, StringComparison.Ordinal));
        await WaitUntil(() => _library.GetProgress(Track("い 波の音.mp3"))?.PositionMs == 42_000, "位置の保存");
        Assert.Null(_library.GetProgress(Track("あ はじまり.mp3")));

        // もう一度開くと、その曲の続きから
        await shell.OpenItemCommand.ExecuteAsync(Card(shell, "海辺の町"));
        Assert.Contains("0:42", shell.Contents!.ResumeText);
        shell.Contents.ResumeCommand.Execute(null);
        await WaitUntil(() => shell.Player is not null, "続きから");
        Assert.Equal((1, 42.0), (shell.Player!.Index, _players[^1].LoadedStart));
        shell.ClosePlayerCommand.Execute(null);

        // 曲を開いたら、その曲を選んでおき、「再生」でその曲から
        shell.SearchText = "おわり";
        await WaitUntil(() => shell.Items.Count == 1, "絞り込み");
        await shell.OpenItemCommand.ExecuteAsync(shell.Items[0]);
        Assert.Equal("う おわり.mp3", Assert.Single(shell.Contents!.Selected).Name);
        Assert.False(shell.Contents.CanResume);
        shell.Contents.ResumeCommand.Execute(null);
        await WaitUntil(() => shell.Player is { Index: 2 }, "開いた曲から");
    }

    private static WorkRow Listed(ShellViewModel shell, string name) => shell.ViewerItems.Single(r => r.DisplayName.Contains(name, StringComparison.Ordinal));

    private async Task SwitchTo(ShellViewModel shell, string name)
    {
        shell.ViewerCurrent = Listed(shell, name); // 左の一覧で押す
        await WaitUntil(() => shell.IsContentsOpen && shell.Contents!.Title.Contains(name, StringComparison.Ordinal), name);
        Assert.Same(Listed(shell, name), shell.ViewerCurrent);
    }

    /// <summary>実際のアプリと同じく、画面のスレッドで動かすもの。</summary>
    [Collection(ViewCollection.Name)]
    public sealed class OnScreen : IDisposable
    {
        private readonly AudioAlbumTests _shelf = new();

        public void Dispose() => _shelf.Dispose();

        [Fact]
        public void LeftList_FollowsTheGallery_AndSwitchesWhatIsShown() => UiThread.Run(async () =>
        {
            var shell = _shelf.Shell();
            await shell.OpenItemCommand.ExecuteAsync(Card(shell, "海辺の町"));
            // ギャラリーと同じ並びで、曲の並ぶフォルダーは 1 行
            Assert.Equal((true, false), (shell.IsMediaListVisible, shell.IsNavVisible));
            Assert.Equal(shell.Items.Select(i => i is GroupCard card ? card.Title : i.DisplayName), shell.ViewerItems.Select(r => r.DisplayName));
            Assert.Same(Listed(shell, "海辺の町"), shell.ViewerCurrent);

            // 左で音声を選ぶと、横が入れ替わる。流している音は止めない
            shell.Contents!.PlayFromStartCommand.Execute(null);
            await _shelf.WaitUntil(() => shell.Player is not null, "再生");
            var player = shell.Player;
            await _shelf.SwitchTo(shell, "雪の駅");
            Assert.Equal(2, shell.Contents!.AllNodes.Count(n => n.IsAudio));
            Assert.Same(player, shell.Player);
            Assert.True(shell.ShowMiniPlayerBar);

            // 動画を選ぶと動画、音声へ戻ると動画は閉じる
            shell.ViewerCurrent = Listed(shell, "架空.mp4");
            await _shelf.WaitUntil(() => shell is { IsVideoFull: true, IsContentsOpen: false }, "動画");
            Assert.Equal((false, "架空.mp4"), (shell.IsContentsOpen, shell.ViewerCurrent?.DisplayName));
            await _shelf.SwitchTo(shell, "ひとりの夜");
            Assert.Equal((false, null), (shell.IsVideoOpen, shell.Player));

            // Ctrl+→・← で、前後の音声の作品（動画は飛ばす）
            var audio = shell.ViewerItems.Where(r => r.Kind == MediaKind.Audio).ToList();
            var at = audio.IndexOf(shell.ViewerCurrent!);
            await shell.OpenContentsNeighborCommand.ExecuteAsync(at > 0 ? "previous" : "next");
            Assert.Same(audio[at > 0 ? at - 1 : 1], shell.ViewerCurrent);

            // 閉じると、見ていた作品を一覧で選ぶ
            await _shelf.SwitchTo(shell, "雪の駅");
            shell.CloseContentsCommand.Execute(null);
            Assert.Equal((false, null), (shell.IsMediaListVisible, shell.ViewerCurrent));
            Assert.Same(Card(shell, "雪の駅"), shell.SelectedItem);
        });

        /// <summary>動画がまだ開き切っていないうちに、左で音声や画像を選ぶ: あとから動画が割り込まない。</summary>
        [Fact]
        public void LeftList_TheLastChoiceWins_WhileAVideoIsStillOpening() => UiThread.Run(async () =>
        {
            var shell = _shelf.Shell();
            _shelf.Put(@"絵\架空の絵.jpg");
            _shelf._library.ScanRoot(_shelf._library.GetRoots().Single());
            shell.Reload();
            await shell.OpenItemCommand.ExecuteAsync(Card(shell, "海辺の町"));
            shell.Contents!.PlayFromStartCommand.Execute(null);
            await _shelf.WaitUntil(() => shell.Player is not null, "再生");
            var (player, made) = (shell.Player, _shelf._players.Count);

            shell.ViewerCurrent = Listed(shell, "架空.mp4");
            await _shelf.SwitchTo(shell, "雪の駅");
            await StaysAsync(() => shell is { IsContentsOpen: true, IsVideoOpen: false });
            if (_shelf._players.Count == made) // PC が混んでいると、音声を選ぶ前に動画が開き終えていることがある
                Assert.Same(player, shell.Player); // 流していた音も、そのまま

            shell.ViewerCurrent = Listed(shell, "架空.mp4");
            await _shelf.SwitchTo(shell, "雪の駅"); // 出したままの音声へ、すぐ戻る
            await StaysAsync(() => shell is { IsContentsOpen: true, IsVideoOpen: false });

            shell.ViewerCurrent = Listed(shell, "架空.mp4");
            shell.ViewerCurrent = Listed(shell, "架空の絵");
            await _shelf.WaitUntil(() => shell.Viewer is not null, "画像");
            await StaysAsync(() => shell is { Viewer: not null, IsVideoOpen: false });

            // あとから選んだ動画は、ふつうに開く
            await _shelf.SwitchTo(shell, "ひとりの夜");
            shell.ViewerCurrent = Listed(shell, "架空.mp4");
            await _shelf.WaitUntil(() => shell is { IsVideoOpen: true, IsContentsOpen: false }, "動画");

            // 動画の読み込みが済むころまで、そのまま
            static async Task StaysAsync(Func<bool> condition)
            {
                for (var i = 0; i < 20; i++)
                {
                    await Task.Delay(20);
                    Assert.True(condition());
                }
            }
        });
    }

    [Fact]
    public async Task LeftList_FollowsTheSearch()
    {
        var shell = Shell();
        shell.SearchText = "の歌";
        await WaitUntil(() => shell.Items.Count == 2, "絞り込み");
        await shell.OpenItemCommand.ExecuteAsync(shell.Items[0]);
        Assert.Equal(["朝の歌.mp3", "夜の歌.mp3"], shell.ViewerItems.Select(r => r.DisplayName).Order(StringComparer.Ordinal).Reverse());
        Assert.Same(shell.Items[0], shell.ViewerCurrent);
        shell.CloseContentsCommand.Execute(null);

        // 見出しで分けた一覧では、ギャラリーと同じく 1 曲ずつ。開いた曲の行に印が付く
        shell.SearchText = "";
        shell.GroupBy = GroupBy.Kind;
        await WaitUntil(() => shell.Items.Count > 2, "絞り込みを外す");
        Assert.DoesNotContain(shell.Items, i => i is GroupCard);
        await shell.OpenItemCommand.ExecuteAsync(shell.Items.OfType<WorkRow>().Single(r => r.DisplayName == "い 波の音.mp3"));
        Assert.Equal(shell.Items.Select(i => i.DisplayName).Order(), shell.ViewerItems.Select(r => r.DisplayName).Order());
        Assert.Equal(("海辺の町", "い 波の音.mp3"), (shell.Contents!.Title, shell.ViewerCurrent?.DisplayName));
        shell.ViewerCurrent = Listed(shell, "か 雪.mp3");
        await WaitUntil(() => shell.Contents!.Title == "雪の駅", "次の曲");
        Assert.Equal("か 雪.mp3", Assert.Single(shell.Contents!.Selected).Name);
    }

    [Fact]
    public async Task LeftList_AFolderRowStandsForAllItsTracks_AndDeletingOpensTheNextWork()
    {
        var shell = Shell();
        await WaitUntil(() => !shell.IsScanning, "始めの走査の終わり");
        TestShell.Unhurried(shell);
        bool Exists(string folder) => Directory.EnumerateFiles(Path.Combine(_root, "音", folder), "*.mp3", SearchOption.AllDirectories).Any();
        await shell.OpenItemCommand.ExecuteAsync(Card(shell, "海辺の町"));
        Assert.Equal(3, shell.ActionTargets.Count);

        // 選んだ行が相手。見ている作品はそのまま
        shell.TogglePickCommand.Execute(Listed(shell, "雪の駅"));
        Assert.Equal((2, "雪の駅"), (shell.ActionTargets.Count, shell.ActionTargetText));
        await shell.WorkActionCommand.ExecuteAsync("delete");
        await WaitUntil(() => !Exists("雪の駅"), "選んだフォルダーの削除");
        Assert.Equal((true, "海辺の町"), (shell.IsContentsOpen, shell.Contents!.Title));
        Assert.DoesNotContain(shell.ViewerItems, r => r.DisplayName == "雪の駅");

        // 見ている作品を消すと、流している音を止めて、次の作品
        shell.Contents.PlayFromStartCommand.Execute(null);
        await WaitUntil(() => shell.Player is not null, "再生");
        await shell.WorkActionCommand.ExecuteAsync("delete");
        await WaitUntil(() => !Exists("海辺の町"), "見ていたフォルダーの削除");
        Assert.True(shell.IsMediaListVisible);
        Assert.NotEqual("海辺の町", shell.ViewerCurrent?.DisplayName);
        Assert.NotNull(shell.ViewerCurrent);

        await shell.UndoCommand.ExecuteAsync(null);
        Assert.True(Exists("海辺の町"));
        await WaitUntil(() => shell.ViewerItems.Any(r => r.DisplayName == "海辺の町"), "左の一覧に戻る");
    }

    [Fact]
    public async Task Tree_TheFolderCardOpensTheTracks_AndTracksCanStillBeListed()
    {
        var shell = Shell();
        shell.SelectedNav = shell.NavItems.First(n => n.Label == "音声");
        shell.GroupBy = GroupBy.Tree;
        shell.GroupDisplay = GroupDisplay.Folders;
        while (shell.Items.OfType<GroupCard>().FirstOrDefault(c => c.Title is "棚" or "音") is { } up)
            await shell.OpenItemCommand.ExecuteAsync(up);
        var card = Card(shell, "海辺の町");
        Assert.True(card.IsAlbum);
        Assert.False(Card(shell, "作者^架空").IsAlbum);
        await shell.OpenItemCommand.ExecuteAsync(card);
        Assert.Equal("海辺の町", shell.Contents!.Title);

        // 「次の作品」は、次のカードのフォルダーへ
        shell.Contents.PlayFromStartCommand.Execute(null);
        await WaitUntil(() => shell.Player?.Title == "海辺の町", "再生");
        shell.Player!.NextWorkCommand.Execute(null);
        await WaitUntil(() => shell.Player?.Title == "雪の駅", "次のカード");
        shell.ClosePlayerCommand.Execute(null);
        shell.CloseContentsCommand.Execute(null);

        card = Card(shell, "海辺の町");
        shell.PrepareCardMenu(card);
        Assert.True(shell.CardCanListTracks);
        shell.ListAlbumTracksCommand.Execute(null);
        shell.EndCardMenu(card);
        Assert.DoesNotContain(shell.Items, i => i is GroupCard { IsAlbum: true, Title: "海辺の町" });
        Assert.True(shell.IsInGroup);
    }

    [Fact]
    public async Task Tracks_CanBeRenamedAndDeletedFromTheScreen()
    {
        var shell = Shell();
        await shell.OpenItemCommand.ExecuteAsync(Card(shell, "海辺の町"));
        var contents = shell.Contents!;
        _dialogs.Name = "い 風の音";
        await WaitUntil(() => !shell.IsScanning, "始めの走査の終わり");
        contents.Pick(contents.AllNodes.Single(n => n.Name == "い 波の音.mp3"));
        contents.FileActionCommand.Execute("rename");
        await WaitUntil(() => shell.Contents is { } now && now.AllNodes.Any(n => n.Name == "い 風の音.mp3"), "名前の変更");
        Assert.Contains(_library.ListWorks(), w => w.SourcePath.EndsWith("い 風の音.mp3", StringComparison.Ordinal));

        // 最初の曲を消しても、残りの曲の画面のまま
        contents = shell.Contents!;
        contents.Pick(contents.AllNodes.Single(n => n.Name == "あ はじまり.mp3"));
        contents.FileActionCommand.Execute("delete");
        await WaitUntil(() => shell.Contents is { } now && now.AllNodes.Count(n => n.IsAudio) == 2, "1 曲減る");
        await shell.FileWork;
        Assert.Equal(2, shell.Contents!.AllNodes.Count(n => n.IsAudio));
        Assert.True(shell.IsContentsOpen);
        Assert.False(File.Exists(Path.Combine(_root, @"音\海辺の町\音声\あ はじまり.mp3")));
        await WaitUntil(() => Card(shell, "海辺の町").Count == 2, "カードの曲の数");
        await shell.UndoCommand.ExecuteAsync(null);
        Assert.True(File.Exists(Path.Combine(_root, @"音\海辺の町\音声\あ はじまり.mp3")));
        // 戻した曲は、開いたままの画面にもすぐ出る
        Assert.True(shell.IsContentsOpen);
        Assert.Equal(3, shell.Contents!.AllNodes.Count(n => n.IsAudio));
    }

    /// <summary>曲（それだけで 1 つの作品）と台本を一緒に選んで消しても、どちらも一覧から外れる。</summary>
    [Fact]
    public void ATrackAndAScript_AreDeletedTogether() => UiThread.Run(async () =>
    {
        var shell = Shell();
        await shell.OpenItemCommand.ExecuteAsync(Card(shell, "海辺の町"));
        await WaitUntil(() => !shell.IsScanning, "始めの走査の終わり");
        var contents = shell.Contents!;
        contents.Tab = ContentTab.Folders; // 曲と台本が一緒に並ぶ形
        foreach (var folder in contents.AllNodes.Where(n => n.IsFolder))
            folder.IsExpanded = true;
        contents.Pick(contents.AllNodes.Single(n => n.Name == "い 波の音.mp3"));
        contents.Pick(contents.AllNodes.Single(n => n.Name == "台本.txt"), toggle: true);
        Assert.Equal(2, contents.Selected.Count);
        contents.FileActionCommand.Execute("delete");
        string[] gone = [@"音\海辺の町\音声\い 波の音.mp3", @"音\海辺の町\台本.txt"];
        await WaitUntil(() => gone.All(p => !File.Exists(Path.Combine(_root, p))), "ごみ箱へ移る");
        await shell.FileWork;
        Assert.DoesNotContain(shell.Contents!.AllNodes, n => n.Name is "い 波の音.mp3" or "台本.txt");
        Assert.Equal(2, shell.Contents!.AllNodes.Count(n => n.IsAudio));
    });

    [Fact]
    public async Task Cover_FollowsThePicturesInTheFolder()
    {
        var shell = Shell();
        await shell.AlbumCoversLoading;
        Assert.EndsWith(".mp3", Card(shell, "雪の駅").Cover!.Work.SourcePath);
        // あとから表紙を足す・消す
        Put(@"音\雪の駅\表紙.jpg");
        File.Delete(Path.Combine(_root, @"音\海辺の町\表紙.jpg"));
        await WaitUntil(() => !shell.IsScanning, "始めの走査の終わり");
        _library.ScanRoot(_library.GetRoots().Single());
        shell.Reload();
        await shell.AlbumCoversLoading;
        Assert.EndsWith("表紙.jpg", Card(shell, "雪の駅").Cover!.Work.SourcePath);
        Assert.EndsWith("え.jpg", Card(shell, "海辺の町").Cover!.Work.SourcePath);
    }

    [Fact]
    public async Task Recommend_ShowsOneTileForEachFolder()
    {
        var shell = Shell();
        WorkSummary Track(string name) => _library.ListWorks().Single(w => w.SourcePath.EndsWith(name, StringComparison.Ordinal));
        _library.SaveProgress(Track("か 雪.mp3"), 0, 95_000);
        _library.SaveProgress(Track("あ はじまり.mp3"), 0, 40_000);
        _library.SaveProgress(Track("い 波の音.mp3"), 0, 65_000); // 最後に聴いた曲
        await WaitUntil(() => !shell.IsScanning, "始めの走査の終わり");
        shell.SelectedNav = shell.NavItems.First(n => n.IsRecommend);
        await shell.RecommendLoading;
        RecommendRow? Row() => shell.Recommendations.SingleOrDefault(r => r.Key == ShellViewModel.ContinueShelf);
        Assert.Equal([("海辺の町", "1:05"), ("雪の駅", "1:35")], Row()!.Tiles.Select(t => (t.Name, t.Badge)));

        // 「これを出さない」は、フォルダーのどの曲も出さない
        await shell.HideRecommendedCommand.ExecuteAsync(Row()!.Tiles[0]);
        await shell.RecommendLoading;
        Assert.Equal(["雪の駅"], Row()!.Tiles.Select(t => t.Name));
    }

    [Fact]
    public async Task NextWork_SkipsTheTracksOfTheSameFolder()
    {
        var shell = Shell();
        await shell.OpenItemCommand.ExecuteAsync(Card(shell, "海辺の町"));
        shell.Contents!.PlayFromStartCommand.Execute(null);
        await WaitUntil(() => shell.Player is not null, "再生");
        shell.Player!.NextWorkCommand.Execute(null);
        await WaitUntil(() => shell.Player?.Title == "雪の駅", "次の作品は、次のフォルダー");
        Assert.Equal((2, 0), (shell.Player!.Items.Count, shell.Player.Index));
    }
}
