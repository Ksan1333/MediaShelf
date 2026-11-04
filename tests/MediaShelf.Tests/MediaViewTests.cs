using System.IO;
using System.Windows.Controls;
using MediaShelf.App.Services;
using MediaShelf.App.ViewModels;
using MediaShelf.App.Views;
using MediaShelf.Core.Model;
using MediaShelf.Core.Platform;
using MediaShelf.Data;
using MediaShelf.Scanning;

namespace MediaShelf.Tests;

/// <summary>
/// v0.64.0（2026-11-04 ユーザー決定）: メディアごとの一覧の表示（大きさ・並べ替え・グループ・見せ方）をメディアの「表示」タブで決める。
/// メディアの編集画面はタブ（基本・フォルダー・作品のまとめ方・表示・名前の形）に分ける。ファイル名はすべて架空。
/// </summary>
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

    private ShellViewModel Shell(Dialogs? dialogs = null) =>
        new(_library, new NullOpener(), dialogs ?? new Dialogs(), settings: new ViewSettingsStore(SettingsPath));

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

    private static readonly MediaViewSettings AudioView = new(CardSize.Large, true, SortBy.Size, true, GroupBy.None, GroupDisplay.Collapsed);

    private static MediaViewSettings Current(ShellViewModel s) => new(s.CardSize, s.IsGridView, s.SortBy, s.SortDescending, s.GroupBy, s.GroupDisplay);

    private static NavItem Nav(ShellViewModel shell, string label) => shell.NavItems.Single(n => n.Label == label);

    [Fact]
    public void AMediaWithItsOwnView_UsesIt_AndOtherItemsKeepTheCommonView() => UiThread.Run(async () =>
    {
        Library();
        var dialogs = new Dialogs { Next = r => r with { View = new MediaViewEdit(AudioView) } };
        var shell = Shell(dialogs);
        shell.Reload();
        var common = Current(shell);

        await shell.EditMediaCommand.ExecuteAsync(shell.MediaRows.Single(r => r.Name == "音声"));
        Assert.Equal(new MediaViewEdit(null), dialogs.LastInitial!.View); // 初めは共通
        Assert.Equal(common, dialogs.LastOptions!.CommonView);
        Assert.Equal("このメディアだけ（大アイコン・容量（降順）・グループなし）", shell.MediaRows.Single(r => r.Name == "音声").ViewText);
        Assert.Equal("共通", shell.MediaRows.Single(r => r.Name == "動画").ViewText);

        shell.SelectedNav = Nav(shell, "音声");
        Assert.Equal(AudioView, Current(shell));
        Assert.True(shell.UsesMediaView);
        Assert.Equal(2, shell.Works.Count);

        shell.SelectedNav = Nav(shell, "動画");
        Assert.Equal(common, Current(shell));
        Assert.False(shell.UsesMediaView);
        shell.SelectedNav = Nav(shell, "すべて");
        Assert.Equal(common, Current(shell));
        Assert.Equal(3, shell.Works.Count);
    });

    [Fact]
    public void RightClickChanges_GoToTheViewInUse_AndAreKept() => UiThread.Run(async () =>
    {
        Library();
        var dialogs = new Dialogs { Next = r => r with { View = new MediaViewEdit(AudioView) } };
        var shell = Shell(dialogs);
        shell.Reload();
        await shell.EditMediaCommand.ExecuteAsync(shell.MediaRows.Single(r => r.Name == "音声"));

        shell.SelectedNav = Nav(shell, "音声");
        shell.SetCardSizeCommand.Execute(CardSize.Small); // 右クリックの「小アイコン」
        shell.SetGroupByCommand.Execute(GroupBy.Folder);
        shell.SelectedNav = Nav(shell, "すべて");
        Assert.Equal(CardSize.Medium, shell.CardSize); // 共通は変わらない
        Assert.Equal(GroupBy.Auto, shell.GroupBy);
        shell.SetSortByCommand.Execute(SortBy.Added); // 共通を変える
        shell.SelectedNav = Nav(shell, "音声");
        var changed = AudioView with { CardSize = CardSize.Small, GroupBy = GroupBy.Folder };
        Assert.Equal(changed, Current(shell));

        // 次に起動しても同じ（共通の表示は設定ファイルの元の欄のまま）
        var saved = new ViewSettingsStore(SettingsPath).Load();
        Assert.Equal(new MediaViewSettings(SortBy: SortBy.Added), saved.CommonView);
        var again = Shell();
        again.Reload();
        Assert.Equal(SortBy.Added, again.SortBy);
        again.SelectedNav = Nav(again, "音声");
        Assert.Equal(changed, Current(again));
    });

    [Fact]
    public void BackToCommon_ForgetsTheOwnView() => UiThread.Run(async () =>
    {
        Library();
        var dialogs = new Dialogs { Next = r => r with { View = new MediaViewEdit(AudioView) } };
        var shell = Shell(dialogs);
        shell.Reload();
        await shell.EditMediaCommand.ExecuteAsync(shell.MediaRows.Single(r => r.Name == "音声"));
        shell.SelectedNav = Nav(shell, "音声");

        dialogs.Next = r => r with { View = new MediaViewEdit(null) };
        await shell.EditMediaCommand.ExecuteAsync(shell.MediaRows.Single(r => r.Name == "音声"));

        Assert.Equal(new MediaViewEdit(AudioView), dialogs.LastInitial!.View); // 画面には今の表示を出す
        Assert.Equal(new MediaViewSettings(), Current(shell)); // 開いたまま共通に戻る
        Assert.Null(new ViewSettingsStore(SettingsPath).Load().MediaViews);
    });

    [Fact]
    public void Dialog_HasTabs_AndReturnsTheChosenView()
    {
        var (tabs, common, own) = StaRunner.Run(() =>
        {
            var options = new MediaEditOptions(true, () => null, f => f.RelativePath, CommonView: new MediaViewSettings(CardSize.Small));
            var request = new MediaEditRequest("架空のメディア", "picture", MediaKind.Image, ["jpg"], [new MediaFolder("root", "")], null,
                View: new MediaViewEdit(null));
            var dialog = new MediaDialog("「架空のメディア」を変える", request, null, _ => null, options);
            var tabBox = (ListBox)dialog.FindName("TabBox");
            var names = tabBox.Items.Cast<MediaDialog.Choice<System.Windows.FrameworkElement>>().Select(i => i.Label).ToList();
            var commonValue = dialog.Value.View;
            ((ListBox)dialog.FindName("ViewModeBox")).SelectedIndex = 1; // このメディアだけ → 共通の表示から始める
            ((ListBox)dialog.FindName("LayoutBox")).SelectedIndex = 3; // 詳細（リスト）
            ((ListBox)dialog.FindName("GroupByBox")).SelectedIndex = 0; // なし
            var ownValue = dialog.Value.View;
            dialog.Close();
            return (names, commonValue, ownValue);
        });
        Assert.Equal(["基本", "フォルダー", "作品のまとめ方", "表示"], tabs); // 名前の形は行があるときだけ
        Assert.Equal(new MediaViewEdit(null), common);
        Assert.Equal(new MediaViewEdit(new MediaViewSettings(CardSize.Small, false, GroupBy: GroupBy.None)), own);
    }

    private sealed class NullOpener : IFileOpener
    {
        public OpenResult Open(string fullPath) => OpenResult.Opened;

        public OpenResult Reveal(string fullPath) => OpenResult.Opened;
    }

    private sealed class Dialogs : IDialogService
    {
        public Func<MediaEditRequest, MediaEditRequest>? Next { get; set; }

        public MediaEditRequest? LastInitial { get; private set; }

        public MediaEditOptions? LastOptions { get; private set; }

        public string? PickFolder(string title) => null;

        public string? PromptRename(string heading, string currentName, string? extension, Func<string, RenamePreview> preview) => null;

        public bool Confirm(string heading, string message, IReadOnlyList<string> details, string confirmText) => false;

        public MediaEditRequest? EditMedia(string heading, MediaEditRequest initial, MediaEditRequest? defaults, Func<MediaEditRequest, string?> validate,
            MediaEditOptions? options = null)
        {
            LastInitial = initial;
            LastOptions = options;
            return Next?.Invoke(initial);
        }
    }
}
