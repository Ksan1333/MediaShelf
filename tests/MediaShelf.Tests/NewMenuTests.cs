using System.Windows.Controls;
using MediaShelf.App.Views;

namespace MediaShelf.Tests;

/// <summary>上の段の「新規作成」のメニュー。</summary>
[Collection(ViewCollection.Name)]
public class NewMenuTests
{
    /// <summary>2026-12-23 ユーザー指摘「作者登録ボタンが見当たらない」: 作者別の一覧のほかの画面からも登録できる。</summary>
    [Fact]
    public void NewMenu_HasAuthorRegistration() => StaRunner.Run(() =>
    {
        var menu = (ContextMenu)new ShellMenus()["NewMenu"];
        Assert.Contains("作者を登録…", menu.Items.OfType<MenuItem>().Select(i => (string)i.Header));
        return 0;
    });
}
