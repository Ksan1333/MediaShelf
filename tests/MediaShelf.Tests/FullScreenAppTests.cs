using MediaShelf.Core.Jobs;
using MediaShelf.Platform;

namespace MediaShelf.Tests;

/// <summary>裏の作業を休む「ほかのアプリの全画面」（2026-12-30 ユーザー指摘「意味がよく分からない」。全画面のアプリがないのに、休んだままになっていた）。</summary>
public class FullScreenAppTests
{
    private static readonly WindowBox Left = new(0, 0, 2560, 1440), LeftWork = new(0, 0, 2560, 1392), Right = new(2560, 0, 5120, 1440), RightWork = new(2560, 0, 5120, 1392);

    private static OpenWindow OnLeft(uint pid, WindowBox box) => new(pid, box, Left, LeftWork);

    private static OpenWindow OnRight(uint pid, WindowBox box) => new(pid, box, Right, RightWork);

    [Fact]
    public void Covering_FindsTheAppThatFillsAMonitor()
    {
        // 左で小さな窓を使っていても、右の画面いっぱいの動画は使っている
        Assert.Equal(2u, FullScreenApp.Covering([OnLeft(1, new(100, 100, 900, 700)), OnRight(2, Right)])?.Pid);
        // 手前の小さな窓（知らせなど）では、使っていないことにしない
        Assert.Equal(2u, FullScreenApp.Covering([OnRight(1, new(2700, 100, 3100, 300)), OnRight(2, Right)])?.Pid);
    }

    [Fact]
    public void Covering_IgnoresWhatOnlyLooksLikeFullScreen()
    {
        OpenWindow[] none =
        [
            OnLeft(1, new(2233, 541, 3527, 1581)),                                  // ふつうの窓
            OnLeft(2, LeftWork),                                                    // 最大化（タスクバーは見えている）
            OnRight(3, new(2552, -8, 5128, 1448)) with { IsMaximized = true },      // 最大化（タスクバーを自動で隠している）
        ];
        Assert.Null(FullScreenApp.Covering(none));
        Assert.Null(FullScreenApp.Covering([]));
        Assert.Null(FullScreenApp.Covering([OnLeft(1, new(0, 0, 5120, 1440)) with { IsOverlay = true }])); // デスクトップの背景
        Assert.Null(FullScreenApp.Covering([OnLeft(1, Left) with { IsOwn = true }]));                      // MediaShelf 自身
        Assert.Null(FullScreenApp.Covering([OnLeft(1, LeftWork) with { IsOwn = true }, OnLeft(2, Left)])); // 最大化した窓の後ろに隠れている
    }

    /// <summary>なぜ休んでいて、いつ動き出すかが、文だけで分かる。</summary>
    [Fact]
    public void BusyReason_SaysWhyAndWhenItGoesOn()
    {
        Assert.Null(new JobConditions().BusyReason);
        Assert.Equal("「架空のプレイヤー」が画面いっぱいに出ているので休んでいます。全画面をやめると、自動で続けます", new JobConditions { FullScreenApp = "架空のプレイヤー" }.BusyReason);
        Assert.StartsWith("ほかのアプリが画面いっぱいに", new JobConditions { FullScreenApp = "" }.BusyReason);
        JobConditions[] all = [new() { Viewing = true }, new() { Gaming = true }, new() { FullScreenApp = "" }, new() { OnBattery = true }, new() { PhoneBusy = true }];
        Assert.All(all, c => Assert.EndsWith("、自動で続けます", c.BusyReason));
    }

    /// <summary>本物の Windows に聞いても落ちない（あるかどうかは、そのときの画面による）。</summary>
    [Fact]
    public void FullScreenAppName_CanAskWindows() => Assert.True(PcUse.FullScreenAppName() is null or { Length: < 260 });
}
