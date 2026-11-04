using System.IO;
using MediaShelf.App.Services;
using MediaShelf.App.ViewModels;
using MediaShelf.Core.Catalog;
using MediaShelf.Core.Model;
using MediaShelf.Core.Platform;
using MediaShelf.Data;
using MediaShelf.Organizing;
using MediaShelf.Scanning;

namespace MediaShelf.Tests;

/// <summary>
/// v0.61.0（2026-11-04 ユーザー指定）: 設定はメディアを一番上に、受信箱・R18 のフォルダーを設定で選ぶ、AI タグの訳の欄と翻訳の設定をやめる、
/// 名前の形はメディアの「変える…」で決める（自分の規則・パターン辞書は一括命名の画面へ）。ファイル名はすべて架空。
/// </summary>
public sealed class SettingsLayoutTests : IDisposable
{
    private readonly TempDirectory _temp = new();
    private readonly FakeVolumeCatalog _volumes = new();
    private readonly LibraryService _library;
    private readonly string _rootPath;

    public SettingsLayoutTests()
    {
        var database = new CatalogDatabase(_temp.Combine("data", "library.db"));
        database.Migrate();
        _library = new LibraryService(new CatalogStore(database), _volumes, new DirectoryWalker(new ZipInspector()));
        _rootPath = _temp.Combine("E", "Library");
        _volumes.Set("vol-e", _temp.Combine("E"));
    }

    public void Dispose() => _temp.Dispose();

    private void Write(string relative)
    {
        var path = Path.Combine(_rootPath, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, [1, 2, 3]);
    }

    private (ShellViewModel Shell, Dialogs Dialogs) Shell()
    {
        Write(@"10_video\架空の動画.mp4");
        Write(@"20_adult\架空の大人の動画.mp4");
        _library.AddRoot(_rootPath);
        _library.ScanRoot(Assert.Single(_library.GetRoots()));
        var dialogs = new Dialogs();
        var shell = new ShellViewModel(_library, new NullOpener(), dialogs, settings: new ViewSettingsStore(_temp.Combine("data", "settings.json")));
        shell.Reload();
        return (shell, dialogs);
    }

    private WorkSummary Work(string title) => _library.ListWorks().Single(w => w.Title == title);

    private static string Xaml(params string[] path) =>
        File.ReadAllText(Path.Combine([AppContext.BaseDirectory, "..", "..", "..", "..", "..", "src", "MediaShelf.App", .. path]));

    [Fact]
    public async Task InboxFolders_CanBeAddedAndRemovedInSettings()
    {
        var (shell, dialogs) = Shell();
        Assert.True(shell.HasNoInboxFolderRows);

        dialogs.Folder = Path.Combine(_rootPath, "10_video");
        await shell.AddInboxFolderCommand.ExecuteAsync(null);

        var row = Assert.Single(shell.InboxFolderRows);
        Assert.EndsWith(@"\10_video", row.Text);
        Assert.True(Work("架空の動画").IsInInbox);
        Assert.False(Work("架空の大人の動画").IsInInbox);

        await shell.RemoveInboxFolderCommand.ExecuteAsync(row);

        Assert.Empty(shell.InboxFolderRows);
        Assert.False(Work("架空の動画").IsInInbox);
    }

    [Fact]
    public async Task R18Folders_SetTheDefaultRating_AndKeepOtherFolderSettings()
    {
        var (shell, dialogs) = Shell();
        dialogs.Folder = Path.Combine(_rootPath, "20_adult");
        await shell.AddInboxFolderCommand.ExecuteAsync(null);
        await shell.AddR18FolderCommand.ExecuteAsync(null);

        Assert.Equal(AgeRating.R18, Work("架空の大人の動画").EffectiveAgeRating);
        Assert.Equal(AgeRating.Unrated, Work("架空の動画").EffectiveAgeRating);
        Assert.Single(shell.R18FolderRows);

        await shell.RemoveR18FolderCommand.ExecuteAsync(shell.R18FolderRows[0]);

        Assert.Empty(shell.R18FolderRows);
        Assert.Equal(AgeRating.Unrated, Work("架空の大人の動画").EffectiveAgeRating);
        Assert.Single(shell.InboxFolderRows); // 同じフォルダーの受信箱はそのまま
    }

    [Fact]
    public async Task FolderOutsideTheLibrary_IsNotSet()
    {
        var (shell, dialogs) = Shell();
        dialogs.Folder = _temp.Combine("E", "外のフォルダー");

        await shell.AddR18FolderCommand.ExecuteAsync(null);

        Assert.Empty(shell.R18FolderRows);
        Assert.Contains("登録したフォルダー", shell.StatusText);
    }

    [Fact]
    public void MediaDialog_ShowsTheNameFormatsOfThatMedia_AndCancelRestoresThem() => UiThread.Run(async () =>
    {
        var (shell, dialogs) = Shell();
        dialogs.OnEdit = options =>
        {
            Assert.Equal([NamingRuleKind.YouTube, NamingRuleKind.Anime, NamingRuleKind.Video], options!.NamingRows!.Select(r => r.Info.Kind));
            options.NamingRows!.Single(r => r.Info.Kind == NamingRuleKind.Video).Template = "{タイトル}";
            return null; // キャンセル
        };
        await shell.EditMediaCommand.ExecuteAsync(shell.MediaRows.Single(r => r.Name == "動画"));

        Assert.Equal("{作者} - {タイトル}", shell.NamingRuleRows.Single(r => r.Info.Kind == NamingRuleKind.Video).Template);

        dialogs.OnEdit = options =>
        {
            Assert.Equal([NamingRuleKind.Game], options!.NamingRows!.Select(r => r.Info.Kind));
            options.NamingRows![0].Template = "{タイトル}";
            return new MediaEditRequest("ゲーム", "gamepad", MediaKind.Game);
        };
        await shell.EditMediaCommand.ExecuteAsync(shell.MediaRows.Single(r => r.Name == "ゲーム"));

        Assert.Equal("{タイトル}", shell.NamingRuleRows.Single(r => r.Info.Kind == NamingRuleKind.Game).Template);
        Assert.Empty(ShellViewModel.NamingKindsOf(MediaKind.Image)); // 画像は名前を変えない
    });

    [Fact]
    public void NamingAdvanced_IsFoldedUntilOpened()
    {
        var (shell, _) = Shell();
        Assert.False(shell.ShowNamingAdvanced);
        shell.ToggleNamingAdvancedCommand.Execute(null);
        Assert.True(shell.ShowNamingAdvanced);
        Assert.Equal("たたむ", shell.NamingAdvancedButtonText);
    }

    [Fact]
    public void Xaml_PutsMediaFirst_AndDropsTranslationAndNamingCards()
    {
        var shell = Xaml("Views", "ShellView.xaml");
        int At(string heading) => shell.IndexOf($"<TextBlock Text=\"{heading}\" Style=\"{{StaticResource SettingsHeading}}\" />", StringComparison.Ordinal);
        Assert.True(At("メディア") > 0);
        Assert.True(At("メディア") < At("受信箱と移動"));
        Assert.True(At("受信箱と移動") < At("年齢区分とぼかし"));
        Assert.True(At("年齢区分とぼかし") < At("登録したフォルダー"));
        Assert.Equal(-1, At("翻訳（外国語のタイトル）"));
        Assert.Equal(-1, At("命名規則（一括命名）"));
        Assert.DoesNotContain("日本語の訳（翻訳対応表）", shell);
        Assert.DoesNotContain("TranslateTitles", shell);
        Assert.DoesNotContain("パターン辞書（名前から作者・日付・ID などを読み取る規則）\" Style", shell); // 一括命名の画面へ移した
        Assert.Contains("ItemsSource=\"{Binding CustomNamingRuleRows}\"", shell);
        Assert.Contains("ItemsSource=\"{Binding Patterns}\"", shell);
        Assert.Contains("x:Name=\"NamingList\"", Xaml("Views", "MediaDialog.xaml"));
    }

    private sealed class NullOpener : IFileOpener
    {
        public OpenResult Open(string fullPath) => OpenResult.Opened;

        public OpenResult Reveal(string fullPath) => OpenResult.Opened;
    }

    private sealed class Dialogs : IDialogService
    {
        public string? Folder { get; set; }

        public Func<MediaEditOptions?, MediaEditRequest?>? OnEdit { get; set; }

        public string? PickFolder(string title) => Folder;

        public string? PromptRename(string heading, string currentName, string? extension, Func<string, RenamePreview> preview) => null;

        public bool Confirm(string heading, string message, IReadOnlyList<string> details, string confirmText) => true;

        public MediaEditRequest? EditMedia(string heading, MediaEditRequest initial, MediaEditRequest? defaults, Func<MediaEditRequest, string?> validate,
            MediaEditOptions? options = null) => OnEdit?.Invoke(options);
    }
}
