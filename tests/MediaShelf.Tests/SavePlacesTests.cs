using System.IO;
using System.Windows;
using System.Windows.Controls;
using MediaShelf.App.Collect;
using MediaShelf.App.Services;
using MediaShelf.App.ViewModels;
using MediaShelf.App.Views;
using MediaShelf.Collecting;
using MediaShelf.Core.Model;
using MediaShelf.Core.Platform;
using MediaShelf.Data;
using MediaShelf.Scanning;

namespace MediaShelf.Tests;

/// <summary>
/// フォルダーと保存先を MediaShelf に任せる（2026-12-17 ユーザー希望）: メディアは名前だけで足せ、サイトは入れるメディアで覚える。
/// </summary>
public sealed class SavePlacesTests : IDisposable
{
    private readonly TempDirectory _temp = new();
    private readonly FakeVolumeCatalog _volumes = new();
    private readonly LibraryService _library;
    private readonly string _top;

    public SavePlacesTests()
    {
        var database = new CatalogDatabase(_temp.Combine("data", "library.db"));
        database.Migrate();
        _library = new LibraryService(new CatalogStore(database), _volumes, new DirectoryWalker(new ZipInspector()));
        _top = _temp.Combine("E", "Media");
        Directory.CreateDirectory(_top);
        _volumes.Set("vol-e", _temp.Combine("E"));
    }

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        _temp.Dispose();
    }

    private sealed class NullOpener : IFileOpener
    {
        public OpenResult Open(string fullPath) => OpenResult.Opened;

        public OpenResult Reveal(string fullPath) => OpenResult.Opened;
    }

    private sealed class Dialogs : IDialogService
    {
        public Func<MediaEditRequest, MediaEditOptions?, MediaEditRequest?> OnEdit { get; set; } = (_, _) => null;
        public int Settings { get; private set; }

        public IReadOnlyList<string> Picks { get; set; } = [];

        public string? PickFolder(string title) => null;

        public IReadOnlyList<string> PickFolders(string title) => Picks;

        public string? PromptRename(string heading, string currentName, string? extension, Func<string, RenamePreview> preview) => null;

        public bool Confirm(string heading, string message, IReadOnlyList<string> details, string confirmText) => true;

        /// <summary>選ぶ画面で返すもの（順に。尽きたら null）。聞かれた見出しは Asked に残す。</summary>
        public Queue<string?> Choices { get; } = new();

        public List<string> Asked { get; } = [];

        public string? Choose(string heading, string message, IReadOnlyList<string> options, string? selected, string confirmText)
        {
            Asked.Add(heading);
            return Choices.TryDequeue(out var choice) ? choice : null;
        }

        public MediaEditRequest? EditMedia(string heading, MediaEditRequest initial, MediaEditRequest? defaults,
            Func<MediaEditRequest, string?> validate, MediaEditOptions? options = null) => OnEdit(initial, options);

        public MediaEditRequest? EditMediaSettings(string heading, MediaEditRequest initial, MediaEditRequest? defaults,
            Func<MediaEditRequest, string?> validate, MediaEditOptions? options = null)
        {
            Settings++;
            return OnEdit(initial, options);
        }
    }

    private ShellViewModel Shell(Dialogs? dialogs = null, bool fallback = true)
    {
        var shell = TestShell.Flat(new ShellViewModel(_library, new NullOpener(), dialogs ?? new Dialogs(), settings: new ViewSettingsStore(_temp.Combine("data", "settings.json")))
        {
            FallbackLibraryHome = fallback ? _ => _top : null,
        });
        shell.Reload();
        return shell;
    }

    private Store NewStore(ShellViewModel shell) => new(_temp.Combine("data", "collect.db")) { MediaFolder = shell.SaveFolderOf };

    private async Task<string> AddAsync(ShellViewModel shell, Dialogs dialogs, string name, MediaKind openAs = MediaKind.Image, IReadOnlyList<string>? extensions = null)
    {
        dialogs.OnEdit = (initial, _) => initial with { Name = name, OpenAs = openAs, Extensions = extensions ?? initial.Extensions };
        await shell.AddMediaCommand.ExecuteAsync(null);
        return shell.MediaRows.Single(r => r.Name == name).Media.Id;
    }

    [Fact]
    public void AddingAMedia_NeedsOnlyAName_AndMediaShelfMakesTheFolder() => UiThread.Run(async () =>
    {
        var dialogs = new Dialogs();
        var shell = Shell(dialogs);
        string? shown = null;
        dialogs.OnEdit = (initial, options) =>
        {
            shown = options!.AutoFolder!("架空の絵");
            return initial with { Name = "架空の絵" };
        };

        await shell.AddMediaCommand.ExecuteAsync(null);

        var path = Path.Combine(_top, "架空の絵");
        Assert.Equal(path, shown); // 足す前に、どこに作るかを見せる
        Assert.True(Directory.Exists(path));
        var media = shell.MediaRows.Single(r => r.Name == "架空の絵").Media;
        Assert.Equal(path, shell.FullPathOfMediaFolder(Assert.Single(media.Folders)));
    });

    [Fact]
    public void WithoutAPlace_NothingIsMadeOnTheDisk() => UiThread.Run(async () =>
    {
        var dialogs = new Dialogs();
        var shell = Shell(dialogs, fallback: false);
        Assert.Null(shell.LibraryHomePath);
        var id = await AddAsync(shell, dialogs, "架空の絵");
        Assert.Empty(shell.MediaRows.Single(r => r.Media.Id == id).Media.Folders);
        Assert.Empty(Directory.GetDirectories(_top));
    });

    [Fact]
    public void TheHome_IsWhereMostMediaFoldersAre_AndCanBeChosen() => UiThread.Run(async () =>
    {
        var dialogs = new Dialogs();
        var shell = Shell(dialogs);
        await AddAsync(shell, dialogs, "架空の絵");
        await AddAsync(shell, dialogs, "架空の本", MediaKind.Manga);
        var plain = new ShellViewModel(_library, new NullOpener(), new Dialogs());
        plain.Reload();
        Assert.Equal(_top, plain.LibraryHomePath); // 2 つ並んでいる場所を選ぶ（渡した決め方は使わない）

        var other = _temp.Combine("E", "Other");
        shell.SetLibraryHome(other);
        Assert.Equal(other, shell.LibraryHomePath);
        Assert.Equal(other, Shell().LibraryHomePath); // 覚えている
        shell.SetLibraryHome(null);
        Assert.Equal(_top, shell.LibraryHomePath);
    });

    [Fact]
    public void ChoosingAMediaForASite_MakesItsFolder_AndFollowsTheMedia() => UiThread.Run(async () =>
    {
        var dialogs = new Dialogs();
        var shell = Shell(dialogs);
        var store = NewStore(shell);
        var id = await AddAsync(shell, dialogs, "架空の絵");

        await shell.SetSaveMediaAsync(store, Sources.Pixiv, id);
        Assert.Equal(Path.Combine(_top, "架空の絵"), FileNames.ResolveFolder(store, Sources.Pixiv));
        Assert.Equal("架空の絵", shell.DescribeSavePlace(store, Sources.Pixiv));

        // まだフォルダーのない基本メディアは、保存を始めるときに作ってメディアに足す
        await shell.SetSaveMediaAsync(store, Sources.YouTube, null);
        var video = shell.MediaRows.Single(r => r.Media.Id == BuiltinMedia.Video).Media;
        Assert.Equal(FileNames.ResolveFolder(store, Sources.YouTube), shell.FullPathOfMediaFolder(Assert.Single(video.Folders)));
        Assert.True(Directory.Exists(FileNames.ResolveFolder(store, Sources.YouTube)));
        await Task.WhenAll(shell.EnsureSaveFolderAsync(store, Sources.YouTube), shell.EnsureSaveFolderAsync(store, Sources.YouTube));
        Assert.Single(shell.MediaRows.Single(r => r.Media.Id == BuiltinMedia.Video).Media.Folders); // 2 回足さない
    });

    [Fact]
    public void OldFolders_ThatAreAMediaFolder_BecomeTheMedia_AndOthersStay() => UiThread.Run(async () =>
    {
        var dialogs = new Dialogs();
        var shell = Shell(dialogs);
        var store = NewStore(shell);
        var id = await AddAsync(shell, dialogs, "架空の絵");
        var folder = Path.Combine(_top, "架空の絵");
        store.SetSetting(SettingKeys.SaveFolderFor(Sources.Pixiv), folder + "\\");
        store.SetSetting(SettingKeys.SaveFolderFor(Sources.YouTube), @"F:\架空の場所");
        var before = FileNames.ResolveFolder(store, Sources.Pixiv)!.TrimEnd('\\');

        shell.AdoptSaveFolders(store);

        Assert.Null(store.GetSetting(SettingKeys.SaveFolderFor(Sources.Pixiv)));
        Assert.Equal(id, store.GetSetting(SettingKeys.SaveMediaFor(Sources.Pixiv)));
        Assert.Equal(before, FileNames.ResolveFolder(store, Sources.Pixiv)); // 保存する場所は変わらない
        Assert.Equal(@"F:\架空の場所", FileNames.ResolveFolder(store, Sources.YouTube)); // 例外はそのまま

        store.SetSetting(SettingKeys.SaveFolderFor(Sources.Pixiv), folder); // あとで自分で指定したものは、読み替えない
        shell.AdoptSaveFolders(store);
        Assert.Equal(folder, store.GetSetting(SettingKeys.SaveFolderFor(Sources.Pixiv)));
    });

    [Fact]
    public void TheSiteMenu_ChoosesTheMedia_WithoutTheSettingsPage() => UiThread.Run(async () =>
    {
        var dialogs = new Dialogs();
        var shell = Shell(dialogs);
        var store = NewStore(shell);
        var id = await AddAsync(shell, dialogs, "架空の絵");
        var changed = 0;

        var menu = SavePlaceMenu.Create(shell, store, Sources.Pixiv, _ => { }, () => changed++, () => null);
        Assert.Contains("おまかせ", (string)menu.Header);
        menu.Items.OfType<MenuItem>().Single(m => (string)m.Header == "架空の絵").RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
        for (var i = 0; i < 100 && changed == 0; i++)
            await Task.Delay(20);

        Assert.Equal(id, store.GetSetting(SettingKeys.SaveMediaFor(Sources.Pixiv)));
        menu = SavePlaceMenu.Create(shell, store, Sources.Pixiv, _ => { }, () => { }, () => null);
        Assert.Equal("保存先：架空の絵", menu.Header);
        Assert.Equal("架空の絵", menu.Items.OfType<MenuItem>().Single(m => m.IsChecked).Header);

        // 例外として場所を指定しているときは、そこにチェック
        store.SetSetting(SettingKeys.SaveFolderFor(Sources.Pixiv), @"F:\架空の場所");
        menu = SavePlaceMenu.Create(shell, store, Sources.Pixiv, _ => { }, () => { }, () => null);
        Assert.StartsWith("別のフォルダーを指定", (string)menu.Items.OfType<MenuItem>().Single(m => m.IsChecked).Header);
    });

    [Fact]
    public void RareSettings_AppearOnlyWhenSearched() => UiThread.Run(async () =>
    {
        var rare = new SettingsGroup { Header = "めったに使わない" };
        var row = new SettingsRow { Header = "ふつうの行" };
        var hidden = new SettingsRow { Header = "隠れた行" };
        var rows = new SettingsRows();
        rows.Children.Add(row);
        rows.Children.Add(hidden);
        var usual = new SettingsGroup { Header = "いつもの", Content = rows };
        SettingsSearch.SetOnlyWhenSearched(rare, true);
        SettingsSearch.SetOnlyWhenSearched(hidden, true);
        var root = new StackPanel();
        root.Children.Add(rare);
        root.Children.Add(usual);

        SettingsSearch.Filter(root, text => text.Contains("隠れた"));
        Assert.Equal((Visibility.Collapsed, Visibility.Visible, Visibility.Collapsed), (rare.Visibility, hidden.Visibility, row.Visibility));
        SettingsSearch.Filter(root, text => text.Contains("めったに"));
        Assert.Equal(Visibility.Visible, rare.Visibility);
        SettingsSearch.Filter(root, null); // 検索をやめたら、また隠す
        Assert.Equal((Visibility.Collapsed, Visibility.Collapsed, Visibility.Visible), (rare.Visibility, hidden.Visibility, row.Visibility));
        Assert.Equal(Visibility.Visible, usual.Visibility);
        await Task.CompletedTask;
    });

    /// <summary>2026-12-17 ユーザー「メディアの存在をあまり意識させたくない」: フォルダーを選ぶだけで、中身に合うメディアに入る。</summary>
    [Fact]
    public void AddingFolders_PutsThemWhereTheirContentsBelong() => UiThread.Run(async () =>
    {
        var dialogs = new Dialogs();
        var shell = Shell(dialogs);
        void Put(string path, int size)
        {
            var full = Path.Combine(_top, path);
            Directory.CreateDirectory(Path.GetDirectoryName(full)!);
            File.WriteAllBytes(full, new byte[size]);
        }
        Put(@"架空の動画\a.mp4", 9000);
        for (var i = 0; i < 20; i++)
            Put($@"架空の動画\thumb{i}.jpg", 50); // 横の小さな絵には引きずられない
        Put(@"架空の絵\中\b.png", 100);
        Put(@"架空のゲーム\game.exe", 10);
        Put(@"架空のゲーム\data.bin", 900);
        Put(@"架空のゲーム\title.png", 100);
        Put(@"いろいろ\c.mp3", 500);
        Put(@"いろいろ\d.zip", 500);
        Put(@"メモ\e.txt", 10);
        string P(string name) => Path.Combine(_top, name);
        Assert.Equal([MediaKind.Video], ShellViewModel.KindsIn(P("架空の動画")));
        Assert.Equal([MediaKind.Image], ShellViewModel.KindsIn(P("架空の絵")));
        Assert.Equal([MediaKind.Game], ShellViewModel.KindsIn(P("架空のゲーム")));
        Assert.Equal([MediaKind.Audio, MediaKind.Manga], ShellViewModel.KindsIn(P("いろいろ")).Order());
        Assert.Empty(ShellViewModel.KindsIn(P("メモ")));
        Assert.Empty(ShellViewModel.KindsIn(P("ない場所")));

        MediaDefinition Of(string key) => shell.MediaRows.Single(r => r.Media.BuiltinKey == key).Media;
        Assert.True(Of(BuiltinMedia.Image).Hidden); // 初めは隠れている
        dialogs.Picks = [P("架空の動画"), P("架空の絵"), P("いろいろ"), P("メモ")];
        await shell.AddFoldersCommand.ExecuteAsync(null);

        string[] FoldersOf(string key) => [.. Of(key).Folders.Select(f => Path.GetFileName(shell.FullPathOfMediaFolder(f)!))];
        Assert.Equal(["架空の動画"], FoldersOf(BuiltinMedia.Video));
        Assert.Equal(["架空の絵"], FoldersOf(BuiltinMedia.Image));
        Assert.Equal(["いろいろ"], FoldersOf(BuiltinMedia.Audio));
        Assert.Equal(["いろいろ"], FoldersOf(BuiltinMedia.Document));
        Assert.Empty(FoldersOf(BuiltinMedia.Fan));
        Assert.False(Of(BuiltinMedia.Image).Hidden); // 入れたので出す
        Assert.Contains("「メモ」", shell.StatusText);

        dialogs.Picks = [P(@"架空の絵\中")]; // もう入っているものは足さない
        await shell.AddFoldersCommand.ExecuteAsync(null);
        Assert.Equal(["架空の絵"], FoldersOf(BuiltinMedia.Image));
        Assert.Contains("もう入っています", shell.StatusText);
    });

    /// <summary>2026-12-18: フォルダーの右クリックの「MediaShelf に追加」。いくつも選ぶと 1 つずつ届くので、読み込みを待ってまとめて入れる。</summary>
    [Fact]
    public void FoldersAddedFromExplorer_WaitForTheLibrary_AndGoInTogether() => UiThread.Run(async () =>
    {
        var shell = Shell(new Dialogs());
        void Put(string path)
        {
            var full = Path.Combine(_top, path);
            Directory.CreateDirectory(Path.GetDirectoryName(full)!);
            File.WriteAllBytes(full, new byte[100]);
        }
        Put(@"架空の動画\a.mp4");
        Put(@"架空の絵\b.png");
        var loaded = new TaskCompletionSource();
        var first = shell.AddFolderFromWindowsAsync(Path.Combine(_top, "架空の動画") + "\\", loaded.Task);
        var second = shell.AddFolderFromWindowsAsync(Path.Combine(_top, "架空の絵"), loaded.Task);
        Assert.Same(first, second); // まとめて入れる
        await Task.Delay(50);
        Assert.Empty(shell.MediaRows.Single(r => r.Media.BuiltinKey == BuiltinMedia.Video).Media.Folders); // 読み込みが終わるまで待つ
        loaded.SetResult();
        await first;
        string[] FoldersOf(string key) => [.. shell.MediaRows.Single(r => r.Media.BuiltinKey == key).Media.Folders.Select(f => Path.GetFileName(shell.FullPathOfMediaFolder(f)!))];
        Assert.Equal(["架空の動画"], FoldersOf(BuiltinMedia.Video));
        Assert.Equal(["架空の絵"], FoldersOf(BuiltinMedia.Image));

        await shell.AddFolderFromWindowsAsync(Path.Combine(_top, "ない場所"), null); // 消えたフォルダーは黙って飛ばす
        Assert.Equal(["架空の動画"], FoldersOf(BuiltinMedia.Video));
    });

    private void PutBooks(string folder, params string[] names)
    {
        Directory.CreateDirectory(folder);
        foreach (var name in names)
        {
            using var zip = System.IO.Compression.ZipFile.Open(Path.Combine(folder, name + ".zip"), System.IO.Compression.ZipArchiveMode.Create);
            using var page = zip.CreateEntry("001.jpg").Open();
            page.Write(new byte[64]);
        }
    }

    private async Task<(ShellViewModel Shell, Dialogs Dialogs, string Doujin, string Comic)> TwoBookMediaAsync()
    {
        var dialogs = new Dialogs();
        var shell = Shell(dialogs);
        var doujin = await AddAsync(shell, dialogs, "架空の同人誌", MediaKind.Manga, ["zip"]);
        var comic = await AddAsync(shell, dialogs, "架空の漫画", MediaKind.Manga, ["zip"]);
        PutBooks(Path.Combine(_top, "架空の同人誌"), "(C105) [架空サークル (架空作者)] 海", "(C104) [空の会 (空)] 山", "[雲の会 (雲)] 川");
        PutBooks(Path.Combine(_top, "架空の漫画"), "海の物語", "山の物語", "川の物語");
        await shell.ScanAllCommand.ExecuteAsync(null);
        return (shell, dialogs, doujin, comic);
    }

    /// <summary>
    /// 2026-12-18 ユーザー希望「このフォルダ！って登録してあとは自動で分類」（ADR 0021）: 同じ種類のメディアが 2 つあれば、
    /// 名前の形が似ているほうに入れる。決めきれなければ聞く。
    /// </summary>
    [Fact]
    public void AddingFolders_GoToTheMediaWithTheSameKindOfNames() => UiThread.Run(async () =>
    {
        var (shell, dialogs, doujin, comic) = await TwoBookMediaAsync();
        var newDoujin = _temp.Combine("E", "届いた同人誌");
        var newComic = _temp.Combine("E", "届いた漫画");
        var mixed = _temp.Combine("E", "まざったもの");
        PutBooks(newDoujin, "(C106) [架空の輪 (輪)] 星", "[架空の環 (環)] 月");
        PutBooks(newComic, "星の物語", "月の物語");
        PutBooks(mixed, "(C106) [架空の輪 (輪)] 風", "風の物語");

        await shell.AddFoldersAsync([newDoujin, newComic]);
        string[] FoldersOf(string id) => [.. shell.MediaRows.Single(r => r.Media.Id == id).Media.Folders.Select(f => Path.GetFileName(shell.FullPathOfMediaFolder(f)!)).Order(StringComparer.Ordinal)];
        Assert.Equal(new[] { "架空の同人誌", "届いた同人誌" }.Order(StringComparer.Ordinal), FoldersOf(doujin));
        Assert.Equal(new[] { "架空の漫画", "届いた漫画" }.Order(StringComparer.Ordinal), FoldersOf(comic));
        Assert.Empty(dialogs.Asked);

        await shell.AddFoldersAsync([mixed]); // 決めきれない: 聞いて、やめたら入れない
        Assert.Equal(["「まざったもの」をどこに入れますか"], dialogs.Asked);
        Assert.DoesNotContain("まざったもの", FoldersOf(comic));
        Assert.Contains("入れませんでした", shell.StatusText);

        dialogs.Choices.Enqueue("架空の漫画");
        await shell.AddFoldersAsync([mixed]);
        Assert.Contains("まざったもの", FoldersOf(comic));
        Assert.DoesNotContain("まざったもの", FoldersOf(doujin));
    });

    /// <summary>2026-12-18 ユーザー回答「成人向けは年齢区分にまとめていい」: メディアをほかのメディアにまとめ、R18 はフォルダーの既定の年齢区分にする。</summary>
    [Fact]
    public void MergingAMedia_MovesItsFolders_AndCanMarkThemR18() => UiThread.Run(async () =>
    {
        var (shell, dialogs, doujin, comic) = await TwoBookMediaAsync();
        var adult = await AddAsync(shell, dialogs, "架空のエロ同人誌", MediaKind.Manga, ["zip"]);
        PutBooks(Path.Combine(_top, "架空のエロ同人誌"), "雨の本");
        await shell.ScanAllCommand.ExecuteAsync(null);
        var source = shell.MediaRows.Single(r => r.Media.Id == adult).Media.Folders.Single();
        GroupCard Card(string media) => new(media, 0, 0, null, null) { MediaId = media };
        shell.MediaHubShowsCards = true;
        shell.SelectedNav = shell.NavItems.First(n => n.Label == ShellViewModel.MediaHubLabel);
        shell.PrepareCardMenu(Card(adult));
        Assert.True(shell.CardCanMergeMedia);
        var builtin = shell.MediaRows.Single(r => r.Media.BuiltinKey == BuiltinMedia.Document).Media.Id;
        shell.PrepareCardMenu(Card(builtin));
        Assert.False(shell.CardCanMergeMedia); // 基本のメディアはまとめない（消せない）

        await shell.MergeCardMediaCommand.ExecuteAsync(Card(adult)); // 選ぶのをやめたら何もしない
        Assert.Contains(shell.MediaRows, r => r.Media.Id == adult);

        dialogs.Choices.Enqueue("架空の同人誌");
        dialogs.Choices.Enqueue(ShellViewModel.MergeAsAdult);
        await shell.MergeCardMediaCommand.ExecuteAsync(Card(adult));
        Assert.DoesNotContain(shell.MediaRows, r => r.Media.Id == adult);
        Assert.Contains(source, shell.MediaRows.Single(r => r.Media.Id == doujin).Media.Folders);
        Assert.Equal(AgeRating.R18, _library.GetFolderPolicies().Own(source.RootId, source.RelativePath)?.AgeRating);
        Assert.Contains("R18", shell.StatusText);
    });

    /// <summary>2026-12-21 ユーザー「メディア自体をエロ扱い」: メディアの右クリックで、対象フォルダーの既定の年齢区分を R18 にする・外す。</summary>
    [Fact]
    public void AMedia_CanBeMarkedR18_AndBack() => UiThread.Run(async () =>
    {
        var (shell, dialogs, doujin, _) = await TwoBookMediaAsync();
        var folder = shell.MediaRows.Single(r => r.Media.Id == doujin).Media.Folders.First();
        GroupCard Card(string media) => new(media, 0, 0, null, null) { MediaId = media };
        shell.MediaHubShowsCards = true;
        shell.SelectedNav = shell.NavItems.First(n => n.Label == ShellViewModel.MediaHubLabel);
        shell.PrepareCardMenu(Card(doujin));
        Assert.True(shell.CardCanMarkMediaAdult);
        Assert.Equal("このメディアを R18 にする", shell.CardMediaAdultText);

        await shell.ToggleCardMediaAdultCommand.ExecuteAsync(Card(doujin));
        Assert.Equal(AgeRating.R18, _library.GetFolderPolicies().Own(folder.RootId, folder.RelativePath)?.AgeRating);
        Assert.Contains(shell.MediaRows.Single(r => r.Media.Id == doujin).Media.Folders, f => f == folder);
        shell.PrepareCardMenu(Card(doujin));
        Assert.Equal("このメディアの R18 をやめる", shell.CardMediaAdultText);
        Assert.Contains("R18 にしました", shell.StatusText);

        await shell.ToggleCardMediaAdultCommand.ExecuteAsync(Card(doujin));
        Assert.Null(_library.GetFolderPolicies().Own(folder.RootId, folder.RelativePath)?.AgeRating);
        shell.PrepareCardMenu(Card(doujin));
        Assert.Equal("このメディアを R18 にする", shell.CardMediaAdultText);
    });

    /// <summary>設定の「メディア」に行かずに、メディア別の右クリックから並べ替え・隠す・出す・消すができる。</summary>
    [Fact]
    public void TheMediaCards_CanBeArrangedHiddenAndDeleted() => UiThread.Run(async () =>
    {
        var dialogs = new Dialogs();
        var shell = Shell(dialogs);
        var id = await AddAsync(shell, dialogs, "架空の絵");
        shell.MediaHubShowsCards = true;
        shell.SelectedNav = shell.NavItems.First(n => n.Label == ShellViewModel.MediaHubLabel);
        string[] Shown() => [.. shell.MediaRows.Where(r => r.IsShown).Select(r => r.Media.Id)];
        GroupCard Card(string media) => new(media, 0, 0, null, null) { MediaId = media };

        shell.PrepareCardMenu(Card(id));
        Assert.True(shell.CardCanArrangeMedia && shell.CardCanDeleteMedia && !shell.CardCanHideMedia);
        shell.MoveCardMediaFirstCommand.Execute(Card(id));
        Assert.Equal(id, Shown()[0]);
        shell.MoveCardMediaOnCommand.Execute(Card(id));
        Assert.Equal(id, Shown()[1]); // 隠したメディアは飛ばして、見えている並びで 1 つ
        shell.MoveCardMediaLastCommand.Execute(Card(id));
        Assert.Equal(id, Shown()[^1]);

        var video = shell.MediaRows.Single(r => r.Media.BuiltinKey == BuiltinMedia.Video).Media.Id;
        shell.PrepareCardMenu(Card(video));
        Assert.True(shell.CardCanHideMedia && !shell.CardCanDeleteMedia);
        shell.HideCardMediaCommand.Execute(Card(video));
        Assert.DoesNotContain(video, Shown());
        Assert.True(shell.BackgroundHasHiddenMedia);
        shell.ShowHiddenMediaCommand.Execute(shell.HiddenMediaRows.Single(r => r.Media.Id == video));
        Assert.Contains(video, Shown());

        await shell.DeleteCardMediaCommand.ExecuteAsync(Card(id));
        Assert.DoesNotContain(shell.MediaRows, r => r.Media.Id == id);
    });

    [Fact]
    public void TheMediaScreen_OpensTheSameSettings() => UiThread.Run(async () =>
    {
        var dialogs = new Dialogs();
        var shell = Shell(dialogs);
        var id = await AddAsync(shell, dialogs, "架空の絵");
        dialogs.OnEdit = (initial, _) => initial with { Name = "架空の絵2" };

        await shell.EditMediaInDialogAsync(id);

        Assert.Equal(1, dialogs.Settings);
        Assert.Equal("架空の絵2", shell.MediaRows.Single(r => r.Media.Id == id).Name);
        Assert.Single(shell.MediaRows.Single(r => r.Media.Id == id).Media.Folders); // フォルダーはそのまま
    });
}
