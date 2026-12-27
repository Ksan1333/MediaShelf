using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using MediaShelf.App;
using MediaShelf.App.Services;
using MediaShelf.App.ViewModels;
using MediaShelf.App.Views;
using MediaShelf.Core.Catalog;
using MediaShelf.Core.Jobs;
using MediaShelf.Core.Model;
using MediaShelf.Core.Platform;
using MediaShelf.Data;
using MediaShelf.Organizing;
using MediaShelf.Platform;
using MediaShelf.Scanning;

namespace MediaShelf.Tests;

/// <summary>GIF の編集（docs/design/features/edit.md）。書き出しは、この PC に ffmpeg があるときだけ本物で確かめる。</summary>
[Collection(ViewCollection.Name)]
public sealed class GifEditTests : IDisposable
{
    private static readonly string Ffmpeg = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), @".ksanhub\MediaShelf\collect\tools\ffmpeg.exe");

    private readonly TempDirectory _temp = new();
    private readonly FakeVolumeCatalog _volumes = new();
    private readonly CatalogStore _store;
    private readonly FakeRecycleBin _bin = new();
    private readonly LibraryService _library;
    private readonly string _drive;

    public GifEditTests()
    {
        _drive = Directory.CreateDirectory(_temp.Combine("E")).FullName;
        _volumes.Set("vol-e", _drive);
        var database = new CatalogDatabase(_temp.Combine("data", "library.db"));
        database.Migrate();
        _store = new CatalogStore(database);
        _library = new LibraryService(_store, _volumes, new DirectoryWalker(new ZipInspector()), _bin, new OperationJournal(_temp.Combine("data", "journal", "operations.jsonl")))
        {
            EditFfmpeg = () => File.Exists(Ffmpeg) ? Ffmpeg : null,
        };
    }

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        _temp.Dispose();
    }

    // ---- 見本の GIF ----

    private static Color ColorOf(int frame) => Color.FromRgb((byte)(20 + (frame * 30)), (byte)(200 - (frame * 25)), (byte)(frame * 17));

    /// <summary>コマごとに色の違う GIF。左上の 4 分の 1 だけ白（向きが分かる）。</summary>
    /// <param name="delays">コマの長さ（1/100 秒）。</param>
    /// <param name="hole">右下の 4 分の 1 を透明にする。</param>
    private static byte[] Gif(int[] delays, int width = 40, int height = 20, bool hole = false, int? loop = null)
    {
        var frames = delays.Select((_, i) => (new[] { ColorOf(i), Colors.White, Colors.Black },
            Enumerable.Range(0, width * height).Select(at => (byte)(at % width < width / 2 && at / width < height / 2 ? 1 : hole && at % width >= width / 2 && at / width >= height / 2 ? 2 : 0)).ToArray()));
        return Write([.. frames], delays, width, height, hole ? 2 : null, loop);
    }

    /// <summary>GIF を組み立てる（WPF の書き出しでは、コマの長さを付けられない）。圧縮はせず、コマごとに色の表を持つ。</summary>
    private static byte[] Write((Color[] Palette, byte[] Pixels)[] frames, int[] delays, int width, int height, int? hole = null, int? loop = null)
    {
        static byte[] Two(int value) => [(byte)value, (byte)(value >> 8)];
        List<byte> all = [.. "GIF89a"u8, .. Two(width), .. Two(height), 0, 0, 0];
        if (loop is { } times)
            all.AddRange([0x21, 0xFF, 11, .. "NETSCAPE2.0"u8, 3, 1, .. Two(times), 0]);
        foreach (var ((palette, pixels), delay) in frames.Zip(delays))
        {
            var bits = Enumerable.Range(2, 7).First(b => 1 << b >= palette.Length);
            all.AddRange([0x21, 0xF9, 4, (byte)((2 << 2) | (hole is null ? 0 : 1)), .. Two(delay), (byte)(hole ?? 0), 0]);
            all.AddRange([0x2C, 0, 0, 0, 0, .. Two(width), .. Two(height), (byte)(0x80 | (bits - 1))]);
            for (var i = 0; i < 1 << bits; i++)
                all.AddRange(i < palette.Length ? [palette[i].R, palette[i].G, palette[i].B] : [0, 0, 0]);
            all.Add((byte)bits);
            List<byte> data = [];
            var (held, count) = (0, 0);
            void Code(int code)
            {
                held |= code << count;
                for (count += bits + 1; count >= 8; count -= 8, held >>= 8)
                    data.Add((byte)held);
            }
            foreach (var pair in pixels.Chunk(2)) // 2 点ごとに辞書を空にすると、符号の長さが変わらない
            {
                Code(1 << bits);
                foreach (var pixel in pair)
                    Code(pixel);
            }
            Code((1 << bits) + 1);
            if (count > 0)
                data.Add((byte)held);
            foreach (var block in data.Chunk(255))
                all.AddRange([(byte)block.Length, .. block]);
            all.Add(0);
        }
        return [.. all, 0x3B];
    }

    private string File1(byte[] bytes, string relative = @"動く絵\架空の波.gif")
    {
        var path = Path.Combine(_drive, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, bytes);
        return path;
    }

    private static int[] Lengths(AnimatedImage gif) => [.. gif.Delays.Select(d => (int)(d.TotalMilliseconds / 10))];

    /// <summary>コマごとの、その点の色（0xAARRGGBB）。</summary>
    private static uint[] ColorsAt(AnimatedImage gif, int x, int y)
    {
        using var cursor = gif.CreateCursor();
        var colors = new uint[gif.FrameCount];
        for (var i = 0; i < colors.Length; i++)
        {
            colors[i] = cursor.Canvas[(y * gif.Width) + x];
            cursor.Advance();
        }
        return colors;
    }

    /// <summary>色の表を作り直すと、1 だけずれることがある。</summary>
    private static bool IsNear(uint color, Color wanted) => color >> 24 == 255
        && Math.Abs((int)(color >> 16 & 255) - wanted.R) <= 1 && Math.Abs((int)(color >> 8 & 255) - wanted.G) <= 1 && Math.Abs((int)(color & 255) - wanted.B) <= 1;

    private GifAnimation Make(byte[] gif, PictureEdit edit)
    {
        var folder = Directory.CreateDirectory(_temp.Combine(Guid.NewGuid().ToString("N"))).FullName;
        var (path, problem) = MotionEditor.Make(Ffmpeg, gif, edit, video: false, folder, null, default);
        Assert.Null(problem);
        return GifAnimation.Decode(File.ReadAllBytes(path!), int.MaxValue)!;
    }

    // ---- 出すコマ ----

    private static IReadOnlyList<(int, int)> Plan(MotionEdit edit, params int[] delays) => edit.Plan([.. delays.Select(d => TimeSpan.FromMilliseconds(d * 10))]);

    [Fact]
    public void Plan_CutsReversesAndBounces()
    {
        int[] delays = [3, 4, 5, 6, 7];
        Assert.Equal([(0, 3), (1, 4), (2, 5), (3, 6), (4, 7)], Plan(MotionEdit.None, delays));
        Assert.Equal([(1, 4), (2, 5), (3, 6)], Plan(new() { Skip = 1, Cut = 1 }, delays));
        Assert.Equal([(3, 6), (2, 5), (1, 4)], Plan(new() { Skip = 1, Cut = 1, Order = MotionOrder.Backward }, delays));
        Assert.Equal([(0, 3), (1, 4), (2, 5), (3, 6), (4, 7), (3, 6), (2, 5), (1, 4)], Plan(new() { Order = MotionOrder.Bounce }, delays)); // 両はしは 1 回
        Assert.Equal([(0, 3), (1, 4)], Plan(new() { Cut = 3, Order = MotionOrder.Bounce }, delays));
    }

    [Fact]
    public void Plan_Speed_KeepsTheTotal_AndDropsFramesThatWouldBeTooShort()
    {
        Assert.Equal([(0, 6), (1, 8)], Plan(new() { Speed = 0.5 }, 3, 4));
        var odd = Plan(new() { Speed = 1.5 }, [.. Enumerable.Repeat(5, 30)]);
        Assert.Equal((30, 100), (odd.Count, odd.Sum(p => p.Item2))); // 端数はならす
        var fast = Plan(new() { Speed = 2 }, [.. Enumerable.Repeat(2, 50)]); // 0.01 秒のコマは、0.1 秒として出るアプリがある
        Assert.All(fast, p => Assert.True(p.Item2 >= 2));
        Assert.Equal((25, 50), (fast.Count, fast.Sum(p => p.Item2)));
        Assert.Single(Plan(new() { Speed = 2, Cut = 0 }, 2, 1));
    }

    // ---- 書き出し ----

    [Fact]
    public void Gif_KeepsColorsLengthsHolesAndLoops()
    {
        if (!File.Exists(Ffmpeg))
            return;
        int[] delays = [3, 3, 10, 7, 2, 50];
        var gif = Gif(delays, hole: true, loop: 3);
        Assert.Equal(delays, Lengths(GifAnimation.Decode(gif, int.MaxValue)!));

        // 前後を切り、右へ回し、左の半分だけにする: 白（左上）は右上へ、透明（右下）は左下へ
        var edit = PictureEdit.None.Turn(1) with { Crop = new(0, 0, 1, 0.5), Motion = new() { Skip = 1, Cut = 1, Order = MotionOrder.Backward } };
        var made = Make(gif, edit);
        Assert.Equal((20, 20), (made.Width, made.Height));
        Assert.Equal([2, 7, 10, 3], Lengths(made));
        Assert.All(ColorsAt(made, 15, 15), c => Assert.True(IsNear(c, Colors.White) || c >> 24 == 255));
        Assert.All(ColorsAt(made, 5, 5).Zip([4, 3, 2, 1]), p => Assert.True(IsNear(p.First, ColorOf(p.Second)), $"{p.First:X8} {ColorOf(p.Second)}"));

        var whole = Make(gif, PictureEdit.None with { Motion = new() { Cut = 1 } });
        Assert.All(ColorsAt(whole, 30, 15), c => Assert.Equal(0u, c));
        Assert.All(ColorsAt(whole, 5, 5), c => Assert.True(IsNear(c, Colors.White)));

        var folder = Directory.CreateDirectory(_temp.Combine("繰り返し")).FullName;
        Assert.Equal(3, MotionEditor.LoopOf(File.ReadAllBytes(MotionEditor.Make(Ffmpeg, gif, edit, false, folder, null, default).Path!)));
        Assert.Equal((-1, 0), (MotionEditor.LoopOf(Gif([5, 5])), MotionEditor.LoopOf(Gif([5, 5], loop: 0))));
    }

    /// <summary>コマごとに色の表が違い、合わせると 255 色を超える GIF でも、切るだけなら色を変えない。</summary>
    [Fact]
    public void Gif_WithManyPalettes_KeepsItsColors()
    {
        if (!File.Exists(Ffmpeg))
            return;
        const int Side = 16;
        Color Of(int frame, int at) => Color.FromRgb((byte)(frame * 60), (byte)at, (byte)(255 - at));
        var pixels = Enumerable.Range(0, Side * Side).Select(n => (byte)(n % 200)).ToArray();
        var gif = Write([.. Enumerable.Range(0, 4).Select(i => (Enumerable.Range(0, 200).Select(n => Of(i, n)).ToArray(), pixels))], [5, 5, 5, 5], Side, Side);
        var made = Make(gif, PictureEdit.None with { Flip = true });
        for (var at = 0; at < Side; at++)
            Assert.All(ColorsAt(made, Side - 1 - at, 3).Index(), c => Assert.True(IsNear(c.Item, Of(c.Index, (3 * Side) + at)), $"{c.Index} {at} {c.Item:X8}"));

        var small = Make(gif, PictureEdit.None with { LongSide = 9 }); // 縮めると中間の色ができる
        Assert.Equal((9, 9, 4), (small.Width, small.Height, small.FrameCount));
    }

    [Fact]
    public void Video_HasTheSameLength_AndEvenSides()
    {
        if (!File.Exists(Ffmpeg))
            return;
        var folder = Directory.CreateDirectory(_temp.Combine("動画")).FullName;
        List<double> steps = [];
        var (path, problem) = MotionEditor.Make(Ffmpeg, Gif([3, 3, 10, 7, 2, 50], 41, 31, hole: true), PictureEdit.None, video: true, folder, steps.Add, default);
        Assert.Null(problem);
        var made = new FfmpegVideoReader(Ffmpeg).Probe(path!, default)!;
        Assert.Equal((40, 30, "h264"), (made.Width, made.Height, made.Codec));
        Assert.Equal(0.75, made.Seconds, 0.02);
        Assert.Equal(steps.Order(), steps);

        using var stop = new CancellationTokenSource();
        stop.Cancel();
        Assert.ThrowsAny<OperationCanceledException>(() => MotionEditor.Make(Ffmpeg, Gif([5, 5]), PictureEdit.None, true, folder, null, stop.Token));
    }

    // ---- 編集の画面 ----

    private sealed class Dialogs : IDialogService
    {
        public string? PickFolder(string title) => null;

        public string? PromptRename(string heading, string currentName, string? extension, Func<string, RenamePreview> preview) => null;

        public bool Confirm(string heading, string message, IReadOnlyList<string> details, string confirmText) => true;

        public string? PromptText(string heading, string message, string initial, string confirmText, IReadOnlyList<string> suggestions, Func<string, string?> validate) => null;
    }

    private sealed class NullOpener : IFileOpener
    {
        public OpenResult Open(string fullPath) => OpenResult.Opened;

        public OpenResult Reveal(string fullPath) => OpenResult.Opened;
    }

    private ShellViewModel Shell()
    {
        Assert.Null(_library.AddRoot(_drive).Error);
        _library.ScanRoot(_library.GetRoots().Single());
        var shell = TestShell.Flat(new ShellViewModel(_library, new NullOpener(), new Dialogs(), settings: new ViewSettingsStore(_temp.Combine("data", "settings.json"))));
        shell.Reload();
        shell.SelectedNav = shell.NavItems.First(n => n.Label == "画像");
        return shell;
    }

    private static uint Shown(EditViewModel editor, int x, int y)
    {
        var pixel = new uint[1];
        ((BitmapSource)editor.Picture).CopyPixels(new Int32Rect(x, y, 1, 1), pixel, 4, 0);
        return pixel[0];
    }

    [Fact]
    public void Preview_PlaysWhatWillBeSaved() => UiThread.Run(() =>
    {
        var (source, _) = PictureEditor.Load(File1(Gif([10, 20, 10, 10, 10])));
        using var editor = new EditViewModel(source!, "架空の波.gif");
        Assert.True(editor is { IsMotion: true, IsPlaying: true, CanSave: false, CanMakeVideo: true, FrameCount: 5, First: 0, Last: 4 });
        Assert.Equal("5 コマ・0.6 秒", editor.LengthText);
        void At(double seconds) => editor.Tick(TimeSpan.FromSeconds(seconds));
        At(10);
        At(10.11);
        Assert.Equal(1, editor.At);
        At(10.25); // まだ 0.2 秒たっていない
        Assert.Equal(1, editor.At);
        At(10.31);
        Assert.Equal(2, editor.At);
        Assert.True(IsNear(Shown(editor, 30, 15), ColorOf(2)));

        // 前を切る: 動かす間は止まって切る所を見せ、離すと切った所から流れる
        editor.First = 1;
        editor.First = 3;
        Assert.Equal((3, false), (editor.At, editor.IsPlaying));
        editor.EndStep();
        Assert.Equal((3, true), (editor.At, editor.IsPlaying));
        Assert.Equal("始まり 4 コマ目", editor.FirstText);
        editor.UndoCommand.Execute(null); // 1 回のドラッグは、1 つで戻る
        Assert.Equal((0, 4), (editor.First, editor.Last));
        editor.Last = 0;
        Assert.Equal((0, 1), (editor.First, editor.Last)); // 2 コマは残す
        editor.EndStep();
        editor.First = 9;
        Assert.Equal(0, editor.First);
        editor.Last = 99;
        Assert.False(editor.CanSave);

        editor.SetOrderCommand.Execute("Backward");
        editor.SetSpeedCommand.Execute("2");
        Assert.Equal("5 コマ・0.3 秒", editor.LengthText);
        editor.Seek(3);
        editor.PlayCommand.Execute(null);
        At(20);
        At(20.06);
        Assert.Equal(2, editor.At); // 逆へ進む
        editor.Seek(-5);
        Assert.Equal((0, false), (editor.At, editor.IsPlaying));

        editor.TurnCommand.Execute("right"); // 40×20 → 20×40。左上の白は右上へ
        Assert.Equal((20, 40), (((BitmapSource)editor.Picture).PixelWidth, ((BitmapSource)editor.Picture).PixelHeight));
        Assert.Equal(0xFFFFFFFF, Shown(editor, 15, 5));
        Assert.True(IsNear(Shown(editor, 5, 5), ColorOf(0)));
        Assert.StartsWith("20 × 40", editor.ResultText);
        return Task.CompletedTask;
    });

    [Fact]
    public void StillGif_IsEditedAsAPicture_AndMovingPicturesOfOtherKindsAreRefused()
    {
        var still = PictureEditor.Load(File1(Gif([5]))).Source!;
        Assert.Null(still.Motion);
        Assert.Equal(".png", still.ExtensionFor("架空の波.gif"));
        still.Dispose();
        using var named = PictureEditor.Load(File1(Gif([5, 5]), "名前だけ.png")).Source!; // 中身が GIF
        Assert.Equal((true, ".gif"), (named.Motion is not null, named.ExtensionFor("名前だけ.png")));
        var broken = Gif([5, 5, 5]);
        Assert.NotNull(PictureEditor.Load(File1(broken[..20], "途中.gif")).Problem);
    }

    /// <summary>ライブラリの GIF を直して、GIF と動画にする。裏で作っている間に、編集の画面は閉じている。</summary>
    [Fact]
    public void SaveInTheBackground_KeepsTags_AndUndoRecyclesOnlyTheNewFile() => UiThread.Run(async () =>
    {
        if (!File.Exists(Ffmpeg))
            return;
        var bytes = Gif([10, 10, 10, 10]);
        var path = File1(bytes);
        var shell = Shell();
        var before = _store.ListWorks(null).Single();
        Assert.Null(_library.SetTagsForWorks([before], ["旅行"], []));
        shell.Reload();
        await shell.EditContentCommand.ExecuteAsync(shell.Works.Single());
        var editor = shell.Editor!;
        Assert.Contains("架空の波_編集.gif", editor.SaveText);
        Assert.False(editor.CanSave);

        var video = shell.MakeEditorVideoCommand.ExecuteAsync(null);
        await shell.MakeEditorVideoCommand.ExecuteAsync(null); // 続けて押しても 1 本だけ
        await video;
        Assert.Same(editor, shell.Editor); // 動画を作っても、編集は続けられる
        Assert.False(editor.CanMakeVideo);
        Assert.Contains("架空の波", editor.VideoNote);
        Assert.True(File.Exists(Path.Combine(_drive, @"動く絵\架空の波_編集.mp4")));

        editor.Last = 1;
        editor.EndStep();
        Assert.True(editor.CanMakeVideo); // 直したので、また作れる
        editor.StartedVideo();
        editor.EndedVideo(editor.Edit, made: false); // 作れなかった・止めたなら、同じ編集のまま、もう一度頼める
        Assert.Equal((true, null), (editor.CanMakeVideo, editor.VideoNote));
        var saving = shell.SaveEditorCommand.ExecuteAsync(null);
        Assert.Null(shell.Editor);
        await saving;
        Assert.Contains("架空の波_編集.gif", shell.StatusText);
        Assert.Contains($" → {MoveExecutor.FormatBytes(new FileInfo(Path.Combine(_drive, @"動く絵\架空の波_編集.gif")).Length)}", shell.StatusText);
        var made = Path.Combine(_drive, @"動く絵\架空の波_編集.gif");
        Assert.Equal(2, GifAnimation.Decode(File.ReadAllBytes(made), 100)!.FrameCount);
        Assert.Equal(bytes, File.ReadAllBytes(path));
        Assert.All(_store.ListWorks(null), w => Assert.Contains("旅行", w.Tags));
        Assert.Equal((2, 1), (_store.ListWorks(null).Count(w => w.Kind == MediaKind.Image), _store.ListWorks(null).Count(w => w.Kind == MediaKind.Video)));
        Assert.Equal(3, Directory.GetFiles(Path.GetDirectoryName(path)!).Length); // 作りかけは残らない

        await shell.UndoCommand.ExecuteAsync(null);
        Assert.Equal([made], _bin.Recycled);
        Assert.True(File.Exists(path));
    });

    [Fact]
    public void WithoutFfmpeg_OrWhenItFails_SaysWhy_AndLeavesNothing() => UiThread.Run(async () =>
    {
        var path = File1(Gif([10, 10, 10]));
        var shell = Shell();
        _library.EditFfmpeg = () => null;
        await shell.EditContentCommand.ExecuteAsync(shell.Works.Single());
        Assert.Null(shell.Editor);
        Assert.Contains("ffmpeg", shell.StatusText);

        _library.EditFfmpeg = () => Path.Combine(Environment.SystemDirectory, "where.exe"); // 断る道具
        await shell.EditContentCommand.ExecuteAsync(shell.Works.Single());
        shell.Editor!.SetSpeedCommand.Execute("2");
        await shell.SaveEditorCommand.ExecuteAsync(null);
        Assert.Contains("作れませんでした", shell.StatusText);
        Assert.Equal([path], Directory.GetFiles(Path.GetDirectoryName(path)!));
        Assert.Single(_store.ListWorks(null));
    });

    [Fact]
    public void StripAndKeys_ReachTheEditor() => UiThread.Run(async () =>
    {
        File1(Gif([10, 10, 10, 10, 10, 10, 10, 10]));
        var shell = Shell();
        _library.EditFfmpeg = () => "ffmpeg.exe";
        var view = new ShellView { DataContext = shell };
        void Layout() => UiThread.Layout(view, 1200, 800);
        await shell.EditContentCommand.ExecuteAsync(shell.Works.Single());
        Layout();
        var editor = shell.Editor!;
        var strip = Find<FrameStrip>(view.EditorHost).Single();
        Assert.Equal((8, 0, 7), (strip.Count, strip.First, strip.Last));
        Assert.Equal(8, strip.Tiles!.Count);
        strip.SetCurrentValue(FrameStrip.FirstProperty, 2);
        strip.SetCurrentValue(FrameStrip.LastProperty, 5);
        Assert.Equal((2, 5), (editor.First, editor.Last));
        editor.UndoCommand.Execute(null);
        editor.UndoCommand.Execute(null);
        Assert.Equal((0, 7), (strip.First, strip.Last)); // 「1 つ戻す」のあとも、つながっている
        strip.SetCurrentValue(FrameStrip.FirstProperty, 6);
        Assert.Equal((StripGrip.First, StripGrip.Last, StripGrip.Seek), (strip.GripAt(strip.XOf(6) - 6), strip.GripAt(strip.XOf(8) + 6), strip.GripAt(strip.XOf(7))));
        Assert.Equal(StripGrip.Seek, strip.GripAt(strip.XOf(2)));

        using var window = new HwndSource(new HwndSourceParameters("MediaShelf.Tests") { Width = 300, Height = 200, WindowStyle = 0 });
        bool Down(Key key)
        {
            var e = new KeyEventArgs(Keyboard.PrimaryDevice, window, 0, key) { RoutedEvent = Keyboard.PreviewKeyDownEvent };
            view.OnPreviewKeyDown(view, e);
            return e.Handled;
        }
        Assert.True(Down(Key.Right));
        Assert.Equal((7, 7), (editor.At, strip.At));
        Assert.False(editor.IsPlaying);
        Assert.True(Down(Key.Space));
        Assert.True(editor.IsPlaying);
        Assert.True(Down(Key.Left));
        Assert.Equal(6, editor.At); // 使う範囲の外へは出ない
        shell.CloseEditorCommand.Execute(null);
        Assert.Null(shell.Editor);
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
