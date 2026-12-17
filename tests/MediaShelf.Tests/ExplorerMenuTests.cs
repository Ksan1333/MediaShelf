using System.IO;
using System.Windows;
using System.Windows.Controls;
using MediaShelf.App.Services;
using MediaShelf.App.Views;
using MediaShelf.Platform;

namespace MediaShelf.Tests;

/// <summary>エクスプローラーの右クリックと同じ項目を足す（2026-12-17）。ファイルはすべて架空。</summary>
[Collection(ViewCollection.Name)]
public sealed class ExplorerMenuTests : IDisposable
{
    private readonly TempDirectory _temp = new();

    public void Dispose() => _temp.Dispose();

    private string NewFile(string folder, string name)
    {
        Directory.CreateDirectory(_temp.Combine(folder));
        var path = _temp.Combine(folder, name);
        File.WriteAllText(path, "架空");
        return path;
    }

    private static ShellMenuEntry Entry(string text, string verb = "", nint submenu = 0, bool isDefault = false) =>
        new(text, verb, submenu == 0 ? 1 : -1, submenu, true, false, isDefault, null);

    [Fact]
    public void Tidy_DropsWhatTheAppAlreadyHas_AndLooseSeparators()
    {
        var line = Entry("");
        var kept = ExplorerMenu.Tidy([
            Entry("開く(&O)", "open", isDefault: true), line, Entry("圧縮"), line, Entry("切り取り(&T)", "cut"), Entry("コピー(&C)", "copy"), line,
            Entry("送る(&N)", submenu: 5), line, Entry("削除(&D)", "delete"), Entry("名前の変更(&M)", "rename"), Entry("プロパティ(&R)", "properties"),
        ], outer: true);
        Assert.Equal(["圧縮", "", "送る(&N)"], kept.Select(e => e.Text));
        Assert.Single(ExplorerMenu.Tidy([Entry("プログラムから開く(&H)...", "openas")], outer: true));
        Assert.Empty(ExplorerMenu.Tidy([Entry("プログラムから開く(&H)...", "openas")], outer: true, hasOpenWith: true));
        Assert.Equal(["開く(&O)"], ExplorerMenu.Tidy([Entry("開く(&O)", "open")], outer: false).Select(e => e.Text)); // 中の段はそのまま
    }

    [Fact]
    public void Label_TurnsTheMarksIntoWpfOnes()
    {
        Assert.Equal(("送る(_N)", ""), ExplorerMenu.Label("送る(&N)"));
        Assert.Equal(("A & B__c", "Ctrl+X"), ExplorerMenu.Label("A && B_c\tCtrl+X"));
    }

    /// <summary>この PC のシェルから読む（何が入っているかは PC によるので、必ずあるものだけを確かめる）。実行はしない。</summary>
    [Fact]
    public async Task Shell_GivesTheItems_OfFilesFoldersAndMixedPlaces()
    {
        var first = NewFile("架空の棚A", "架空のメモ1.txt");
        var second = NewFile("架空の棚B", "架空のメモ2.txt");
        foreach (var paths in new[] { [first], [first, NewFile("架空の棚A", "架空のメモ3.txt")], [first, second], new[] { _temp.Combine("架空の棚A") } })
        {
            var place = new ShellMenuThread.Place();
            var entries = await place.Run(() =>
            {
                using var menu = ShellContextMenu.Create(paths, extended: false);
                Assert.NotNull(menu);
                var read = menu.Read();
                return read;
            });
            Assert.Contains(entries, e => e.Verb == "properties");
            Assert.Contains(entries, e => e.Verb == "copy");
        }
        Assert.Null(await new ShellMenuThread.Place().Run(() => ShellContextMenu.Create([_temp.Combine("ない.txt")], false)));
    }

    /// <summary>「送る」の中は、Windows が裏で集めてから入る。</summary>
    [Fact]
    public void SendTo_IsFilled_WhenOpened() => UiThread.Run(async () =>
    {
        var session = new ExplorerMenu.Session(new ShellMenuThread.Place(), [NewFile("架空の棚A", "架空のメモ1.txt")], new ContextMenu(), null);
        var outer = await session.OpenAsync(extended: false);
        var sendTo = outer.Single(e => e.Text.StartsWith("送る") || e.Text.Contains("end to", StringComparison.OrdinalIgnoreCase));
        var inside = await session.ReadInsideAsync(sendTo.Submenu);
        Assert.True(inside.Count >= 3, string.Join(" / ", inside.Select(e => e.Text)));
        Assert.Equal(inside.Count, inside.Select(e => e.Text).Distinct().Count()); // 読み直しても重ならない
        session.Release();
    });

    /// <summary>選んだ項目を Windows が実行する（ショートカットの作成。窓は出ない）。</summary>
    [Fact]
    public async Task Invoke_RunsTheItem()
    {
        var file = NewFile("架空の棚A", "架空のメモ1.txt");
        Assert.True(await new ShellMenuThread.Place().Run(() =>
        {
            using var menu = ShellContextMenu.Create([file], extended: false)!;
            return menu.Invoke(menu.Read().Single(e => e.Verb == "link").Id, 0, Path.GetDirectoryName(file));
        }));
        for (var i = 0; i < 50 && Directory.GetFiles(_temp.Combine("架空の棚A")).Length < 2; i++)
            await Task.Delay(100);
        Assert.Contains(Directory.GetFiles(_temp.Combine("架空の棚A")), f => f.EndsWith(".lnk"));
    }

    [Fact]
    public void Attach_AddsThemBelow_AndTakesThemAwayWhenOpenedAgain() => UiThread.Run(async () =>
    {
        var file = NewFile("架空の棚A", "架空のメモ1.txt");
        var menu = new ContextMenu();
        menu.Items.Add(new MenuItem { Header = "開く" });
        await ExplorerMenu.AttachAsync(menu, [file], nested: false);
        var count = menu.Items.Count;
        Assert.True(count > 2);
        Assert.IsType<Separator>(menu.Items[1]);
        Assert.DoesNotContain(menu.Items.OfType<MenuItem>(), i => i.Header is string text && (text.Contains("削除") || text.Contains("読んで")));

        await ExplorerMenu.AttachAsync(menu, [file], nested: false); // 開き直しても重ならない
        Assert.Equal(count, menu.Items.Count);

        await ExplorerMenu.AttachAsync(menu, [file], nested: true);
        Assert.Equal(3, menu.Items.Count);
        Assert.True(((MenuItem)menu.Items[2]).Items.Count > 1);

        await ExplorerMenu.AttachAsync(menu, [_temp.Combine("ない.txt")], nested: true); // 読めなければ足さない
        Assert.Single(menu.Items);
        await ExplorerMenu.AttachAsync(menu, [], nested: false);
        Assert.Single(menu.Items);
    });
}
