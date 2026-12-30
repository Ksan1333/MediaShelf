using System.IO;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using MediaShelf.App.Diagnostics;
using MediaShelf.App.ViewModels;
using MediaShelf.Core.Catalog;

namespace MediaShelf.Tests;

/// <summary>
/// v1.8.0（2026-11-09 ユーザー指摘「バックアップの UIUX がわかりにくすぎる」）。
/// 先頭に今の状態とボタン 1 つ、呼び方はバックアップ元・バックアップ先に揃える。
/// </summary>
[Collection(ViewCollection.Name)]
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
        var none = ShellViewModel.DescribeBackup(0, 0, 0, 0);
        Assert.Equal("バックアップ先がまだありません", none.Title);
        Assert.True(none.NeedsAttention);

        // 中身が合わない → つながっていない → 前回 一部できなかった の順
        Assert.Equal("中身が合わないファイルが 2 件あります", ShellViewModel.DescribeBackup(3, 2, 1, 1).Title);
        Assert.Equal("1 組のドライブがつながっていません", ShellViewModel.DescribeBackup(3, 0, 1, 1).Title);
        var partial = ShellViewModel.DescribeBackup(3, 0, 0, 1);
        Assert.Equal("1 組は前回 一部できませんでした", partial.Title);
        Assert.True(partial.NeedsAttention);
    }

    /// <summary>中身を比べるまで「揃っている」とは言えない（嘘の安心をさせない）。</summary>
    [Fact]
    public void State_DoesNotClaimEverythingIsBackedUp()
    {
        var idle = ShellViewModel.DescribeBackup(3, 0, 0, 0);
        Assert.Equal("完全バックアップ 3 組を登録しています", idle.Title);
        Assert.False(idle.NeedsAttention);
        Assert.DoesNotContain("揃っています", idle.Title + idle.Detail);
    }

    /// <summary>2026-11-09 ユーザー希望「バックアップをいつ実行したかわかるようにしてほしい」。</summary>
    [Fact]
    public void LastRun_SaysWhenAndHowItEnded()
    {
        var now = new DateTime(2026, 11, 9, 12, 0, 0, DateTimeKind.Utc);
        string Local(DateTime at) => at.ToLocalTime().ToString("yyyy/MM/dd HH:mm");
        BackupRun Run(TimeSpan ago, string state = BackupRun.Done) => new(now - ago, state);

        Assert.Equal("実行の記録はまだありません", ShellViewModel.DescribeRun(null, now));
        Assert.Equal($"最後の実行: {Local(now)}（たった今）", ShellViewModel.DescribeRun(Run(TimeSpan.Zero), now));
        Assert.EndsWith("（5 分前）", ShellViewModel.DescribeRun(Run(TimeSpan.FromMinutes(5)), now));
        Assert.EndsWith("（3 時間前）", ShellViewModel.DescribeRun(Run(TimeSpan.FromHours(3)), now));
        Assert.EndsWith("（2 日前）", ShellViewModel.DescribeRun(Run(TimeSpan.FromDays(2)), now));
        Assert.EndsWith("（1 時間前・一部できませんでした）", ShellViewModel.DescribeRun(Run(TimeSpan.FromHours(1), BackupRun.Partial), now));
        Assert.EndsWith("（1 時間前・中止しました）", ShellViewModel.DescribeRun(Run(TimeSpan.FromHours(1), BackupRun.Cancelled), now));

        // 先頭: いちばん新しい実行。古い組や記録のない組が隠れないよう、記録のない数も出す
        Assert.Equal("", ShellViewModel.DescribeLastRun([], now));
        Assert.Equal("実行の記録はまだありません", ShellViewModel.DescribeLastRun([null, null], now));
        var old = Run(TimeSpan.FromDays(30));
        var recent = Run(TimeSpan.FromHours(3));
        Assert.Equal($"最後の実行: {Local(recent.AtUtc)}（3 時間前）", ShellViewModel.DescribeLastRun([old, recent], now));
        Assert.EndsWith("（3 時間前）　記録のないもの 2 件", ShellViewModel.DescribeLastRun([null, recent, null, old], now));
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
            foreach (var old in new[] { "写し先", "写し元", "写す元", "バックアップ側", "今すぐ反映", "自動でバックアップ", "消す予定" })
                Assert.False(text.Contains(old, StringComparison.Ordinal), $"{Path.GetFileName(file)} に「{old}」");
        }
    }

    /// <summary>先頭のカードに状態の札（合わないファイルがあるので黄色）と「すべてバックアップ」（強調色）。行に実行と照合の記録。下に合わないファイルの一覧。</summary>
    [Fact]
    public void Page_DrawsTheStateTheRunRecordsAndTheProblemList()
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

        // 2026-11-27 ユーザー希望「全ての画面のレイアウトを統一させたい」: どの画面にも検索バーとパンくずを出したので、中身が 57 下がった
        // 2026-12-15 ユーザー希望「こんな感じで設定とかアイコンとか配置したり…」: 検索を最上段へ移し、題名の行をなくし、左右の余白を 16 にした（108 上がった）
        Assert.True(Count(542, 586, 188, 232, 0xFFD60A) > 500, "状態の札が黄色でない");
        Assert.True(Count(1095, 1240, 192, 228, PageColor.Of("バックアップ")) > 2000, "すべてバックアップのボタンが描かれていない");

        int TextPixels(int top, int bottom) => // 2026-12-17: 目次を画面の中の左へ移し、上の段が 2 段になった
            Enumerable.Range(top, bottom - top).Sum(y => Enumerable.Range(600, 240).Count(x => ((pixels[y * 1280 + x] >> 8) & 0xFF) > 0x70));
        Assert.True(TextPixels(236, 250) > 150, "先頭のカードに最後の実行が描かれていない");
        Assert.True(TextPixels(MirrorRunLine, MirrorRunLine + 13) > 150, "完全バックアップの行に最後の実行が描かれていない");
        Assert.True(TextPixels(MirrorVerifyLine, MirrorVerifyLine + 13) > 150, "完全バックアップの行に中身の照合が描かれていない");
        var red = Enumerable.Range(ProblemTop, 20).Sum(y => Enumerable.Range(264, 960).Count(x => ((pixels[y * 1280 + x] >> 16) & 0xFF) > 0xB0 && ((pixels[y * 1280 + x] >> 8) & 0xFF) < 0x70));
        Assert.True(red > 50, $"合わないファイルの種類が赤で描かれていない（{red}）");

        // 一覧のあとには何も描かれない（縦に余っている下の方は地の色だけ）
        var lastDrawn = Enumerable.Range(0, 1350).Reverse().First(y => Enumerable.Range(520, 720).Any(x => (pixels[y * 1280 + x] & 0xFFFFFF) != 0x202022));
        Assert.True(lastDrawn < ProblemTop + 60, $"下の端が y={lastDrawn}（余計なものが描かれている）");
    }

    // 2026-11-13: 完全バックアップと合わないファイルの説明を短くして 1 行ずつ減ったので、上へずれた。
    // 2026-11-14: 上に帯、左にツリーを足し、説明の字を 13px にしたので下・右へずれた（下の端は左のツリーを除いて見る）
    // 2026-11-27: 左のツリーをサイドバーへ移したので、左へ 236 ずれた（状態の札・文字の x）
    // 2026-11-27 ユーザー希望「全ての画面のレイアウトを統一させたい」: どの画面にも検索バーとパンくずを出したので、下へ 57 ずれた
    // 2026-12-15 ユーザー指摘「画面を最大にすると…バックアップで画面が横にびよーんと伸びる」: 完全バックアップを 1 組 1 枚のカードにしたので、行は上へ、下の一覧は下へずれた
    // 2026-12-20: 上に「3-2-1」の数え方のカードを足したので、下へずれた
    private const int MirrorRunLine = 675;

    private const int MirrorVerifyLine = 694;

    // 2026-11-20 段階⑤: 完全バックアップの見本に 2 つ目の組（組をまたいで移す見本）と、1 つ目の組の除外の行を足したので、合わないファイルの一覧が下へずれた
    // 2026-11-27: 左のツリーをサイドバーへ移して幅が広がり、説明が 1 行に収まったので上へずれた
    private const int ProblemTop = 1092;
}
