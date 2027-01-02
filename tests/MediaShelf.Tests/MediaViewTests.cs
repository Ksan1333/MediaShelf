using System.IO;
using MediaShelf.App.Services;
using MediaShelf.App.ViewModels;
using MediaShelf.App.Views;
using MediaShelf.Core.Model;
using MediaShelf.Core.Platform;
using MediaShelf.Data;
using MediaShelf.Scanning;

namespace MediaShelf.Tests;

/// <summary>
/// メディアごとの一覧の表示（大きさ・並べ替え・グループ・見せ方）。
/// v0.64.0 はメディアの「表示」タブで決めていた。v0.65.0（2026-11-04 ユーザー決定）からは、メディアを開いて右クリックで変えると
/// そのメディアにだけ自動で覚える（選ぶ画面はない）。メディアの編集画面のタブは 基本・フォルダー・作品のまとめ方・名前の形。
/// 設定は 1 ページで左に目次（メディア／受信箱／表示／タグ／削除／その他。v1.0.2）。ファイル名はすべて架空。
/// </summary>
[Collection(ViewCollection.Name)]
public sealed class MediaViewTests : IDisposable
{
    private readonly TempDirectory _temp = new();
    private readonly FakeVolumeCatalog _volumes = new();
    private readonly LibraryService _library;

    public MediaViewTests()
    {
        var database = new CatalogDatabase(_temp.Combine("data", "library.db"));
        database.Migrate();
        _library = new LibraryService(new CatalogStore(database), _volumes, new DirectoryWalker(new ZipInspector()));
    }

    public void Dispose() => _temp.Dispose();

    private string SettingsPath => _temp.Combine("data", "settings.json");

    private ShellViewModel Shell() =>
        new(_library, new NullOpener(), new Dialogs(), settings: new ViewSettingsStore(SettingsPath));

    private void Library()
    {
        var rootPath = _temp.Combine("E", "Library");
        _volumes.Set("vol-e", _temp.Combine("E"));
        foreach (var relative in new[] { @"10_video\架空の動画.mp4", @"40_audio\架空の曲.mp3", @"40_audio\架空の曲 2.mp3" })
        {
            var path = Path.Combine(rootPath, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllBytes(path, [1, 2, 3]);
        }
        _library.AddRoot(rootPath);
        _library.ScanRoot(Assert.Single(_library.GetRoots()));
    }

    private static MediaViewSettings Current(ShellViewModel s) => new(s.CardSize, s.IsGridView, s.SortBy, s.SortDescending, s.GroupBy, s.GroupDisplay);

    private static NavItem Nav(ShellViewModel shell, string label) => shell.NavItems.Single(n => n.Label == label);

    [Fact]
    public void ChangingTheViewOfAMedia_IsRememberedForThatMediaOnly() => UiThread.Run(() =>
    {
        Library();
        var shell = Shell();
        shell.Reload();
        var common = Current(shell);
        Assert.Equal(CardSize.Medium, common.CardSize);

        // まだ変えていないメディアは共通の表示で開く。グループはフォルダーの階層（2026-11-22 ユーザー希望「全てのメディア別をフォルダで分け入れるように」）
        // 音声は、作者のフォルダーに分けない（2027-01-02 ユーザー希望「作者別のフォルダにわけず、全て同じように出したい」）
        var mediaDefault = common with { GroupBy = GroupBy.Tree, GroupDisplay = GroupDisplay.Folders };
        shell.SelectedNav = Nav(shell, "音声");
        Assert.Equal(mediaDefault with { GroupBy = GroupBy.None }, Current(shell));
        Assert.True(shell.UsesMediaView);
        Assert.Equal("表示は「音声」だけに覚えます", shell.MediaViewNote);

        shell.SetCardSizeCommand.Execute(CardSize.Large); // 右クリックの「大アイコン」
        shell.SetSortByCommand.Execute(SortBy.Size);
        shell.SetGroupByCommand.Execute(GroupBy.Age);
        var audio = mediaDefault with { CardSize = CardSize.Large, SortBy = SortBy.Size, GroupBy = GroupBy.Age };
        Assert.Equal(audio, Current(shell));
        Assert.Equal(2, shell.Works.Count);

        // ほかのメディア・メディア別は共通のまま。大きさも画面ごと（2026-11-11 ユーザー希望「サイズは各画面で別々に」）
        shell.SelectedNav = Nav(shell, "動画");
        Assert.Equal(mediaDefault, Current(shell));
        shell.SelectedNav = Nav(shell, "メディア別");
        Assert.Equal(common, Current(shell));
        Assert.False(shell.UsesMediaView);
        Assert.Equal("並べ替え・グループは、ほかの一覧と共通です", shell.MediaViewNote);
        Assert.Equal(3, shell.Works.Count);

        // すべてで変えると共通が変わる（音声は覚えたまま）
        shell.SetSortByCommand.Execute(SortBy.Added);
        shell.SelectedNav = Nav(shell, "動画");
        Assert.Equal(mediaDefault with { SortBy = SortBy.Added }, Current(shell));
        shell.SelectedNav = Nav(shell, "音声");
        Assert.Equal(audio, Current(shell));
        return Task.CompletedTask;
    });

    /// <summary>
    /// 2026-11-11 ユーザー希望「サイズは各画面で別々にしてほしい」: 大きさは画面ごとに覚える。v0.77.0 までにメディアに覚えた大きさは使わず、
    /// まだ変えていない画面は前の共通の大きさで開く。
    /// </summary>
    [Fact]
    public void CardSize_IsPerScreen_AndOldMediaSizesAreIgnored() => UiThread.Run(() =>
    {
        Library();
        var first = Shell();
        first.Reload();
        var audioId = first.MediaRows.Single(r => r.Name == "音声").Media.Id;
        var store = new ViewSettingsStore(SettingsPath);
        store.Save(store.Load() with
        {
            CardSize = CardSize.Small,
            MediaViews = new() { [audioId] = new MediaViewSettings(CardSize: CardSize.Large, SortBy: SortBy.Size) },
        });

        var shell = Shell();
        shell.Reload();
        shell.SelectedNav = Nav(shell, "音声");
        Assert.Equal(CardSize.Small, shell.CardSize); // 前の版の「大」は使わない
        Assert.Equal(SortBy.Size, shell.SortBy);      // 並べ替えはメディアごとのまま
        shell.SetCardSizeCommand.Execute(CardSize.Medium);
        foreach (var label in new[] { "動画", "メディア別" })
        {
            shell.SelectedNav = Nav(shell, label);
            Assert.Equal(CardSize.Small, shell.CardSize);
        }
        shell.SelectedNav = Nav(shell, "音声");
        Assert.Equal(CardSize.Medium, shell.CardSize);
        var saved = new ViewSettingsStore(SettingsPath).Load();
        Assert.Equal(CardSize.Small, saved.CardSize);
        Assert.Equal(CardSize.Medium, saved.CardSizes!["media:" + audioId]);
        return Task.CompletedTask;
    });

    [Fact]
    public void RememberedViews_AreKeptAfterRestart_AndForgottenWithTheMedia() => UiThread.Run(() =>
    {
        Library();
        var shell = Shell();
        shell.Reload();
        shell.SelectedNav = Nav(shell, "音声");
        shell.SetCardSizeCommand.Execute(CardSize.Small);
        shell.SelectedNav = Nav(shell, "メディア別");
        shell.SetSortByCommand.Execute(SortBy.Added);

        // 共通の表示は設定ファイルの元の欄のまま（大きさは画面ごとなので、音声で変えても共通は変わらない）
        var saved = new ViewSettingsStore(SettingsPath).Load();
        Assert.Equal(new MediaViewSettings(SortBy: SortBy.Added), saved.CommonView);
        var audioId = shell.MediaRows.Single(r => r.Name == "音声").Media.Id;
        Assert.Equal(CardSize.Small, saved.MediaViews![audioId].CardSize);

        var again = Shell();
        again.Reload();
        Assert.Equal(SortBy.Added, again.SortBy);
        Assert.Equal(CardSize.Medium, again.CardSize); // メディア別は変えていないので前の大きさ
        again.SelectedNav = Nav(again, "音声");
        Assert.Equal(CardSize.Small, again.CardSize);
        Assert.Equal(SortBy.Name, again.SortBy); // 音声は変えたときの並べ替え（共通を変える前）のまま
        return Task.CompletedTask;
    });

    /// <summary>
    /// 2026-11-11 ユーザー希望「音声メディアのまとめかたは 04_voice/作者^あああ みたいなフォルダごとにグループ化してほしい。…画像は一番下のフォルダで分けて」:
    /// 前の版の設定ファイルは、ゲーム以外のメディアを 1 回だけ「いちばん上のフォルダー」、画像を「フォルダー」にそろえる。ほかの表示は変えない。
    /// 2026-11-22: 続けて、どのメディアも 1 回だけ「フォルダーの階層」にそろえる（ゲームも。並べ替えなどはそのまま）。
    /// </summary>
    [Fact]
    public void OldSettings_GroupMediaByTheirFoldersOnce() => UiThread.Run(() =>
    {
        Library();
        var first = Shell();
        first.Reload();
        var audioId = first.MediaRows.Single(r => r.Name == "音声").Media.Id;
        var store = new ViewSettingsStore(SettingsPath);
        store.Save(store.Load() with
        {
            ViewDefaultsVersion = 2,
            MediaViews = new()
            {
                [audioId] = new MediaViewSettings(SortBy: SortBy.Size, GroupBy: GroupBy.TopFolder),
                ["game"] = new MediaViewSettings(GroupBy: GroupBy.None, GroupDisplay: GroupDisplay.Sections),
            },
        });

        var shell = Shell();
        shell.Reload();
        shell.SelectedNav = Nav(shell, "音声");
        Assert.Equal((GroupBy.None, GroupDisplay.Folders, SortBy.Size), (shell.GroupBy, shell.GroupDisplay, shell.SortBy)); // 音声だけは、続けて平らに（2027-01-02）
        shell.SelectedNav = Nav(shell, "動画");
        Assert.Equal(GroupBy.Tree, shell.GroupBy);
        var saved = new ViewSettingsStore(SettingsPath).Load();
        Assert.Equal(ViewSettings.CurrentViewDefaultsVersion, saved.ViewDefaultsVersion);
        Assert.Equal(GroupBy.Tree, saved.MediaViews!["image"].GroupBy);
        Assert.Equal((GroupBy.Tree, GroupDisplay.Folders), (saved.MediaViews["game"].GroupBy, saved.MediaViews["game"].GroupDisplay));

        // 2 回目からはそろえない（変えた分を覚える）
        shell.SelectedNav = Nav(shell, "音声");
        shell.SetGroupByCommand.Execute(GroupBy.Age);
        var again = Shell();
        again.Reload();
        again.SelectedNav = Nav(again, "音声");
        Assert.Equal(GroupBy.Age, again.GroupBy);
        return Task.CompletedTask;
    });

    /// <summary>
    /// 2026-11-12 ユーザー指摘「音声メディアのまとめかたは…フォルダごとにグループ化してほしい…この指示出来てませんよ」:
    /// メディア別のカードから入ったときも、そのメディアの表示（作者などのフォルダーごと）を使い、中で変えた表示はそのメディアに覚える。
    /// </summary>
    [Fact]
    public void EnteringAMediaCard_UsesThatMediasView() => UiThread.Run(async () =>
    {
        foreach (var relative in new[] { @"40_audio\作者^架空A\架空の朗読.mp3", @"40_audio\作者^架空B\架空の歌.mp3" })
        {
            var path = _temp.Combine("E", "Library", relative);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllBytes(path, [1, 2, 3]);
        }
        Library();
        var first = Shell();
        first.Reload();
        var audioId = first.MediaRows.Single(r => r.Name == "音声").Media.Id;
        var store = new ViewSettingsStore(SettingsPath);
        store.Save(store.Load() with { ViewDefaultsVersion = 2, MediaViews = [] }); // 前の版の設定（作者などのフォルダーごとにそろえる）
        var shell = Shell();
        shell.Reload();
        shell.SelectedNav = Nav(shell, ShellViewModel.MediaHubLabel);
        var common = (shell.GroupBy, shell.GroupDisplay);
        var audio = shell.Items.OfType<GroupCard>().Single(c => c.Label == "音声");

        await shell.OpenItemCommand.ExecuteAsync(audio);

        // 2027-01-02 からは、作者のフォルダーのカードを挟まず、どのフォルダーの作品も同じように並べる
        Assert.Equal((GroupBy.None, GroupDisplay.Folders), (shell.GroupBy, shell.GroupDisplay));
        Assert.All(shell.Items.OfType<GroupCard>(), c => Assert.True(c.IsAlbum)); // 1 曲ずつの曲が並ぶフォルダーだけは、1 枚のカード
        Assert.Superset(new HashSet<string> { @"40_audio\作者^架空A\架空の朗読.mp3", @"40_audio\作者^架空B\架空の歌.mp3" }, shell.Items.OfType<WorkRow>().Select(r => r.Work.SourcePath).ToHashSet());

        shell.SetGroupByCommand.Execute(GroupBy.Kind); // 中で変えたらこのメディアに覚える（カードからは出ない）
        Assert.Equal(GroupBy.Kind, shell.GroupBy);
        shell.CloseGroupCommand.Execute(null); // 戻る
        Assert.Equal(common, (shell.GroupBy, shell.GroupDisplay)); // メディア別そのものの表示は変わらない
        shell.SelectedNav = Nav(shell, "音声");
        Assert.Equal(GroupBy.Kind, shell.GroupBy);
    });

    /// <summary>2026-11-12: メディアの設定は 1 画面。一覧での分け方は出さず（受け取った値をそのまま返す）、1 作品の決め方は畳んでおく。</summary>
    [Fact]
    public void Editor_IsOnePage_WithoutListGrouping_AndTheAdvancedPartFolded()
    {
        var (names, advanced, value) = StaRunner.Run(() =>
        {
            var options = new MediaEditOptions(true, () => [], f => f.RelativePath);
            var request = new MediaEditRequest("架空のメディア", "picture", MediaKind.Image, ["jpg"], [new MediaFolder("root", "")], null,
                ListGroupBy: GroupBy.Kind, ListDisplay: GroupDisplay.Sections);
            var editor = new MediaEditor(request, null, _ => null, options);
            var names = new[] { "TabBox", "ListPage", "ListTopFolder", "ViewPage" }.Where(n => editor.FindName(n) is not null).ToList();
            var advanced = ((System.Windows.FrameworkElement)editor.FindName("AdvancedPanel")).Visibility;
            return (names, advanced, editor.Value);
        });
        Assert.Empty(names);
        Assert.Equal(System.Windows.Visibility.Collapsed, advanced);
        Assert.Equal((GroupBy.Kind, GroupDisplay.Sections), (value.ListGroupBy!.Value, value.ListDisplay!.Value)); // 分け方は変えずに返す
    }

    [Fact]
    public void Settings_HaveSections_AndUnknownSectionsFallBackToTheFirst()
    {
        // v0.65.0 はタブ。v1.0.2 は 1 ページ。2026-12-16（ユーザー「設定は直して」）: 9 つを 6 つにまとめ、選んだものだけを出す
        Assert.Equal(["機能", "ライブラリ", "表示", "キーボード", "集める", "作る", "Windows との連携", "データと削除"], ShellViewModel.SettingsSections);
        Assert.All(ShellViewModel.SettingsPlaces.Values, section => Assert.Contains(section, ShellViewModel.SettingsSections));
        var shell = Shell();
        Assert.Equal("機能", shell.SettingsSection);
        shell.SettingsSection = "表示";
        Assert.Equal("表示", shell.SettingsSection);
        shell.SettingsSection = "架空の節";
        Assert.Equal("機能", shell.SettingsSection);
        shell.SelectSettingsSectionCommand.Execute("削除");
        Assert.Equal("データと削除", shell.SettingsSection);
        Assert.True(SnapshotOptionsHaveTab("削除"));
        Assert.True(SnapshotOptionsHaveTab("データと削除"));
        Assert.False(SnapshotOptionsHaveTab("架空の節"));
    }

    private static bool SnapshotOptionsHaveTab(string tab) =>
        MediaShelf.App.Diagnostics.SnapshotOptions.TryParse(["--render-snapshot", "x.png", "--page", "設定", "--settings-tab", tab], out var options, out _)
        && options?.SettingsTab == tab;

    private sealed class NullOpener : IFileOpener
    {
        public OpenResult Open(string fullPath) => OpenResult.Opened;

        public OpenResult Reveal(string fullPath) => OpenResult.Opened;
    }

    private sealed class Dialogs : IDialogService
    {
        public string? PickFolder(string title) => null;

        public string? PromptRename(string heading, string currentName, string? extension, Func<string, RenamePreview> preview) => null;

        public bool Confirm(string heading, string message, IReadOnlyList<string> details, string confirmText) => false;
    }
}
