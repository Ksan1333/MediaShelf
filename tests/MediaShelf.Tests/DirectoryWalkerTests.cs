using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using MediaShelf.Core.Catalog;
using MediaShelf.Core.Model;
using MediaShelf.Scanning;

namespace MediaShelf.Tests;

public sealed class DirectoryWalkerTests : IDisposable
{
    private readonly TempDirectory _temp = new();
    private readonly DirectoryWalker _walker = new(new ZipInspector());

    public void Dispose() => _temp.Dispose();

    [Fact]
    public void WalksFilesAndSkipsIgnored()
    {
        _temp.WriteFile(@"lib\a\1.mp3");
        _temp.WriteFile(@"lib\a\desktop.ini");
        _temp.WriteFile(@"lib\b.mp4");

        var tree = _walker.Walk(_temp.Combine("lib"));

        Assert.Equal(2, tree.FileCount);
        Assert.Equal(@"a\1.mp3", Assert.Single(Assert.Single(tree.Root.Directories).Files).RelativePath);
        Assert.Empty(tree.Issues);
    }

    [Fact]
    public void ReadsZipDirectory_AndRecordsBrokenZip()
    {
        Directory.CreateDirectory(_temp.Combine("lib"));
        using (var zip = ZipFile.Open(_temp.Combine("lib", "book.zip"), ZipArchiveMode.Create))
        {
            zip.CreateEntry("001.png");
            zip.CreateEntry("002.png");
            zip.CreateEntry("sub/");
        }
        _temp.WriteFile(@"lib\broken.zip", "not a zip");

        var tree = _walker.Walk(_temp.Combine("lib"));

        Assert.Equal(new ZipSummary(2, 2, 0, 0, 0, 0), tree.Root.Files.Single(f => f.Name == "book.zip").Zip);
        Assert.Null(tree.Root.Files.Single(f => f.Name == "broken.zip").Zip);
        Assert.Equal(ScanIssueCodes.ArchiveUnreadable, Assert.Single(tree.Issues).Code);
    }

    [Fact]
    public void DoesNotFollowJunctions()
    {
        _temp.WriteFile(@"outside\secret.mp4");
        Directory.CreateDirectory(_temp.Combine("lib"));
        // ジャンクションは管理者権限なしで作れる（mklink /J）。画面は出さない
        var info = new ProcessStartInfo("cmd.exe") { CreateNoWindow = true, UseShellExecute = false };
        foreach (var arg in new[] { "/c", "mklink", "/J", _temp.Combine("lib", "link"), _temp.Combine("outside") })
            info.ArgumentList.Add(arg);
        using (var process = Process.Start(info)!)
        {
            process.WaitForExit();
            Assert.Equal(0, process.ExitCode);
        }

        var tree = _walker.Walk(_temp.Combine("lib"));

        Assert.Equal(0, tree.FileCount);
        Assert.Equal(ScanIssueCodes.ReparsePointSkipped, Assert.Single(tree.Issues).Code);
        Directory.Delete(_temp.Combine("lib", "link"));
    }

    [Fact]
    public void Cancellation_Throws()
    {
        _temp.WriteFile(@"lib\a.mp4");
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        Assert.Throws<OperationCanceledException>(() => _walker.Walk(_temp.Combine("lib"), cancellationToken: cts.Token));
    }

    [Fact]
    public void FileCategoryIsRecorded()
    {
        _temp.WriteFile(@"lib\Game.exe", "NOT-A-REAL-EXE");
        var tree = _walker.Walk(_temp.Combine("lib"));
        Assert.Equal(FileCategory.Executable, Assert.Single(tree.Root.Files).Category);
    }
}
