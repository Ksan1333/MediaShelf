using MediaShelf.App.Services;
using MediaShelf.App.Views;

namespace MediaShelf.Tests;

/// <summary>見つからないフォルダーの直し方を選ぶ窓（2026-12-17。直す処理は GatherTests）。</summary>
[Collection(ViewCollection.Name)]
public sealed class MissingFoldersDialogTests
{
    /// <summary>窓: 今の場所が見つかっていれば「直す」を選んでおき、消すほうは選ばない。どの行も、選べるのは 1 つだけ。</summary>
    [Fact]
    public void TheDialog_NeverStartsWithRemoving_AndKeepsOneChoice() => StaRunner.Run(() =>
    {
        var found = new MissingFolder("1", "甲", @"D:\甲", 3, 1, 0, @"D:\乙");
        var lost = new MissingFolder("2", "丙", @"D:\丙", 2, 0, 0, null);
        var dialog = new MissingFoldersDialog([found, lost], () => null);
        Assert.Equal([new MissingFolderChoice(found, @"D:\乙")], dialog.Choices);
        var row = new MissingFoldersDialog.Row(found) { IsRemoved = true };
        Assert.Equal((false, false, true), (row.IsKept, row.IsMoved, row.IsRemoved));
        row.IsMoved = true;
        Assert.Equal((false, true, false), (row.IsKept, row.IsMoved, row.IsRemoved));
        Assert.Contains("お気に入り 1 件", row.RemoveText);
        dialog.Close();
        return 0;
    });
}
