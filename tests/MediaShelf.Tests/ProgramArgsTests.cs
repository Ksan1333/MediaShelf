using MediaShelf.App;
using Xunit;

namespace MediaShelf.Tests;

/// <summary>KsanHub から入れた直後の起動（画面を出さずに終わる）の見分け方。</summary>
public sealed class ProgramArgsTests
{
    [Fact]
    public void KsanHubの引数があれば画面を出さない()
    {
        Assert.True(Program.IsKsanHubInstall(new[] { @"C:\app\MediaShelf.exe", "--ksanhub-installed" }));
        Assert.True(Program.IsKsanHubInstall(new[] { @"C:\app\MediaShelf.exe", "--KsanHub-Installed" }));
    }

    [Fact]
    public void ふつうの起動では画面を出す()
    {
        Assert.False(Program.IsKsanHubInstall(new[] { @"C:\app\MediaShelf.exe" }));
        Assert.False(Program.IsKsanHubInstall(new[] { @"C:\app\MediaShelf.exe", @"D:\Pictures\a.png" }));
        // 先頭（exe のパス）は見ない
        Assert.False(Program.IsKsanHubInstall(new[] { "--ksanhub-installed" }));
    }
}
