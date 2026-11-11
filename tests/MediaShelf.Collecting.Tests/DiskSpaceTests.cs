namespace MediaShelf.Collecting.Tests;

public class DiskSpaceTests
{
    [Theory]
    [InlineData("unable to write data: [Errno 28] No space left on device")]
    [InlineData("Postprocessing: av_interleaved_write_frame(): No space left on device")]
    [InlineData("[WinError 112] There is not enough space on the disk")]
    [InlineData("[WinError 112] ディスクに十分な空き領域がありません。")]
    public void 容量不足のエラー文を見分ける(string text) => Assert.True(DiskSpace.IsDiskFullMessage(text));

    [Fact]
    public void ほかのエラーは容量不足にしない()
    {
        Assert.False(DiskSpace.IsDiskFullMessage("[youtube] aaaaaaaaaaa: Video unavailable"));
        Assert.False(DiskSpace.IsDiskFullMessage(null));
    }

    [Fact]
    public void 空きが2GBを下回ったら止める_分からなければ止めない()
    {
        Assert.True(DiskSpace.IsLow(2L * 1024 * 1024 * 1024 - 1));
        Assert.False(DiskSpace.IsLow(2L * 1024 * 1024 * 1024));
        Assert.False(DiskSpace.IsLow(null));
    }

    [Fact]
    public void 説明にドライブと空きを出す() =>
        Assert.StartsWith($"保存先の空き容量が足りません（{P.RootLabel} の空き 0.5 GB、必要 2.0 GB 以上）", DiskSpace.StopMessage(P.Of("save", "BGM"), 512L * 1024 * 1024));
}
