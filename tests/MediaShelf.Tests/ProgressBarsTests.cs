using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using MediaShelf.App.Services;
using MediaShelf.App.ViewModels;
using MediaShelf.App.Views;
using MediaShelf.Core.Jobs;
using MediaShelf.Data;
using MediaShelf.Organizing;

namespace MediaShelf.Tests;

/// <summary>進み具合の棒（2026-12-23 ユーザー「２つの進捗バーを用意しよう。上がそのファイルの進捗率、下が黄色で全体の進捗率」）。</summary>
[Collection(ViewCollection.Name)]
public sealed class ProgressBarsTests : IDisposable
{
    private readonly TempDirectory _temp = new();

    public void Dispose() => _temp.Dispose();

    private sealed class Now<T>(Action<T> report) : IProgress<T>
    {
        public void Report(T value) => report(value);
    }

    [Fact]
    public void ManyFiles_ShowTheFileAboveAndTheWholeInYellow() => UiThread.Run(async () =>
    {
        await Task.Yield();
        var bars = new ProgressBars();
        bars.Resources["AccentBrush"] = Brushes.Blue;
        bars.Resources["WarningFillBrush"] = Brushes.Yellow;
        (double Value, Brush Color, int Row)[] Shown() =>
            [.. bars.Children.OfType<ProgressBar>().Where(b => b.Visibility == Visibility.Visible).OrderBy(Grid.GetRow).Select(b => (b.Value, b.Foreground, Grid.GetRow(b)))];
        string[] Texts() => [.. bars.Children.OfType<TextBlock>().Where(t => t.Visibility == Visibility.Visible).Select(t => t.Text)];

        Assert.True(bars.Children.OfType<ProgressBar>().Single(b => b.Visibility == Visibility.Visible).IsIndeterminate); // まだ分からない

        (bars.Percent, bars.FilePercent) = (30, 30);
        Assert.Equal([(30.0, (Brush)Brushes.Blue, 1)], Shown()); // 1 つだけなら、棒も 1 本
        Assert.Empty(Texts());

        (bars.IsMany, bars.Percent, bars.FilePercent) = (true, 12.9, 45.2);
        Assert.Equal([(45.2, (Brush)Brushes.Blue, 0), (12.9, (Brush)Brushes.Yellow, 1)], Shown());
        Assert.Equal(["このファイル", "45%", "全体", "12%"], Texts());

        bars.FilePercent = null; // 1 件が一瞬のもの
        Assert.Equal([(12.9, (Brush)Brushes.Yellow, 1)], Shown());

        bars.FilePercent = -1; // 今のファイルの割合が分からない段階でも、棒の数は変えない
        Assert.Equal(2, Shown().Length);
        Assert.True(bars.Children.OfType<ProgressBar>().Single(b => Grid.GetRow(b) == 0).IsIndeterminate);
    });

    [Fact]
    public void Activity_PutsThePercentBesideTheBars_WhenThereAreTwo()
    {
        var activity = new StatusActivity("容量を減らす変換…");
        activity.Show(40, 40, many: false);
        Assert.True(activity.ShowsPercentText);
        activity.Show(40, 80, many: true);
        Assert.False(activity.ShowsPercentText);
        activity.Show(40, null, many: true);
        Assert.True(activity.ShowsPercentText);
        activity.IsDone = true;
        activity.Show(90, 90, many: false); // 遅れて届いた分は書かない
        Assert.Equal((40.0, null, true), (activity.Percent, activity.FilePercent, activity.IsMany));
    }

    /// <summary>写す・確定させる・照合するの段階が変わっても、どちらの棒も戻らない。</summary>
    [Fact]
    public void DroppedFiles_NeverGoBackwards()
    {
        var activity = new StatusActivity("");
        var seen = new List<(double File, double Whole)>();
        foreach (var index in new[] { 0, 1 })
            foreach (var phase in new[] { CopyPhase.Copy, CopyPhase.Flush, CopyPhase.Verify })
                foreach (var done in new long[] { 0, 50, 100 })
                {
                    ShellViewModel.ShowDropProgress(activity, "「架空」", "コピー", 2, index, "a.mp4", new CopyProgress(phase, done, 100));
                    seen.Add((activity.FilePercent!.Value, activity.Percent!.Value));
                }
        Assert.Equal(seen.Select(s => s.Whole).Order(), seen.Select(s => s.Whole));
        Assert.Equal(seen.Take(9).Select(s => s.File).Order(), seen.Take(9).Select(s => s.File));
        Assert.Equal((100.0, 50.0), seen[8]);
        Assert.Equal((100.0, 100.0), seen[^1]);
        ShellViewModel.ShowDropProgress(new StatusActivity(""), "「架空」", "コピー", 1, 0, "a.mp4", new CopyProgress(CopyPhase.Copy, 1, 2));
    }

    [Fact]
    public void CopiedFiles_TellHowFarEachFileIs()
    {
        var moves = new List<PlannedMove>();
        foreach (var (name, size) in new[] { ("大.bin", 3_500_000), ("小.bin", 10), ("空.bin", 0) })
        {
            File.WriteAllBytes(_temp.Combine(name), new byte[size]);
            moves.Add(new(_temp.Combine(name), _temp.Combine("先", name)));
        }
        var reports = new List<BackupCopyProgress>();
        var meter = new CopyMeter(new Now<BackupCopyProgress>(reports.Add), 3, 3_500_010, checksCopies: true);
        var result = new MoveExecutor(new OperationJournal(_temp.Combine("journal", "operations.jsonl"))).CopyFiles(moves, meter.Files(["大.bin", "小.bin", "空.bin"], 3, 3_500_010));
        Assert.All(result.Outcomes, o => Assert.True(o.Copied));
        var big = reports.Where(r => r.Current == "大.bin").Select(r => r.FilePercent!.Value).ToList();
        Assert.Equal(big.Order(), big);
        Assert.Contains(50, big);
        Assert.Contains(big, p => p is > 0 and < 50);
        Assert.Contains(big, p => p is > 50 and < 100);
        Assert.Equal(100, big[^1]);
        Assert.All(reports, r => Assert.InRange(r.FilePercent!.Value, 0, 100));
    }

    /// <summary>止まったとみなすのは、できた長さも読んだ量も変わらないときだけ。休ませている間は数えない。</summary>
    [Fact]
    public void StallWatch_WaitsForNothingToMove()
    {
        var watch = new StallWatch(3);
        Assert.False(watch.Look(0, 10, false));
        Assert.False(watch.Look(0, 10, false));
        Assert.False(watch.Look(0, 10, false));
        Assert.False(watch.Look(0, 20, false)); // 読んでいる
        Assert.False(watch.Look(0, 20, false));
        Assert.False(watch.Look(0, 20, false));
        Assert.False(watch.Look(5, 20, false)); // 書いている
        for (var i = 0; i < 10; i++)
            Assert.False(watch.Look(5, 20, resting: true));
        Assert.False(watch.Look(5, 20, false));
        Assert.False(watch.Look(5, 20, false));
        Assert.True(watch.Look(5, 20, false));
    }

    [Fact]
    public void RecycleProgress_CountsThePartOfTheFile()
    {
        Assert.Equal(25, new DuplicateRecycleProgress(0, 2, "a", 50).Percent);
        Assert.Equal(100, new DuplicateRecycleProgress(2, 2, "", 100).Percent);
        Assert.Equal(0, new DuplicateRecycleProgress(0, 0, "", 0).Percent);
    }
}
