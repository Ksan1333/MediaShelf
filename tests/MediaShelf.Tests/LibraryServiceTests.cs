using System.Diagnostics;
using System.IO;
using MediaShelf.App.Diagnostics;
using MediaShelf.App.Services;
using MediaShelf.App.ViewModels;
using MediaShelf.Core.Catalog;
using MediaShelf.Core.Model;
using MediaShelf.Core.Platform;
using MediaShelf.Data;
using MediaShelf.Organizing;
using MediaShelf.Platform;
using MediaShelf.Scanning;

namespace MediaShelf.Tests;

public sealed class LibraryServiceTests : IDisposable
{
    private readonly TempDirectory _temp = new();
    private readonly FakeVolumeCatalog _volumes = new();
    private readonly FakeRecycleBin _recycleBin;
    private readonly LibraryService _library;

    public LibraryServiceTests()
    {
        _recycleBin = new FakeRecycleBin { Holding = _temp.Combine("recycle-bin") }; // 戻せるごみ箱（2026-11-20「削除の取り消し」）
        var database = new CatalogDatabase(_temp.Combine("data", "library.db"));
        database.Migrate();
        _library = new LibraryService(new CatalogStore(database), _volumes, new DirectoryWalker(new ZipInspector()),
            _recycleBin, new OperationJournal(_temp.Combine("data", "journal", "operations.jsonl")));
    }

    public void Dispose() => _temp.Dispose();

    [Fact]
    public void Translations_AreKept_AndCleared()
    {
        _library.SetTranslation("架空の題", "A made-up title", "test");
        _library.SetTranslation("架空の題", "An imaginary title", "test"); // 訳し直したら置き換える
        Assert.Equal([new("架空の題", "An imaginary title")], _library.GetTranslations());
        Assert.Equal(1, _library.ClearTranslations());
        Assert.Empty(_library.GetTranslations());
    }

    /// <summary>
    /// 2026-11-22: ライブラリの外のファイルの AI の結果は、ボリュームとマウント先からの相対パスで残す（ドライブ文字が変わっても、同じファイルの結果を引ける）。
    /// ボリュームの分からない場所はフルパスのまま。結果のあるフォルダー（上のフォルダーも）を、今つながっている場所で返す。
    /// </summary>
    [Fact]
    public void FileAiResults_FollowTheVolume_WhenTheDriveLetterChanges()
    {
        _volumes.Set("vol-x", _temp.Combine("X"));
        var modified = new DateTime(2026, 11, 22, 1, 2, 3, DateTimeKind.Utc);
        var unknown = _temp.Combine("ボリュームの外", "二.png");
        _library.SaveFileAiResults([
            (_temp.Combine("X", "架空のフォルダー", "一.png"), 10, modified, AgeRating.R18, [("長い髪", 0.9)]),
            (unknown, 20, modified, AgeRating.General, []),
        ]);
        var folders = _library.GetFileAiFolders();
        Assert.Contains(_temp.Combine("X", "架空のフォルダー"), folders);
        Assert.Contains(_temp.Combine("X"), folders); // 上のフォルダーも
        Assert.Contains(_temp.Combine("ボリュームの外"), folders);

        // 同じボリュームが別の場所につながった（ドライブ文字が変わった）
        _volumes.Set("vol-x", _temp.Combine("Y"));
        var moved = _temp.Combine("Y", "架空のフォルダー");
        var (path, result) = Assert.Single(_library.GetFileAiResultsIn(moved));
        Assert.Equal(Path.Combine(moved, "一.png"), path);
        Assert.Equal((AgeRating.R18, 10L), (result.Rating, result.SizeBytes));
        Assert.Equal([("長い髪", 0.9)], result.Tags);
        Assert.Empty(_library.GetFileAiResultsIn(_temp.Combine("X", "架空のフォルダー")));
        Assert.Contains(moved, _library.GetFileAiFolders());
        Assert.DoesNotContain(_temp.Combine("X", "架空のフォルダー"), _library.GetFileAiFolders());
        Assert.Equal([Path.Combine(moved, "一.png"), unknown],
            _library.GetFileAiResults([Path.Combine(moved, "一.png"), unknown]).Keys.Order(StringComparer.Ordinal));

        Assert.Equal(1, _library.RemoveFileAiResultsUnder(_temp.Combine("Y")));
        Assert.Equal(1, _library.RemoveFileAiResults([unknown]));
        Assert.False(_library.HasFileAiResults());
    }

    [Fact]
    public void DemoLibrary_EndToEnd_DetectsEveryMediaKind()
    {
        _volumes.Set("vol-e", _temp.Combine("E"));
        var root = DemoLibrary.Create(_temp.Combine("E"));
        Assert.Null(_library.AddRoot(root).Error);

        var summary = _library.ScanRoot(Assert.Single(_library.GetRoots()));

        Assert.NotNull(summary);
        var works = _library.ListWorks();
        var byTitle = works.ToDictionary(w => w.Title);
        Assert.Equal(MediaKind.Video, byTitle["夜明けの記録"].Kind);
        Assert.Equal(MediaKind.Video, byTitle["架空アニメ - 01"].Kind);
        Assert.Equal(MediaKind.Manga, byTitle["架空のまんが 第1巻"].Kind);
        Assert.Equal(MediaKind.Manga, byTitle["架空の画集"].Kind);
        Assert.Equal((MediaKind.Audio, WorkUnit.Folder), (byTitle["架空の音声作品"].Kind, byTitle["架空の音声作品"].Unit));
        Assert.Equal(MediaKind.Audio, byTitle["架空の朗読"].Kind);
        Assert.Equal((MediaKind.Game, WorkUnit.Folder), (byTitle["架空のゲーム v1.0"].Kind, byTitle["架空のゲーム v1.0"].Unit));
        Assert.Equal(MediaKind.Game, byTitle["架空の体験版"].Kind);
        Assert.Equal(5, works.Count(w => w.Kind == MediaKind.Image)); // CG集の 3 枚 + カメラ 2 枚
        Assert.Equal((MediaKind.Video, WorkUnit.Folder), (byTitle["架空の動画作品"].Kind, byTitle["架空の動画作品"].Unit));
        Assert.Equal(ThumbnailMode.Image, byTitle["架空の旅行記"].ThumbnailMode);
        Assert.True(byTitle["壊れた"].NeedsReview);
        Assert.Equal(1, summary.Issues); // 壊れた.zip

        // パターン辞書の値
        Assert.Equal("星見サークル", byTitle["夜明けの記録"].FirstFact(NameFields.Author));
        Assert.Equal(("架空作者", "架空サークル", "2024-01"),
            (byTitle["架空のまんが 第1巻"].FirstFact(NameFields.Author), byTitle["架空のまんが 第1巻"].FirstFact(NameFields.Circle),
             byTitle["架空のまんが 第1巻"].FirstFact(NameFields.Date)));
        var touhou = byTitle["Touhou^ 架空の弾幕"]; // ID と _1080p はタイトルから除く
        Assert.Contains(new NameFact(NameFields.Tag, "ジャンル:ほのぼの", "P4"), touhou.Facts);
        Assert.Equal("niconico:sm12345678", touhou.FirstFact(NameFields.ExternalId));
        Assert.Equal("dlsite:RJ00000002", byTitle["架空のゲーム v1.0"].FirstFact(NameFields.ExternalId));
    }

    [Fact]
    public void DisablingAPattern_AppliesOnNextScan()
    {
        _volumes.Set("vol-e", _temp.Combine("E"));
        _library.AddRoot(DemoLibrary.Create(_temp.Combine("E")));
        _library.SetPatternEnabled("P5", false);
        Assert.NotNull(_library.AddUserPattern("壊れた", "(["));
        Assert.Null(_library.AddUserPattern("夜明け", "(?<tag>夜明け)"));

        _library.ScanRoot(_library.GetRoots().Single());

        var work = _library.ListWorks().Single(w => w.Title == "星見サークル; 夜明けの記録");
        Assert.Null(work.FirstFact(NameFields.Author));
        Assert.Equal("タグ:夜明け", work.FirstFact(NameFields.Tag));
    }

    [Fact]
    public void Search_MatchesAuthorAndIds()
    {
        _volumes.Set("vol-e", _temp.Combine("E"));
        _library.AddRoot(DemoLibrary.Create(_temp.Combine("E")));
        _library.ScanRoot(_library.GetRoots().Single());
        var shell = TestShell.Flat(new ShellViewModel(_library, new RecordingOpener([]), new NoDialogs()));
        shell.Reload();
        TestShell.ShowAllMedia(shell);

        shell.SearchText = "架空作者";
        Assert.Equal(3, shell.Works.Count);
        shell.SearchText = "rj00000002";
        Assert.Equal("架空のゲーム v1.0", Assert.Single(shell.Works).Title);

        shell.SearchText = "20240105";
        var video = Assert.Single(shell.Works);
        Assert.Equal(("2024-01-05", "動画ファイル ／ P8 P11 P17"), (video.DateText, video.Reason));
        shell.SearchText = "120005";
        Assert.Equal("2024-01-01", Assert.Single(shell.Works).DateText);
    }

    [Fact]
    public void MissingWorks_AreNotListed_ButComeBackWhenTheFileReturns()
    {
        // 2026-11-12 ユーザー指摘「音声のメディア別が崩れすぎてる」: フォルダーの名前を変えたあとの古いパスの作品（見つからない）が並んでいた
        _volumes.Set("vol-e", _temp.Combine("E"));
        _library.AddRoot(DemoLibrary.Create(_temp.Combine("E")));
        _library.ScanRoot(_library.GetRoots().Single());
        Assert.Null(_library.SetTagsForWorks([_library.ListWorks().First(w => w.Title != "夜明けの記録")], ["架空のタグ"], [])); // タグを読む確かめ用（2026-11-23 から自動のタグはない）
        var shell = TestShell.Flat(new ShellViewModel(_library, new RecordingOpener([]), new NoDialogs()));
        shell.Reload();
        TestShell.ShowAllMedia(shell);
        var before = shell.Works.Count;
        var video = shell.Works.First(w => w.Title == "夜明けの記録").Work;
        var full = Path.Combine(_library.GetRoots().Single().CurrentPath!, video.SourcePath);
        var aside = full + ".aside";
        File.Move(full, aside);

        _library.ScanRoot(_library.GetRoots().Single());
        shell.Reload();
        Assert.Contains(_library.ListWorks(), w => w.Id == video.Id && w.Availability == Availability.Missing); // DB には残す
        // 一覧に出す分だけを読むとき（2026-11-12 軽量化）: 見つからない作品は読まず、ほかの作品のタグ・名前の事実は全部を読んだときと同じ
        var shown = _library.ListWorks(includeMissing: false);
        Assert.DoesNotContain(shown, w => w.Id == video.Id);
        static string Key(WorkSummary w) => $"{w.Id}|{w.Title}|{string.Join(",", w.Tags)}|{string.Join(",", w.Facts.Select(f => f.Field + "=" + f.Value))}";
        Assert.Equal(_library.ListWorks().Where(w => w.Availability != Availability.Missing).Select(Key), shown.Select(Key));
        Assert.Contains(shown, w => w.Tags.Count > 0);
        Assert.DoesNotContain(shell.Works, w => w.Work.Id == video.Id);
        Assert.Equal(before - 1, shell.Works.Count);

        File.Move(aside, full);
        _library.ScanRoot(_library.GetRoots().Single());
        shell.Reload();
        Assert.Contains(shell.Works, w => w.Work.Id == video.Id);
    }

    [Fact]
    public void DriveLetterChange_IsFollowed_WithoutDuplicates()
    {
        _volumes.Set("vol-x", _temp.Combine("E"));
        _temp.WriteFile(@"E\lib\a.mp4");
        _temp.WriteFile(@"E\lib\b.mp4");
        Assert.Null(_library.AddRoot(_temp.Combine("E", "lib")).Error);
        _library.ScanRoot(_library.GetRoots().Single());
        var ids = _library.ListWorks().Select(w => w.Id).Order().ToList();

        // 同じボリュームが別の文字（フォルダー）にマウントされた状態を再現する
        Directory.Move(_temp.Combine("E"), _temp.Combine("F"));
        _volumes.Set("vol-x", _temp.Combine("F"));

        var status = Assert.Single(_library.GetRoots());
        Assert.Equal((RootState.Online, _temp.Combine("F", "lib")), (status.State, status.CurrentPath));
        var summary = _library.ScanRoot(status)!;

        Assert.Equal(0, summary.Added);
        Assert.Equal(ids, _library.ListWorks().Select(w => w.Id).Order().ToList());
        Assert.Equal(_temp.Combine("F") + "\\", _library.GetRoots().Single().Root.LastMountPath);
    }

    [Fact]
    public void OfflineVolume_KeepsWorks_AndSkipsScan()
    {
        _volumes.Set("vol-x", _temp.Combine("E"));
        _temp.WriteFile(@"E\lib\a.mp4");
        _library.AddRoot(_temp.Combine("E", "lib"));
        _library.ScanRoot(_library.GetRoots().Single());

        _volumes.Volumes.Clear();

        var status = Assert.Single(_library.GetRoots());
        Assert.Equal(RootState.Offline, status.State);
        Assert.Null(_library.ScanRoot(status));
        var work = Assert.Single(_library.ListWorks());
        Assert.Equal(Availability.Online, work.Availability);
        Assert.Null(LibraryService.ResolveWorkPath(work, _library.GetRoots()));
    }

    [Fact]
    public void OverlappingRoots_AreRejected()
    {
        _volumes.Set("vol-x", _temp.Combine("E"));
        Directory.CreateDirectory(_temp.Combine("E", "lib", "sub"));
        Assert.Null(_library.AddRoot(_temp.Combine("E", "lib")).Error);

        Assert.NotNull(_library.AddRoot(_temp.Combine("E", "lib", "sub")).Error);
        Assert.NotNull(_library.AddRoot(_temp.Combine("E")).Error);
        Assert.NotNull(_library.AddRoot(_temp.Combine("E", "LIB")).Error);
    }

    [Fact]
    public void UnknownVolume_IsRejected()
    {
        Directory.CreateDirectory(_temp.Combine("nowhere"));
        Assert.NotNull(_library.AddRoot(_temp.Combine("nowhere")).Error);
    }

    [Fact]
    public void ShellViewModel_FiltersByKindAndText_AndOpensResolvedPath()
    {
        _volumes.Set("vol-e", _temp.Combine("E"));
        _library.AddRoot(DemoLibrary.Create(_temp.Combine("E")));
        _library.ScanRoot(_library.GetRoots().Single());
        var opened = new List<string>();
        var shell = TestShell.Flat(new ShellViewModel(_library, new RecordingOpener(opened), new NoDialogs()));
        shell.Reload();

        shell.SelectedNav = shell.NavItems.Single(n => n.Label == "ドキュメント");
        Assert.Equal(3, shell.Works.Count);
        shell.SearchText = "第2巻";
        var row = Assert.Single(shell.Works);

        shell.OpenExternalCommand.Execute(row);
        Assert.Equal(Path.Combine(_temp.Combine("E", DemoLibrary.RootName), row.Work.SourcePath), Assert.Single(opened));
    }

    [Fact]
    public void WorkMenu_RevealsAndCopies_WithoutOpening()
    {
        _volumes.Set("vol-e", _temp.Combine("E"));
        _library.AddRoot(DemoLibrary.Create(_temp.Combine("E")));
        _library.ScanRoot(_library.GetRoots().Single());
        var opened = new List<string>();
        var clipboard = new RecordingClipboard();
        var shell = TestShell.Flat(new ShellViewModel(_library, new RecordingOpener(opened), new NoDialogs(), clipboard: clipboard));
        shell.Reload();
        var row = shell.Works.Single(w => w.Title == "架空の音声作品");
        var path = Path.Combine(_temp.Combine("E", DemoLibrary.RootName), row.Work.SourcePath);

        shell.CopyPathCommand.Execute(row);
        shell.SelectedWork = row;
        shell.CopyTitleCommand.Execute(null); // 引数なしは選択中の作品

        Assert.Empty(opened);
        Assert.Equal([path, "架空の音声作品"], clipboard.Texts);
    }

    [Fact]
    public void WorkMenu_OfflineDrive_ReportsInsteadOfCopying()
    {
        _volumes.Set("vol-e", _temp.Combine("E"));
        _library.AddRoot(DemoLibrary.Create(_temp.Combine("E")));
        _library.ScanRoot(_library.GetRoots().Single());
        _volumes.Volumes.Clear();
        var clipboard = new RecordingClipboard();
        var shell = TestShell.Flat(new ShellViewModel(_library, new RecordingOpener([]), new NoDialogs(), clipboard: clipboard));
        shell.Reload();

        shell.CopyPathCommand.Execute(shell.Works[0]);

        Assert.Empty(clipboard.Texts);
        Assert.Contains("接続されていません", shell.StatusText);
    }

    private WorkSummary ScanSingleVideo()
    {
        _volumes.Set("vol-e", _temp.Combine("E"));
        _temp.WriteFile(@"E\lib\v\作者A; 古い題.mp4", "video");
        _temp.WriteFile(@"E\lib\v\作者A; 古い題.srt", "sub");
        _library.AddRoot(_temp.Combine("E", "lib"));
        _library.ScanRoot(_library.GetRoots().Single());
        return Assert.Single(_library.ListWorks());
    }

    [Fact]
    public void Rename_KeepsWorkId_AndRereadsTitleAndFacts()
    {
        var work = ScanSingleVideo();
        var roots = _library.GetRoots();

        var plan = _library.PlanRename(work, roots, "作者B; 新しい題 [RJ01234567]");
        Assert.Equal(2, plan.Moves.Count);
        Assert.Null(_library.Rename(work, plan));

        var renamed = Assert.Single(_library.ListWorks());
        Assert.Equal((work.Id, "新しい題", @"v\作者B; 新しい題 [RJ01234567].mp4"), (renamed.Id, renamed.Title, renamed.SourcePath));
        Assert.Equal("作者B", renamed.FirstFact(NameFields.Author));
        Assert.Equal("dlsite:RJ01234567", renamed.FirstFact(NameFields.ExternalId));
        Assert.True(File.Exists(_temp.Combine("E", "lib", "v", "作者B; 新しい題 [RJ01234567].srt")));

        // 再走査しても同じ作品のまま（新規・見つからないにならない）
        var summary = _library.ScanRoot(_library.GetRoots().Single())!;
        Assert.Equal((0, 0), (summary.Added, summary.Missing));
        Assert.Equal(work.Id, Assert.Single(_library.ListWorks()).Id);
    }

    [Fact]
    public void Delete_RecyclesFiles_AndRemovesTheWork()
    {
        var work = ScanSingleVideo();

        var plan = _library.PlanDelete(work, _library.GetRoots());
        Assert.Null(_library.Delete(work, plan));

        Assert.Equal(2, _recycleBin.Recycled.Count);
        Assert.Empty(_library.ListWorks());
        Assert.Equal(0, _library.ScanRoot(_library.GetRoots().Single())!.Works);
    }

    [Fact]
    public async Task WorkMenu_RenameAndDelete_GoThroughDialogs()
    {
        ScanSingleVideo();
        var dialogs = new ScriptedDialogs { NewName = "新しい題", ConfirmResult = true };
        var shell = TestShell.Flat(new ShellViewModel(_library, new RecordingOpener([]), dialogs));
        shell.Reload();

        await shell.RenameCommand.ExecuteAsync(shell.Works[0]);

        Assert.Equal("作者A; 古い題", dialogs.CurrentName);
        Assert.Equal(".mp4", dialogs.Extension);
        Assert.Equal("", dialogs.UnchangedPreview!.Error); // 名前を変えるまでは決定できない（エラー表示はしない）
        Assert.Equal("新しい題", Assert.Single(shell.Works).Title);
        Assert.Equal(shell.Works[0], shell.SelectedWork);

        await shell.DeleteCommand.ExecuteAsync(null); // 引数なしは選択中の作品
        Assert.Null(dialogs.ConfirmDetails); // 2026-11-20: 確認なしで移す（Ctrl+Z で戻せる）
        Assert.Contains(_recycleBin.Recycled, r => r.EndsWith(@"v\新しい題.mp4", StringComparison.Ordinal));
        Assert.Empty(shell.Works);
    }

    /// <summary>
    /// 2026-11-20 ユーザー指摘「削除にダイアログが挟まる」「削除の取り消しができない」: 確認なしでごみ箱へ移してすぐ一覧から外し、
    /// Ctrl+Z（元に戻す）でごみ箱から戻す。戻した作品は同じ作品（タグ・お気に入りを保つ）。
    /// </summary>
    [Fact]
    public async Task WorkMenu_Delete_WithoutConfirm_AndUndoPutsItBack()
    {
        var work = ScanSingleVideo();
        _library.SetFavorite([work], true);
        Assert.Null(_library.SetWorkTags(work, ["架空のタグ"]));
        var dialogs = new ScriptedDialogs { ConfirmResult = false };
        var shell = TestShell.Flat(new ShellViewModel(_library, new RecordingOpener([]), dialogs));
        shell.Reload();
        Assert.False(shell.CanUndo);

        await shell.DeleteCommand.ExecuteAsync(shell.Works[0]);

        Assert.Null(dialogs.ConfirmDetails);
        Assert.Equal(2, _recycleBin.Recycled.Count); // 動画と字幕
        Assert.False(File.Exists(_temp.Combine("E", "lib", "v", "作者A; 古い題.mp4")));
        Assert.Empty(shell.Works);
        Assert.Empty(_library.ListWorks(includeMissing: false));
        Assert.Equal(Availability.Missing, Assert.Single(_library.ListWorks()).Availability); // 取り消せるよう記録は残す
        Assert.Equal("「古い題」をごみ箱へ移しました（Ctrl+Z で元に戻せます）", shell.StatusText);
        Assert.True(shell.CanUndo);
        Assert.Equal("元に戻す: 「古い題」をごみ箱へ移した", shell.UndoText);

        await shell.UndoCommand.ExecuteAsync(null);

        Assert.True(File.Exists(_temp.Combine("E", "lib", "v", "作者A; 古い題.mp4")));
        Assert.True(File.Exists(_temp.Combine("E", "lib", "v", "作者A; 古い題.srt")));
        var back = Assert.Single(shell.Works);
        Assert.Equal(work.Id, back.Work.Id);
        Assert.True(back.Work.IsFavorite);
        Assert.Equal(["架空のタグ"], back.Work.Tags);
        Assert.Equal("「古い題」をごみ箱から戻しました", shell.StatusText);
        Assert.False(shell.CanUndo);
    }

    /// <summary>
    /// 2026-11-20 ユーザー指摘「これが長すぎる」: 長い題名をごみ箱へ移しても、「元に戻す」のメニューと知らせには題名の先頭だけを出す
    /// （「その他 ▾」のメニューが窓の幅いっぱいに広がらない・状態欄の「Ctrl+Z で元に戻せます」が切れない）。
    /// </summary>
    [Fact]
    public async Task WorkMenu_Delete_LongTitle_UndoShowsOnlyTheStartOfTheTitle()
    {
        _volumes.Set("vol-e", _temp.Combine("E"));
        _temp.WriteFile(@"E\lib\v\作者A; 架空の作品のとても長い題名と長い副題がつづく特別な完全版の記録.mp4", "video");
        _library.AddRoot(_temp.Combine("E", "lib"));
        _library.ScanRoot(_library.GetRoots().Single());
        var shell = TestShell.Flat(new ShellViewModel(_library, new RecordingOpener([]), new ScriptedDialogs()));
        shell.Reload();
        var title = Assert.Single(shell.Works).Title;
        Assert.True(title.Length > ShellViewModel.UndoNameLength, title);
        var start = title[..ShellViewModel.UndoNameLength] + "…";

        await shell.DeleteCommand.ExecuteAsync(shell.Works[0]);

        Assert.Equal($"元に戻す: 「{start}」をごみ箱へ移した", shell.UndoText);
        Assert.Equal($"「{start}」をごみ箱へ移しました（Ctrl+Z で元に戻せます）", shell.StatusText);

        await shell.UndoCommand.ExecuteAsync(null);

        Assert.Equal($"「{start}」をごみ箱から戻しました", shell.StatusText);
        Assert.Equal(title, Assert.Single(shell.Works).Title); // 作品の題名はそのまま
    }

    [Theory]
    [InlineData("夜明けの記録", "夜明けの記録")]
    [InlineData("あいうえおかきくけこさしすせそた", "あいうえおかきくけこさしすせそた")] // ちょうど 16 文字は短くしない
    [InlineData("あいうえおかきくけこさしすせそたち", "あいうえおかきくけこさしすせそた…")]
    [InlineData("あいうえおかきくけこさしすせそ たちつてと", "あいうえおかきくけこさしすせそ…")] // 切ったところの空白は除く
    public void UndoName_KeepsOnlyTheStartOfLongNames(string name, string expected) =>
        Assert.Equal(expected, ShellViewModel.UndoName(name));

    [Fact]
    public void UndoName_DoesNotSplitAnEmoji() =>
        Assert.Equal(new string('あ', 15) + "…", ShellViewModel.UndoName(new string('あ', 15) + "😀いう"));

    /// <summary>2026-11-20: 取り消せなくなった（窓を閉じた・履歴からあふれた）作品は、前の版の削除と同じく DB から消す。</summary>
    [Fact]
    public async Task WorkMenu_Delete_IsForgottenWhenItCanNoLongerBeUndone()
    {
        ScanSingleVideo();
        var shell = TestShell.Flat(new ShellViewModel(_library, new RecordingOpener([]), new ScriptedDialogs()));
        shell.Reload();
        await shell.DeleteCommand.ExecuteAsync(shell.Works[0]);
        Assert.Single(_library.ListWorks());

        shell.ForgetUndo();

        Assert.Empty(_library.ListWorks());
        Assert.False(shell.CanUndo);
        Assert.Equal(0, _library.ScanRoot(_library.GetRoots().Single())!.Works);
    }

    /// <summary>ごみ箱へ移した作品を戻す（LibraryService）。取り消せなくなったら、まだ見つからない作品だけを消す。</summary>
    [Fact]
    public void Recycle_KeepsTheRecord_Unrecycle_BringsItBack_AndForgetOnlyRemovesMissingWorks()
    {
        var work = ScanSingleVideo();
        var plan = _library.PlanDelete(work, _library.GetRoots());
        var since = DateTime.UtcNow;

        Assert.Null(_library.Recycle(work, plan));
        Assert.Empty(_library.ListWorks(includeMissing: false));
        Assert.Null(_library.Unrecycle(work, plan, since));
        Assert.Equal(work.Id, Assert.Single(_library.ListWorks(includeMissing: false)).Id);

        _library.ForgetRecycled([work.Id]); // 戻したあとは消さない
        Assert.Single(_library.ListWorks());

        Assert.Null(_library.Recycle(work, plan));
        _library.ForgetRecycled([work.Id]);
        Assert.Empty(_library.ListWorks());
    }

    /// <summary>2026-11-20: フォルダー画面でファイルを別のフォルダーへ移す（上書きしない）・登録したフォルダーの外へ出した作品を戻す。</summary>
    [Fact]
    public void MoveLoose_NeverOverwrites_AndMoveOutOfLibraryCanBeUndone()
    {
        var work = ScanSingleVideo();
        var outside = _temp.Combine("外");
        Directory.CreateDirectory(outside);
        var video = _temp.Combine("E", "lib", "v", "作者A; 古い題.mp4");
        _temp.WriteFile(@"外\同じ名前.txt", "外");
        _temp.WriteFile(@"中\同じ名前.txt", "中");

        Assert.Equal("移す先に同じ名前のものがあります（上書きしません）", LibraryService.MoveLoose(_temp.Combine("中", "同じ名前.txt"), outside).Error);
        Assert.Equal("外", File.ReadAllText(_temp.Combine("外", "同じ名前.txt")));
        Assert.Equal("移す先が同じフォルダーです", LibraryService.MoveLoose(video, Path.GetDirectoryName(video)!).Error);
        Assert.Equal("見つかりません", LibraryService.MoveLoose(_temp.Combine("ない.txt"), outside).Error);

        var (error, target) = _library.MoveOutOfLibrary(work, video, outside);
        Assert.Null(error);
        Assert.Equal(Path.Combine(outside, "作者A; 古い題.mp4"), target);
        Assert.False(File.Exists(video));
        Assert.Empty(_library.ListWorks(includeMissing: false)); // 登録したフォルダーの外へ出したので一覧から外す

        Assert.Null(_library.MoveBackIntoLibrary(work, target!, video));
        Assert.True(File.Exists(video));
        Assert.Equal(work.Id, Assert.Single(_library.ListWorks(includeMissing: false)).Id);
    }

    private sealed class ScriptedDialogs : IDialogService
    {
        public string? NewName { get; init; }
        public bool ConfirmResult { get; init; }
        public string? CurrentName { get; private set; }
        public string? Extension { get; private set; }
        public RenamePreview? UnchangedPreview { get; private set; }
        public IReadOnlyList<string>? ConfirmDetails { get; private set; }

        public string? PickFolder(string title) => null;

        public string? PromptRename(string heading, string currentName, string? extension, Func<string, RenamePreview> preview)
        {
            (CurrentName, Extension, UnchangedPreview) = (currentName, extension, preview(currentName));
            return NewName;
        }

        public bool Confirm(string heading, string message, IReadOnlyList<string> details, string confirmText)
        {
            ConfirmDetails = details;
            return ConfirmResult;
        }
    }

    private sealed class RecordingClipboard : IClipboardService
    {
        public List<string> Texts { get; } = [];

        public bool SetText(string text)
        {
            Texts.Add(text);
            return true;
        }
    }

    private sealed class RecordingOpener(List<string> opened) : IFileOpener
    {
        public OpenResult Open(string fullPath)
        {
            opened.Add(fullPath);
            return OpenResult.Opened;
        }

        public OpenResult Reveal(string fullPath)
        {
            opened.Add("select:" + fullPath);
            return OpenResult.Opened;
        }
    }

    private sealed class NoDialogs : IDialogService
    {
        public string? PickFolder(string title) => null;

        public string? PromptRename(string heading, string currentName, string? extension, Func<string, RenamePreview> preview) => null;

        public bool Confirm(string heading, string message, IReadOnlyList<string> details, string confirmText) => false;
    }
}

public sealed class ShellFileOpenerTests : IDisposable
{
    private readonly TempDirectory _temp = new();
    private readonly List<ProcessStartInfo> _started = [];

    public void Dispose() => _temp.Dispose();

    private ShellFileOpener Opener() => new(info =>
    {
        _started.Add(info);
        return null;
    });

    [Fact]
    public void File_OpensWithShellExecute()
    {
        var path = _temp.WriteFile("movie.mp4");
        Assert.Equal(OpenResult.Opened, Opener().Open(path));
        var info = Assert.Single(_started);
        Assert.True(info.UseShellExecute);
        Assert.Equal(path, info.FileName);
    }

    [Fact]
    public void Folder_OpensExplorerWithArgumentList()
    {
        Directory.CreateDirectory(_temp.Combine("作品 & 名前"));
        Assert.Equal(OpenResult.Opened, Opener().Open(_temp.Combine("作品 & 名前")));
        var info = Assert.Single(_started);
        Assert.Equal(("explorer.exe", false), (info.FileName, info.UseShellExecute));
        Assert.Equal([_temp.Combine("作品 & 名前")], info.ArgumentList);
    }

    [Fact]
    public void FolderWithComma_IsQuoted()
    {
        // explorer は「,」を引数の区切りとして読む。囲まないと別の場所が開く
        Directory.CreateDirectory(_temp.Combine("赤,青"));
        Assert.Equal(OpenResult.Opened, Opener().Open(_temp.Combine("赤,青")));
        Assert.Equal("\"" + _temp.Combine("赤,青") + "\"", Assert.Single(_started).Arguments);
    }

    [Fact]
    public void Reveal_SelectsItemInExplorer_EvenForExecutables()
    {
        var path = _temp.WriteFile(@"作品 & 名前\Game.exe", "NOT-A-REAL-EXE");
        Assert.Equal(OpenResult.Opened, Opener().Reveal(path));
        var info = Assert.Single(_started);
        Assert.Equal(("explorer.exe", false), (info.FileName, info.UseShellExecute));
        Assert.Equal("/select,\"" + path + "\"", info.Arguments);
        Assert.Equal(OpenResult.NotFound, Opener().Reveal(_temp.Combine("none.mp4")));
    }

    [Theory]
    [InlineData("Game.exe")]
    [InlineData("run.bat")]
    [InlineData("link.lnk")]
    public void Executables_AreBlocked(string name)
    {
        Assert.Equal(OpenResult.Blocked, Opener().Open(_temp.WriteFile(name, "NOT-A-REAL-EXE")));
        Assert.Empty(_started);
    }

    [Fact]
    public void Missing_IsNotFound() => Assert.Equal(OpenResult.NotFound, Opener().Open(_temp.Combine("none.mp4")));

    [Theory]
    [InlineData(@"C:\Users\架空\AppData\Local\MediaShelf\MediaShelf.exe")]
    [InlineData("\"D:\\開発\\mediashelf.EXE\"")]
    public void DefaultAppIsMediaShelf_IsNotStartedAgain(string executable)
    {
        // 2026-11-28: RAR を MediaShelf で開くようにした人が、音声の RAR を「既定のアプリで開く」と、MediaShelf が自分を開き直し続けないように
        var asked = new List<string>();
        var opener = new ShellFileOpener(info =>
        {
            _started.Add(info);
            return null;
        }, extension =>
        {
            asked.Add(extension);
            return executable;
        });

        Assert.Equal(OpenResult.SelfAssociated, opener.Open(_temp.WriteFile("架空の音声.rar")));
        Assert.Empty(_started);
        Assert.Equal([".rar"], asked);
    }

    [Fact]
    public void DefaultAppIsAnotherApp_Opens_AndFoldersDoNotAsk()
    {
        var asked = 0;
        var opener = new ShellFileOpener(info =>
        {
            _started.Add(info);
            return null;
        }, _ =>
        {
            asked++;
            return @"C:\Program Files\架空の解凍ソフト\Unpack.exe";
        });

        Assert.Equal(OpenResult.Opened, opener.Open(_temp.WriteFile("架空の音声.rar")));
        Directory.CreateDirectory(_temp.Combine("架空のフォルダー"));
        Assert.Equal(OpenResult.Opened, opener.Open(_temp.Combine("架空のフォルダー")));
        Assert.Equal(2, _started.Count);
        Assert.Equal(1, asked);
    }
}

public sealed class WindowsVolumeCatalogTests
{
    [Fact]
    public void LocatesTempFolderOnARealVolume()
    {
        var catalog = new WindowsVolumeCatalog();
        var temp = Path.GetTempPath();

        Assert.True(catalog.TryLocate(temp, out var volume, out var relative));
        Assert.Matches("^[0-9a-f-]{36}$", volume.VolumeId);
        Assert.Equal(Path.GetFullPath(temp), Path.GetFullPath(Path.Combine(volume.MountPath, relative)) + "\\");
        Assert.Contains(catalog.GetMountedVolumes(), v => v.VolumeId == volume.VolumeId);
    }
}
