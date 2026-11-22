using System.IO;
using MediaShelf.App.Services;
using MediaShelf.App.ViewModels;
using MediaShelf.Core.Catalog;
using MediaShelf.Core.Model;
using MediaShelf.Core.Platform;
using MediaShelf.Data;
using MediaShelf.Scanning;

namespace MediaShelf.Tests;

/// <summary>
/// v0.62.0（2026-11-04 ユーザー決定）: 「登録したフォルダー」を画面に出さず、メディア・受信箱・R18 で足したフォルダーを裏で登録する。
/// 違うメディアで重なるフォルダーは作品・タグ・お気に入りを共有し、同じメディアで重なるフォルダーは上にまとめる。ファイル名はすべて架空。
/// </summary>
public sealed class RegisterFolderTests : IDisposable
{
    private readonly TempDirectory _temp = new();
    private readonly FakeVolumeCatalog _volumes = new();
    private readonly LibraryService _library;
    private readonly string _top;

    public RegisterFolderTests()
    {
        var database = new CatalogDatabase(_temp.Combine("data", "library.db"));
        database.Migrate();
        _library = new LibraryService(new CatalogStore(database), _volumes, new DirectoryWalker(new ZipInspector()));
        _top = _temp.Combine("E", "Media");
        _volumes.Set("vol-e", _temp.Combine("E"));
        Write(@"10_video\架空の動画.mp4");
        Write(@"40_voice\架空の音声.mp3");
        Write(@"90_other\架空のメモ.mp4");
    }

    public void Dispose() => _temp.Dispose();

    private void Write(string relative)
    {
        var path = Path.Combine(_top, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, [1, 2, 3]);
    }

    private WorkSummary Work(string title) => _library.ListWorks().Single(w => w.Title == title);

    private ShellViewModel Shell(Dialogs dialogs)
    {
        var shell = TestShell.Flat(new ShellViewModel(_library, new NullOpener(), dialogs, settings: new ViewSettingsStore(_temp.Combine("data", "settings.json"))));
        shell.Reload();
        return shell;
    }

    [Fact]
    public void RegisterFolder_InsideAnExistingFolder_UsesThatRegistration()
    {
        var root = _library.AddRoot(_top).Root!;

        var result = _library.RegisterFolder(Path.Combine(_top, "10_video"), addToBuiltinMedia: true);

        Assert.Null(result.Error);
        Assert.False(result.IsNew);
        Assert.Equal((root.Id, "10_video"), (result.Root!.Id, result.RelativePath));
        Assert.Single(_library.GetRoots());
    }

    [Fact]
    public void RegisterFolder_AboveExistingFolders_MergesThem_KeepingWorksTagsAndFavorites()
    {
        var video = _library.AddRoot(Path.Combine(_top, "10_video")).Root!;
        _library.ScanRoot(_library.GetRoots().Single());
        var work = Work("架空の動画");
        _library.SetFavorite([work], true);
        Assert.Null(_library.SetWorkTags(work, ["架空のタグ"]));
        _library.SetFolderSetting(new FolderSetting(video.Id, "", null, AgeRating.R18));

        var result = _library.RegisterFolder(_top, addToBuiltinMedia: false);

        Assert.Null(result.Error);
        Assert.True(result.IsNew);
        Assert.Equal(new RootMerge(video.Id, "10_video"), Assert.Single(result.Merged));
        var root = Assert.Single(_library.GetRoots());
        Assert.Equal(result.Root!.Id, root.Root.Id);
        var moved = Work("架空の動画");
        Assert.Equal(work.Id, moved.Id); // 同じ作品のまま
        Assert.Equal(@"10_video\架空の動画.mp4", moved.SourcePath);
        Assert.True(moved.IsFavorite);
        Assert.Equal(["架空のタグ"], moved.Tags);
        Assert.Equal(AgeRating.R18, _library.GetFolderPolicies().Own(root.Root.Id, "10_video")?.AgeRating);
        // 基本メディアの対象フォルダー（中の登録の全体）も、新しい登録の中の場所になる
        Assert.Contains(new MediaFolder(root.Root.Id, "10_video"), _library.GetMediaDefinitions().Single(m => m.Id == BuiltinMedia.Video).Folders);

        _library.ScanRoot(root);
        Assert.Equal(work.Id, Work("架空の動画").Id); // 走査し直しても同じ作品
        // 2026-11-12 から、どのメディアの対象フォルダーでもない場所（ここでは上のフォルダーの残り）は走査しない
        Assert.DoesNotContain(_library.ListWorks(), w => w.Title == "架空の音声");
    }

    [Fact]
    public void SameMediaOverlap_IsMergedIntoTheUpperFolder() =>
        Assert.Equal([new MediaFolder("r", "10_video"), new MediaFolder("s", "")],
            ShellViewModel.NormalizeMediaFolders([new("r", "10_video"), new("r", @"10_video\架空"), new("s", ""), new("s", "x"), new("r", "10_VIDEO")]));

    /// <summary>
    /// 2026-11-22 ユーザー指摘「年齢区分でR18にしてるだけのフォルダが走査対象になってたり登録フォルダになってたりと変」:
    /// 登録の外のフォルダーを R18 にしても、メディアの対象にせず走査もしない（前は基本メディアの対象に入れて走査していた）。
    /// フォルダー画面の左のツリーの「登録したフォルダー」にも出ず、すべて再走査でも読まない。R18 をやめたら、作品も設定もない裏の登録は聞かずに外す。
    /// </summary>
    [Fact]
    public void OutsideFolder_ForR18_IsNotScanned_NorListedAsARegisteredFolder() => UiThread.Run(async () =>
    {
        Write(@"90_other\@tmp\架空の新着.mp4");
        _library.AddRoot(Path.Combine(_top, "10_video")); // メディアの対象フォルダー（基本メディア）
        var dialogs = new Dialogs { Folder = Path.Combine(_top, "90_other") };
        var shell = Shell(dialogs);

        await shell.AddR18FolderCommand.ExecuteAsync(null);

        var row = Assert.Single(shell.R18FolderRows);
        Assert.Equal(2, _library.GetRoots().Count); // 年齢区分を覚える場所として裏で登録する
        Assert.DoesNotContain("走査", shell.StatusText);
        Assert.DoesNotContain(_library.GetMediaDefinitions(), m => m.Folders.Any(f => f.RootId == row.Folder.RootId)); // メディアの対象にしない
        Assert.Empty(_library.ListWorks());
        Assert.Equal(["10_video"], RegisteredTreeFolders(shell));
        await shell.FolderChecks;
        Assert.Empty(shell.AutoInboxFolderRows); // すぐ下の @tmp も新着の整理にしない

        await shell.ScanAllCommand.ExecuteAsync(null);
        Assert.Equal(["架空の動画"], _library.ListWorks().Select(w => w.Title)); // R18 にしただけのフォルダーは読まない
        Assert.StartsWith("走査完了: 作品 1（新規 1、", shell.StatusText);

        // フォルダー画面でも、そのフォルダーを走査し直すボタンは出さない（読む場所がない）
        shell.SelectedNav = shell.NavItems.Single(n => n.IsFolderBrowser);
        shell.NavigateTo(FolderLocation.OnDisk(Path.Combine(_top, "90_other")));
        await shell.FolderLoading;
        Assert.False(shell.ShowRescanMedia);
        shell.NavigateTo(FolderLocation.OnDisk(Path.Combine(_top, "10_video")));
        await shell.FolderLoading;
        Assert.True(shell.ShowRescanMedia);

        await shell.RemoveR18FolderCommand.ExecuteAsync(row);
        Assert.Empty(dialogs.Confirmed); // 作品も設定もない登録は聞かずに外す
        Assert.Single(_library.GetRoots());
        Assert.Empty(shell.R18FolderRows);
    });

    /// <summary>
    /// 2026-11-22: 左のツリーの「登録したフォルダー」は、メディアの対象フォルダーと新着の整理にしたフォルダー。R18 にしただけの上のフォルダー
    /// （メディアの対象フォルダーを中に持つ裏の登録）は出さない。同じ名前が並ぶときは親フォルダーの名前を添え、フルパスはツールチップに出す。
    /// </summary>
    [Fact]
    public void DiskTree_ListsMediaAndInboxFolders_NotTheR18Folder() => UiThread.Run(async () =>
    {
        var other = _temp.Combine("E", "Other", "10_video");
        Directory.CreateDirectory(other);
        var root = _library.RegisterFolder(_top, addToBuiltinMedia: false).Root!;
        var otherRoot = _library.RegisterFolder(other, addToBuiltinMedia: false).Root!;
        _library.SetFolderSetting(new FolderSetting(root.Id, "", null, AgeRating.R18));
        _library.SetFolderSetting(new FolderSetting(root.Id, "90_other", FolderHandling.Inbox, null));
        _library.AddMediaDefinition("架空の動画", "palette", MediaKind.Video, [".mp4"], [new MediaFolder(root.Id, "10_video"), new MediaFolder(otherRoot.Id, "")], null);
        var dialogs = new Dialogs();
        var shell = Shell(dialogs);

        Assert.Equal(["10_video（Media）", "90_other", "10_video（Other）"], RegisteredTreeFolders(shell));
        var group = shell.DiskTree.Single(n => n.Header == "登録したフォルダー");
        Assert.Equal([Path.Combine(_top, "10_video"), Path.Combine(_top, "90_other"), other], group.Children.Select(n => n.Key));
        Assert.Equal(other, group.Children[2].ToolTip);
        Assert.False(shell.HasNoRoots);

        // メディアの対象フォルダーを変えたら、ツリーも作り直す
        var tree = shell.DiskTree;
        dialogs.OnEdit = (initial, _) => initial with { Folders = [new MediaFolder(root.Id, "10_video")] };
        await MediaEditing.EditAsync(shell, dialogs, shell.MediaRows.Single(r => r.Name == "架空の動画"));
        Assert.NotSame(tree, shell.DiskTree);
        Assert.Equal(["10_video", "90_other"], RegisteredTreeFolders(shell));
    });

    /// <summary>R18 にしただけの裏の登録は、すぐ下に @tmp があっても走査せず、新着の整理のフォルダーにもしない（2026-11-22）。</summary>
    [Fact]
    public void R18OnlyRegistration_DoesNotScanItsTmp()
    {
        Write(@"90_other\@tmp\架空の新着.mp4");
        _library.AddRoot(Path.Combine(_top, "10_video"));
        var root = _library.RegisterFolder(Path.Combine(_top, "90_other"), addToBuiltinMedia: false).Root!;
        _library.SetFolderSetting(new FolderSetting(root.Id, "", null, AgeRating.R18));
        var status = _library.GetRoots().Single(r => r.Root.Id == root.Id);

        var targets = _library.ScanTargets(status);
        Assert.NotNull(targets);
        Assert.Empty(targets); // 何も読まない（null はルート全体）
        Assert.Equal(new ScanSummary(root.Id, 0, 0, 0, 0), _library.ScanRoot(status));
        Assert.Empty(_library.InboxFolders(status, []));
        Assert.Empty(_library.ListWorks());

        // 新着の整理にすれば読む（すぐ下の @tmp も新着の整理のフォルダー）
        _library.SetFolderSetting(new FolderSetting(root.Id, "", FolderHandling.Inbox, AgeRating.R18));
        Assert.Null(_library.ScanTargets(status));
        Assert.Equal(["", "@tmp"], _library.InboxFolders(status, []));
    }

    /// <summary>走査中に出す場所（2026-11-22: ルートの名前ではなく実際に読むフォルダー。4 か所からは「ほか N か所」）。</summary>
    [Fact]
    public void ScanPlaceText_NamesTheFoldersToRead()
    {
        Assert.Equal("「架空」", ShellViewModel.ScanPlaceText("架空", [""]));
        Assert.Equal(@"「架空\1_anime・架空\2_manga」", ShellViewModel.ScanPlaceText("架空", ["1_anime", @"2_manga\"]));
        Assert.Equal(@"「架空\1_anime・架空\1_av」ほか 3 か所", ShellViewModel.ScanPlaceText("架空", ["1_anime", "1_av", "2_manga", "3_game", "@tmp"]));
    }

    /// <summary>フォルダー画面の左のツリーの「登録したフォルダー」の名前（なければ空）。</summary>
    private static List<string> RegisteredTreeFolders(ShellViewModel shell) =>
        shell.DiskTree.SingleOrDefault(n => n.Header == "登録したフォルダー")?.Children.Select(n => n.Header).ToList() ?? [];

    [Fact]
    public void MediaFolder_OutsideTheLibrary_IsRegisteredOnDecide_OnlyForThatMedia() => UiThread.Run(async () =>
    {
        var dialogs = new Dialogs { Folder = Path.Combine(_top, "40_voice") };
        var shell = Shell(dialogs);
        dialogs.OnEdit = (initial, options) =>
        {
            var picked = options!.PickFolder().Single();
            Assert.StartsWith("pending:", picked.RootId); // まだ登録しない
            Assert.Contains("決めると足して走査します", options.DescribeFolder(picked));
            Assert.Empty(_library.GetRoots());
            return initial with { Folders = [picked] };
        };

        await MediaEditing.EditAsync(shell, dialogs, shell.MediaRows.Single(r => r.Name == "音声"));

        var root = Assert.Single(_library.GetRoots());
        Assert.Equal([new MediaFolder(root.Root.Id, "")], _library.GetMediaDefinitions().Single(m => m.Id == BuiltinMedia.Audio).Folders);
        Assert.Empty(_library.GetMediaDefinitions().Single(m => m.Id == BuiltinMedia.Video).Folders); // ほかのメディアには入れない
        Assert.Contains(_library.ListWorks(), w => w.Title == "架空の音声");
    });

    /// <summary>2026-11-04 ユーザー指摘「メディアを足すが 8 個以上超えるとできない」。</summary>
    [Fact]
    public void ManyMedia_CanBeAdded() => UiThread.Run(async () =>
    {
        var shell = Shell(new Dialogs { OnEdit = (initial, _) => initial });
        string? stuck = null;
        for (var i = 0; i < 12; i++)
        {
            var before = shell.MediaRows.Count;
            await shell.AddMediaCommand.ExecuteAsync(null);
            if (shell.MediaRows.Count != before + 1)
            {
                stuck = $"{i + 1} 個目で止まった: {shell.StatusText}";
                break;
            }
        }
        Assert.Null(stuck);
        Assert.Equal(12, _library.GetMediaDefinitions().Count(m => !m.IsBuiltin));
    });

    /// <summary>
    /// 2026-11-04 ユーザー指摘「メディアの内容でフォルダ登録したのになぜか外された。年齢区分で@KXを追加したから外された？」:
    /// 自分のメディアの対象フォルダーを含む上のフォルダーを R18 で足しても、メディアの対象フォルダーはそのまま（新しい登録の中の場所）。
    /// </summary>
    [Fact]
    public void AddingAnUpperFolderForR18_KeepsTheMediaFolder() => UiThread.Run(async () =>
    {
        var dialogs = new Dialogs { Folder = Path.Combine(_top, "90_other") };
        var shell = Shell(dialogs);
        dialogs.OnEdit = (initial, options) => initial with { Name = "ファン", Folders = [options!.PickFolder().Single()], Extensions = ["mp4"] };
        await shell.AddMediaCommand.ExecuteAsync(null);
        Assert.Contains(_library.ListWorks(), w => w.Title == "架空のメモ");

        dialogs.Folder = _top;
        await shell.AddR18FolderCommand.ExecuteAsync(null);

        var root = Assert.Single(_library.GetRoots());
        var fan = shell.MediaRows.Single(r => r.Name == "ファン");
        Assert.Equal([new MediaFolder(root.Root.Id, "90_other")], fan.Media.Folders); // 画面が覚えている対象も新しい場所
        // 開いてそのまま決めても外れない（前は消えた登録を書き戻して外れていた）
        dialogs.OnEdit = (initial, _) => initial;
        await MediaEditing.EditAsync(shell, dialogs, fan);
        Assert.Equal([new MediaFolder(root.Root.Id, "90_other")], _library.GetMediaDefinitions().Single(m => m.Name == "ファン").Folders);
    });

    [Fact]
    public void DifferentMediaOverlap_SharesTheWork_AndCancelLeavesNoRegistration() => UiThread.Run(async () =>
    {
        _library.AddRoot(Path.Combine(_top, "10_video"));
        _library.ScanRoot(_library.GetRoots().Single());
        var work = Work("架空の動画");
        _library.SetFavorite([work], true);
        var dialogs = new Dialogs { Folder = _top };
        var shell = Shell(dialogs);

        // やめたら登録しない
        dialogs.OnEdit = (_, options) => { options!.PickFolder(); return null; };
        await MediaEditing.EditAsync(shell, dialogs, shell.MediaRows.Single(r => r.Name == "音声"));
        Assert.Single(_library.GetRoots());

        // 音声の対象を上のフォルダーにする → 動画の対象は中の場所のまま、作品は同じ
        dialogs.OnEdit = (initial, options) => initial with { Folders = [options!.PickFolder().Single()] };
        await MediaEditing.EditAsync(shell, dialogs, shell.MediaRows.Single(r => r.Name == "音声"));

        var root = Assert.Single(_library.GetRoots());
        Assert.Equal([new MediaFolder(root.Root.Id, "10_video")], _library.GetMediaDefinitions().Single(m => m.Id == BuiltinMedia.Video).Folders);
        Assert.Equal([new MediaFolder(root.Root.Id, "")], _library.GetMediaDefinitions().Single(m => m.Id == BuiltinMedia.Audio).Folders);
        Assert.Equal(work.Id, Work("架空の動画").Id);
        Assert.True(Work("架空の動画").IsFavorite);
    });

    [Fact]
    public void FolderNoLongerUsed_AsksBeforeForgettingIt() => UiThread.Run(async () =>
    {
        _library.AddRoot(_top);
        _library.ScanRoot(_library.GetRoots().Single());
        var dialogs = new Dialogs { ConfirmAnswer = false };
        var shell = Shell(dialogs);
        foreach (var media in new[] { "画像", "ドキュメント", "ゲーム", "動画" })
        {
            dialogs.OnEdit = (initial, _) => initial with { Folders = [] };
            await MediaEditing.EditAsync(shell, dialogs, shell.MediaRows.Single(r => r.Name == media));
        }
        Assert.Empty(dialogs.Confirmed); // まだ音声が使っている

        dialogs.OnEdit = (initial, _) => initial with { Folders = [] };
        await MediaEditing.EditAsync(shell, dialogs, shell.MediaRows.Single(r => r.Name == "音声"));
        Assert.Contains("どのメディアにも使われなくなりました", Assert.Single(dialogs.Confirmed));
        Assert.Single(_library.GetRoots()); // 「いいえ」なら残す

        dialogs.ConfirmAnswer = true;
        dialogs.OnEdit = (initial, _) => initial with { Folders = [] };
        await MediaEditing.EditAsync(shell, dialogs, shell.MediaRows.Single(r => r.Name == "音声"));
        Assert.Single(dialogs.Confirmed); // 前から使っていない登録は聞き直さない
    });

    private sealed class NullOpener : IFileOpener
    {
        public OpenResult Open(string fullPath) => OpenResult.Opened;

        public OpenResult Reveal(string fullPath) => OpenResult.Opened;
    }

    private sealed class Dialogs : IDialogService
    {
        public string? Folder { get; set; }

        public bool ConfirmAnswer { get; set; } = true;

        public List<string> Confirmed { get; } = [];

        public Func<MediaEditRequest, MediaEditOptions?, MediaEditRequest?>? OnEdit { get; set; }

        public string? PickFolder(string title) => Folder;

        public string? PromptRename(string heading, string currentName, string? extension, Func<string, RenamePreview> preview) => null;

        public bool Confirm(string heading, string message, IReadOnlyList<string> details, string confirmText)
        {
            Confirmed.Add(heading);
            return ConfirmAnswer;
        }

        public MediaEditRequest? EditMedia(string heading, MediaEditRequest initial, MediaEditRequest? defaults, Func<MediaEditRequest, string?> validate,
            MediaEditOptions? options = null) => OnEdit?.Invoke(initial, options);
    }
}
