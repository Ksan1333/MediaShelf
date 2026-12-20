using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.IO.Pipes;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using MediaShelf.App.Services;
using MediaShelf.Platform;
using MediaShelf.Recovery;
using MediaShelf.Recovery.Cloning;
using MediaShelf.Recovery.Helper;
using MediaShelf.Recovery.Ntfs;

namespace MediaShelf.Tests;

/// <summary>
/// データの救出の Helper と、本体とのパイプ（ADR 0023）。テストでは管理者にせず、dotnet で同じ Helper を動かして複製（.img）を読む。
/// 物理ディスクを読むところは、ここでは確かめられない（実機で試す）。
/// </summary>
public sealed class RecoveryHelperTests : IDisposable
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(30);
    private readonly string root = Directory.CreateTempSubdirectory("mediashelf-recovery-").FullName;

    public void Dispose() => Directory.Delete(root, recursive: true);

    private static Process Launch(params string[] args)
    {
        var info = new ProcessStartInfo("dotnet") { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
        info.ArgumentList.Add(Path.Combine(AppContext.BaseDirectory, "MediaShelf.Recovery.Helper.dll"));
        foreach (var a in args)
            info.ArgumentList.Add(a);
        return Process.Start(info)!;
    }

    [Fact]
    public async Task Helper_OpensListsAndHashesAnImage_AndEndsWithTheApp()
    {
        var image = Path.Combine(root, "disk.img");
        string[] expected;
        using (var zip = ZipFile.OpenRead(Path.Combine(AppContext.BaseDirectory, "Fixtures", "ntfs-live.zip")))
        {
            zip.GetEntry("disk.img")!.ExtractToFile(image);
            using var reader = new StreamReader(zip.GetEntry("expected.tsv")!.Open(), Encoding.UTF8);
            expected = reader.ReadToEnd().Split('\n').First(l => l.StartsWith("F\tばらばら.bin\t", StringComparison.Ordinal)).Split('\t');
        }
        Process? helper = null;
        await using (var app = await RecoveryHelper.StartAsync(pipe => Process.GetProcessById((helper = Launch("serve", pipe)).Id), Wait))
        {
            var opened = await app.CallAsync<OpenedSource>("open", new OpenArgs("image:" + image));
            var partition = Assert.Single(opened.Partitions);
            Assert.Equal((PartitionTable.Mbr, FileSystemKind.Ntfs, "FIXTURE", null), (opened.Table, partition.FileSystem, partition.Label, partition.Problem));

            var listing = await app.CallAsync<NtfsListing>("list", new PathArgs(opened.Id, partition.Number, "たくさん"));
            Assert.Equal((300, 0, "項目 001.txt"), (listing.Entries.Count, listing.Damaged, listing.Entries[0].Name));

            // 頼みは並んで進み、答えは取り違えない
            var hashes = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => app.CallAsync<HashResult>("hash", new PathArgs(opened.Id, partition.Number, "ばらばら.bin"))));
            Assert.All(hashes, h => Assert.Equal(new HashResult(long.Parse(expected[2]), expected[3]), h));

            Assert.Contains("見つかりません", (await Assert.ThrowsAsync<RecoveryHelperException>(() => app.CallAsync<HashResult>("hash", new PathArgs(opened.Id, partition.Number, "ない.bin")))).Message);
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => app.CallAsync<HashResult>("hash", new PathArgs(opened.Id, partition.Number, "ばらばら.bin"), ct: new CancellationToken(true)));
            await app.CallAsync<object?>("close", new IdArgs(opened.Id));
            Assert.Contains("開いていません", (await Assert.ThrowsAsync<RecoveryHelperException>(() => app.CallAsync<NtfsListing>("list", new PathArgs(opened.Id, partition.Number, "")))).Message);
        }
        // 管理者のプロセスは本体から終わらせられないので、つながりが切れたら自分で終わる
        using (helper)
            Assert.True(helper!.WaitForExit(Wait));
    }

    /// <summary>Helper は読むだけで、複製のファイルは本体が書く。</summary>
    [Fact]
    public async Task Clone_ReadsThroughTheHelper()
    {
        var image = Path.Combine(root, "disk.img");
        using (var zip = ZipFile.OpenRead(Path.Combine(AppContext.BaseDirectory, "Fixtures", "ntfs-live.zip")))
            zip.GetEntry("disk.img")!.ExtractToFile(image);
        var copy = Path.Combine(root, "copy.img");
        await using (var session = new RecoveryGateway.Session(await RecoveryHelper.StartAsync(pipe => Launch("serve", pipe), Wait)))
        {
            var opened = await session.OpenAsync("image:" + image, default);
            Assert.Equal(512, opened.SectorSize);
            var result = await Task.Run(() => new DiskCloner(session.RawOf(opened), copy).Run(new()));
            Assert.Equal(new CloneResult(CloneOutcome.Finished, opened.Length, 0), result);
            await session.CloseAsync(opened.Id);
            Assert.Contains("開いていません", Assert.Throws<IOException>(() => session.RawOf(opened).ReadExactly(0, 512)).Message);
        }
        Assert.Equal(File.ReadAllBytes(image), File.ReadAllBytes(copy));
    }

    [Fact]
    public async Task Start_RefusesAProcessItDidNotLaunch()
    {
        Process? helper = null;
        var error = await Assert.ThrowsAsync<RecoveryHelperException>(() => RecoveryHelper.StartAsync(pipe =>
        {
            helper = Launch("serve", pipe);
            return Process.GetCurrentProcess(); // 起動したのは別のもの、ということにする
        }, Wait));
        Assert.Contains("別のプログラム", error.Message);
        using (helper)
            Assert.True(helper!.WaitForExit(Wait));
    }

    [Fact]
    public async Task Start_ExplainsWhenTheHelperEndsOrIsDenied()
    {
        Assert.Contains("すぐに終わりました", (await Assert.ThrowsAsync<RecoveryHelperException>(() => RecoveryHelper.StartAsync(_ => Launch(), Wait))).Message);
        Assert.Contains("許可が出なかった", (await Assert.ThrowsAsync<RecoveryHelperException>(() => RecoveryHelper.StartAsync(_ => throw new System.ComponentModel.Win32Exception(1223), Wait))).Message);
        Assert.Contains("見つかりません", (await Assert.ThrowsAsync<RecoveryHelperException>(() => RecoveryHelper.StartAsync(Path.Combine(root, "ない.exe")))).Message);
    }

    /// <summary>パイプにつなげるのは今のユーザーだけ（Administrators や Everyone にも許さない）。</summary>
    [Fact]
    public void Pipe_AllowsOnlyTheCurrentUser()
    {
        using var pipe = RecoveryHelper.CreatePipe("mediashelf-recovery-test-" + Guid.NewGuid().ToString("N"));
        var rules = pipe.GetAccessControl().GetAccessRules(true, true, typeof(SecurityIdentifier)).Cast<PipeAccessRule>().ToList();
        using var me = WindowsIdentity.GetCurrent();
        Assert.Equal(me.User, Assert.Single(rules, r => r.AccessControlType == AccessControlType.Allow).IdentityReference);
        Assert.Equal(new SecurityIdentifier(WellKnownSidType.NetworkSid, null), Assert.Single(rules, r => r.AccessControlType == AccessControlType.Deny).IdentityReference);
    }

    /// <summary>ディスクを読むのと同じ開き方のハンドルでは、書けない。</summary>
    [Fact]
    public void Device_IsOpenedReadOnly()
    {
        var path = Path.Combine(root, "disk.bin");
        var data = new byte[10_000];
        new Random(3).NextBytes(data);
        File.WriteAllBytes(path, data);
        using (var source = DeviceBlockSource.Open(path, data.Length, 512))
        {
            Assert.Throws<UnauthorizedAccessException>(() => RandomAccess.Write(source.Handle, new byte[512], 0));
            Assert.Equal(data[777..5000], source.ReadExactly(777, 5000 - 777));
            Assert.Equal(data[9990..], source.ReadExactly(9990, 10));
        }
        Assert.Equal(data, File.ReadAllBytes(path));
    }

    /// <summary>Helper が使う Windows の API に、書くものを足さない（足すときは、このテストと ADR 0023 を見直す）。</summary>
    [Fact]
    public void Helper_DeclaresNoWritingApi()
    {
        var used = new[] { typeof(DeviceBlockSource).Assembly, typeof(IBlockSource).Assembly }.SelectMany(a => a.GetTypes())
            .SelectMany(t => t.GetMethods(BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly))
            .Where(m => m.GetCustomAttribute<DllImportAttribute>() is not null).Select(m => m.Name).Distinct().Order();
        Assert.Equal(["CreateFileW", "DeviceIoControl", "ReadFile"], used);
    }

    /// <summary>Windows が入っているディスクは、ディスクでもボリュームでも、開く前に断る。「複製」としてディスクを渡すこともできない。</summary>
    [Fact]
    public void Source_RefusesTheSystemDiskAndDisguisedDevices()
    {
        var drive = Environment.SystemDirectory[0];
        var disks = PhysicalDisks.SystemDisks();
        Assert.NotEmpty(disks);
        foreach (var spec in disks.Select(n => $"disk:{n}").Append($"volume:{drive}"))
        {
            Assert.Contains("Windows が入っている", Assert.Throws<IOException>(() => SourceSpec.Open(spec)).Message);
            Assert.NotNull(SourceSpec.RefuseDestination(spec, Environment.SystemDirectory));
        }
        foreach (var spec in new[] { @"image:\\.\PhysicalDrive0", "image://./PhysicalDrive0", @"image:\\?\C:\x.img", "image:x.img", "disk:", "disk:a", "volume:CD", "0" })
            Assert.Contains("書き方が正しくありません", Assert.Throws<IOException>(() => SourceSpec.Open(spec)).Message);
        Assert.Null(SourceSpec.RefuseDestination(@"image:C:\架空\x.img", root));
    }

    [Fact]
    public void Disks_ListTheSystemDisk()
    {
        var system = Assert.Single(PhysicalDisks.List(), d => d.IsSystem && d.Mounts.Contains(Path.GetPathRoot(Environment.SystemDirectory)!));
        Assert.True(system.Size > 1L << 30);
        Assert.True(system.SectorSize is 512 or 4096);
        Assert.Empty(PhysicalDisks.NumbersOf(@"\\server\share\a"));
    }
}
