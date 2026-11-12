using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using MediaShelf.App.Services;
using MediaShelf.App.ViewModels;
using MediaShelf.App.Views;
using MediaShelf.Core.Platform;
using MediaShelf.Data;
using MediaShelf.Reading;
using MediaShelf.Scanning;

namespace MediaShelf.Tests;

/// <summary>
/// 読み込み中の印（2026-11-12 ユーザー希望「読み込み中はローディングインジケーターを入れるような処理をすべての画面を対象に入れて」）。
/// 0.3 秒以上続く読み込みだけ印を出し、終われば消す。描いた結果に回る弧（アクセントの青）が写ることも確かめる。
/// </summary>
public sealed class LoadingIndicatorTests : IDisposable
{
    private readonly TempDirectory _temp = new();

    public void Dispose() => _temp.Dispose();

    [Fact]
    public void すぐ終わる読み込みでは出さず_続くと出し_終われば消す() => UiThread.Run(async () =>
    {
        var indicator = new LoadingIndicator { Text = "読み込んでいます…" };
        indicator.IsActive = true;
        Assert.False(indicator.IsShown); // すぐには出さない（ちらつかない）
        indicator.IsActive = false;
        await Task.Delay(LoadingIndicator.ShowDelay + TimeSpan.FromMilliseconds(200));
        Assert.False(indicator.IsShown); // 0.3 秒たつ前に終わった読み込みは出さないまま

        indicator.IsActive = true;
        await Task.Delay(LoadingIndicator.ShowDelay + TimeSpan.FromMilliseconds(200));
        Assert.True(indicator.IsShown);
        Assert.False(indicator.IsHitTestVisible); // 下の画面の操作の邪魔をしない
        indicator.IsActive = false;
        Assert.False(indicator.IsShown);
    });

    [Fact]
    public void 描くと札の中に青い弧と文が写る() => UiThread.Run(() =>
    {
        var indicator = new LoadingIndicator { IsPill = true, Text = "「架空の作品」を開いています…", Foreground = Brushes.White, IsActive = true };
        indicator.ShowNow();
        indicator.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        var size = indicator.DesiredSize;
        Assert.True(size.Width > 150, $"文の分の幅がある: {size.Width}");
        indicator.Arrange(new Rect(size));
        var bitmap = new RenderTargetBitmap((int)Math.Ceiling(size.Width), (int)Math.Ceiling(size.Height), 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(indicator);
        var pixels = new byte[bitmap.PixelWidth * bitmap.PixelHeight * 4];
        bitmap.CopyPixels(pixels, bitmap.PixelWidth * 4, 0);
        int blue = 0, white = 0;
        for (var i = 0; i < pixels.Length; i += 4)
        {
            var (b, g, r) = (pixels[i], pixels[i + 1], pixels[i + 2]);
            if (b > 200 && r < 60 && g is > 100 and < 160)
                blue++; // アクセントの青（#0A84FF）の弧
            if (b > 200 && g > 200 && r > 200)
                white++; // 文
        }
        Assert.True(blue > 20, $"青い弧の画素: {blue}");
        Assert.True(white > 20, $"文の画素: {white}");
        return Task.CompletedTask;
    });

    [Fact]
    public void 読み込みが重なっても_新しい文を出し_全部終わったら消える() => UiThread.Run(() =>
    {
        var database = new CatalogDatabase(_temp.Combine("data", "library.db"));
        database.Migrate();
        var library = new LibraryService(new CatalogStore(database), new FakeVolumeCatalog(), new DirectoryWalker(new ZipInspector()));
        var shell = new ShellViewModel(library, new NullOpener(), new Dialogs(), dataDirectory: _temp.Combine("data"));
        var changed = new List<string?>();
        shell.PropertyChanged += (_, e) => changed.Add(e.PropertyName);
        Assert.False(shell.IsLoading);

        var first = shell.BeginLoading("ライブラリを読み込んでいます…");
        var second = shell.BeginLoading("「架空の作品」を開いています…");
        Assert.True(shell.IsLoading);
        Assert.Equal("「架空の作品」を開いています…", shell.LoadingText);
        second.Dispose();
        Assert.Equal("ライブラリを読み込んでいます…", shell.LoadingText);
        second.Dispose(); // 2 回目の Dispose は何もしない
        Assert.True(shell.IsLoading);
        first.Dispose();
        Assert.False(shell.IsLoading);
        Assert.Null(shell.LoadingText);
        Assert.Contains(nameof(ShellViewModel.IsLoading), changed);
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        return Task.CompletedTask;
    });

    [Fact]
    public void ビューアはページを読んでいる間だけ読み込み中() => UiThread.Run(async () =>
    {
        var gate = new TaskCompletionSource();
        using var viewer = new ViewerViewModel("架空", new SlowBook(gate.Task), isBook: true, new ReaderOptions(false, false, true));
        Assert.True(viewer.IsPageLoading);
        gate.SetResult();
        await viewer.LoadTask;
        Assert.False(viewer.IsPageLoading);
        Assert.Single(viewer.DisplayedPages);
    });

    private sealed class SlowBook(Task gate) : IPageSource
    {
        private static readonly byte[] Image = Png();

        public IReadOnlyList<string> Pages { get; } = ["001.png", "002.png"];

        public byte[] ReadPage(int index)
        {
            gate.Wait(TimeSpan.FromSeconds(10));
            return Image;
        }

        public void Dispose()
        {
        }

        private static byte[] Png()
        {
            var source = BitmapSource.Create(8, 8, 96, 96, PixelFormats.Bgra32, null, new byte[8 * 8 * 4], 8 * 4);
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(source));
            using var stream = new MemoryStream();
            encoder.Save(stream);
            return stream.ToArray();
        }
    }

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
