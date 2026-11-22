using System.IO;
using MediaShelf.App.Diagnostics;
using MediaShelf.App.Services;
using MediaShelf.App.ViewModels;
using MediaShelf.Core.Catalog;
using MediaShelf.Core.Model;
using MediaShelf.Core.Platform;
using MediaShelf.Data;
using MediaShelf.Organizing;
using MediaShelf.Scanning;

namespace MediaShelf.Tests;

/// <summary>フォルダー設定の受け継ぎ（§5.1）・年齢区分とぼかし（§5.9）・保管フォルダーでの変更の禁止。</summary>
public sealed class FolderPolicyTests : IDisposable
{
    private readonly TempDirectory _temp = new();
    private readonly FakeRecycleBin _recycleBin = new();
    private readonly LibraryService _library;
    private readonly string _rootId;

    public FolderPolicyTests()
    {
        var volumes = new FakeVolumeCatalog();
        volumes.Set("vol-e", _temp.Combine("E"));
        var database = new CatalogDatabase(_temp.Combine("data", "library.db"));
        database.Migrate();
        _library = new LibraryService(new CatalogStore(database), volumes, new DirectoryWalker(new ZipInspector()),
            _recycleBin, new OperationJournal(_temp.Combine("data", "journal", "operations.jsonl")));
        _rootId = _library.AddRoot(DemoLibrary.Create(_temp.Combine("E"))).Root!.Id;
        _library.ScanRoot(_library.GetRoots().Single());
    }

    public void Dispose() => _temp.Dispose();

    private WorkSummary Work(string title) => _library.ListWorks().Single(w => w.Title == title);

    private void Set(string path, FolderHandling? handling, AgeRating? age) =>
        _library.SetFolderSetting(new FolderSetting(_rootId, path, handling, age));

    [Fact]
    public void Resolver_NearestFolderWins_PerField()
    {
        var resolver = new FolderPolicyResolver(
        [
            new FolderSetting("r", "", FolderHandling.Keep, AgeRating.General),
            new FolderSetting("r", @"@KX", null, AgeRating.R18),
            new FolderSetting("r", @"@KX\4_picture\一部", FolderHandling.Organize, AgeRating.General),
        ]);

        Assert.Equal(new FolderPolicy(FolderHandling.Keep, AgeRating.R18, "", "@KX"), resolver.Resolve("r", @"@kx\2_manga\a.zip"));
        Assert.Equal(new FolderPolicy(FolderHandling.Organize, AgeRating.General, @"@KX\4_picture\一部", @"@KX\4_picture\一部"),
            resolver.Resolve("r", @"@KX\4_picture\一部\b.png"));
        Assert.Equal(AgeRating.General, resolver.Resolve("r", "x.mp4").AgeRating);
        Assert.Equal(FolderPolicy.Default, resolver.Resolve("other-root", @"@KX\a.zip"));
    }

    /// <summary>v1.15.0（2026-11-11 ユーザー希望）: 登録したフォルダーのすぐ下の @tmp は、手で指定しなくても新着の整理。手での指定も使える。</summary>
    [Fact]
    public void TempFolder_DirectlyUnderRoot_IsInbox_UnlessSetByHand()
    {
        var resolver = new FolderPolicyResolver(
        [
            new FolderSetting("r", "", FolderHandling.Keep, null),
            new FolderSetting("s", @"@tmp\残す", FolderHandling.Organize, null),
            new FolderSetting("t", @"@tmp", FolderHandling.Keep, null),
            new FolderSetting("u", @"新着", FolderHandling.Inbox, null),
        ]);

        Assert.Equal((FolderHandling.Inbox, "@TMP"), (resolver.Resolve("r", @"@TMP\a.mp4").Handling, resolver.Resolve("r", @"@TMP\a.mp4").HandlingFrom));
        Assert.Equal(FolderHandling.Inbox, resolver.Resolve("x", @"@tmp\作品\01.jpg").Handling);
        Assert.Equal(FolderHandling.Inbox, resolver.Resolve("x", @"@tmp").Handling);
        Assert.Equal(FolderHandling.Organize, resolver.Resolve("s", @"@tmp\残す\a.mp4").Handling); // 中で手で付けた扱いが先
        Assert.Equal(FolderHandling.Keep, resolver.Resolve("t", @"@tmp\a.mp4").Handling); // @tmp に手で付けた扱いが先
        // 2026-11-14 ユーザー指摘「新着の整理が正しく読み込まれない」: メディアのフォルダーの中の @tmp も新着の整理（前はルートのすぐ下だけ）
        Assert.Equal((FolderHandling.Inbox, @"1_anime\@tmp"),
            (resolver.Resolve("x", @"1_anime\@tmp\作品\a.mp4").Handling, resolver.Resolve("x", @"1_anime\@tmp\作品\a.mp4").HandlingFrom));
        Assert.Equal(FolderHandling.Inbox, resolver.Resolve("x", @"1_anime\@tmp\作品\a.mp4", new Dictionary<(string, string), FolderPolicy>()).Handling);
        Assert.Equal(FolderHandling.Organize, resolver.Resolve("x", @"1_anime\@tmpx\a.mp4").Handling);
        Assert.Equal(FolderHandling.Organize, resolver.Resolve("x", @"tmp\a.mp4").Handling);
        Assert.Equal(FolderHandling.Inbox, resolver.Resolve("u", @"新着\a.mp4").Handling); // 手での指定もそのまま
        // 走査した作品も新着の整理に出る
        var rootPath = _library.GetRoots().Single().CurrentPath!;
        Directory.CreateDirectory(Path.Combine(rootPath, "@tmp"));
        File.WriteAllBytes(Path.Combine(rootPath, "@tmp", "架空の新着.mp4"), [1, 2, 3]);
        _library.ScanRoot(_library.GetRoots().Single());
        Assert.True(Work("架空の新着").IsInInbox);
        // メディアのフォルダーの中の @tmp に入れた作品も
        Directory.CreateDirectory(Path.Combine(rootPath, "1_anime", "@tmp"));
        File.WriteAllBytes(Path.Combine(rootPath, "1_anime", "@tmp", "架空の中の新着.mp4"), [1, 2, 3]);
        _library.ScanRoot(_library.GetRoots().Single());
        Assert.True(Work("架空の中の新着").IsInInbox);
        var cache = new Dictionary<(string, string), FolderPolicy>();
        Assert.Equal(FolderHandling.Inbox, resolver.Resolve("x", @"@tmp", cache).Handling);
        Assert.Equal(FolderHandling.Inbox, resolver.Resolve("x", @"@tmp\a.mp4", cache).Handling);
    }

    [Fact]
    public void NewRoot_IsOrganize_AndUnrated()
    {
        Assert.All(_library.ListWorks(), w =>
        {
            Assert.False(w.IsKept);
            Assert.Equal(AgeRating.Unrated, w.EffectiveAgeRating);
        });
    }

    [Fact]
    public void FolderAgeRating_IsInherited_AndWorkValueWins()
    {
        Set("60_picture", null, AgeRating.R18);
        Set(@"60_picture\@camera", null, AgeRating.General);

        Assert.Equal(AgeRating.R18, Work("001").EffectiveAgeRating);
        Assert.Equal(AgeRating.General, Work("20240101_120000_1").EffectiveAgeRating);

        _library.SetWorkAgeRating(Work("001"), AgeRating.R15);
        Assert.Equal((AgeRating.R15, true), (Work("001").EffectiveAgeRating, Work("001").AgeRatingIsManual));

        // 「フォルダーに従う」に戻す
        _library.SetWorkAgeRating(Work("001"), null);
        Assert.Equal((AgeRating.R18, false), (Work("001").EffectiveAgeRating, Work("001").AgeRatingIsManual));

        // 設定を外すと未分類に戻る
        Set("60_picture", null, null);
        Assert.Equal(AgeRating.Unrated, Work("001").EffectiveAgeRating);
    }

    [Fact]
    public void ManualAgeRating_SurvivesRescan()
    {
        _library.SetWorkAgeRating(Work("夜明けの記録"), AgeRating.R18);
        _library.ScanRoot(_library.GetRoots().Single());
        Assert.Equal(AgeRating.R18, Work("夜明けの記録").EffectiveAgeRating);
    }

    [Fact]
    public void KeptFolder_RefusesRenameAndDelete_WithoutTouchingFiles()
    {
        Set("10_video", FolderHandling.Keep, null);
        var work = Work("夜明けの記録");
        var roots = _library.GetRoots();

        Assert.True(work.IsKept);
        Assert.Contains("保管", _library.PlanRename(work, roots, "新しい名前").Error);
        Assert.Contains("保管", _library.PlanDelete(work, roots).Error);
        Assert.Empty(_recycleBin.Recycled);

        // 子フォルダーで整理対象に戻せる（ここでは親を整理対象に戻す）
        Set("10_video", FolderHandling.Organize, null);
        Assert.Null(_library.PlanRename(Work("夜明けの記録"), roots, "新しい名前").Error);
    }

    [Fact]
    public void KeptFolder_IsCheckedAgainAtExecution()
    {
        var work = Work("夜明けの記録");
        var roots = _library.GetRoots();
        var plan = _library.PlanRename(work, roots, "新しい名前");
        Assert.True(plan.IsValid);

        Set("", FolderHandling.Keep, null); // 計画の後にルートを保管にした

        Assert.Contains("保管", _library.Rename(work, plan));
        Assert.True(File.Exists(Path.Combine(_library.GetRoots().Single().CurrentPath!, work.SourcePath)));
    }

    [Fact]
    public void RenamingAFolderWork_MovesSettingsInside()
    {
        var work = Work("架空の音声作品");
        Set(Path.Combine(work.SourcePath, "mp3"), null, AgeRating.R15);
        var roots = _library.GetRoots();

        Assert.Null(_library.Rename(work, _library.PlanRename(work, roots, "改名した音声作品")));

        var setting = Assert.Single(_library.GetFolderPolicies().Resolve(_rootId, @"40_voice\改名した音声作品\mp3\x.mp3") is { AgeRatingFrom: { } from } ? [from] : Array.Empty<string>());
        Assert.Equal(@"40_voice\改名した音声作品\mp3", setting);
    }

    private ShellViewModel Shell(ViewSettingsStore? settings = null)
    {
        var shell = TestShell.Flat(new ShellViewModel(_library, new NullOpener(), new NullDialogs(), settings: settings));
        shell.Reload();
        return shell;
    }

    [Fact]
    public async Task FolderMenu_SetsHandlingAndAge_AndCardsBlur()
    {
        var shell = Shell();
        shell.SelectedNav = shell.NavItems.Single(n => n.IsFolderBrowser);
        shell.NavigateTo(FolderLocation.OnDisk(_library.GetRoots().Single().CurrentPath!)); // 2026-11-13: フォルダー画面は PC のフォルダー
        await shell.FolderLoading;
        shell.SelectCommand.Execute(shell.Items.OfType<FolderItem>().Single(f => f.Title == "60_picture"));

        await shell.SetFolderAgeRatingCommand.ExecuteAsync("r18");
        await shell.SetFolderHandlingCommand.ExecuteAsync("keep");

        var folder = shell.Items.OfType<FolderItem>().Single(f => f.Title == "60_picture");
        Assert.True(folder.IsSelected);
        Assert.Equal((true, true, false), (folder.IsAgeR18, folder.IsHandlingKeep, folder.IsAgeInherited));
        Assert.Contains("保管", folder.Subtitle);
        Assert.Contains("R18", folder.Subtitle);

        shell.OpenItemCommand.Execute(folder);
        await shell.FolderLoading;
        shell.OpenItemCommand.Execute(shell.Items.OfType<FolderItem>().Single(f => f.Title == "@camera"));
        await shell.FolderLoading;
        var photo = shell.Works.First(); // フォルダー画面のファイルもフォルダーの年齢区分を受け継ぐ
        Assert.True(photo.IsBlurred); // 既定は R18 をぼかす
        Assert.False(photo.CanEditFiles);
        Assert.False(shell.RenameCommand.CanExecute(photo));
        Assert.Equal("R18（フォルダー）", photo.AgeLabel);

        // 子フォルダーの「親に従う」の表示
        shell.GoUpCommand.Execute(null);
        await shell.FolderLoading;
        Assert.Equal("親フォルダーに従う（R18）", shell.Items.OfType<FolderItem>().Single(f => f.Title == "@camera").InheritedAgeText);
    }

    [Fact]
    public async Task WorkMenu_SetsAgeRating()
    {
        var shell = Shell();
        shell.SelectedWork = shell.Works.Single(w => w.Title == "夜明けの記録");

        await shell.SetWorkAgeRatingCommand.ExecuteAsync("r15");

        var row = shell.SelectedWork!;
        Assert.Equal((true, "R15", false), (row.IsAgeR15, row.AgeLabel, row.IsBlurred)); // R15 は既定ではぼかさない
        shell.SetBlurFromCommand.Execute(AgeRating.R15);
        Assert.True(row.IsBlurred);
        shell.BlurEnabled = false;
        Assert.False(row.IsBlurred);
    }

    [Fact]
    public void KeptWork_RenameFromKeyboard_OnlyShowsStatus()
    {
        Set("10_video", FolderHandling.Keep, null);
        var dialogs = new NullDialogs();
        var shell = TestShell.Flat(new ShellViewModel(_library, new NullOpener(), dialogs));
        shell.Reload();
        shell.SelectedWork = shell.Works.Single(w => w.Title == "夜明けの記録");

        shell.RenameCommand.Execute(null);

        Assert.Equal(0, dialogs.Prompts);
        Assert.Contains("保管", shell.StatusText);
    }

    [Fact]
    public async Task MultiDelete_SkipsKeptWorks_AndRecyclesTheRest()
    {
        Set("10_video", FolderHandling.Keep, null);
        var dialogs = new NullDialogs { ConfirmResult = true };
        var shell = TestShell.Flat(new ShellViewModel(_library, new NullOpener(), dialogs));
        shell.Reload();
        TestShell.ShowAllMedia(shell);
        var kept = shell.Works.Single(w => w.Title == "夜明けの記録");
        var others = shell.Works.Where(w => !w.Work.IsKept).Take(2).ToList();
        shell.SelectCommand.Execute(others[0]);
        shell.ToggleSelectCommand.Execute(others[1]);
        shell.ToggleSelectCommand.Execute(kept);

        // 名前の変更は 1 件ずつ。削除はまとめてできる（保管の作品は除く）
        Assert.False(shell.RenameCommand.CanExecute(kept));
        Assert.True(shell.DeleteCommand.CanExecute(kept));
        Assert.Equal("削除（ごみ箱へ、3 件）", shell.DeleteMenuText);
        var count = shell.Works.Count;

        await shell.DeleteCommand.ExecuteAsync(kept);

        Assert.Null(dialogs.ConfirmMessage); // 2026-11-20 ユーザー指摘「削除にダイアログが挟まる」: 確認なし（Ctrl+Z で戻せる）
        Assert.Equal(count - 2, shell.Works.Count);
        Assert.Equal(count - 2, _library.ListWorks(includeMissing: false).Count);
        Assert.Contains(shell.Works, w => w.Work.Id == kept.Work.Id);
        Assert.DoesNotContain(shell.Works, w => others.Any(o => o.Work.Id == w.Work.Id));
        Assert.Equal("2 件をごみ箱へ移しました（Ctrl+Z で元に戻せます）。保管フォルダーの 1 件は移しません", shell.StatusText);
        Assert.True(Assert.Single(shell.Works, w => w.IsSelected).Work.IsKept); // 移さなかった保管の作品は選んだまま
    }

    [Fact]
    public void MultiDelete_OnlyKeptWorks_IsDisabled()
    {
        Set("", FolderHandling.Keep, null);
        var shell = TestShell.Flat(new ShellViewModel(_library, new NullOpener(), new NullDialogs()));
        shell.Reload();
        shell.SelectCommand.Execute(shell.Works[0]);
        shell.ToggleSelectCommand.Execute(shell.Works[1]);

        Assert.False(shell.DeleteCommand.CanExecute(shell.Works[0]));
    }

    /// <summary>
    /// 2026-11-22 ユーザー希望「ギャラリーで年齢区分でグループ化できるというか年齢区分をラベルで出してほしいような気がする」:
    /// カードの右上の年齢区分の札は、区分の分かる作品に出す（未分類には出さない。色は区分ごと）。出す・出さないは設定に覚える（既定は出す）。
    /// </summary>
    [Fact]
    public async Task AgeBadges_ShowTheRating_AndTheSettingIsRemembered()
    {
        var path = _temp.Combine("data", "settings.json");
        var shell = Shell(new ViewSettingsStore(path));
        shell.SelectedWork = shell.Works.Single(w => w.Title == "夜明けの記録");
        Assert.True(shell.ShowAgeBadges);
        Assert.False(shell.SelectedWork!.HasAgeBadge); // 未分類には出さない

        await shell.SetWorkAgeRatingCommand.ExecuteAsync("r15");
        var row = shell.SelectedWork!;
        Assert.Equal((true, "R15", AgeRating.R15, "年齢区分: R15"), (row.HasAgeBadge, row.AgeShortLabel, row.EffectiveAgeRating, row.AgeBadgeToolTip));
        Assert.NotEqual(MediaShelf.App.Views.AgeVisuals.ColorOf(AgeRating.R18), MediaShelf.App.Views.AgeVisuals.ColorOf(AgeRating.R15));

        shell.ShowAgeBadges = false;
        Assert.False(Shell(new ViewSettingsStore(path)).ShowAgeBadges);
    }

    [Fact]
    public void BlurSettings_AreRemembered_AndOldFilesGetDefaults()
    {
        var path = _temp.Combine("data", "settings.json");
        var first = Shell(new ViewSettingsStore(path));
        first.SetBlurStrengthCommand.Execute(BlurStrength.Strong);
        first.RevealOnHover = false;

        var second = Shell(new ViewSettingsStore(path));
        Assert.Equal((BlurStrength.Strong, false, true, AgeRating.R18), (second.BlurStrength, second.RevealOnHover, second.BlurEnabled, second.BlurFrom));

        var old = _temp.WriteFile(@"data\old.json", """{ "CardSize": "Large", "GroupBy": "None", "IsGridView": true }""");
        Assert.Equal(new ViewSettings(CardSize.Large), new ViewSettingsStore(old).Load());
    }

    private sealed class NullOpener : IFileOpener
    {
        public OpenResult Open(string fullPath) => OpenResult.Opened;

        public OpenResult Reveal(string fullPath) => OpenResult.Opened;
    }

    private sealed class NullDialogs : IDialogService
    {
        public int Prompts { get; private set; }
        public bool ConfirmResult { get; init; }
        public string? ConfirmMessage { get; private set; }
        public IReadOnlyList<string>? ConfirmDetails { get; private set; }

        public string? PickFolder(string title) => null;

        public string? PromptRename(string heading, string currentName, string? extension, Func<string, RenamePreview> preview)
        {
            Prompts++;
            return null;
        }

        public bool Confirm(string heading, string message, IReadOnlyList<string> details, string confirmText)
        {
            (ConfirmMessage, ConfirmDetails) = (message, details);
            return ConfirmResult;
        }
    }
}
