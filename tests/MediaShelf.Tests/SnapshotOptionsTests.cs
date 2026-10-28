using System.IO;
using MediaShelf.App.Diagnostics;

namespace MediaShelf.Tests;

public sealed class SnapshotOptionsTests
{
    [Fact]
    public void NoSnapshotArgument_ReturnsNullOptions()
    {
        Assert.True(SnapshotOptions.TryParse([], out var options, out _));
        Assert.Null(options);
    }

    [Fact]
    public void ParsesPathSizeAndScale()
    {
        Assert.True(SnapshotOptions.TryParse(["--render-snapshot", "out.png", "--size", "1024x640", "--scale", "1.25"], out var options, out _));
        Assert.NotNull(options);
        Assert.Equal(Path.GetFullPath("out.png"), options.OutputPath);
        Assert.Equal((1024, 640, 1.25), (options.Width, options.Height, options.Scale));
    }

    [Theory]
    [InlineData("--render-snapshot")]
    [InlineData("--render-snapshot", "a.png", "--size", "abc")]
    [InlineData("--render-snapshot", "a.png", "--scale", "0")]
    public void InvalidArguments_Fail(params string[] args)
    {
        Assert.False(SnapshotOptions.TryParse(args, out _, out var error));
        Assert.NotNull(error);
    }
}
