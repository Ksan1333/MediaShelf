using System.IO;
using MediaShelf.App.Services;
using MediaShelf.App.ViewModels;
using MediaShelf.Core.Model;
using MediaShelf.Core.Platform;
using MediaShelf.Data;
using MediaShelf.Scanning;
using Microsoft.Data.Sqlite;

namespace MediaShelf.Tests;

/// <summary>
/// v0.54.0: メディアの定義（docs/design/media-definitions.md §9 の段階 1）。写真を画像にまとめる・アニメを消す・
/// メディアの定義の保存と移行・左の一覧をメディアの定義から作る・名前・アイコン・並び順の編集。ファイル名はすべて架空。
/// </summary>
public sealed class MediaDefinitionTests : IDisposable
{
    private readonly TempDirectory _temp = new();
    private readonly FakeVolumeCatalog _volumes = new();
    private readonly CatalogDatabase _database;
    private readonly LibraryService _library;

    public MediaDefinitionTests()
    {
        _database = new CatalogDatabase(_temp.Combine("data", "library.db"));
        _database.Migrate();
        _library = new LibraryService(new CatalogStore(_database), _volumes, new DirectoryWalker(new ZipInspector()));
    }

    public void Dispose() => _temp.Dispose();

    private string SettingsPath => _temp.Combine("data", "settings.json");

    private ShellViewModel Shell(IDialogService? dialogs = null) =>
        new(_library, new NullOpener(), dialogs ?? new MediaDialogs(), settings: new ViewSettingsStore(SettingsPath));

    // 2026-11-11 からメディアは左の一覧に出さず、メディア別のカードから入る。出すメディアは、隠していないメディアの項目
    private static IReadOnlyList<string> Shown(ShellViewModel shell) =>
        shell.NavItems.Where(n => n.IsMedia && !n.Media!.Hidden).Select(n => n.Label).ToList();

    private void Library()
    {
        var rootPath = _temp.Combine("E", "Library");
        _volumes.Set("vol-e", _temp.Combine("E"));
        Write(rootPath, @"10_video\架空の動画.mp4");
        Write(rootPath, @"30_manga\架空作者\架空のまんが 第1巻.pdf");
        Write(rootPath, @"40_audio\架空の曲.mp3");
        Write(rootPath, @"50_picture\架空の写真.jpg");
        _library.AddRoot(rootPath);
        _library.ScanRoot(Assert.Single(_library.GetRoots()));
    }

    private static void Write(string root, string relative)
    {
        var path = Path.Combine(root, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, [1, 2, 3]);
    }

    [Fact]
    public void Defaults_AreTheFiveBuiltinMedia_WithoutAnime_AndTheFirstThreeShown()
    {
        Library();
        var media = _library.GetMediaDefinitions();
        Assert.Equal(["画像", "動画", "ドキュメント", "音声", "ゲーム", "ファンサイト"], media.Select(m => m.Name)); // D1・D2・D5（v1.15.0 でファンサイト）。並びは 2026-11-04 ユーザー指定（v0.55.0）
        Assert.Equal([BuiltinMedia.Image, BuiltinMedia.Video, BuiltinMedia.Document, BuiltinMedia.Audio, BuiltinMedia.Game, BuiltinMedia.Fan], media.Select(m => m.BuiltinKey));
        Assert.Equal([MediaKind.Image, MediaKind.Video, MediaKind.Manga, MediaKind.Audio, MediaKind.Game, MediaKind.Image], media.Select(m => m.OpenAs));
        var rootId = _library.GetRoots().Single().Root.Id;
        Assert.All(media.Where(m => m.BuiltinKey != BuiltinMedia.Fan), m => Assert.Equal([new MediaFolder(rootId, "")], m.Folders)); // 足したルートは基本メディアの対象にも入る（§6.4）
        Assert.Empty(media.Single(m => m.BuiltinKey == BuiltinMedia.Fan).Folders); // v1.15.0: ファンサイトは自分で選ぶ

        var shell = Shell();
        shell.Reload();
        Assert.Equal(["動画", "ドキュメント", "音声", "ファンサイト"], Shown(shell)); // v0.48.0 の既定と同じ（v1.15.0 でファンサイト）。アニメは無い
        Assert.DoesNotContain(shell.NavItems, n => n.Label == "アニメ");
        Assert.All(shell.NavItems.Where(n => n.IsMedia), n => Assert.NotEqual("", n.Glyph)); // 左の一覧にアイコンを出す
        shell.SelectedNav = shell.NavItems.Single(n => n.Label == "ドキュメント");
        Assert.Equal(["架空のまんが 第1巻"], shell.Works.Select(w => w.Title));
    }

    [Fact]
    public void Photos_AreImages()
    {
        // D3: 画像と写真を区別しない。画像だけのファイルは「画像」（D19）
        Library();
        var picture = _library.ListWorks().Single(w => w.SourcePath.EndsWith(".jpg", StringComparison.Ordinal));
        Assert.Equal(MediaKind.Image, picture.Kind);
        Assert.Equal(MediaKind.Image, EnumText.Parse<MediaKind>("photo")); // v0.54.0 より前の値も読める
        var shell = Shell();
        shell.Reload();
        shell.SetMediaShown(BuiltinMedia.Image, true);
        shell.SelectedNav = shell.NavItems.Single(n => n.Label == "画像");
        Assert.Equal(["架空の写真"], shell.Works.Select(w => w.Title));
        Assert.Equal("画像", shell.Works.Single().KindLabel);
    }

    [Fact]
    public void MigratingAnOldLibrary_TurnsPhotosIntoImages_KeepsIds_AndAddsAllRootsToTheBuiltinMedia()
    {
        // v21（v0.53.x）の DB を作り、写真の作品を入れてから v22 に移す
        var path = _temp.Combine("old", "library.db");
        var old = new CatalogDatabase(path, Schema.Migrations.Take(21).ToList());
        old.Migrate();
        using (var connection = old.Open())
        using (var command = connection.CreateCommand())
        {
            command.CommandText = """
                INSERT INTO volumes (id, volume_guid, serial, label, last_mount, last_seen_at) VALUES ('v1', 'g1', 1, 'X', 'X:\', '2026-01-01');
                INSERT INTO library_roots (id, volume_id, relative_root, root_key, display_name, created_at) VALUES ('r1', 'v1', 'lib', 'LIB', 'lib', '2026-01-01');
                INSERT INTO library_roots (id, volume_id, relative_root, root_key, display_name, created_at) VALUES ('r2', 'v1', 'lib2', 'LIB2', 'lib2', '2026-01-02');
                INSERT INTO works (id, root_id, source_path, path_key, unit, kind, title, created_at, updated_at, favorite)
                    VALUES ('w1', 'r1', 'a.jpg', 'A.JPG', 'file', 'photo', '架空の写真', '2026-01-01', '2026-01-01', 1);
                """;
            command.ExecuteNonQuery();
        }

        var migrated = new CatalogDatabase(path);
        migrated.Migrate();

        var store = new CatalogStore(migrated);
        var work = store.ListWorks().Single();
        Assert.Equal(("w1", MediaKind.Image, true), (work.Id, work.Kind, work.IsFavorite));
        var media = store.GetMediaDefinitions();
        Assert.Equal(6, media.Count);
        Assert.All(media.Where(m => m.BuiltinKey != BuiltinMedia.Fan), m => Assert.Equal(["r1", "r2"], m.Folders.Select(f => f.RootId)));
        Assert.True(File.Exists(Directory.GetFiles(Path.GetDirectoryName(path)!, "library.db.v21.*.bak").Single())); // 移す前に複製を残す（§5.15）
    }

    [Fact]
    public void OldSidebarSettings_AreCarriedOver_Once()
    {
        // v0.48.0 の「標準の項目」（LibraryItems）は、左の一覧に出すかへ読み替え、設定からは消す
        Library();
        new ViewSettingsStore(SettingsPath).Save(new ViewSettings(LibraryItems: ["動画", "アニメ", "画像"]));

        var shell = Shell();

        Assert.Equal(["画像", "動画", "ファンサイト"], Shown(shell));
        Assert.Null(new ViewSettingsStore(SettingsPath).Load().LibraryItems);
        Assert.Equal([false, false, true, true, true, false], _library.GetMediaDefinitions().Select(m => m.Hidden));
        Assert.Equal(["画像", "動画", "ファンサイト"], Shown(Shell())); // 次の起動でも同じ
    }

    [Fact]
    public void Media_CanBeShownAndHidden_AndHidingTheOpenOneGoesBackToAll()
    {
        Library();
        var shell = Shell();
        shell.Reload();
        shell.MediaRows.Single(r => r.Name == "画像").IsShown = true;
        Assert.Equal(["画像", "動画", "ドキュメント", "音声", "ファンサイト"], Shown(shell));

        shell.SelectedNav = shell.NavItems.Single(n => n.Label == "動画");
        shell.MediaRows.Single(r => r.Name == "動画").IsShown = false;

        Assert.Equal("メディア別", shell.SelectedNav.Label);
        Assert.Equal(["画像", "ドキュメント", "音声", "ファンサイト"], Shown(shell));
        Assert.Equal(["画像", "ドキュメント", "音声", "ファンサイト"], Shown(Shell()));
    }

    /// <summary>2026-11-12 ユーザー「一覧での分け方が無い」: メディアの設定で選んだ分け方を、そのメディアの表示に覚え、開いていればすぐ並べ直す。</summary>
    [Fact]
    public void ListGrouping_ChosenInTheMediaSettings_IsUsedForThatMedia() => OnUi(async () =>
    {
        Library();
        var dialogs = new MediaDialogs { Change = r => r with { ListGroupBy = App.Services.GroupBy.Age, ListDisplay = App.Services.GroupDisplay.Sections } };
        var shell = Shell(dialogs);
        shell.Reload();
        shell.SelectedNav = shell.NavItems.Single(n => n.Label == "音声");
        var before = shell.GroupBy;

        await MediaEditing.EditAsync(shell, dialogs, shell.MediaRows.Single(r => r.Name == "音声"));

        Assert.Equal(before, dialogs.LastInitial!.ListGroupBy); // 画面には今の分け方を出す
        Assert.Equal(App.Services.GroupBy.Age, shell.GroupBy);
        Assert.Equal("年齢区分ごと（見出し）", shell.MediaRows.Single(r => r.Name == "音声").ListText);
        shell.SelectedNav = shell.NavItems.Single(n => n.Label == "動画");
        Assert.NotEqual(App.Services.GroupBy.Age, shell.GroupBy); // ほかのメディアは変わらない
        var again = Shell();
        again.Reload();
        again.SelectedNav = again.NavItems.Single(n => n.Label == "音声");
        Assert.Equal(App.Services.GroupBy.Age, again.GroupBy);
    });

    [Fact]
    public void Renaming_KeepsTheWorksTheSettingAndTheOrder() => OnUi(async () =>
    {
        // D8: 基本メディアも名前を変えられる（例: ドキュメント → 漫画）
        Library();
        var dialogs = new MediaDialogs { Next = new MediaEditRequest("漫画", "note") };
        var shell = Shell(dialogs);
        shell.Reload();
        shell.SelectedNav = shell.NavItems.Single(n => n.Label == "ドキュメント");

        await MediaEditing.EditAsync(shell, dialogs, shell.MediaRows.Single(r => r.Name == "ドキュメント"));

        Assert.Equal(("ドキュメント", "book"), (dialogs.LastDefaults!.Name, dialogs.LastDefaults.Icon)); // 「既定に戻す」の値
        Assert.Equal(["動画", "漫画", "音声", "ファンサイト"], Shown(shell));
        Assert.Equal("漫画", shell.SelectedNav.Label); // 開いていた画面はそのまま
        Assert.Equal(["架空のまんが 第1巻"], shell.Works.Select(w => w.Title));
        Assert.Equal(MediaIcons.GlyphOf("note"), shell.NavItems.Single(n => n.Label == "漫画").Glyph);
        Assert.Equal("「ドキュメント」を「漫画」に変えました", shell.StatusText);
        var again = Shell();
        again.Reload();
        Assert.Equal(["動画", "漫画", "音声", "ファンサイト"], Shown(again));
        Assert.Equal(BuiltinMedia.Document, _library.GetMediaDefinitions().Single(m => m.Name == "漫画").BuiltinKey);
    });

    [Fact]
    public void Names_MustBeUniqueAndNotEmpty()
    {
        Library();
        var shell = Shell();
        Assert.Equal("名前を入力してください", shell.ValidateMediaName("  ", BuiltinMedia.Document));
        Assert.Equal("「動画」は左の一覧にもうあります。別の名前にしてください", shell.ValidateMediaName("動画", BuiltinMedia.Document));
        Assert.NotNull(shell.ValidateMediaName("メディア別", BuiltinMedia.Document)); // 左の一覧のほかの項目とも重ならない
        Assert.NotNull(shell.ValidateMediaName("設定", BuiltinMedia.Document));
        Assert.Null(shell.ValidateMediaName("ドキュメント", BuiltinMedia.Document)); // 自分の名前のままはよい
        Assert.Null(shell.ValidateMediaName("漫画", BuiltinMedia.Document));

        shell.RenameMedia(BuiltinMedia.Document, "動画", "book"); // 通らない名前は変えない
        Assert.Equal("ドキュメント", _library.GetMediaDefinitions().Single(m => m.Id == BuiltinMedia.Document).Name);
    }

    [Fact]
    public void Order_CanBeChangedByDragging_AndIsKept()
    {
        // v0.65.0: ↑↓ をやめ、行をドラッグして落とした隙間へ動かす（0 = 先頭の前、行数 = 最後の後ろ）
        Library();
        var shell = Shell();
        shell.Reload();
        string Id(string name) => shell.MediaRows.Single(r => r.Name == name).Media.Id;

        shell.MoveMediaTo(Id("音声"), ShellViewModel.DropIndex(3, 1)); // 音声を 画像 と 動画 の間へ
        Assert.Equal(["画像", "音声", "動画", "ドキュメント", "ゲーム", "ファンサイト"], shell.MediaRows.Select(r => r.Name));
        Assert.Equal("「音声」を 2 番目にしました", shell.StatusText);

        shell.MoveMediaTo(Id("画像"), ShellViewModel.DropIndex(0, 6)); // 画像を最後の後ろへ
        Assert.Equal(["音声", "動画", "ドキュメント", "ゲーム", "ファンサイト", "画像"], shell.MediaRows.Select(r => r.Name));
        shell.MoveMediaTo(Id("動画"), ShellViewModel.DropIndex(1, 2)); // 自分のすぐ後ろの隙間は動かない
        shell.MoveMediaTo(Id("動画"), 99); // 範囲の外は端へ
        Assert.Equal(["音声", "ドキュメント", "ゲーム", "ファンサイト", "画像", "動画"], shell.MediaRows.Select(r => r.Name));

        Assert.Equal(["音声", "ドキュメント", "ファンサイト", "動画"], Shown(shell));
        Assert.Equal(["音声", "ドキュメント", "ファンサイト", "動画"], Shown(Shell()));
    }

    [Theory]
    [InlineData(3, 0, 0)]
    [InlineData(3, 3, 3)]
    [InlineData(3, 4, 3)]
    [InlineData(0, 5, 4)]
    [InlineData(2, 1, 1)]
    public void DropIndex_SkipsTheGapRightAfterTheRow(int from, int gap, int expected) =>
        Assert.Equal(expected, ShellViewModel.DropIndex(from, gap));

    [Fact]
    public void OnlyBuiltinMedia_CanBeHidden_AndOnlyOwnMedia_CanBeDeleted() => OnUi(async () =>
    {
        // v0.65.0（2026-11-04 ユーザー決定）: 基本のメディアは消さずに隠す。自分のメディアは隠さずに消す
        Library();
        var dialogs = new MediaDialogs { Next = new MediaEditRequest("架空の分類", "palette") };
        var shell = Shell(dialogs);
        shell.Reload();
        await shell.AddMediaCommand.ExecuteAsync(null);

        var builtin = shell.MediaRows.Single(r => r.Name == "動画");
        var own = shell.MediaRows.Single(r => r.Name == "架空の分類");
        Assert.True(builtin.CanHide);
        Assert.False(builtin.CanDelete);
        Assert.False(builtin.ShowsDelete);
        Assert.False(own.CanHide);
        Assert.True(own.CanDelete);
        Assert.True(own.ShowsDelete);

        // v0.65.1: 目のボタンで隠す・出す
        builtin.ToggleShownCommand.Execute(null);
        Assert.False(shell.MediaRows.Single(r => r.Name == "動画").IsShown);
        Assert.DoesNotContain("動画", Shown(shell));
        Assert.StartsWith("メディア別から隠しています", shell.MediaRows.Single(r => r.Name == "動画").ShownToolTip);
        shell.MediaRows.Single(r => r.Name == "動画").ToggleShownCommand.Execute(null);
        Assert.Contains("動画", Shown(shell));

        // 前の版で隠した自分のメディアは、戻せるように目のボタンを出す（ごみ箱はその間は出さない。ボタンは 2 つのまま）
        own.IsShown = false;
        var hiddenOwn = shell.MediaRows.Single(r => r.Name == "架空の分類");
        Assert.True(hiddenOwn.CanHide);
        Assert.False(hiddenOwn.ShowsDelete);
    });

    [Fact]
    public void Icons_AreTheSixteenMediaIcons()
    {
        // D20: メディアらしい 16 個（絵文字は v0.55.0）
        Assert.Equal(16, MediaIcons.All.Count);
        Assert.Equal(16, MediaIcons.All.Select(i => i.Glyph).Distinct().Count());
        Assert.All(MediaIcons.All, i => Assert.InRange(i.Glyph[0], '\uE000', '\uF8FF')); // Segoe Fluent Icons の私用領域の字
        Assert.All(BuiltinMedia.Defaults, d => Assert.True(MediaIcons.IsKnown(d.Icon)));
    }

    private static void OnUi(Func<Task> body) => UiThread.Run(body);

    private sealed class NullOpener : IFileOpener
    {
        public OpenResult Open(string fullPath) => OpenResult.Opened;

        public OpenResult Reveal(string fullPath) => OpenResult.Opened;
    }

    private sealed class MediaDialogs : IDialogService
    {
        public MediaEditRequest? Next { get; set; }

        /// <summary>Next がないとき、画面の初めの値をこう変えて返す。</summary>
        public Func<MediaEditRequest, MediaEditRequest>? Change { get; set; }

        public MediaEditRequest? LastDefaults { get; private set; }

        public MediaEditRequest? LastInitial { get; private set; }

        public string? PickFolder(string title) => null;

        public string? PromptRename(string heading, string currentName, string? extension, Func<string, RenamePreview> preview) => null;

        public bool Confirm(string heading, string message, IReadOnlyList<string> details, string confirmText) => false;

        public MediaEditRequest? EditMedia(string heading, MediaEditRequest initial, MediaEditRequest? defaults, Func<MediaEditRequest, string?> validate,
            MediaEditOptions? options = null)
        {
            LastDefaults = defaults;
            LastInitial = initial;
            var result = Next ?? (Change is { } change ? change(initial) : null);
            Assert.Null(result is null ? null : validate(result)); // 画面の検査を通る入力だけを渡す
            return result;
        }
    }
}
