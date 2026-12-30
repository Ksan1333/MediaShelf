using MediaShelf.App.Collect;
using MediaShelf.Collecting;

namespace MediaShelf.Tests;

/// <summary>2026-12-31 ユーザー指摘「作者登録で既に登録されていますの時、何もアクションができない」: その場で、足す・移す・開くを選べる。</summary>
[Collection(ViewCollection.Name)]
public sealed class CreatorDialogTests : IDisposable
{
    private readonly TempDirectory _temp = new();

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        _temp.Dispose();
    }

    private static AccountRef X(string name) => CreatorAccounts.Parse("https://x.com/" + name)!;

    private (Store Store, long Owner) Make()
    {
        var store = new Store(_temp.Combine("collect.db"));
        return (store, store.SaveCreator(null, new("架空の絵師", null, false, [], [X("main"), X("taken")])));
    }

    private static CreatorDialog Open(Store store, long? id = null) =>
        new(null, store, id, new("架空の作者", null, false, ["本"], [X("taken"), X("mine")]), "作者を追加", _ => { });

    private static string[] Names(CreatorDialog dialog) => [.. dialog.Choices.Select(System.Windows.Automation.AutomationProperties.GetName)];

    private static void Press(CreatorDialog dialog, string name) =>
        dialog.Choices.Single(b => System.Windows.Automation.AutomationProperties.GetName(b) == name).RaiseEvent(new(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));

    [Fact]
    public void WhenTheAccountIsTaken_ItCanJoinThatAuthor() => UiThread.Run(() =>
    {
        var (store, owner) = Make();
        var dialog = Open(store);
        dialog.Save();
        Assert.Null(dialog.Saved);
        Assert.Equal(["「架空の絵師」に足す", "移して登録", "「架空の絵師」を開く"], Names(dialog));

        Press(dialog, "「架空の絵師」に足す");
        Assert.Equal(new SavedCreator(owner, Joined: true), dialog.Saved);
        var joined = Assert.Single(store.GetCreators());
        Assert.Equal(["main", "taken", "mine"], joined.Accounts.Select(a => a.AccountId));
        Assert.Equal(["架空の作者"], joined.Aliases);
        return Task.CompletedTask;
    });

    [Fact]
    public void WhenTheAccountIsTaken_ItCanMoveHere() => UiThread.Run(() =>
    {
        var (store, owner) = Make();
        var dialog = Open(store);
        dialog.Save();
        Press(dialog, "移して登録");
        Assert.NotNull(dialog.Saved);
        Assert.False(dialog.Saved.Joined);
        Assert.Equal(["main"], store.GetCreators().Single(c => c.Id == owner).Accounts.Select(a => a.AccountId));
        Assert.Equal(["taken", "mine"], store.GetCreators().Single(c => c.Id == dialog.Saved.Id).Accounts.Select(a => a.AccountId));
        return Task.CompletedTask;
    });

    /// <summary>前からの作者を直しているときは、その作者のまま（別の作者には足さない）。</summary>
    [Fact]
    public void WhileEditing_ItOffersMovingAndOpening() => UiThread.Run(() =>
    {
        var (store, _) = Make();
        var id = store.SaveCreator(null, new("架空の作者", null, false, [], [X("mine")]));
        var dialog = Open(store, id);
        dialog.Save();
        Assert.Equal(["移して保存", "「架空の絵師」を開く"], Names(dialog));
        Press(dialog, "移して保存");
        Assert.Equal(id, dialog.Saved?.Id);
        return Task.CompletedTask;
    });
}
