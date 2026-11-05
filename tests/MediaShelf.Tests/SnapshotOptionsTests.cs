using System.IO;
using MediaShelf.App.Diagnostics;
using MediaShelf.App.Services;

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
        Assert.Equal((1024, 640, 1.25, false), (options.Width, options.Height, options.Scale, options.Demo));
    }

    [Fact]
    public void ParsesDemoFlag()
    {
        Assert.True(SnapshotOptions.TryParse(["--demo", "--render-snapshot", "out.png"], out var options, out _));
        Assert.True(options!.Demo);
    }

    [Fact]
    public void ParsesOneByOne()
    {
        Assert.True(SnapshotOptions.TryParse(["--render-snapshot", "out.png", "--page", "一括命名", "--one-by-one"], out var options, out _));
        Assert.True(options!.OneByOne);
    }

    [Fact]
    public void ParsesHistory_AndTheRevertDialogIsGone()
    {
        Assert.True(SnapshotOptions.TryParse(["--render-snapshot", "out.png", "--demo", "--history"], out var options, out _));
        Assert.True(options!.History);
        Assert.DoesNotContain("revert-name", SnapshotOptions.Dialogs); // v0.70.0 でなくした
    }

    [Fact]
    public void ParsesTranslate()
    {
        Assert.True(SnapshotOptions.TryParse(["--render-snapshot", "out.png", "--demo", "--translate", "--page", "一括命名"], out var options, out _));
        Assert.True(options!.Translate);
        Assert.True(SnapshotOptions.TryParse(["--render-snapshot", "out.png"], out var plain, out _));
        Assert.False(plain!.Translate);
    }

    [Fact]
    public void ParsesViewSettings()
    {
        Assert.True(SnapshotOptions.TryParse(["--render-snapshot", "out.png", "--card-size", "Large", "--group-by", "folder", "--list"], out var options, out _));
        Assert.Equal((CardSize.Large, GroupBy.Folder, true), (options!.CardSize, options.GroupBy, options.List));
        Assert.Equal(GroupDisplay.Sections, options.GroupDisplay);

        Assert.True(SnapshotOptions.TryParse(["--render-snapshot", "out.png", "--group-display", "folders"], out var folders, out _));
        Assert.Equal(GroupDisplay.Folders, folders!.GroupDisplay); // v0.58.0
        Assert.False(SnapshotOptions.TryParse(["--render-snapshot", "out.png", "--group-display", "9"], out _, out _));
    }

    [Fact]
    public void ParsesPageAndFolder()
    {
        Assert.True(SnapshotOptions.TryParse(["--render-snapshot", "out.png", "--page", "フォルダー", "--folder", @"40_voice"], out var options, out _));
        Assert.Equal(("フォルダー", "40_voice"), (options!.Page, options.Folder));
    }

    [Fact]
    public void ParsesDialog()
    {
        Assert.True(SnapshotOptions.TryParse(["--render-snapshot", "out.png", "--demo", "--dialog", "rename-error"], out var options, out _));
        Assert.Equal("rename-error", options!.Dialog);
    }

    [Fact]
    public void ParsesSort()
    {
        Assert.True(SnapshotOptions.TryParse(["--render-snapshot", "out.png", "--sort", "size", "--desc"], out var options, out _));
        Assert.Equal((SortBy.Size, true), (options!.SortBy, options.SortDescending));
    }

    [Theory]
    [InlineData("--render-snapshot")]
    [InlineData("--render-snapshot", "a.png", "--size", "abc")]
    [InlineData("--render-snapshot", "a.png", "--scale", "0")]
    [InlineData("--render-snapshot", "a.png", "--card-size", "huge")]
    [InlineData("--render-snapshot", "a.png", "--group-by", "9")]
    [InlineData("--render-snapshot", "a.png", "--dialog", "open")]
    [InlineData("--render-snapshot", "a.png", "--sort", "random")]
    public void InvalidArguments_Fail(params string[] args)
    {
        Assert.False(SnapshotOptions.TryParse(args, out _, out var error));
        Assert.NotNull(error);
    }
}
