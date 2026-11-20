using System.IO;
using MediaShelf.Platform;

namespace MediaShelf.Tests;

/// <summary>エクスプローラーと同じサムネイル（IShellItemImageFactory。専用の STA スレッドで読む）。</summary>
public sealed class ShellThumbnailProviderTests
{
    /// <summary>
    /// 読めないファイルは「サムネイルなし」にして、次の頼みも続けて読む（読むスレッドが落ちるとアプリごと終わる）。
    /// 2026-11-20: 一時フォルダーを消している最中に頼んだサムネイルで、シェルが「パスが見つかりません」（DirectoryNotFoundException）を返し、
    /// テストのホストが落ちた。消えたフォルダー・ないファイルはふつう「ファイルが見つかりません」が返るので、ここでは消している最中の競合は再現できない。
    /// </summary>
    [Fact]
    public void MissingFolderOrFile_GivesNoThumbnail_AndKeepsWorking()
    {
        using var temp = new TempDirectory();
        using var provider = new WindowsShellThumbnailProvider();

        Assert.Null(provider.GetThumbnail(temp.Combine("消えたフォルダー", "架空の画像.png"), 96, iconOnly: false));
        Assert.Null(provider.GetThumbnail(temp.Combine("架空の画像.png"), 96, iconOnly: false));
        // スレッドは生きている（次の頼みにも答える）
        Directory.CreateDirectory(temp.Combine("ある"));
        var icon = provider.GetThumbnail(temp.Combine("ある"), 32, iconOnly: true);
        Assert.True(icon is null || icon.Width > 0);
    }
}
