using System.IO;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using MediaShelf.App.Diagnostics;
using MediaShelf.App.ViewModels;

namespace MediaShelf.Tests;

/// <summary>
/// v1.8.0（2026-11-09 ユーザー指摘「バックアップの UIUX がわかりにくすぎる」）。
/// 先頭に今の状態とボタン 1 つ、呼び方はバックアップ元・バックアップ先に揃える。
/// </summary>
public sealed class BackupPageTests : IDisposable
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), "MediaShelf.Tests", Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
            Directory.Delete(_tempDir, recursive: true);
    }

    private static string AppRoot => Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "src", "MediaShelf.App");

    [Fact]
    public void State_ShowsWhatNeedsHandlingFirst()
    {
        Assert.Equal("バックアップ先がまだありません", ShellViewModel.DescribeBackup(0, 0, 0, 0, 0).Title);
        Assert.True(ShellViewModel.DescribeBackup(0, 0, 0, 0, 0).NeedsAttention);

        // 失敗 → つながっていない → 待っている の順
        Assert.Equal("2 件を処理できませんでした", ShellViewModel.DescribeBackup(1, 1, 2, 5, 3).Title);
        Assert.Equal("3 件のバックアップ先がつながっていません", ShellViewModel.DescribeBackup(1, 1, 0, 5, 3).Title);

        var waiting = ShellViewModel.DescribeBackup(1, 0, 0, 5, 0);
        Assert.Equal("5 件が順番を待っています", waiting.Title);
        Assert.False(waiting.NeedsAttention);
    }

    /// <summary>中身を比べるまで「揃っている」とは言えない（嘘の安心をさせない）。</summary>
    [Fact]
    public void State_DoesNotClaimEverythingIsBackedUp()
    {
        var idle = ShellViewModel.DescribeBackup(6, 3, 0, 0, 0);
        Assert.Equal("待っている作業はありません", idle.Title);
        Assert.Contains("自動 6 フォルダー・完全バックアップ 3 組", idle.Detail);
        Assert.False(idle.NeedsAttention);
        Assert.DoesNotContain("揃っています", idle.Title + idle.Detail);
    }

    /// <summary>同じものを「写し先」「写し元」「写す元」「バックアップ側」と呼び分けない。</summary>
    [Fact]
    public void OldNames_AreGoneFromTheApp()
    {
        var files = Directory.EnumerateFiles(AppRoot, "*.*", SearchOption.AllDirectories)
            .Where(f => f.EndsWith(".xaml") || f.EndsWith(".cs") || f.EndsWith(".md"))
            .Where(f => !f.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}") && !f.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}"));
        foreach (var file in files)
        {
            var text = File.ReadAllText(file);
            foreach (var old in new[] { "写し先", "写し元", "写す元", "バックアップ側", "今すぐ反映" })
                Assert.False(text.Contains(old, StringComparison.Ordinal), $"{Path.GetFileName(file)} に「{old}」");
        }
    }

    /// <summary>先頭のカードに、状態の札（失敗があるので黄色）と「すべてバックアップ」（強調色）が描かれる。消す予定の一覧は閉じている。</summary>
    [Fact]
    public void Page_DrawsTheStateAndTheOneMainButton_WithDeletionsClosed()
    {
        var path = Path.Combine(_tempDir, "backup.png");
        Directory.CreateDirectory(_tempDir);
        var pixels = StaRunner.Run(() =>
        {
            SnapshotScenario.Run(new SnapshotOptions(path, 1280, 1400, 1.0, Demo: true) { Page = "バックアップ" });
            using var stream = File.OpenRead(path);
            var frame = BitmapDecoder.Create(stream, BitmapCreateOptions.None, BitmapCacheOption.OnLoad).Frames[0];
            var converted = new FormatConvertedBitmap(frame, PixelFormats.Bgra32, null, 0);
            var data = new uint[converted.PixelWidth * converted.PixelHeight];
            converted.CopyPixels(data, converted.PixelWidth * 4, 0);
            return data;
        });
        int Count(int left, int right, int top, int bottom, uint color) =>
            Enumerable.Range(top, bottom - top).Sum(y => Enumerable.Range(left, right - left).Count(x => (pixels[y * 1280 + x] & 0xFFFFFF) == color));

        Assert.True(Count(282, 326, 124, 168, 0xFFD60A) > 500, "状態の札が黄色でない");
        Assert.True(Count(1075, 1220, 128, 164, 0x0A84FF) > 2000, "すべてバックアップのボタンが描かれていない");

        // 閉じた「消す予定」のあとには何も描かれない（縦に余っている下の方は地の色だけ）
        var lastDrawn = Enumerable.Range(0, 1350).Reverse().First(y => Enumerable.Range(264, 960).Any(x => (pixels[y * 1280 + x] & 0xFFFFFF) != 0));
        Assert.True(lastDrawn < 880, $"下の端が y={lastDrawn}（一覧が開いている）");
    }
}
