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
        Assert.Contains(_library.ListWorks(), w => w.Title == "架空の音声");
    }

    [Fact]
    public void RegisterFolder_MovesTheBackupOfTheInnerFolder()
    {
        var video = _library.AddRoot(Path.Combine(_top, "10_video")).Root!;
        Directory.CreateDirectory(_temp.Combine("D", "写し"));
        _volumes.Set("vol-d", _temp.Combine("D"));
        Assert.Null(_library.SetBackupPair(video, _temp.Combine("D", "写し")));

        var result = _library.RegisterFolder(_top, addToBuiltinMedia: true);

        Assert.Null(result.Error); // v0.63.0: バックアップ先は、上の登録の中のフォルダーのバックアップ先として移す
        var pair = Assert.Single(_library.GetBackupPairs());
        Assert.Equal((result.Root!.Id, "10_video"), (pair.RootId, pair.SourcePath));
    }

    [Fact]
    public void SameMediaOverlap_IsMergedIntoTheUpperFolder() =>
        Assert.Equal([new MediaFolder("r", "10_video"), new MediaFolder("s", "")],
            ShellViewModel.NormalizeMediaFolders([new("r", "10_video"), new("r", @"10_video\架空"), new("s", ""), new("s", "x"), new("r", "10_VIDEO")]));

    [Fact]
    public void OutsideFolder_ForR18_IsRegisteredAndScanned() => UiThread.Run(async () =>
    {
        var dialogs = new Dialogs { Folder = Path.Combine(_top, "90_other") };
        var shell = Shell(dialogs);

        await shell.AddR18FolderCommand.ExecuteAsync(null);

        Assert.Single(shell.R18FolderRows);
        Assert.Equal(AgeRating.R18, Work("架空のメモ").EffectiveAgeRating);
        Assert.Contains("走査しました", shell.StatusText);
    });

    [Fact]
    public void MediaFolder_OutsideTheLibrary_IsRegisteredOnDecide_OnlyForThatMedia() => UiThread.Run(async () =>
    {
        var dialogs = new Dialogs { Folder = Path.Combine(_top, "40_voice") };
        var shell = Shell(dialogs);
        dialogs.OnEdit = (initial, options) =>
        {
            var picked = options!.PickFolder()!;
            Assert.StartsWith("pending:", picked.RootId); // まだ登録しない
            Assert.Contains("決めると足して走査します", options.DescribeFolder(picked));
            Assert.Empty(_library.GetRoots());
            return initial with { Folders = [picked] };
        };

        await shell.EditMediaCommand.ExecuteAsync(shell.MediaRows.Single(r => r.Name == "音声"));

        var root = Assert.Single(_library.GetRoots());
        Assert.Equal([new MediaFolder(root.Root.Id, "")], _library.GetMediaDefinitions().Single(m => m.Id == BuiltinMedia.Audio).Folders);
        Assert.Empty(_library.GetMediaDefinitions().Single(m => m.Id == BuiltinMedia.Video).Folders); // ほかのメディアには入れない
        Assert.Contains(_library.ListWorks(), w => w.Title == "架空の音声");
    });

    /// <summary>v0.63.0: バックアップ先はメディアの「変える…」で対象フォルダーごとに選ぶ。まだ登録していないフォルダーでも、登録したあとの場所に付ける。</summary>
    [Fact]
    public void MediaDialog_ChoosesABackupPerTargetFolder() => UiThread.Run(async () =>
    {
        var backup = _temp.Combine("D", "音声の写し");
        Directory.CreateDirectory(backup);
        _volumes.Set("vol-d", _temp.Combine("D"));
        var dialogs = new Dialogs { Folder = Path.Combine(_top, "40_voice") };
        var shell = Shell(dialogs);
        dialogs.OnEdit = (initial, options) =>
        {
            var picked = options!.PickFolder()!;
            Assert.Equal(new MediaBackupInfo("写しなし", false), options.DescribeBackup!(picked));
            dialogs.Folder = backup;
            var path = options.PickBackupFolder!(picked);
            return initial with { Folders = [picked], Backups = new Dictionary<MediaFolder, string?> { [picked] = path } };
        };

        await shell.EditMediaCommand.ExecuteAsync(shell.MediaRows.Single(r => r.Name == "音声"));

        var root = Assert.Single(_library.GetRoots());
        var pair = Assert.Single(_library.GetBackupPairs());
        Assert.Equal((root.Root.Id, "", "音声の写し"), (pair.RootId, pair.SourcePath, pair.RelativePath));
        Assert.Contains("バックアップ先を変えました", shell.StatusText);

        // 次に開くと今のバックアップ先を出し、外せる
        dialogs.OnEdit = (initial, options) =>
        {
            var folder = Assert.Single(initial.Folders!);
            var info = options!.DescribeBackup!(folder);
            Assert.True(info.Own);
            Assert.Contains("音声の写し", info.Text);
            return initial with { Backups = new Dictionary<MediaFolder, string?> { [folder] = null } };
        };
        await shell.EditMediaCommand.ExecuteAsync(shell.MediaRows.Single(r => r.Name == "音声"));
        Assert.Empty(_library.GetBackupPairs());
        Assert.True(Directory.Exists(backup)); // バックアップ先のフォルダーには触れない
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
        dialogs.OnEdit = (initial, options) => initial with { Name = "ファン", Folders = [options!.PickFolder()!], Extensions = ["mp4"] };
        await shell.AddMediaCommand.ExecuteAsync(null);
        Assert.Contains(_library.ListWorks(), w => w.Title == "架空のメモ");

        dialogs.Folder = _top;
        await shell.AddR18FolderCommand.ExecuteAsync(null);

        var root = Assert.Single(_library.GetRoots());
        var fan = shell.MediaRows.Single(r => r.Name == "ファン");
        Assert.Equal([new MediaFolder(root.Root.Id, "90_other")], fan.Media.Folders); // 画面が覚えている対象も新しい場所
        // 開いてそのまま決めても外れない（前は消えた登録を書き戻して外れていた）
        dialogs.OnEdit = (initial, _) => initial;
        await shell.EditMediaCommand.ExecuteAsync(fan);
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
        await shell.EditMediaCommand.ExecuteAsync(shell.MediaRows.Single(r => r.Name == "音声"));
        Assert.Single(_library.GetRoots());

        // 音声の対象を上のフォルダーにする → 動画の対象は中の場所のまま、作品は同じ
        dialogs.OnEdit = (initial, options) => initial with { Folders = [options!.PickFolder()!] };
        await shell.EditMediaCommand.ExecuteAsync(shell.MediaRows.Single(r => r.Name == "音声"));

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
            await shell.EditMediaCommand.ExecuteAsync(shell.MediaRows.Single(r => r.Name == media));
        }
        Assert.Empty(dialogs.Confirmed); // まだ音声が使っている

        dialogs.OnEdit = (initial, _) => initial with { Folders = [] };
        await shell.EditMediaCommand.ExecuteAsync(shell.MediaRows.Single(r => r.Name == "音声"));
        Assert.Contains("どのメディアにも使われなくなりました", Assert.Single(dialogs.Confirmed));
        Assert.Single(_library.GetRoots()); // 「いいえ」なら残す

        dialogs.ConfirmAnswer = true;
        dialogs.OnEdit = (initial, _) => initial with { Folders = [] };
        await shell.EditMediaCommand.ExecuteAsync(shell.MediaRows.Single(r => r.Name == "音声"));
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
