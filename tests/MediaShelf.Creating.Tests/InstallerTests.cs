using System.IO.Compression;
using System.Security.Cryptography;

namespace MediaShelf.Creating.Tests;

/// <summary>生成エンジンを入れる・入れ替える。</summary>
public sealed class InstallerTests : IDisposable
{
    readonly string _temp = Directory.CreateTempSubdirectory("mediashelf-installer-").FullName;

    public void Dispose() => Directory.Delete(_temp, recursive: true);

    string Engine => Path.Combine(_temp, "engine", "kiln-engine.exe");

    string Zip(string name, Action<ZipArchive> fill)
    {
        var path = Path.Combine(_temp, name);
        using (var zip = ZipFile.Open(path, ZipArchiveMode.Create)) fill(zip);
        return path;
    }

    static EnginePackage PackageOf(string zip) => new("1.0.0", "", Path.GetFileName(zip), Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(zip))), new FileInfo(zip).Length);

    /// <summary>MediaShelf に埋め込んだ SHA-256 と違う zip は、展開もせずに断る。</summary>
    [Fact]
    public async Task Install_RefusesAnotherFile()
    {
        var zip = Zip("a.zip", z => z.CreateEntry("kiln-engine.exe"));
        var installer = new EngineInstaller(Engine, PackageOf(zip) with { Sha256 = new string('0', 64) });
        var e = await Assert.ThrowsAsync<EngineException>(() => installer.InstallAsync(zip, null, default));
        Assert.Contains("SHA-256", e.Message);
        Assert.False(Directory.Exists(Path.GetDirectoryName(Engine)));
        await Assert.ThrowsAsync<EngineException>(() => new EngineInstaller(Engine, null).InstallAsync(zip, null, default));
    }

    /// <summary>起動できないものなら、前からの生成エンジンを残す。作りかけのフォルダーは残さない。</summary>
    [Fact]
    public async Task Install_KeepsTheOldOneWhenTheNewOneFails()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Engine)!);
        File.WriteAllText(Engine, "old");
        var zip = Zip("b.zip", z => z.CreateEntry("readme.txt"));
        await Assert.ThrowsAsync<EngineException>(() => new EngineInstaller(Engine, PackageOf(zip)).InstallAsync(zip, null, default));
        Assert.Equal("old", File.ReadAllText(Engine));
        Assert.Equal(["engine"], Directory.GetDirectories(_temp).Select(Path.GetFileName));
    }

    /// <summary>本物の生成エンジンの zip を入れて、前のものと入れ替える。</summary>
    [RealEngineFact]
    public async Task RealEngine_Installs()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Engine)!);
        File.WriteAllText(Path.Combine(_temp, "engine", "old.txt"), "old");
        var zip = Zip("c.zip", z => z.CreateEntryFromFile(RealEngineFactAttribute.Exe!, "kiln-engine.exe", CompressionLevel.Fastest));
        await new EngineInstaller(Engine, PackageOf(zip)).InstallAsync(zip, null, default);
        Assert.Equal(new FileInfo(RealEngineFactAttribute.Exe!).Length, new FileInfo(Engine).Length);
        Assert.Equal(["kiln-engine.exe"], Directory.GetFiles(Path.Combine(_temp, "engine")).Select(Path.GetFileName));
        Assert.Equal(["engine"], Directory.GetDirectories(_temp).Select(Path.GetFileName));
    }
}
