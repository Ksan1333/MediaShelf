using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using MediaShelf.App;
using MediaShelf.App.Services;
using MediaShelf.App.ViewModels;
using MediaShelf.App.Views;
using MediaShelf.Core.Catalog;
using MediaShelf.Core.Model;
using MediaShelf.Data;
using MediaShelf.Core.Platform;
using MediaShelf.Organizing;
using MediaShelf.Platform;
using MediaShelf.Scanning;
using SkiaSharp;

namespace MediaShelf.Tests;

/// <summary>編集したものの保存と、編集の画面の開き閉じ（docs/design/features/edit.md）。</summary>
[Collection(ViewCollection.Name)]
public sealed class EditLibraryTests : IDisposable
{
    private readonly TempDirectory _temp = new();
    private readonly FakeVolumeCatalog _volumes = new();
    private readonly CatalogStore _store;
    private readonly FakeRecycleBin _bin = new();
    private readonly LibraryService _library;
    private readonly string _drive;

    public EditLibraryTests()
    {
        _drive = Directory.CreateDirectory(_temp.Combine("E")).FullName;
        _volumes.Set("vol-e", _drive);
        var database = new CatalogDatabase(_temp.Combine("data", "library.db"));
        database.Migrate();
        _store = new CatalogStore(database);
        _library = new LibraryService(_store, _volumes, new DirectoryWalker(new ZipInspector()), _bin, new OperationJournal(_temp.Combine("data", "journal", "operations.jsonl")));
    }

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        _temp.Dispose();
    }

    private static readonly DateTime Taken = new(2020, 5, 4, 3, 2, 0, DateTimeKind.Utc);

    private string Picture(string relative, string? under = null)
    {
        var path = Path.Combine(under ?? _drive, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using var bitmap = new SKBitmap(60, 40);
        bitmap.Erase(new SKColor(20, 120, 200));
        using var data = bitmap.Encode(SKEncodedImageFormat.Png, 100);
        File.WriteAllBytes(path, data.ToArray());
        File.SetLastWriteTimeUtc(path, Taken);
        return path;
    }

    private RootStatus Register()
    {
        Assert.Null(_library.AddRoot(_drive).Error);
        _library.ScanRoot(_library.GetRoots().Single());
        return _library.GetRoots().Single();
    }

    private WorkSummary Work(string title) => _store.ListWorks(null).Single(w => w.Title == title);

    private EditSaved Save(string path, PictureEdit edit, WorkSummary? work)
    {
        using var source = PictureEditor.Load(path).Source!;
        return _library.SavePictureEdit(path, source, edit, work);
    }

    private static readonly PictureEdit Half = new() { Crop = new(0, 0, 0.5, 1) };

    [Theory]
    [InlineData("架空の海.png")] // 登録したフォルダーのすぐ下
    [InlineData(@"旅行\架空の海.png")]
    public void Saved_NextToTheOriginal_WithItsTags(string relative)
    {
        var path = Picture(relative);
        var bytes = File.ReadAllBytes(path);
        Register();
        var unread = Picture(@"あとから\読んでいない.png");
        var before = Work("架空の海");
        Assert.Null(_library.SetTagsForWorks([before], ["旅行"], []));
        _library.SetWorkAgeRating(before, AgeRating.R18);
        _store.SetFactsManually(before.Id, NameFields.Author, ["架空の作者"]);
        before = Work("架空の海");

        var saved = Save(path, Half, before);
        Assert.Null(saved.Problem);
        Assert.Equal(Path.Combine(Path.GetDirectoryName(path)!, "架空の海_編集.png"), saved.Path);
        Assert.Equal(bytes, File.ReadAllBytes(path));
        Assert.Equal((Taken, Taken), (File.GetLastWriteTimeUtc(path), File.GetLastWriteTimeUtc(saved.Path!)));
        Assert.NotNull(saved.Work);
        Assert.NotEqual(before.Id, saved.Work.Id);
        Assert.Equal((WorkUnit.File, MediaKind.Image, AgeRating.R18), (saved.Work.Unit, saved.Work.Kind, saved.Work.AgeRating));
        Assert.Contains("旅行", saved.Work.Tags);
        Assert.Equal("架空の作者", saved.Work.FirstFact(NameFields.Author));
        Assert.Equal(before.Id, Work("架空の海").Id);
        Assert.Equal(2, _store.ListWorks(null).Count); // ほかのフォルダーは読まない
        Assert.True(File.Exists(unread));

        // もう 1 回: 上書きしない。編集したものを編集しても「_編集」は重ねない
        Assert.Equal("架空の海_編集 (2).png", Path.GetFileName(Save(path, Half, before).Path));
        Assert.Equal("架空の海_編集 (3).png", Path.GetFileName(Save(saved.Path!, Half, saved.Work).Path));
        Assert.DoesNotContain(Directory.EnumerateFiles(Path.GetDirectoryName(path)!), f => f.EndsWith(MoveExecutor.PartialSuffix, StringComparison.Ordinal));

        // 走査しても、同じ作品のまま
        _library.ScanRoot(_library.GetRoots().Single());
        Assert.Equal(saved.Work.Id, _store.ListWorks(null).Single(w => w.SourcePath.EndsWith("架空の海_編集.png", StringComparison.Ordinal)).Id);
    }

    [Fact]
    public void KeptFolder_IsNotTouched()
    {
        var path = Picture(@"保管\架空の山.png");
        var root = Register();
        _store.SetFolderSetting(new FolderSetting(root.Root.Id, "保管", FolderHandling.Keep, null));
        var saved = Save(path, Half, Work("架空の山"));
        Assert.Contains("保管フォルダー", saved.Problem);
        Assert.Equal([path], Directory.EnumerateFiles(Path.GetDirectoryName(path)!));
    }

    [Fact]
    public void Failure_LeavesNothing()
    {
        var path = Picture(@"旅行\架空の川.png");
        using var source = PictureEditor.Load(path).Source!;
        Directory.Delete(Path.GetDirectoryName(path)!, recursive: true); // 編集している間に、フォルダーがなくなった
        Assert.NotNull(_library.SavePictureEdit(path, source, Half, null).Problem);
        Assert.Empty(Directory.EnumerateFileSystemEntries(_drive));
    }

    /// <summary>鍵のかかったコレクションの画像を直したら、できたものも同じ鍵の中。</summary>
    [Fact]
    public void LockedPicture_StaysLocked()
    {
        var path = Picture(@"旅行\架空の手紙.png");
        Register();
        var work = Work("架空の手紙");
        var id = _library.CreateCollection("架空の鍵");
        _library.AddToCollection(id, [work.Id]);
        _library.LockCollection(id, "2580");
        Assert.True(_library.OpenLock(id, "2580"));
        var saved = Save(path, Half, work);
        Assert.Null(saved.Note);
        var locked = _library.LockedWorks(evenOpened: true);
        Assert.True(locked(saved.Work!));

        var outside = Picture("架空の日記.png", _temp.Combine("外"));
        _volumes.Set("vol-out", _temp.Combine("外"));
        _library.AddFilesToCollection(id, [outside]);
        Assert.Contains(outside, _library.LockedPaths(evenOpened: true));
        Assert.Contains(Save(outside, Half, null).Path!, _library.LockedPaths(evenOpened: true));
    }

    // ---- 画面 ----

    private sealed class Dialogs : IDialogService
    {
        public bool Answer { get; set; }

        public int Asked { get; private set; }

        public string? PickFolder(string title) => null;

        public string? PromptRename(string heading, string currentName, string? extension, Func<string, RenamePreview> preview) => null;

        public bool Confirm(string heading, string message, IReadOnlyList<string> details, string confirmText)
        {
            Asked++;
            return Answer;
        }

        public string? PromptText(string heading, string message, string initial, string confirmText, IReadOnlyList<string> suggestions, Func<string, string?> validate) => null;
    }

    private (ShellViewModel Shell, Dialogs Dialogs) Shell()
    {
        var dialogs = new Dialogs();
        var shell = TestShell.Flat(new ShellViewModel(_library, new NullOpener(), dialogs, settings: new ViewSettingsStore(_temp.Combine("data", "settings.json"))));
        shell.Reload();
        shell.SelectedNav = shell.NavItems.First(n => n.Label == "画像");
        return (shell, dialogs);
    }

    private sealed class NullOpener : IFileOpener
    {
        public OpenResult Open(string fullPath) => OpenResult.Opened;

        public OpenResult Reveal(string fullPath) => OpenResult.Opened;
    }

    [Fact]
    public void EditSaveAndUndo() => UiThread.Run(async () =>
    {
        var path = Picture(@"旅行\架空の海.png");
        Register();
        var (shell, dialogs) = Shell();
        var row = shell.Works.Single(w => w.Title == "架空の海");
        Assert.True(row.CanEditContent);
        await shell.EditContentCommand.ExecuteAsync(row);
        var editor = shell.Editor!;
        Assert.True(shell.IsEditorShown);
        Assert.False(editor.CanSave); // まだ何も直していない
        Assert.Contains("架空の海_編集.png", editor.SaveText);

        editor.SetRatioCommand.Execute("1:1");
        Assert.Equal("40 × 40", editor.ResultText);
        editor.TurnCommand.Execute("right");
        editor.Brightness = 10;
        editor.Brightness = 20; // 1 回のドラッグ
        editor.EndStep();
        editor.Brightness = 30;
        await editor.WhenDrawn();
        editor.UndoCommand.Execute(null);
        Assert.Equal(20, editor.Brightness);
        editor.UndoCommand.Execute(null);
        Assert.Equal((0, 1), (editor.Brightness, editor.Edit.Turns));
        editor.ResetCommand.Execute(null);
        Assert.False(editor.CanSave);
        editor.UndoCommand.Execute(null); // 「最初に戻す」も戻せる
        Assert.Equal("1:1", editor.Ratio);

        await shell.SaveEditorCommand.ExecuteAsync(null);
        Assert.Null(shell.Editor);
        Assert.Contains("架空の海_編集.png", shell.StatusText);
        Assert.Contains(shell.Works, w => w.Title.Contains("編集", StringComparison.Ordinal));
        Assert.Equal(0, dialogs.Asked);

        await shell.UndoCommand.ExecuteAsync(null);
        Assert.Equal([Path.Combine(_drive, @"旅行\架空の海_編集.png")], _bin.Recycled);
        Assert.DoesNotContain(shell.Works, w => w.Title.Contains("編集", StringComparison.Ordinal));
        Assert.True(File.Exists(path));
    });

    [Fact]
    public void Leaving_AsksOnlyWhenChanged_AndTheEditorStaysWithItsTab() => UiThread.Run(async () =>
    {
        Picture(@"旅行\架空の海.png");
        Register();
        var (shell, dialogs) = Shell();
        var row = shell.Works.Single(w => w.Title == "架空の海");
        await shell.EditContentCommand.ExecuteAsync(row);
        shell.CloseEditorCommand.Execute(null);
        Assert.Equal((0, null), (dialogs.Asked, shell.Editor));

        await shell.EditContentCommand.ExecuteAsync(row);
        shell.Editor!.MirrorCommand.Execute(null);
        shell.CloseEditorCommand.Execute(null);
        Assert.Equal(1, dialogs.Asked);
        Assert.NotNull(shell.Editor); // 「やめない」

        var first = shell.ActiveTab;
        shell.NewTabCommand.Execute(null);
        Assert.False(shell.IsEditorShown); // ほかのタブでは出さない
        shell.CloseTabCommand.Execute(first);
        Assert.Equal(2, dialogs.Asked);
        Assert.Contains(first, shell.ScreenTabs);
        shell.ActiveTab = first;
        Assert.True(shell.IsEditorShown);
        dialogs.Answer = true;
        shell.CloseTabCommand.Execute(first);
        Assert.Null(shell.Editor);
        Assert.DoesNotContain(first, shell.ScreenTabs);
    });

    /// <summary>窓が受けたキーは編集だけに効き、後ろの一覧は動かない。枠とスライダーは、動かすと編集に届く。</summary>
    [Fact]
    public void KeysAndHandles_ReachOnlyTheEditor() => UiThread.Run(async () =>
    {
        Picture(@"旅行\架空の海.png");
        Picture(@"旅行\架空の山.png");
        Register();
        var (shell, _) = Shell();
        var view = new ShellView { DataContext = shell };
        void Layout() => UiThread.Layout(view, 1200, 800);
        Layout();
        shell.SelectedItem = shell.Works[0];
        await shell.EditContentCommand.ExecuteAsync(shell.Works[0]);
        Layout();
        Assert.Equal(Visibility.Collapsed, view.Nav.Visibility); // 戻る・検索は押せない
        using var window = new HwndSource(new HwndSourceParameters("MediaShelf.Tests") { Width = 300, Height = 200, WindowStyle = 0 });
        bool Down(Key key)
        {
            var e = new KeyEventArgs(Keyboard.PrimaryDevice, window, 0, key) { RoutedEvent = Keyboard.PreviewKeyDownEvent };
            view.OnPreviewKeyDown(view, e);
            return e.Handled;
        }
        foreach (var key in new[] { Key.Right, Key.Delete, Key.F2, Key.D1 })
            Assert.True(Down(key));
        Assert.Same(shell.Works[0], shell.SelectedItem);
        Assert.Equal(2, shell.Works.Count);
        Assert.False(Down(Key.Tab));

        var frame = Find<CropFrame>(view.EditorHost).Single();
        Assert.False(frame.PictureRect.IsEmpty);
        frame.SetCurrentValue(CropFrame.CropProperty, new CropArea(0.1, 0.1, 0.5, 0.5));
        Assert.Equal(0.1, shell.Editor!.Edit.Crop.X);
        shell.Editor.UndoCommand.Execute(null); // 「1 つ戻す」で枠も戻り、そのあともつながっている
        Assert.Equal(CropArea.All, frame.Crop);
        frame.SetCurrentValue(CropFrame.CropProperty, new CropArea(0.2, 0.1, 0.5, 0.5));
        Assert.Equal(0.2, shell.Editor.Edit.Crop.X);
        Assert.Equal(CropGrip.Left | CropGrip.Top, frame.GripAt(new Point(frame.PictureRect.X + (frame.PictureRect.Width * 0.2), frame.PictureRect.Y + (frame.PictureRect.Height * 0.1))));
        var sliders = Find<Slider>(view.EditorHost).ToList();
        Assert.Equal(4, sliders.Count);
        sliders[0].SetCurrentValue(RangeBase.ValueProperty, 25d);
        Assert.Equal(25, shell.Editor.Brightness);
        await shell.Editor.WhenDrawn();

        shell.Editor.ResetCommand.Execute(null);
        Assert.True(Down(Key.Escape));
        Assert.Null(shell.Editor);
        Assert.Equal(Visibility.Visible, view.Nav.Visibility);
    });

    private static IEnumerable<T> Find<T>(DependencyObject node) where T : DependencyObject
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(node); i++)
        {
            var child = VisualTreeHelper.GetChild(node, i);
            if (child is T found)
                yield return found;
            foreach (var one in Find<T>(child))
                yield return one;
        }
    }
}
