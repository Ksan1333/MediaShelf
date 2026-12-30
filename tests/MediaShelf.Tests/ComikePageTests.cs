using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using MediaShelf.App.Collect;
using MediaShelf.App.Diagnostics;
using MediaShelf.App.Services;
using MediaShelf.App.ViewModels;
using MediaShelf.Collecting;
using MediaShelf.Core.Platform;
using MediaShelf.Data;
using MediaShelf.Scanning;

namespace MediaShelf.Tests;

/// <summary>
/// コミケモードの画面（2026-12-15 ユーザー希望「できればコミケモードが欲しいんだ。ツールあたりに。そして、配置図とそのサークルの場所を書き込んだり、
/// そのサークルの作品（pixivやX）を閲覧出来たり、Dlsite等の作品もみたい」）。サークル・配置図・絵は架空で、外へはつながない。
/// </summary>
[Collection(ViewCollection.Name)]
public sealed class ComikePageTests : IDisposable
{
    private readonly TempDirectory _temp = new();

    /// <summary>画面に渡す今日の日付。C109 が始まる前の日に決めておく（本当の日付だと、開催の途中と終わったあとで、はじめに出る日が変わる）。</summary>
    private DateOnly _today = new(2026, 12, 20);

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        _temp.Dispose();
    }

    private sealed class Opened
    {
        public required ComikePage Page { get; init; }
        public required ShellViewModel Shell { get; init; }
        public required Store Store { get; init; }
        public required ComikeFiles Files { get; init; }
        public List<string> Status { get; } = [];
        public List<string> Artists { get; } = [];

        public T Find<T>(string name) where T : class => (T)Page.FindName(name);

        public void Layout(double width = 1200, double height = 800) => UiThread.Layout(Page, width, height);

        /// <summary>日・ホールのタブの数。</summary>
        public int[] Counts(string tabs) => [.. Find<ListBox>(tabs).Items.Cast<ComikeTab>().Select(t => t.Count)];

        public ComikeEntry EntryOf(string place, int day = 1) =>
            Page.Shown.Single(e => e.Circle.Place == place && e.Circle.Day == day);

        public void Scope(string name)
        {
            Find<RadioButton>(name).IsChecked = true;
            Layout();
        }
    }

    /// <param name="scan">ライブラリのフォルダーに作品を置く。置いたら、走査してから開く。</param>
    private async Task<Opened> OpenAsync(bool data = true, bool favorites = true, Action<string>? scan = null)
    {
        var folder = _temp.Combine("collect");
        Directory.CreateDirectory(folder);
        var store = new Store(Path.Combine(folder, "collect.db"));
        if (data)
            DemoComike.Write(store, folder, favorites);
        var database = new CatalogDatabase(_temp.Combine("library.db"));
        database.Migrate();
        var volumes = new FakeVolumeCatalog();
        var library = new LibraryService(new CatalogStore(database), volumes, new DirectoryWalker(new ZipInspector()), new FakeRecycleBin { Holding = _temp.Combine("recycle-bin") });
        if (scan is not null)
        {
            var root = _temp.Combine("E", "Library");
            Directory.CreateDirectory(root);
            volumes.Set("vol-e", _temp.Combine("E"));
            scan(root);
            library.AddRoot(root);
            library.ScanRoot(library.GetRoots().Single());
        }
        var shell = new ShellViewModel(library, new NullOpener(), new Dialogs());
        var status = new List<string>();
        var artists = new List<string>();
        var page = new ComikePage(shell, store, Path.Combine(folder, "comike"), status.Add, () => Task.FromResult<Microsoft.Web.WebView2.Core.CoreWebView2Environment?>(null),
            _ => { }, artists.Add, DemoComike.Thumbnails, () => _today);
        var opened = new Opened { Page = page, Shell = shell, Store = store, Files = new ComikeFiles(Path.Combine(folder, "comike"), ComikePage.DefaultEvent) };
        await page.ReloadAsync();
        opened.Layout();
        Assert.Empty(status);
        page.Tag = (status, artists);
        return opened;
    }

    private static (List<string> Status, List<string> Artists) Said(Opened o) => ((List<string>, List<string>))o.Page.Tag;

    [Fact]
    public void Favorites_AreSplitByDayAndHall_AndFilteredBySearchAndMark() => UiThread.Run(async () =>
    {
        var o = await OpenAsync();
        var all = o.Store.GetComikeFavorites("C109");
        int Of(int day, string? hall = null) => all.Count(f => f.Circle.Day == day && (hall is null || f.Circle.Hall == hall));

        Assert.Equal([all.Count, Of(1), Of(2), Of(3)], o.Counts("DayTabs")); // いちばん左は「すべての日」
        Assert.Equal([Of(1), Of(1, "east123"), Of(1, "east7"), Of(1, "west12"), Of(1, "south12"), Of(1, "company")], o.Counts("HallTabs"));
        Assert.Equal(Of(1), o.Page.Shown.Count);
        Assert.Same(o.Page.Shown[0], o.Page.Selected); // 初めて開いたときは最初のサークルを出す
        Assert.Equal($"C109　お気に入り {all.Count:N0}・カット {Directory.GetFiles(o.Files.CutFolder).Length:N0}", o.Shell.ComikeCountText);

        o.Find<ListBox>("DayTabs").SelectedIndex = 2;
        o.Find<ListBox>("HallTabs").SelectedIndex = 3;
        Assert.Equal(Of(2, "west12"), o.Page.Shown.Count);
        Assert.All(o.Page.Shown, e => Assert.Equal((2, "west12"), (e.Circle.Day, e.Circle.Hall)));

        var must = o.Find<System.Windows.Controls.Primitives.ToggleButton>("OnlyMust");
        must.IsChecked = true;
        must.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
        Assert.Equal(all.Count(f => f is { Priority: ComikePriority.Must, Circle: { Day: 2, Hall: "west12" } }), o.Page.Shown.Count);
        Assert.NotEmpty(o.Page.Shown);
        must.IsChecked = false;
        must.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));

        // 探すと、ほかの日の数も見つかった数になる（全角でも探せる）
        var target = all.First(f => f.Circle is { Day: 3, Hall: "east7" }).Circle;
        o.Page.SearchBox.Text = target.Place.Replace('0', '０');
        for (var i = 0; i < 50 && o.Counts("DayTabs")[1] == Of(1); i++)
            await Task.Delay(50);
        Assert.Equal(all.Count(f => f.Circle.Place == target.Place && f.Circle.Day == 3), o.Counts("DayTabs")[3]);
        Assert.Empty(o.Page.Shown);
        Assert.Equal(Visibility.Visible, o.Find<StackPanel>("EmptyPane").Visibility);
        Assert.Equal("見つかりません", o.Find<TextBlock>("EmptyTitle").Text);
    });

    /// <summary>開催の途中は今日から見せ、終わった日のタブは淡くする。開いたまま日付が変わったら、窓に戻ったときに今日へ移る（2026-12-30 ユーザー希望）。</summary>
    [Fact]
    public void Days_StartFromToday_AndFollowTheDate() => UiThread.Run(async () =>
    {
        _today = new(2026, 12, 30);
        var o = await OpenAsync();
        var tabs = o.Find<ListBox>("DayTabs");
        bool[] Past() => [.. tabs.Items.Cast<ComikeTab>().Select(t => t.IsPast)];
        Assert.Equal(2, tabs.SelectedIndex); // 0 は「すべての日」
        Assert.All(o.Page.Shown, e => Assert.Equal(2, e.Circle.Day));
        Assert.Equal([false, true, false, false], Past());

        _today = new(2026, 12, 31);
        await o.Page.RefreshAsync();
        Assert.Equal(3, tabs.SelectedIndex);
        Assert.All(o.Page.Shown, e => Assert.Equal(3, e.Circle.Day));
        Assert.Equal([false, true, true, false], Past());

        // 終わったら、どの日も淡くしない。自分で選んだ「すべての日」は、日付が変わってもそのまま
        tabs.SelectedIndex = 0;
        _today = new(2027, 1, 1);
        await o.Page.RefreshAsync();
        Assert.Equal(0, tabs.SelectedIndex);
        Assert.Equal([false, false, false, false], Past());
    });

    [Fact]
    public void Mark_AddsAndRemovesTheFavorite_AndKeepsTheMemo() => UiThread.Run(async () =>
    {
        var o = await OpenAsync();
        o.Scope("ShowEverything");
        var entry = o.Page.Shown.First(e => !e.IsFavorite && !e.IsKnown);
        var before = o.Store.GetComikeFavorites("C109").Count;
        o.Page.Select(entry);
        Assert.Equal(Visibility.Collapsed, o.Find<StackPanel>("MemoPane").Visibility); // メモはお気に入りに付ける

        o.Page.SetPriority(entry, ComikePriority.Must);
        Assert.Equal(ComikePriority.Must, o.Store.GetComikeFavorites("C109").Single(f => f.Circle.Id == entry.Circle.Id).Priority);
        Assert.Equal("◎", entry.Mark);
        Assert.Equal($"お気に入り {before + 1:N0}", o.Find<RadioButton>("ShowFavorites").Content);

        o.Find<TextBox>("MemoBox").Text = "架空の新刊 500 円";
        o.Page.Select(o.Page.Shown.First(e => e != entry)); // ほかを選ぶとしまう
        Assert.Equal("架空の新刊 500 円", o.Store.GetComikeFavorites("C109").Single(f => f.Circle.Id == entry.Circle.Id).Memo);
        o.Page.SetPriority(entry, ComikePriority.Maybe); // 印を変えてもメモは残る
        Assert.Equal(("架空の新刊 500 円", ComikePriority.Maybe), o.Store.GetComikeFavorites("C109").Where(f => f.Circle.Id == entry.Circle.Id).Select(f => (f.Memo, f.Priority)).Single());

        var plain = o.Page.Shown.First(e => e.IsFavorite && string.IsNullOrEmpty(e.Memo) && string.IsNullOrEmpty(e.Buys));
        o.Page.SetPriority(plain, null);
        Assert.DoesNotContain(o.Store.GetComikeFavorites("C109"), f => f.Circle.Id == plain.Circle.Id);
        Assert.False(plain.IsFavorite);
    });

    [Fact]
    public void Buys_AreAddedUp_AndVisitedCirclesCanBeHidden() => UiThread.Run(async () =>
    {
        var o = await OpenAsync();
        ComikeFavorite Saved(ComikeEntry e) => o.Store.GetComikeFavorite("C109", e.Circle.Id)!;
        foreach (var e in o.Page.Shown.Where(e => e.Buys is not null || e.IsVisited).ToList())
        {
            o.Store.SetComikeBuys("C109", e.Circle.Id, null);
            o.Store.SetComikeVisited("C109", e.Circle.Id, false);
        }
        await o.Page.ReloadAsync();
        var (first, second) = (o.Page.Shown[0], o.Page.Shown[1]);
        Assert.DoesNotContain("買うもの", o.Find<TextBlock>("ShownText").Text);
        Assert.Equal((true, first.Memo), (first.Memo is { Length: > 0 }, first.NoteText)); // 買うものがなければメモ、それもなければジャンル
        Assert.Contains(o.Page.Shown, e => e.Memo is null && e.NoteText == e.Circle.Genre);

        o.Page.Select(first);
        o.Find<TextBox>("BuysBox").Text = "新刊セット 1500\n既刊 500×2\n無料配布";
        Assert.Equal("合計 2,500 円（値段なし 1）", o.Find<TextBlock>("BuysTotal").Text);
        o.Page.Select(second); // ほかを選ぶとしまう
        Assert.Equal("新刊セット 1500\n既刊 500×2\n無料配布", Saved(first).Buys);
        Assert.Equal("新刊セット ほか 2 つ　2,500 円", first.NoteText);
        Assert.Equal("", o.Find<TextBox>("BuysBox").Text);
        Assert.EndsWith("買うもの 2,500 円", o.Find<TextBlock>("ShownText").Text);

        // 右の欄の「回った」は、選んでいるサークルのもの。もう一度押すと外れる
        o.Page.Select(first);
        var visited = o.Find<System.Windows.Controls.Primitives.ToggleButton>("VisitedButton");
        visited.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
        Assert.Equal((true, true, "✓ 回った"), (first.IsVisited, Saved(first).VisitedAt is not null, visited.Content));
        Assert.EndsWith("回った 1", o.Find<TextBlock>("ShownText").Text);
        var all = o.Page.Shown.Count;
        o.Find<System.Windows.Controls.Primitives.ToggleButton>("OnlyNotVisited").IsChecked = true;
        o.Find<System.Windows.Controls.Primitives.ToggleButton>("OnlyNotVisited").RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
        Assert.Equal((all - 1, false), (o.Page.Shown.Count, o.Page.Shown.Contains(first)));
        o.Page.SetVisited(first, false);
        Assert.Equal((all, null), (o.Page.Shown.Count, Saved(first).VisitedAt));
    });

    /// <summary>完売で買えなかったものは合計に入れず、「残りは完売」で回ったことにする。</summary>
    [Fact]
    public void SoldOutItems_AreLeftOut_AndTheRestCanBeSoldOutAtOnce() => UiThread.Run(async () =>
    {
        var o = await OpenAsync();
        var entry = o.Page.Shown.First(e => e.IsFavorite && !e.IsVisited);
        o.Page.Select(entry);
        o.Page.SetBuys(entry, "新刊セット 1500\n既刊 500×2\nしおり 300");
        var rest = o.Find<Button>("RestSoldOut");
        Assert.Equal(("全部完売", Visibility.Visible), (rest.Content, rest.Visibility));
        o.Page.SetBuys(entry, ComikeBuys.WithBought(ComikeBuys.WithSoldOut(entry.Buys, 0, true), 2, true));
        Assert.Equal(("残りは完売", "合計 1,300 円（完売 1）", "代金 1,000 円"), (rest.Content, o.Find<TextBlock>("BuysTotal").Text, o.Find<TextBlock>("ChangeText").Text));
        Assert.Equal([(false, true), (false, false), (true, false)], o.Find<ItemsControl>("BuyChecks").Items.Cast<ComikeCheck>().Select(c => (c.Done, c.SoldOut)));
        Assert.Equal("既刊 ほか 1 つ　1,300 円", entry.NoteText);

        rest.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
        Assert.Equal(("✕ 新刊セット 1500\n✕ 既刊 500×2\n✓ しおり 300", true, Visibility.Collapsed), (entry.Buys, entry.IsVisited, rest.Visibility));
        o.Page.SetBuys(entry, "✕ 新刊セット 1500");
        Assert.Equal(("完売　新刊セット", "合計 0 円（完売 1）"), (entry.NoteText, o.Find<TextBlock>("BuysTotal").Text));
    });

    [Fact]
    public void MissedItems_CanBeNotedForMailOrder_AndAreShownTogether() => UiThread.Run(async () =>
    {
        var o = await OpenAsync();
        void Press(string name) => o.Find<Button>(name).RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
        var entry = o.Page.Shown.First(e => e.IsFavorite && !e.IsVisited);
        o.Page.Select(entry);
        o.Page.SetBuys(entry, "");
        Assert.Equal(("あとで通販で買う", Visibility.Visible, Visibility.Collapsed), (o.Find<Button>("RestMail").Content, o.Find<Button>("RestMail").Visibility, o.Find<StackPanel>("MailPane").Visibility));
        o.Page.SetBuys(entry, "✓ しおり 300\n✕ 新刊セット 1500\n既刊 500×2");
        Press("RestMail");
        Assert.Equal(("✓ しおり 300\n〒 新刊セット 1500\n〒 既刊 500×2", true, "しおり　300 円　通販 2"), (entry.Buys, entry.IsVisited, entry.NoteText));
        Assert.Equal(("合計 300 円　通販 2 つ 2,500 円", Visibility.Collapsed, Visibility.Visible, 3), (o.Find<TextBlock>("BuysTotal").Text, o.Find<Button>("RestMail").Visibility, o.Find<StackPanel>("MailPane").Visibility, o.Find<ItemsControl>("MailButtons").Items.Count));
        o.Page.SetBuys(entry, "✓〒 新刊セット 1500");
        Assert.Equal(("通販（注文済み）　新刊セット　1,500 円", "通販 1 つ 1,500 円（注文済み 1）"), (entry.NoteText, o.Find<TextBlock>("BuysTotal").Text));

        var (only, days) = (o.Find<System.Windows.Controls.Primitives.ToggleButton>("OnlyMail"), o.Find<ListBox>("DayTabs"));
        var day = days.SelectedIndex;
        only.IsChecked = true;
        only.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
        Assert.Equal(0, days.SelectedIndex); // どの日のものもまとめて
        Assert.Contains(entry, o.Page.Shown);
        Assert.All(o.Page.Shown, e => Assert.Contains("〒", e.Buys));
        only.IsChecked = false;
        only.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
        Assert.Equal(day, days.SelectedIndex);
    });

    /// <summary>完売だったものは、委託先を出し、あとで手に入ったら「入手できた」にできる。</summary>
    [Fact]
    public void MissedItems_ShowWhereTheyAreSold_AndCanBeMarkedAsObtained() => UiThread.Run(async () =>
    {
        var o = await OpenAsync();
        var entry = o.Page.Shown.First(e => e.IsFavorite && !e.IsVisited);
        o.Page.Select(entry);
        o.Page.SetBuys(entry, "新刊セット 1500 https://example.com/item/1\nしおり 300");
        List<ComikeCheck> Rows() => [.. o.Find<ItemsControl>("BuyChecks").Items.Cast<ComikeCheck>()];
        var (pane, total) = (o.Find<StackPanel>("MailPane"), o.Find<TextBlock>("BuysTotal"));
        Assert.Equal([("新刊セット", true, false), ("しおり", false, false)], Rows().Select(r => (r.Name, r.HasUrl, r.Missed)));
        Assert.Equal(Visibility.Collapsed, pane.Visibility);

        o.Page.SetBuys(entry, ComikeBuys.WithSoldOut(entry.Buys, 0, true));
        Assert.Equal((Visibility.Visible, true, "合計 300 円（完売 1）"), (pane.Visibility, Rows()[0].Missed, total.Text));
        var links = o.Find<ItemsControl>("MailButtons").Items.Cast<ComikeSite>().ToList();
        var shop = entry.Circle.Works.Where(w => Comike.IsShop(w.Site)).Select(w => w.Url).ToList();
        Assert.Equal(shop, links.Take(shop.Count).Select(l => l.Url)); // 一覧に載っている商品のページを先に
        Assert.Equal(["BOOTH で探す", "メロンブックスで探す", "とらのあなで探す"], links.Skip(shop.Count).Select(l => l.Label));

        o.Page.SetBuys(entry, ComikeBuys.WithGot(entry.Buys, 0, true));
        Assert.Equal((Visibility.Collapsed, true, true, "合計 300 円　入手できた 1"), (pane.Visibility, Rows()[0].Done, Rows()[0].Got, total.Text));
        Assert.Equal("✓✕ 新刊セット 1500 https://example.com/item/1\nしおり 300", entry.Buys);
        o.Page.SetBuys(entry, "✓✕〒 新刊セット 1500");
        Assert.Equal("入手済み　新刊セット", entry.NoteText);
        var only = o.Find<System.Windows.Controls.Primitives.ToggleButton>("OnlyMail");
        only.IsChecked = true;
        only.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
        Assert.DoesNotContain(entry, o.Page.Shown); // 届いたものは「通販で買う」に出さない
    });

    [Fact]
    public void BoughtItemsAndTheBudget_ShowWhatIsLeft() => UiThread.Run(async () =>
    {
        var o = await OpenAsync();
        foreach (var e in o.Page.Shown.Where(e => e.Buys is not null || e.IsVisited).ToList())
        {
            o.Store.SetComikeBuys("C109", e.Circle.Id, null);
            o.Store.SetComikeVisited("C109", e.Circle.Id, false);
        }
        await o.Page.ReloadAsync();
        var (first, second) = (o.Page.Shown[0], o.Page.Shown[1]);
        o.Page.SetBuys(second, "色紙 3000");
        o.Page.Select(first);
        o.Page.SetBuys(first, "新刊セット 1500\n既刊 500×2");
        o.Find<TextBox>("PaidBox").Text = "５，０００円";
        Assert.Equal("おつり 2,500 円", o.Find<TextBlock>("ChangeText").Text);
        o.Page.SetBuys(first, ComikeBuys.WithBought(first.Buys, 0, true));
        Assert.Equal(("おつり 4,000 円", "✓ 新刊セット 1500\n既刊 500×2"), (o.Find<TextBlock>("ChangeText").Text, first.Buys)); // まだの分だけを払う
        o.Find<TextBox>("PaidBox").Text = "600";
        Assert.Equal("あと 400 円", o.Find<TextBlock>("ChangeText").Text);
        o.Page.Select(second);
        Assert.Equal(("", "代金 3,000 円"), (o.Find<TextBox>("PaidBox").Text, o.Find<TextBlock>("ChangeText").Text)); // 前のサークルで出した金額は残さない
        o.Page.Select(first);

        void Click(string name) => o.Find<System.Windows.Controls.Primitives.ButtonBase>(name).RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
        Click("PlanButton");
        ComikeDayBudget Day1() => o.Find<ItemsControl>("Budgets").Items.Cast<ComikeDayBudget>().First();
        Assert.Equal((Visibility.Visible, Visibility.Collapsed), (o.Find<Border>("PlanPane").Visibility, o.Find<Border>("DetailPane").Visibility));
        Assert.Equal("これから買うもの 4,000 円　使った 1,500 円", Day1().Summary);
        Day1().Budget = "5000";
        Assert.Equal(("500 円 足りません", true, "5000"), (Day1().Rest, Day1().IsShort, o.Store.GetComikePlan("C109")["budget:1"]));
        // 回ったのに買えなかった既刊の分は、もう要らない
        o.Page.SetVisited(first, true);
        Assert.Equal(("これから買うもの 3,000 円　使った 1,500 円", "全部買っても 500 円 残ります", false), (Day1().Summary, Day1().Rest, Day1().IsShort));

        var items = o.Find<ItemsControl>("ItemChecks");
        Assert.StartsWith("持ち物　1 / ", o.Find<TextBlock>("ItemsHead").Text);
        o.Find<System.Windows.Controls.Primitives.ToggleButton>("ItemsEdit").IsChecked = true;
        Click("ItemsEdit");
        o.Find<TextBox>("ItemsBox").Text = "水\r\n✓ カイロ\r\n";
        o.Find<System.Windows.Controls.Primitives.ToggleButton>("ItemsEdit").IsChecked = false;
        Click("ItemsEdit");
        Assert.Equal([new(0, "水", "", false), new(1, "カイロ", "", true)], items.Items.Cast<ComikeCheck>());
        Assert.Equal("水\n✓ カイロ", o.Store.GetComikePlan("C109")["items"]);
        Click("PlanButton");
        Assert.Equal(Visibility.Collapsed, o.Find<Border>("PlanPane").Visibility);
    });

    [Fact]
    public void Bulk_AddsTheCirclesFoundByName() => UiThread.Run(async () =>
    {
        var o = await OpenAsync();
        var had = o.Store.GetComikeFavorites("C109").Select(f => f.Circle.Id).ToHashSet();
        o.Page.ShowSample("bulk", null);
        await o.Page.BulkTask;
        o.Layout();
        Assert.Equal((Visibility.Visible, Visibility.Collapsed), (o.Find<Border>("BulkPane").Visibility, o.Find<Border>("DetailPane").Visibility));
        var lines = o.Find<ItemsControl>("BulkLines").Items.Cast<ComikeBulkLine>().ToList();
        Assert.Equal(("もう入っています", "見つかりません"), (lines[2].Note, lines[^1].Note));
        var fresh = lines.Take(2).SelectMany(l => l.Picks).Where(p => p.IsChecked).Select(p => p.Entry.Circle.Id).ToList();
        Assert.Equal(2, fresh.Count);
        o.Find<RadioButton>("BulkMaybe").IsChecked = true;
        o.Find<Button>("BulkSave").RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
        await o.Page.BulkTask;
        var now = o.Store.GetComikeFavorites("C109");
        Assert.Equal(fresh.Order(), now.Where(f => !had.Contains(f.Circle.Id)).Select(f => f.Circle.Id).Order());
        Assert.All(now.Where(f => fresh.Contains(f.Circle.Id)), f => Assert.Equal(ComikePriority.Maybe, f.Priority));
        Assert.All(o.Find<ItemsControl>("BulkLines").Items.Cast<ComikeBulkLine>().Take(3), l => Assert.Equal("もう入っています", l.Note));
    });

    [Fact]
    public void Companies_AreInTheirOwnHall_WithoutAMap() => UiThread.Run(async () =>
    {
        var o = await OpenAsync();
        o.Scope("ShowEverything");
        o.Page.ShowSample("company", null);
        o.Layout();
        var companies = o.Page.Shown;
        Assert.Equal(24, companies.Count(e => e.Circle.Day == 1));
        Assert.All(companies, e => Assert.True(ComikeCompanies.IsCompany(e.Circle)));
        Assert.False(o.Find<Button>("HallButton").IsEnabled);
        Assert.Equal(Visibility.Collapsed, o.Find<Button>("ArtistButton").Visibility);
        Assert.DoesNotContain(o.Find<ItemsControl>("SiteButtons").Items.Cast<ComikeSite>(), s => s.Label is "公式カタログ" or "コミケラボ");

        o.Page.ShowSample("company-map", null);
        o.Layout();
        Assert.Equal("企業ブースの地図はありません", o.Find<TextBlock>("EmptyTitle").Text);
        Assert.Equal((Visibility.Visible, Visibility.Collapsed), (o.Find<FrameworkElement>("EmptyPane").Visibility, o.Find<FrameworkElement>("EmptyFetch").Visibility));
    });

    [Fact]
    public void MenuPicture_IsRead_AndThePickedItemsGoToTheBuys() => UiThread.Run(async () =>
    {
        if (WindowsTextReader.Create() is null)
            return; // 日本語の読み取りが入っていない PC
        var o = await OpenAsync();
        o.Page.ShowSample("menutext", null);
        await o.Page.MenuTextTask;
        o.Layout();
        Assert.Equal(DemoComike.MenuItems, o.Page.MenuPickList.Select(p => (p.Name, int.Parse(p.Price))));
        var add = o.Find<Button>("MenuPicksAdd");
        Assert.False(add.IsEnabled);
        o.Page.MenuPickList[0].IsChecked = o.Page.MenuPickList[2].IsChecked = true;
        o.Page.MenuPickList[2].Name = "直した名前";
        o.Page.MenuPickList[2].Price = "１,２００円";
        Assert.Equal("2 つを買うものに入れる", add.Content);
        var before = o.Page.Selected!.Buys;
        add.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
        Assert.Equal($"{before}\n{DemoComike.MenuItems[0].Name} {DemoComike.MenuItems[0].Price}\n直した名前 1200", o.Page.Selected.Buys);
        Assert.Equal(o.Page.Selected.Buys, o.Store.GetComikeFavorite("C109", o.Page.Selected.Circle.Id)!.Buys);
        Assert.Equal(Visibility.Collapsed, o.Find<Border>("MenuTextPane").Visibility);

        // もう一度読んで同じものを選んでも、2 度は入らない。名前を消したものは数えない
        var once = o.Page.Selected.Buys;
        o.Find<Button>("ReadMenuButton").RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
        await o.Page.MenuTextTask;
        o.Page.MenuPickList[0].IsChecked = o.Page.MenuPickList[1].IsChecked = true;
        o.Page.MenuPickList[1].Name = " ";
        Assert.Equal("1 つを買うものに入れる", add.Content);
        add.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
        Assert.Equal(once, o.Page.Selected.Buys);
        Assert.Contains("もう入っています", Said(o).Status[^1]);
    });

    [Fact]
    public void Route_NumbersTheCirclesStillToVisit_AndGoesOnFromTheLastOne() => UiThread.Run(async () =>
    {
        var o = await OpenAsync();
        o.Page.ShowSample("route", null);
        o.Layout();
        await o.Page.RouteTask;
        ComikeEntry[] Numbered() => [.. o.Page.Shown.Where(e => e.RouteNumber is not null).OrderBy(e => e.RouteNumber)];
        var before = Numbered();
        Assert.Equal(o.Page.Shown.Where(e => e.IsFavorite && !e.IsVisited).Select(e => e.Circle.Id).Order(), before.Select(e => e.Circle.Id).Order());
        Assert.True(before.Length > 4);
        Assert.Equal(Enumerable.Range(1, before.Length).Select(i => (int?)i), before.Select(e => e.RouteNumber));
        var musts = before.Count(e => e.Priority == ComikePriority.Must);
        Assert.All(before.Take(musts), e => Assert.Equal(ComikePriority.Must, e.Priority)); // 本命が先
        Assert.Equal(before, o.Find<ListBox>("MapList").Items.Cast<ComikeEntry>().Take(before.Length));

        // 回ると番号が 1 つ減り、そこから先を並べ直す
        o.Page.SetVisited(before[0], true);
        await o.Page.RouteTask;
        Assert.Equal((before.Length - 1, null), (Numbered().Length, before[0].RouteNumber));
        Assert.All(Numbered(), e => Assert.StartsWith("約 ", e.LegText));

        // 「次はここへ」
        var far = Numbered()[^1];
        var button = new Button { DataContext = far };
        button.Click += (s, e) => typeof(ComikePage).GetMethod("OnRouteFirst", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.Invoke(o.Page, [s, e]);
        button.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
        await o.Page.RouteTask;
        Assert.Equal(1, far.RouteNumber);

        // 一覧に戻ると、番号は消える
        o.Page.ShowSample("cuts", null);
        await o.Page.RouteTask;
        o.Find<System.Windows.Controls.Primitives.ToggleButton>("RouteMode").IsChecked = false;
        o.Page.ShowSample("map", null);
        await o.Page.RouteTask;
        Assert.Empty(Numbered());
    });

    [Fact]
    public void AllDays_ListsEveryDay_AndTheMapPicksOneDayUntilYouComeBack() => UiThread.Run(async () =>
    {
        var o = await OpenAsync();
        var all = o.Store.GetComikeFavorites("C109");
        var days = o.Find<ListBox>("DayTabs");
        ComikeTab Picked() => (ComikeTab)days.SelectedItem;

        days.SelectedIndex = 0;
        o.Layout();
        Assert.Equal((all.Count, "すべての日"), (o.Page.Shown.Count, Picked().Text));
        Assert.Equal(all.Count, o.Counts("HallTabs")[0]);
        var rows = o.Find<ListBox>("Cards").Items.Cast<object>().ToList();
        Assert.Equal(all.Select(f => f.Circle.Day).Distinct().Count(), rows.OfType<ComikeDayRow>().Count()); // 日ごとに見出しで区切る
        Assert.StartsWith("1日目", Assert.IsType<ComikeDayRow>(rows[0]).Text);
        Assert.Equal(o.Page.Shown.Select(e => e.Circle.Day).Order(), o.Page.Shown.Select(e => e.Circle.Day));
        Assert.Equal(o.Page.Shown, rows.OfType<ComikeEntry>()); // 1 サークル 1 行

        // 図は 1 日ずつ。戻ると「すべての日」のまま
        var last = o.Page.Shown.Last(e => e.Circle.Day == 3);
        o.Page.Select(last);
        o.Page.ShowSample("map", null);
        o.Layout();
        Assert.Equal((3, last.Circle.Hall), (Picked().Day, ((ComikeTab)o.Find<ListBox>("HallTabs").SelectedItem).Key));
        o.Page.ShowSample("cuts", null);
        Assert.Equal(0, Picked().Day);

        // 図の中で日を選んだら、その日のまま
        o.Page.ShowSample("map", null);
        days.SelectedIndex = 2;
        o.Page.ShowSample("cuts", null);
        Assert.Equal(2, Picked().Day);
        Assert.All(o.Page.Shown, e => Assert.Equal(2, e.Circle.Day));
    });

    [Fact]
    public void Map_ShowsTheHallOfTheSelectedCircle_AndFollowsTheSelection() => UiThread.Run(async () =>
    {
        var o = await OpenAsync();
        o.Find<ListBox>("DayTabs").SelectedIndex = 2;
        var west = o.Page.Shown.First(e => e.Circle.Hall == "west12");
        o.Page.Select(west);
        o.Page.ShowSample("map", null);
        o.Layout();

        // 1 枚の図は 1 つのホールなので、「すべて」から選んだサークルのホールに替わる
        Assert.Equal("west12", ((ComikeTab)o.Find<ListBox>("HallTabs").SelectedItem).Key);
        Assert.All(o.Page.Shown, e => Assert.Equal("west12", e.Circle.Hall));
        Assert.Equal(Visibility.Visible, o.Find<Border>("MapPane").Visibility);
        var map = o.Find<ComikeMapView>("Map");
        Assert.True(map.ActualWidth > 400);

        // ほかのホールのサークルの場所を見る：日もホールも替わり、大きく出す
        var zoom = map.Zoom;
        o.Page.ShowSample("map-zoom", o.Store.GetComikeFavorites("C109").First(f => f.Circle is { Day: 3, Hall: "south12" }).Circle.Place);
        Assert.Equal("south12", ((ComikeTab)o.Find<ListBox>("HallTabs").SelectedItem).Key);
        Assert.True(map.Zoom > zoom);
        Assert.True(map.ShowsNumbers);
    });

    [Fact]
    public void Slots_ShowWorksUntilYouPutPicturesIn() => UiThread.Run(async () =>
    {
        var o = await OpenAsync();
        var entry = o.Page.Shown.First(e => !o.Files.HasCut(e.Circle.Id) && o.Files.PicturesOf(ComikePictureKind.Sample, e.Circle.Id).Count == 0 && e.Circle.Works.Any(w => !Comike.IsShop(w.Site)));
        o.Page.Select(entry);
        Assert.Equal(["カット", "お品書き", "新刊", "サンプル"], entry.Slots.Select(s => s.Label));
        var (cut, sample) = (entry.SlotOf(ComikePictureKind.Cut)!, entry.SlotOf(ComikePictureKind.Sample)!);
        await ShownAsync(sample);
        Assert.Equal(("作品", 0), (sample.Badge, sample.Count)); // サンプルの代わりの、作品の絵
        Assert.Null(cut.Image); // カットの代わりは出さない
        Assert.Equal(Visibility.Visible, cut.EmptyVisibility);

        Assert.True(await o.Page.SetCutAsync(entry.Circle, Picture(3000, 1500))); // 大きい絵は縮めてしまう
        Assert.True(await o.Page.AddPicturesAsync(entry, [(ComikePictureKind.Sample, Picture(400, 600)), (ComikePictureKind.Sample, Picture(400, 600))], "https://x.com/fic/status/123456789"));
        await ShownAsync(cut);
        await ShownAsync(sample);
        Assert.Equal(("", 1), (cut.Badge, cut.Count));
        Assert.Equal(("2 枚", 2, null), (sample.Badge, sample.Count, sample.Work));
        Assert.Contains("サンプル 2 枚を保存しました", Said(o).Status.Last());
        Assert.Equal("https://x.com/fic/status/123456789", o.Files.SourceOf(o.Files.PicturesOf(ComikePictureKind.Sample, entry.Circle.Id)[1]));
        Assert.True(o.Files.HasSource("123456789"));
        Assert.NotNull(o.Find<Image>("CutImage").Source);
        using (var file = File.OpenRead(o.Files.CutPath(entry.Circle.Id)))
            Assert.Equal((1600, 800), BitmapDecoder.Create(file, BitmapCreateOptions.None, BitmapCacheOption.OnLoad).Frames[0] is var f ? (f.PixelWidth, f.PixelHeight) : default);
        Assert.Null(ComikeCuts.Decode([1, 2, 3]));
        Assert.Null(ComikeCuts.Decode(Png(Picture(16, 16)))); // アイコンなどの小さな絵
    });

    /// <summary>R-18 の作品の絵は設定の「ぼかし」に従う。保存したカットはぼかさない。</summary>
    [Fact]
    public void AdultWorks_AreBlurred_WhenBlurIsOn() => UiThread.Run(async () =>
    {
        var o = await OpenAsync();
        o.Scope("ShowEverything");
        var entry = o.Page.Shown.First(e => e.Circle.Works.FirstOrDefault(w => !Comike.IsShop(w.Site)) is { Adult: true } && o.Files.PicturesOf(ComikePictureKind.Sample, e.Circle.Id).Count == 0);
        var adult = entry.SlotOf(ComikePictureKind.Sample)!;
        await ShownAsync(adult);
        Assert.Equal(o.Shell.BlurEnabled, adult.IsBlurred);
        var hidden = o.Page.Shown[^1].SlotOf(ComikePictureKind.Sample)!;
        Assert.False(hidden.HasImage); // まだ画面に出ていないもの
        o.Shell.BlurEnabled = !o.Shell.BlurEnabled;
        Assert.Equal(o.Shell.BlurEnabled, adult.IsBlurred);
        o.Shell.BlurEnabled = true;
        Assert.True(adult.IsBlurred);
        await Task.Delay(200);
        Assert.False(hidden.HasImage); // ぼかしを変えても、出ていないものまで読みに行かない
        await o.Page.AddPicturesAsync(entry, [(ComikePictureKind.Cut, Picture(200, 280)), (ComikePictureKind.Menu, Picture(200, 280)), (ComikePictureKind.New, Picture(200, 280))]);
        foreach (var slot in entry.Slots.Take(3))
            await ShownAsync(slot);
        Assert.Equal([false, false, entry.Circle.Adult], entry.Slots.Take(3).Select(s => s.IsBlurred)); // カットとお品書きは、字を読むものなのでぼかさない
    });

    /// <summary>1 日 1 万サークルを送っても、絵を持ち続けるのは決めた数まで（古いものから手放す）。</summary>
    [Fact]
    public void Pictures_AreReleased_AfterManyCards() => UiThread.Run(async () =>
    {
        var o = await OpenAsync(favorites: false);
        o.Find<RadioButton>("ShowEverything").IsChecked = true;
        var entries = o.Page.Shown.Where(e => e.Circle.Works.Any(w => !Comike.IsShop(w.Site))).Skip(200).Take(ComikePage.MostPictures + 20).Select(e => e.SlotOf(ComikePictureKind.Sample)!).ToList();
        Assert.Equal(ComikePage.MostPictures + 20, entries.Count);
        foreach (var part in entries.Chunk(40))
        {
            foreach (var entry in part)
                _ = entry.Image;
            for (var i = 0; i < 200 && !part.All(e => e.HasImage); i++)
                await Task.Delay(10);
        }
        Assert.True(entries[^1].HasImage);
        Assert.False(entries[0].HasImage);
        Assert.InRange(o.Page.Shown.Sum(e => e.MadeSlots.Count(s => s.HasImage)), 200, ComikePage.MostPictures);
    });

    [Theory]
    [InlineData("2026-12-20", 2)] // 始まる前は、取り込んだ日から見せる
    [InlineData("2026-12-31", 3)] // 開催中は、その日
    public void Import_ReadsThePdf_WithMarksAndDays(string today, int day) => UiThread.Run(async () =>
    {
        _today = DateOnly.Parse(today, System.Globalization.CultureInfo.InvariantCulture);
        var o = await OpenAsync(favorites: false);
        Assert.Equal(Visibility.Collapsed, o.Find<StackPanel>("EmptyPane").FindName("EmptyImport") is Button b ? b.Visibility : Visibility.Hidden); // 一覧はあるので、ふつうの空の案内
        var circles = o.Files.LoadCircles();
        var must = circles.First(c => c is { Day: 2, Hall: "east7" });
        var want = circles.First(c => c is { Day: 2, Hall: "west12" });
        var pdf = _temp.Combine("お気に入り.pdf");
        WriteFavorites(pdf, [$"東7ホール", "2日目（12/30 水）", "#1", "◎", must.Place, must.Name, "#2", "○", want.Place, want.Name], [must.Id, want.Id, 12345]);

        await o.Page.ImportAsync([pdf]);

        Assert.Equal([(must.Id, ComikePriority.Must), (want.Id, ComikePriority.Want)], o.Store.GetComikeFavorites("C109").Select(f => (f.Circle.Id, f.Priority)));
        Assert.Equal([2, 0, 2, 0], o.Counts("DayTabs"));
        Assert.Equal(day, ((ComikeTab)o.Find<ListBox>("DayTabs").SelectedItem).Day);
        Assert.Contains("2 件読みました", Said(o).Status.Last());
        Assert.Contains("1 件は今の一覧にありません", Said(o).Status.Last());
        Assert.Equal(Visibility.Visible, o.Find<Border>("RegisterBar").Visibility);

        // もう一度入れても増えない。コミケラボのものでない PDF・PDF でないファイルは何も変えない
        await o.Page.ImportAsync([pdf]);
        Assert.Contains("新しく入れたもの 0 件", Said(o).Status.Last());
        WriteFavorites(_temp.Combine("ほか.pdf"), ["架空の文書"], []);
        await o.Page.ImportAsync([_temp.Combine("ほか.pdf")]);
        Assert.Contains("コミケラボのお気に入りの PDF ではない", Said(o).Status.Last());
        Assert.Equal(2, o.Store.GetComikeFavorites("C109").Count);
    });

    [Fact]
    public void Empty_ExplainsHowToStart() => UiThread.Run(async () =>
    {
        var o = await OpenAsync(data: false);
        // 回の名前（ほかの催しへの切り替え）だけは、いつも出す
        Assert.Equal((Visibility.Visible, Visibility.Collapsed, Visibility.Collapsed, Visibility.Collapsed, Visibility.Collapsed),
            (o.Find<StackPanel>("EmptyPane").Visibility, o.Find<ListBox>("DayTabs").Visibility, o.Find<Border>("ModeButtons").Visibility, o.Find<Border>("DetailPane").Visibility, o.Find<WrapPanel>("FilterPanel").Visibility));
        Assert.Equal(Visibility.Visible, o.Find<Button>("EmptyImport").Visibility);
    });

    [Fact]
    public void Register_AddsTheArtistsWithDayTags_ThenHidesTheBar() => UiThread.Run(async () =>
    {
        var o = await OpenAsync();
        var missing = o.Store.GetComikeFavorites("C109").Where(f => f.CreatorId is null && !ComikeCompanies.IsCompany(f.Circle)).ToList(); // 企業は作者ではない
        Assert.NotEmpty(missing);
        var bar = o.Find<Border>("RegisterBar");
        Assert.Equal(Visibility.Visible, bar.Visibility);
        Assert.Contains($"{missing.Count:N0} サークル", o.Find<TextBlock>("RegisterText").Text);

        o.Find<Button>("RegisterButton").RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
        for (var i = 0; i < 100 && Said(o).Status.Count == 0; i++)
            await Task.Delay(50);

        Assert.Equal(Visibility.Collapsed, bar.Visibility);
        Assert.Contains("作者別に", Said(o).Status.Last());
        var creators = o.Store.GetCreators().ToDictionary(c => c.Id);
        Assert.All(o.Store.GetComikeFavorites("C109").Where(f => ComikeCompanies.IsCompany(f.Circle)), f => Assert.Null(f.CreatorId));
        Assert.All(o.Store.GetComikeFavorites("C109").Where(f => !ComikeCompanies.IsCompany(f.Circle)), f => Assert.Contains($"C109-{f.Circle.Day}日目", creators[f.CreatorId!.Value].Tags));
        Assert.DoesNotContain(creators.Values, c => c.Favorite); // 作者のお気に入りは付けない（2026-12-19）
    });

    [Fact]
    public void Parts_MoveToTheSearchBar() => UiThread.Run(async () =>
    {
        var o = await OpenAsync();
        var (box, search) = (new ContentControl(), new ContentControl());
        o.Page.PlaceParts(box, search);
        o.Page.PlaceParts(box, search); // 何度呼んでもよい
        Assert.Same(o.Page.SearchBox, box.Content);
        Assert.Same(o.Find<DockPanel>("TopBar"), search.Content);
        var (otherBox, otherSearch) = (new ContentControl(), new ContentControl());
        o.Page.PlaceParts(otherBox, otherSearch);
        Assert.Null(box.Content);
        Assert.Null(search.Content);
        Assert.NotNull(otherBox.Content);
        Assert.NotNull(otherSearch.Content);
    });

    /// <summary>一覧は 2 カラム：左に細い一覧、右に選んだサークルの詳しい欄（2026-12-29 ユーザー希望）。</summary>
    [Fact]
    public void List_IsNarrow_AndTheDetailTakesTheRest() => UiThread.Run(async () =>
    {
        var o = await OpenAsync();
        var (cards, detail, note, name) = (o.Find<ListBox>("Cards"), o.Find<Border>("DetailPane"), o.Find<StackPanel>("NotePane"), o.Find<StackPanel>("NamePane"));
        o.Layout(1600, 900);
        Assert.Equal(o.Page.Shown, cards.Items.Cast<object>().OfType<ComikeEntry>()); // 広くても 1 列
        Assert.Same(o.Page.Shown[0], o.Page.Selected); // はじめから先頭を出す
        Assert.InRange(cards.ActualWidth, 270, 420);
        Assert.True(detail.ActualWidth > cards.ActualWidth * 2);
        Assert.Equal((true, Visibility.Collapsed), (o.Page.IsWide, o.Find<Button>("DetailClose").Visibility)); // いつも出しているので、閉じるボタンはない
        Assert.Same(o.Find<StackPanel>("ActPane"), note.Parent); // 買うもの・リンク・メモは右にまとめる
        var columns = o.Page.WorkColumns;

        o.Page.Select(o.Page.Shown[1]);
        Assert.Equal(o.Page.Shown[1].Name, o.Find<TextBlock>("NameText").Text);

        o.Layout(760, 640); // 狭い窓では、右の欄を縦に 1 列
        Assert.False(o.Page.IsWide);
        Assert.Equal((3, true, false), (o.Page.WorkColumns, columns >= 3, o.Page.HasRowMarks));
        Assert.Same(o.Find<Grid>("DetailGrid"), note.Parent);
        Assert.Same(o.Find<Grid>("HeadPane"), name.Parent);
        o.Layout(1600, 900);
        Assert.Same(o.Find<StackPanel>("HeadText"), name.Parent);

        o.Page.ShowSample("map", null); // 地図では、真ん中を広く
        o.Layout(1600, 900);
        Assert.True(o.Find<Border>("MapPane").ActualWidth > o.Find<Border>("MapListPane").ActualWidth * 2);
    });

    /// <summary>作者別に登録した人の、手元のライブラリの作品も出す。コミケラボに作品のない人は、一覧の絵の代わりにもする（2026-12-29）。</summary>
    [Fact]
    public void OwnWorks_AreShownForRegisteredCreators() => UiThread.Run(async () =>
    {
        var o = await OpenAsync(scan: root =>
        {
            var folder = Path.Combine(root, "60_picture", "作者^架空の作者別の人");
            Directory.CreateDirectory(folder);
            foreach (var n in new[] { 1, 2 })
                File.WriteAllBytes(Path.Combine(folder, $"架空の絵 {n}.png"), Png(Picture(300, 400)));
        });
        var target = o.Page.Shown.First(e => e.Creator is null && e.Circle.X is not null);
        var id = o.Store.SaveCreator(null, new CreatorDraft("架空の作者別の人", null, false, [], [CreatorAccounts.Parse("https://x.com/" + target.Circle.X)!], false));
        o.Store.SetComikeCreator("C109", target.Circle.Id, id);
        await o.Page.ReloadAsync();
        target = o.Page.Shown.First(e => e.Circle.Id == target.Circle.Id);
        Assert.Equal(id, target.Creator?.Id);

        o.Page.Select(target);
        var tiles = o.Find<ItemsControl>("OwnWorks");
        await Task.Delay(50);
        Assert.True(tiles.Items.IsEmpty);
        o.Shell.Reload(); // 起動してすぐは、作品を読み終える前に開くことがある
        o.Page.RefreshOwn();
        for (var i = 0; i < 250 && tiles.Items.Count == 0; i++)
            await Task.Delay(20); // 作者の索引は裏で作る
        Assert.Equal((2, "手元の作品　2", Visibility.Visible), (tiles.Items.Count, o.Find<TextBlock>("OwnTitle").Text, o.Find<FrameworkElement>("OwnHeader").Visibility));
        Click(o, "OwnAll");
        Assert.Equal(["架空の作者別の人"], Said(o).Artists);

        o.Page.Select(o.Page.Shown.First(e => e.Creator is null)); // 登録していない人には出さない
        Assert.Equal((0, Visibility.Collapsed), (tiles.Items.Count, o.Find<FrameworkElement>("OwnHeader").Visibility));
    });

    /// <summary>作品の絵は、一度に 4 枚まで、後から出たものを先に取る。待ちが多すぎる古いものは取りやめる。</summary>
    [Fact]
    public void Thumbnails_TakeTheNewestFirst_AFewAtATime() => UiThread.Run(async () =>
    {
        var asked = new List<string>();
        var gate = new List<TaskCompletionSource<ImageSource?>>();
        var thumbnails = new ComikeThumbnails(work =>
        {
            asked.Add(work.Url);
            gate.Add(new());
            return gate[^1].Task;
        });
        static ComikeWork Work(int i) => new(Sources.Pixiv, $"https://example.invalid/{i}", "", false);
        var tasks = Enumerable.Range(0, 70).Select(i => thumbnails.GetAsync(Work(i))).ToList();
        Assert.Equal(["0", "1", "2", "3"], asked.Select(u => u.Split('/')[^1]));
        Assert.True((await tasks[4]).Dropped); // 待ちは 60 枚まで。古いものから取りやめる
        Assert.False(tasks[69].IsCompleted);
        gate[0].SetResult(null);
        Assert.False((await tasks[0]).Dropped);
        Assert.Equal("69", asked[4].Split('/')[^1]);
        gate[1].SetException(new IOException("架空の失敗"));
        Assert.Null((await tasks[1]).Image); // 取れなくても続ける
        Assert.Equal(6, asked.Count);
    });

    /// <summary>一覧と地図の 2 つだけ。サイトとジャンルの表は重ねて出し、閉じると元のほうへ戻る（2026-12-26）。</summary>
    [Fact]
    public void Modes_AreListAndMap_AndTheRestOpensOnTop() => UiThread.Run(async () =>
    {
        var o = await OpenAsync();
        Assert.Equal(["一覧", "地図"], new[] { "CutsMode", "MapMode" }.Select(n => o.Find<RadioButton>(n).Content));
        Assert.Equal((Visibility.Visible, true), (o.Find<Border>("DetailPane").Visibility, o.Find<ColumnDefinition>("DetailColumn").Width.IsStar)); // 一覧の右には、いつも詳しい欄

        o.Page.ShowSample("map", null);
        o.Page.ShowSample("genres", null);
        Assert.Equal(Visibility.Visible, o.Find<FrameworkElement>("GenrePane").Visibility);
        Assert.True(o.Find<RadioButton>("MapMode").IsChecked); // 下は地図のまま
        o.Find<Button>("SiteClose").RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
        Assert.Equal((Visibility.Collapsed, Visibility.Visible), (o.Find<FrameworkElement>("GenrePane").Visibility, o.Find<Border>("MapPane").Visibility));
        // 地図の右は、出しているホールのサークルを場所の順に
        o.Page.ShowSample("cuts", null);
        o.Page.ShowSample("map", null);
        Assert.Equal((Visibility.Visible, Visibility.Collapsed), (o.Find<Border>("MapListPane").Visibility, o.Find<Border>("DetailPane").Visibility));
        Assert.Equal(o.Page.Shown, o.Find<ListBox>("MapList").Items.Cast<ComikeEntry>());
    });

    [Fact]
    public void OnlyNoMenu_ShowsTheCirclesStillWithoutOne() => UiThread.Run(async () =>
    {
        var o = await OpenAsync();
        bool HasMenu(ComikeEntry e) => o.Files.PicturesOf(ComikePictureKind.Menu, e.Circle.Id).Count > 0;
        var (all, with) = (o.Page.Shown.Count, o.Page.Shown.Count(HasMenu));
        Assert.InRange(with, 1, all - 1);
        Assert.StartsWith($"{all:N0} サークル　うち、お品書きあり {with:N0}　買うもの ", o.Find<TextBlock>("ShownText").Text);
        var only = o.Find<System.Windows.Controls.Primitives.ToggleButton>("OnlyNoMenu");
        only.IsChecked = true;
        only.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
        Assert.Equal(all - with, o.Page.Shown.Count);
        Assert.DoesNotContain(o.Page.Shown, HasMenu);
        await o.Page.AddPicturesAsync(o.Page.Shown[0], [(ComikePictureKind.Menu, Picture(300, 400))]);
        Assert.Equal(all - with, o.Page.Shown.Count); // 入れてすぐに消えると、続けて触れない
        Assert.EndsWith("お品書きあり 1", o.Find<TextBlock>("ShownText").Text);
    });

    /// <summary>大きく見る：同じサークルの絵を順に、上下で次のサークルへ。消した絵は Ctrl+Z で戻る。</summary>
    [Fact]
    public void Large_MovesBetweenPicturesAndCircles_AndRemovedOnesComeBack() => UiThread.Run(async () =>
    {
        var o = await OpenAsync();
        var with = o.Page.Shown.Where(e => o.Files.PicturesOf(ComikePictureKind.New, e.Circle.Id).Count > 0).ToList();
        var first = with[0];
        await o.Page.ShowLargeAsync(first, kind: ComikePictureKind.New);
        Assert.Equal(Visibility.Visible, o.Find<Grid>("LargePane").Visibility);
        Assert.Contains(first.Name + "　—　新刊", o.Find<TextBlock>("LargeText").Text);
        Assert.True(o.Find<Button>("LargePost").IsEnabled); // 見本の新刊は、投稿から入れた形
        await o.Page.ShowLargeBesideAsync(1);
        Assert.Contains(o.Page.Selected!.Name, o.Find<TextBlock>("LargeText").Text);
        Assert.NotSame(first, o.Page.Selected);
        await o.Page.ShowLargeAsync(null);
        Assert.Equal(Visibility.Collapsed, o.Find<Grid>("LargePane").Visibility);

        var path = o.Files.PicturesOf(ComikePictureKind.New, first.Circle.Id)[0];
        var source = o.Files.SourceOf(path);
        await o.Page.RemoveAsync(first, ComikePictureKind.New, path);
        Assert.False(File.Exists(path));
        Assert.Contains("Ctrl+Z", Said(o).Status.Last());
        await o.Shell.UndoCommand.ExecuteAsync(null);
        Assert.Equal((true, source), (File.Exists(path), o.Files.SourceOf(path)));
        await ShownAsync(first.SlotOf(ComikePictureKind.New)!);
    });

    /// <summary>ツイートから入れる：投稿した人のサークルを選び、文から種類の見当を付け、入れたら次の投稿へ。</summary>
    [Fact]
    public void Tweets_GoToTheCircleOfTheAuthor() => UiThread.Run(async () =>
    {
        var o = await OpenAsync();
        var target = o.Page.Shown.Last(e => e.Circle.X is not null && o.Files.PicturesOf(ComikePictureKind.Menu, e.Circle.Id).Count == 0);
        o.Page.StartTweets("これ https://x.com/a/status/2000000001?s=20\nhttps://twitter.com/b/status/2000000002/photo/1 https://x.com/a/status/2000000001");
        Assert.Equal((Visibility.Visible, Visibility.Collapsed, "2 件中 1 件目"), (o.Find<Border>("TweetPane").Visibility, o.Find<Border>("DetailPane").Visibility, o.Find<TextBlock>("TweetCount").Text));
        Assert.False(o.Find<Button>("TweetSave").IsEnabled);
        ComikeTweetPhoto Photo(int n) => new(n, Picture(300, 400), false);
        o.Page.TakeTweet(null); // まだ出ていない
        o.Page.TakeTweet(new(target.Circle.X!.ToUpperInvariant(), "【お品書き】新刊のサンプルです", [Photo(1), Photo(2), new(3, null, false)]));
        o.Page.TakeTweet(new(target.Circle.X, "【お品書き】新刊のサンプルです", [Photo(3)])); // 遅れて出た絵
        Assert.Equal(target.PlaceText + "　" + target.Name, o.Find<TextBlock>("TweetCircle").Text);
        var shots = o.Find<ItemsControl>("TweetShots").Items.Cast<TweetShot>().ToList();
        Assert.Equal([ComikePictureKind.Menu, ComikePictureKind.New, ComikePictureKind.Sample], shots.Select(s => s.Kind));
        shots[1].IsCut = true;
        shots[2].IsCut = true; // カットは 1 枚だけ
        Assert.Equal([ComikePictureKind.Menu, null, ComikePictureKind.Cut], shots.Select(s => s.Kind));
        Assert.Equal("2 枚を保存して次へ", o.Find<Button>("TweetSave").Content);
        await o.Page.SaveTweetAsync();
        Assert.Equal((1, true), (o.Files.PicturesOf(ComikePictureKind.Menu, target.Circle.Id).Count, o.Files.HasCut(target.Circle.Id)));
        Assert.Equal($"https://x.com/{target.Circle.X}/status/2000000001", o.Files.SourceOf(o.Files.PicturesOf(ComikePictureKind.Menu, target.Circle.Id)[0]), ignoreCase: true);

        // 2 件目：知らない人なら、自分で選ぶ
        Assert.Equal("2 件中 2 件目", o.Find<TextBlock>("TweetCount").Text);
        o.Page.TakeTweet(new("somebody_else", "", [Photo(1)]));
        Assert.Contains("見つかりません", o.Find<TextBlock>("TweetWhy").Text);
        Assert.False(o.Find<Button>("TweetSave").IsEnabled); // 何件も貼ったときは、選んでいたサークルに入れない
        o.Page.ChooseTweetCircle(target);
        await o.Page.SaveTweetAsync();
        Assert.Equal(2, o.Files.PicturesOf(ComikePictureKind.Menu, target.Circle.Id).Count);
        // 最後の投稿を保存しても、画面はそのまま。押したときだけ一覧へ戻る（2026-12-28）
        Assert.Equal((Visibility.Visible, "2 件中 2 件目", target), (o.Find<Border>("TweetPane").Visibility, o.Find<TextBlock>("TweetCount").Text, o.Page.Selected));
        Assert.Contains($"「{target.Name}」に保存しました", o.Find<TextBlock>("TweetNote").Text);
        Assert.Equal((false, "✓ 保存しました", "一覧へ戻る"), (o.Find<Button>("TweetSave").IsEnabled, o.Find<Button>("TweetSave").Content, o.Find<Button>("TweetSkip").Content)); // 続けて押しても、2 度保存しない

        // 保存したあとに種類を選び直すと、その種類へ移る
        var kept = (TweetShot)o.Find<ItemsControl>("TweetShots").Items[0];
        Assert.Equal((ComikePictureKind.Menu, Visibility.Visible, Visibility.Collapsed), (kept.Kind!.Value, kept.SavedVisibility, kept.NoneVisibility));
        kept.IsNew = true;
        for (var i = 0; i < 100 && o.Files.PicturesOf(ComikePictureKind.New, target.Circle.Id).Count == 0; i++)
            await Task.Delay(20);
        Assert.Equal((1, 1), (o.Files.PicturesOf(ComikePictureKind.Menu, target.Circle.Id).Count, o.Files.PicturesOf(ComikePictureKind.New, target.Circle.Id).Count));
        Assert.False(o.Find<Button>("TweetSave").IsEnabled);
        Click(o, "TweetSkip");
        Assert.Equal((Visibility.Collapsed, Visibility.Visible), (o.Find<Border>("TweetPane").Visibility, o.Find<ListBox>("Cards").Visibility));
        Assert.DoesNotContain(Said(o).Status, s => s.StartsWith("残りの", StringComparison.Ordinal));

        // 同じ投稿をもう一度貼ったら、知らせて「保存しない」から始める
        o.Page.StartTweets("https://x.com/a/status/2000000001");
        for (var i = 0; i < 100 && !o.Page.TweetWasSaved; i++)
            await Task.Delay(20);
        o.Page.TakeTweet(new(target.Circle.X, "お品書き", [Photo(1)]));
        Assert.Contains("前に保存して", o.Find<TextBlock>("TweetNote").Text);
        Assert.Null(((TweetShot)o.Find<ItemsControl>("TweetShots").Items[0]).Kind);
    });

    /// <summary>開いていたサークルの X と違う人の投稿は、そのサークルに入れない（2026-12-29 ユーザー指摘「サークル名と違う画像が紐づいてる」）。</summary>
    [Fact]
    public void Tweets_OfAStranger_DoNotGoToTheOpenCircle() => UiThread.Run(async () =>
    {
        var o = await OpenAsync();
        bool Without(ComikeEntry e) => o.Files.PicturesOf(ComikePictureKind.Menu, e.Circle.Id).Count == 0;
        var known = o.Page.Shown.Last(e => e.Circle.X is not null && Without(e));
        ComikeTweet Post(string user) => new(user, "お品書き", [new(1, Picture(300, 400), false)]);
        o.Page.PressCard(known);
        o.Page.StartTweets("https://x.com/a/status/2000000061"); // 1 件だけ
        o.Page.TakeTweet(Post("somebody_else"));
        Assert.Contains($"「{known.Name}」の X とは違う人です", o.Find<TextBlock>("TweetWhy").Text);
        Assert.False(o.Find<Button>("TweetSave").IsEnabled);
        Assert.Same(known, o.Find<ListBox>("TweetFound").Items[0]); // 告知用の別のアカウントなら、すぐ選べる
        o.Page.ChooseTweetCircle(known);
        await o.Page.SaveTweetAsync();
        Assert.False(Without(known));

        o.Page.ShowSample("cuts", null);
        var unknown = o.Page.Shown.First(e => e != known && e.Circle.Pixiv is null && e.Creator is null && Without(e));
        o.Page.PressCard(unknown); // pixiv の分からないサークルなら、開いていたサークルに
        o.Page.StartTweets("https://www.pixiv.net/artworks/2000000062");
        o.Page.TakeTweet(Post("900000001"));
        Assert.Equal(unknown.PlaceText + "　" + unknown.Name, o.Find<TextBlock>("TweetCircle").Text);
        Assert.True(o.Find<Button>("TweetSave").IsEnabled);
    });

    /// <summary>サークルの欄の「登録」：だれの投稿でも、絵がそろったらそのサークルに自動で保存する。前の残りは混ぜない（2026-12-28）。</summary>
    [Fact]
    public void Register_PutsThePostIntoTheOpenCircle() => UiThread.Run(async () =>
    {
        var o = await OpenAsync();
        var target = o.Page.Shown.Last(e => o.Files.PicturesOf(ComikePictureKind.Menu, e.Circle.Id).Count == 0);
        var other = o.Page.Shown.First(e => e != target && e.Circle.X is not null);
        ComikeTweet Post(string? user) => new(user!, "お品書き", [new(1, Picture(300, 400), false)]);
        var box = o.Find<TextBox>("PostBox");
        void Register(string text)
        {
            box.Text = text;
            Click(o, "PostButton");
        }

        async Task ReadAsync(ComikeTweet post) // 絵がそろうまで、何度か見る
        {
            for (var i = 0; i < 100 && !o.Files.HasSource("2000000052"); i++)
            {
                o.Page.TakeTweet(i == 0 ? post : post with { Photos = [] }); // 2 回目からは、まだ持っていない絵だけが来る
                await o.Page.AutoSave;
                await Task.Delay(20);
            }
        }

        o.Page.StartTweets("https://x.com/a/status/2000000050 https://x.com/a/status/2000000051");
        o.Page.ShowSample("cuts", null); // 途中でやめた残り
        o.Page.PressCard(other);
        Assert.False(o.Find<Button>("PostButton").IsEnabled);
        box.Text = "https://x.com/a/status/2000000052";
        Assert.True(o.Find<Button>("PostButton").IsEnabled);
        o.Page.PressCard(target);
        Assert.Equal("", box.Text); // 前のサークルに貼った URL を、次のサークルに入れない
        Register("どこにもない文字");
        Assert.Contains("見つかりません", Said(o).Status[^1]);
        Assert.Equal(Visibility.Visible, o.Find<Border>("DetailPane").Visibility);

        Register("https://x.com/a/status/2000000052");
        Assert.Equal(("", "", Visibility.Collapsed), (o.Find<TextBlock>("TweetCount").Text, box.Text, o.Find<Button>("TweetSkip").Visibility)); // 1 件だけなら、数も「飛ばす」も出さない
        Assert.True(o.Page.PressPage(2)); // ダブルクリックの 2 回目は使わない
        Assert.True((bool)o.Find<Border>("ModeButtons").Tag); // 「一覧」を選んだ色にしない
        await ReadAsync(Post(other.Circle.X));
        Assert.Equal((target.PlaceText + "　" + target.Name, "✓ 保存しました"), (o.Find<TextBlock>("TweetCircle").Text, o.Find<Button>("TweetSave").Content));
        o.Page.TakeTweet(Post(other.Circle.X) with { Photos = [] }); // 見続けていても、もう一度は保存しない
        await o.Page.AutoSave;
        Assert.Equal((1, Visibility.Visible), (o.Files.PicturesOf(ComikePictureKind.Menu, target.Circle.Id).Count, o.Find<Border>("TweetPane").Visibility));

        // 続けて別の投稿を貼ると、だれのものか分からなければ選んでもらう
        o.Page.StartTweets("https://x.com/a/status/2000000053");
        Assert.Equal("2 件中 2 件目", o.Find<TextBlock>("TweetCount").Text);
        o.Page.TakeTweet(Post("nobody_1"));
        Assert.Contains("見つかりません", o.Find<TextBlock>("TweetWhy").Text);
        Click(o, "TweetSkip");
        Assert.Equal((Visibility.Visible, target, false), (o.Find<Border>("DetailPane").Visibility, o.Page.Selected, (bool)o.Find<Border>("ModeButtons").Tag)); // 元のサークルの欄に戻る

        o.Page.StartTweets(null); // 前の残りは、続きから
        Assert.Equal("2 件中 1 件目", o.Find<TextBlock>("TweetCount").Text);
    });

    /// <summary>アカウントの URL を貼って「登録」：そのサークルの X・pixiv になり、ボタンが出る。読み直しても残り、外せる（2026-12-29）。</summary>
    [Fact]
    public void Register_PutsTheAccountsIntoTheOpenCircle() => UiThread.Run(async () =>
    {
        var o = await OpenAsync();
        var target = o.Page.Shown.First(e => e.IsFavorite && e.Creator is null);
        var before = target.Circle;
        List<string> Sites() => [.. o.Find<ItemsControl>("SiteButtons").Items.Cast<ComikeSite>().Select(s => s.Url)];
        ComikeCircle Saved() => o.Store.GetComikeFavorite("C109", target.Circle.Id)!.Circle;
        o.Page.PressCard(target);
        o.Find<TextBox>("PostBox").Text = "https://x.com/fic_new_artist";
        Click(o, "PostButton");
        await o.Page.AccountsSaved;
        Assert.Equal(("", Visibility.Visible, Visibility.Collapsed), (o.Find<TextBox>("PostBox").Text, o.Find<Border>("DetailPane").Visibility, o.Find<Border>("TweetPane").Visibility)); // 絵の保存は始めない
        Assert.Contains("X（@fic_new_artist）を登録しました", Said(o).Status[^1]);
        Assert.Contains("https://x.com/fic_new_artist", Sites());
        Assert.Equal(("fic_new_artist", before.Pixiv), (Saved().X, Saved().Pixiv));

        o.Find<TextBox>("PostBox").Text = "https://www.pixiv.net/users/987654321";
        o.Page.RegisterPosts();
        await o.Page.AccountsSaved;
        await o.Page.ReloadAsync();
        Assert.Equal(("fic_new_artist", "987654321", target), (target.Circle.X, target.Circle.Pixiv, o.Page.Selected));
        Assert.Contains("https://www.pixiv.net/users/987654321", Sites());
        Assert.Equal((Visibility.Visible, Visibility.Visible), (o.Find<Button>("FindMenuButton").Visibility, o.Find<Button>("FindWorkButton").Visibility));

        await o.Page.SetAccountsAsync(target, null);
        Assert.Equal((before.X, before.Pixiv), (target.Circle.X, target.Circle.Pixiv));
        Assert.Equal((before.X, before.Pixiv), (Saved().X, Saved().Pixiv));

        // 投稿と一緒に貼れば、両方
        o.Find<TextBox>("PostBox").Text = "https://x.com/a/status/2000000071 https://x.com/fic_new_artist";
        o.Page.RegisterPosts();
        await o.Page.AccountsSaved;
        Assert.Equal(("fic_new_artist", Visibility.Visible), (target.Circle.X, o.Find<Border>("TweetPane").Visibility));
    });

    /// <summary>スマホで登録した投稿：開き直すと知らせ、「…」から 1 件ずつ開いて、登録したサークルに保存する。開いたら、待ちから外れる（2026-12-29）。</summary>
    [Fact]
    public void PostsFromThePhone_AreSavedIntoTheirCircles() => UiThread.Run(async () =>
    {
        var o = await OpenAsync();
        var targets = o.Page.Shown.Where(e => o.Files.PicturesOf(ComikePictureKind.Menu, e.Circle.Id).Count == 0).Take(2).ToList();
        o.Files.AddPosts(targets[0].Circle.Id, PostLink.Find("https://x.com/a/status/2000000081"));
        o.Files.AddPosts(targets[1].Circle.Id, PostLink.Find("https://x.com/b/status/2000000082"));
        await o.Page.ReloadAsync();
        Assert.Contains("スマホで登録した投稿が 2 件", Said(o).Status[^1]);
        Assert.Contains("https://x.com/a/status/2000000081", targets[0].Circle.Menus);

        o.Page.SavePhonePosts();
        foreach (var (target, key) in targets.Zip(["2000000081", "2000000082"]))
        {
            for (var i = 0; i < 100 && !o.Files.HasSource(key); i++)
            {
                o.Page.TakeTweet(new("nobody_1", "お品書き", i == 0 ? [new(1, Picture(300, 400), false)] : []));
                await o.Page.AutoSave;
                await Task.Delay(20);
            }
            Assert.Single(o.Files.PicturesOf(ComikePictureKind.Menu, target.Circle.Id));
        }
        for (var i = 0; i < 100 && o.Files.ReadPosts().Values.Any(p => p.ContainsValue(true)); i++)
            await Task.Delay(20);
        Assert.DoesNotContain(o.Files.ReadPosts().Values, p => p.ContainsValue(true));
        Assert.Equal(2, o.Files.ReadPosts().Count); // リンクは残る
    });

    /// <summary>「登録」で何件か貼ったとき：文に値段があれば、絵を保存したあと、選ぶのを待ってから次へ。自分で種類を選び始めたら、押すまで保存しない。</summary>
    [Fact]
    public void Register_WaitsForPricesAndForMyChoice() => UiThread.Run(async () =>
    {
        var o = await OpenAsync();
        var target = o.Page.Shown.Last(e => o.Files.PicturesOf(ComikePictureKind.Menu, e.Circle.Id).Count == 0 && string.IsNullOrWhiteSpace(e.Buys));
        ComikeTweet Post(string text) => new("nobody_1", text, [new(1, Picture(300, 400), false)]);
        o.Page.PressCard(target);
        o.Find<TextBox>("PostBox").Text = "https://x.com/a/status/2000000061 https://x.com/a/status/2000000062";
        o.Page.RegisterPosts();
        for (var i = 0; i < 100 && !o.Files.HasSource("2000000061"); i++)
        {
            // 2 枚目は「表示」を押すまで出ない。待っても出なければ、1 枚目だけを保存して知らせる
            o.Page.TakeTweet(Post("お品書き\n架空の新刊 500円") with { Photos = i == 0 ? [new(1, Picture(300, 400), false), new(2, null, false)] : [new(2, null, false)] });
            Assert.Equal(i >= 12, o.Files.HasSource("2000000061") || !o.Page.AutoSave.IsCompleted);
            await o.Page.AutoSave;
            await Task.Delay(20);
        }
        Assert.Contains("まだ見えない絵が 1 枚", o.Find<TextBlock>("TweetNote").Text);
        Assert.Equal(("2 件中 1 件目", "次の投稿へ"), (o.Find<TextBlock>("TweetCount").Text, o.Find<Button>("TweetSkip").Content));
        o.Page.TweetPickList[0].IsChecked = true;
        Assert.Equal("買うもの 1 つを保存して次へ", o.Find<Button>("TweetSave").Content);
        await o.Page.SaveTweetAsync();
        Assert.Equal(("架空の新刊 500", "2 件中 2 件目"), (target.Buys, o.Find<TextBlock>("TweetCount").Text));

        o.Page.TakeTweet(Post("お品書き"));
        ((TweetShot)o.Find<ItemsControl>("TweetShots").Items[0]).IsSample = true;
        for (var i = 0; i < 20; i++)
        {
            o.Page.TakeTweet(Post("お品書き") with { Photos = [] });
            await o.Page.AutoSave;
            await Task.Delay(10);
        }
        Assert.Equal((false, "1 枚を保存"), (o.Files.HasSource("2000000062"), o.Find<Button>("TweetSave").Content));
        await o.Page.SaveTweetAsync();
        Assert.True(o.Files.HasSource("2000000062"));
    });

    /// <summary>pixiv の作品：作者の番号でサークルを選び、はじめの 10 枚だけを入れる候補にし、残りは選んだものだけを入れる。X の投稿と混ぜて貼れる。</summary>
    [Fact]
    public void PixivWorks_GoToTheCircleOfTheAuthor() => UiThread.Run(async () =>
    {
        var o = await OpenAsync();
        var target = o.Page.Shown.First(e => e.Circle.Pixiv is not null && o.Files.PicturesOf(ComikePictureKind.Sample, e.Circle.Id).Count == 0);
        List<TweetShot> Shots() => [.. o.Find<ItemsControl>("TweetShots").Items.Cast<TweetShot>()];
        ComikeTweetPhoto Photo(int n) => new(n, Picture(300, 400), false);
        o.Page.StartTweets("https://www.pixiv.net/artworks/2000001 https://x.com/a/status/2000000041 https://www.pixiv.net/en/artworks/2000001#2 https://www.pixiv.net/artworks/2000002");
        Assert.Equal("3 件中 1 件目", o.Find<TextBlock>("TweetCount").Text);
        o.Page.TakeTweet(new(target.Circle.Pixiv, "架空の本文見本", [.. Enumerable.Range(1, 8).Select(Photo), new(9, null, false), new(10, null, false)], "架空の作者", 12));
        Assert.Contains("8 / 10 枚", o.Find<TextBlock>("TweetNote").Text);
        Assert.Equal((target.PlaceText + "　" + target.Name, Visibility.Visible, "残り 2 枚も出す"), (o.Find<TextBlock>("TweetCircle").Text, o.Find<Button>("TweetMore").Visibility, o.Find<Button>("TweetMore").Content));
        o.Page.TakeTweet(new(target.Circle.Pixiv, "架空の本文見本", [Photo(9), Photo(10)], "架空の作者", 12));
        Assert.All(Shots(), s => Assert.Equal(ComikePictureKind.Sample, s.Kind)); // 手がかりがなければサンプル
        Click(o, "TweetMore");
        o.Page.TakeTweet(new(target.Circle.Pixiv, "架空の本文見本", [Photo(11), Photo(12)], "架空の作者", 12));
        Assert.Equal((12, 10, Visibility.Collapsed), (Shots().Count, Shots().Count(s => s.Kind is not null), o.Find<Button>("TweetMore").Visibility));
        foreach (var shot in Shots().Take(9))
            shot.IsNone = true;
        Shots()[11].IsMenu = true;
        await o.Page.SaveTweetAsync();
        var menu = Assert.Single(o.Files.PicturesOf(ComikePictureKind.Menu, target.Circle.Id).TakeLast(1));
        Assert.Equal(("https://www.pixiv.net/artworks/2000001", true, false), (o.Files.SourceOf(menu), o.Files.HasSource("pixiv:2000001"), o.Files.HasSource("2000001")));
        Assert.Single(o.Files.PicturesOf(ComikePictureKind.Sample, target.Circle.Id));
        Assert.True(o.Store.GetComikeFavorite(o.Files.EventId, target.Circle.Id)!.Priority <= ComikePriority.Want);

        Assert.Equal((Visibility.Collapsed, "3 件中 2 件目"), (o.Find<Button>("TweetMore").Visibility, o.Find<TextBlock>("TweetCount").Text));
        Click(o, "TweetSkip");
        o.Page.TakeTweet(new("999999999", "ログインの要る架空の作品", [], "だれでもない架空の人", 0)); // 絵が返らない
        for (var i = 0; i < 12; i++)
            o.Page.TakeTweet(null);
        Assert.Contains("pixiv にログイン", o.Find<TextBlock>("TweetNote").Text);
        Assert.Contains("「だれでもない架空の人」 のサークルは見つかりません", o.Find<TextBlock>("TweetWhy").Text);
    });

    /// <summary>投稿の文の値段は、選んだものだけを買うものに入れる。絵を入れなくてもよく、同じものは 2 度入れない。</summary>
    [Fact]
    public void PricesInTweets_GoToTheThingsToBuy_WhenChosen() => UiThread.Run(async () =>
    {
        var o = await OpenAsync();
        var target = o.Page.Shown.First(e => e.Circle.X is not null && string.IsNullOrWhiteSpace(e.Memo) && string.IsNullOrWhiteSpace(e.Buys));
        o.Page.SetPriority(target, null);
        const string text = "架空の新刊 500円\n架空のセット 1,500円";
        async Task PasteAsync(int photos)
        {
            o.Page.StartTweets("https://x.com/a/status/2000000011");
            o.Page.TakeTweet(new(target.Circle.X, text, [.. Enumerable.Range(1, photos).Select(n => new ComikeTweetPhoto(n, Picture(300, 400), false))]));
            await Task.CompletedTask;
        }

        await PasteAsync(1);
        Assert.Equal([("架空の新刊", "500", false), ("架空のセット", "1500", false)], o.Page.TweetPickList.Select(p => (p.Name, p.Price, p.IsChecked)));
        Assert.Equal((Visibility.Visible, "1 枚を保存"), (o.Find<Border>("TweetPrices").Visibility, o.Find<Button>("TweetSave").Content));
        o.Page.TweetPickList[1].IsChecked = true;
        o.Page.TweetPickList[1].Price = "1400"; // 入れる前に直せる
        o.Page.TakeTweet(new(target.Circle.X, text, [])); // 読み直しても、選んだものは消えない
        Assert.Equal("1 枚・買うもの 1 つを保存", o.Find<Button>("TweetSave").Content);
        await o.Page.SaveTweetAsync();
        Assert.Equal(("架空のセット 1400", ComikePriority.Want), (target.Buys, target.Priority!.Value));
        Assert.Contains("買うもの 1 つを保存し、○", Said(o).Status[^1]);

        // 前に絵を入れた投稿でも、値段だけ足せる
        await PasteAsync(0);
        Assert.Equal("保存", o.Find<Button>("TweetSave").Content);
        (o.Page.TweetPickList[0].IsChecked, o.Page.TweetPickList[1].IsChecked, o.Page.TweetPickList[1].Price) = (true, true, "1400");
        await o.Page.SaveTweetAsync();
        Assert.Equal("架空のセット 1400\n架空の新刊 500", o.Store.GetComikeFavorite(o.Files.EventId, target.Circle.Id)!.Buys);
        Assert.Empty(o.Page.TweetPickList); // 保存した値段は、一覧から外す
    });

    /// <summary>↑ ↓ で隣のサークルへ、PageUp・PageDown で何行か、Home・End で端へ移る。</summary>
    [Fact]
    public void Keys_MoveInTheList() => UiThread.Run(async () =>
    {
        var o = await OpenAsync();
        void Press(Key key) => o.Page.Select(o.Page.CardBeside(key));
        o.Page.Select(o.Page.Shown[0]);
        foreach (var (key, at) in new[] { (Key.Down, 1), (Key.PageDown, 7), (Key.Up, 6), (Key.PageUp, 0), (Key.End, o.Page.Shown.Count - 1), (Key.Home, 0) })
        {
            Press(key);
            Assert.Same(o.Page.Shown[at], o.Page.Selected);
        }
        Assert.Null(o.Page.CardBeside(Key.Right));
    });

    /// <summary>サイトを出しているとき、アプリの「戻る」は、まずサイトを閉じて一覧へ戻す。</summary>
    [Fact]
    public void AppBack_ClosesTheSiteFirst() => UiThread.Run(async () =>
    {
        var o = await OpenAsync();
        var closed = 0;
        o.Shell.SetInside(this, () => { closed++; o.Shell.SetInside(this, null); });
        Assert.True(o.Shell.CanPageBack);
        o.Shell.SetInside(o, null); // ほかの画面が閉じても、消えない
        o.Shell.PageBackCommand.Execute(null);
        Assert.Equal(1, closed);
        o.Page.ShowSample("site", null);
        Assert.Equal(Visibility.Visible, o.Find<DockPanel>("SitePane").Visibility);
        await o.Page.BackInSiteAsync(); // 戻るページがなければ、一覧へ
        Assert.Equal((Visibility.Collapsed, Visibility.Visible), (o.Find<DockPanel>("SitePane").Visibility, o.Find<ListBox>("Cards").Visibility));
        o.Page.StartTweets("https://x.com/a/status/2000000021 https://x.com/a/status/2000000022");
        await o.Page.BackInSiteAsync(); // 貼った投稿の途中なら、残りをなくさない
        Assert.Equal(Visibility.Visible, o.Find<Border>("TweetPane").Visibility);
    });

    /// <summary>投稿から絵を入れたサークルは ○ にする。◎ は下げず、投稿でない絵では付けない。</summary>
    [Fact]
    public void PicturesFromTweets_MarkTheCircleAsWanted() => UiThread.Run(async () =>
    {
        var o = await OpenAsync();
        var entry = o.Page.Shown.First(e => e.IsFavorite && string.IsNullOrWhiteSpace(e.Memo) && string.IsNullOrWhiteSpace(e.Buys)); // 書いてあると、外すときに確かめる
        var circle = entry.Circle.Id;
        ComikePriority? Saved() => o.Store.GetComikeFavorite(o.Files.EventId, circle)?.Priority;
        Task Add(string? source) => o.Page.AddPicturesAsync(entry, [(ComikePictureKind.Sample, Picture(300, 400))], source);
        const string tweet = "https://x.com/fic/status/2000000009";

        o.Page.SetPriority(entry, null);
        await Add(null);
        await Add("https://example.com/a.png");
        Assert.Equal((null, null), (entry.Priority, Saved()));
        await Add(tweet);
        Assert.Equal((ComikePriority.Want, ComikePriority.Want), (entry.Priority!.Value, Saved()!.Value));
        Assert.Contains(entry, o.Page.Shown);

        o.Page.SetPriority(entry, ComikePriority.Must);
        await Add(tweet);
        Assert.Equal(ComikePriority.Must, Saved());
        o.Page.SetPriority(entry, ComikePriority.Maybe);
        await Add(tweet);
        Assert.Equal(ComikePriority.Want, Saved());
    });

    static void Click(Opened o, string name) => o.Find<System.Windows.Controls.Primitives.ButtonBase>(name).RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));

    /// <summary>切り替えのボタンを、マウスで押したのと同じに（替えてから Click）。</summary>
    static void Press(Opened o, string name)
    {
        var button = o.Find<ToggleButton>(name);
        button.IsChecked = button.IsChecked != true;
        Click(o, name);
    }

    static IEnumerable<DependencyObject> Inside(DependencyObject from) =>
        Enumerable.Range(0, VisualTreeHelper.GetChildrenCount(from)).Select(i => VisualTreeHelper.GetChild(from, i)).SelectMany(c => Inside(c).Prepend(c));

    static async Task SearchAsync(Opened o, string text)
    {
        o.Page.SearchBox.Text = text;
        while (o.Page.IsSearchWaiting)
            await Task.Delay(20);
    }

    static void EditItems(Opened o, bool on)
    {
        o.Find<System.Windows.Controls.Primitives.ToggleButton>("ItemsEdit").IsChecked = on;
        Click(o, "ItemsEdit");
    }

    /// <summary>別の回へ移ったら、前の回の候補を今の回に入れない。書いている途中の持ち物は、元の回に残す（2026-12-27）。</summary>
    [Fact]
    public void Switching_LeavesNothingOfTheOtherEvent() => UiThread.Run(async () =>
    {
        var o = await OpenAsync();
        o.Page.ShowSample("bulk", null);
        await o.Page.BulkTask;
        Assert.NotEmpty(o.Find<ItemsControl>("BulkLines").Items);
        Click(o, "BulkFind"); // 探している途中で切り替える
        o.Page.ShowSample("plan", null);
        EditItems(o, true);
        o.Find<TextBox>("ItemsBox").Text = "架空のうちわ";
        await o.Page.ShowEventAsync("C110");
        await o.Page.BulkTask;
        Assert.Equal((0, Visibility.Collapsed, Visibility.Collapsed), (o.Find<ItemsControl>("BulkLines").Items.Count, o.Find<Border>("BulkPane").Visibility, o.Find<Border>("PlanPane").Visibility));
        Assert.True(o.Find<Button>("BulkFind").IsEnabled);
        Assert.Equal("架空のうちわ", o.Store.GetComikePlan("C109")["items"]);
        Assert.Empty(o.Store.GetComikePlan("C110"));
    });

    /// <summary>「すべてのサークルから探す」の途中で別の回へ移っても、言葉を消すと、前の範囲と印に戻る。前の回の日へ移るボタンは残さない（2026-12-27）。</summary>
    [Fact]
    public void Switching_WhileSearchingEverywhere_StillComesBack() => UiThread.Run(async () =>
    {
        var o = await OpenAsync();
        Press(o, "OnlyMust");
        await SearchAsync(o, "どこにもない架空の名前");
        await o.Page.JumpsTask;
        Assert.NotEmpty(o.Find<ItemsControl>("EmptyJumps").Items);
        var moving = o.Page.ShowEventAsync("C110");
        Assert.Empty(o.Find<ItemsControl>("EmptyJumps").Items);
        await moving;
        await o.Page.ShowEventAsync("C109");

        var ids = o.Store.GetComikeFavorites("C109").Select(f => f.Circle.Id).ToHashSet();
        await SearchAsync(o, o.Files.LoadCircles().First(c => !ids.Contains(c.Id) && c.Author.Length > 0).Author);
        await o.Page.JumpsTask;
        o.Find<ItemsControl>("EmptyJumps").Items.Cast<ComikeJump>().First(j => j.Text.StartsWith("すべてのサークルから探す")).Go();
        Assert.Equal((true, false), (o.Find<RadioButton>("ShowEverything").IsChecked, o.Find<ToggleButton>("OnlyMust").IsChecked));
        await o.Page.ShowEventAsync("C110");
        await o.Page.ShowEventAsync("C109");
        await SearchAsync(o, "");
        Assert.Equal((true, true), (o.Find<RadioButton>("ShowFavorites").IsChecked, o.Find<ToggleButton>("OnlyMust").IsChecked));
        Assert.NotEmpty(o.Page.Shown);
    });

    [Fact]
    public void Bulk_KeepsMarksPutMeanwhile_AndWhatYouLeftOut() => UiThread.Run(async () =>
    {
        var o = await OpenAsync();
        o.Page.ShowSample("bulk", null);
        await o.Page.BulkTask;
        ComikeBulkPick Pick(int line) => o.Find<ItemsControl>("BulkLines").Items.Cast<ComikeBulkLine>().ElementAt(line).Picks[0];
        var (first, second) = (Pick(0).Entry, Pick(1).Entry);
        o.Page.SetPriority(first, ComikePriority.Must); // 探したあとで、一覧から ◎ にした
        Click(o, "BulkSave");
        await o.Page.BulkTask;
        Assert.Equal((ComikePriority.Must, ComikePriority.Want), (first.Priority!.Value, second.Priority!.Value));

        o.Page.SetPriority(second, null);
        o.Page.SetPriority(first, null);
        Click(o, "BulkFind");
        await o.Page.BulkTask;
        Pick(0).IsChecked = false;
        Click(o, "BulkSave");
        await o.Page.BulkTask;
        Assert.Equal((false, false), (first.IsFavorite, Pick(0).IsChecked)); // 外したものは、続けて押しても入らない
    });

    [Fact]
    public void Items_StayEmpty_WhenYouRemoveThemAll() => UiThread.Run(async () =>
    {
        var o = await OpenAsync();
        o.Page.ShowSample("plan", null);
        EditItems(o, true);
        o.Find<TextBox>("ItemsBox").Text = "";
        EditItems(o, false);
        await o.Page.ReloadAsync();
        Assert.Equal(("持ち物　0 / 0", 0), (o.Find<TextBlock>("ItemsHead").Text, o.Find<ItemsControl>("ItemChecks").Items.Count));
    });

    /// <summary>開いたままの画面にも、スマホで付けた印を出し、書いている途中の文とは行ごとに合わせる（2026-12-27）。</summary>
    [Fact]
    public void ChangesFromThePhone_AreShown_AndNotOverwritten() => UiThread.Run(async () =>
    {
        var o = await OpenAsync();
        var (entry, other) = (o.Page.Shown[0], o.Page.Shown[1]);
        o.Page.SetVisited(other, false);
        o.Page.Select(entry);
        o.Page.SetBuys(entry, "新刊 500\n既刊 300");
        o.Store.SetComikeBuys("C109", entry.Circle.Id, "✓ 新刊 500\n既刊 300"); // スマホで「買えた」
        o.Store.SetComikeVisited("C109", other.Circle.Id, true);
        var box = o.Find<TextBox>("BuysBox");
        box.Text += "\r\nしおり 50円"; // 知らずに書いている途中
        await o.Page.RefreshAsync();
        Assert.True(other.IsVisited);
        o.Page.Select(other);
        Assert.Equal("✓ 新刊 500\n既刊 300\nしおり 50円", o.Store.GetComikeFavorite("C109", entry.Circle.Id)!.Buys);
        Assert.Equal("✓ 新刊 500\n既刊 300\nしおり 50円", entry.Buys);
        var cards = o.Find<ListBox>("Cards").ItemsSource;
        await o.Page.RefreshAsync();
        Assert.Same(cards, o.Find<ListBox>("Cards").ItemsSource); // 変わっていなければ、描き直さない
    });

    /// <summary>読み直している間に書いた文と、押した印は、読み直した中身で元に戻らない（2026-12-27）。</summary>
    [Fact]
    public void Reload_KeepsWhatYouDoMeanwhile() => UiThread.Run(async () =>
    {
        var o = await OpenAsync();
        ComikeFavorite Saved(ComikeEntry e) => o.Store.GetComikeFavorite("C109", e.Circle.Id)!;
        var (entry, other) = (o.Page.Shown[0], o.Page.Shown[1]);
        o.Page.SetVisited(other, false);
        o.Page.SetBuys(entry, "新刊 500");
        o.Page.Select(entry);
        o.Store.SetComikeBuys("C109", entry.Circle.Id, "✓ 新刊 500"); // スマホで「買えた」
        var reading = o.Page.ReloadAsync();
        Thread.Sleep(400); // 裏で読み終わったが、まだ画面には出していない
        var box = o.Find<TextBox>("BuysBox");
        box.Text += "\r\nしおり 50";
        box.CaretIndex = box.Text.Length;
        o.Page.SetVisited(other, true);
        await reading;
        Assert.Equal(("✓ 新刊 500\nしおり 50", true), (Saved(entry).Buys, other.IsVisited));
        Assert.Equal((Saved(entry).Buys, box.Text.Length), (box.Text.ReplaceLineEndings("\n"), box.CaretIndex)); // 続けて書ける
    });

    /// <summary>ほかのサークルへ移ったあとの Ctrl+Z で、前のサークルの買うものとメモが戻らない（2026-12-27）。</summary>
    [Fact]
    public void Undo_StaysInTheSameCircle() => UiThread.Run(async () =>
    {
        var o = await OpenAsync();
        var with = o.Page.Shown.Where(e => o.Files.PicturesOf(ComikePictureKind.Menu, e.Circle.Id).Count > 0).ToList();
        o.Page.SetBuys(with[0], "新刊 500");
        o.Page.SetBuys(with[1], "既刊 300");
        o.Page.Select(with[0]);
        o.Page.ShowSample("detail", null);
        o.Layout(); // 画面に並べるまで、戻せる記録は付かない
        foreach (var name in new[] { "BuysBox", "MemoBox" })
        {
            var box = o.Find<TextBox>(name);
            box.AppendText("架空");
            Assert.True(box.CanUndo);
        }
        o.Page.Select(with[1]);
        Assert.Equal((false, false), (o.Find<TextBox>("BuysBox").CanUndo, o.Find<TextBox>("MemoBox").CanUndo));

        await o.Page.ShowLargeAsync(with[0], kind: ComikePictureKind.Menu);
        o.Layout();
        var large = o.Find<TextBox>("LargeBuys");
        large.AppendText("\r\n色紙 3000");
        Assert.True(large.CanUndo);
        await o.Page.ShowLargeBesideAsync(1);
        Assert.False(large.CanUndo);
    });

    /// <summary>1 回目の押しで、指している所に別のものが来たら、ダブルクリックの 2 回目はそれに効かない（2026-12-27）。</summary>
    [Fact]
    public void SecondPress_IsNotForWhatCameUnderThePointer() => UiThread.Run(async () =>
    {
        var o = await OpenAsync();
        void Once()
        {
            Assert.True(o.Page.PressPage(2));
            Assert.Equal((false, false), (o.Page.PressPage(1), o.Page.PressPage(2))); // 次に押したときは効く
        }
        ToggleButton InRow(ComikeEntry entry, string text) => Inside(o.Find<ListBox>("MapList")).OfType<ToggleButton>().First(b => b.DataContext == entry && b.Content as string == text);
        void ClickOn(ToggleButton button) => button.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));

        // 絵を開いた・閉じた
        await o.Page.ShowLargeAsync(o.Page.Shown.First(e => o.Files.PicturesOf(ComikePictureKind.Menu, e.Circle.Id).Count > 0));
        Once();
        await o.Page.ShowLargeAsync(null);
        Once();

        // 地図の右の一覧：◎ を押すと、そこに「回ったら押す」が出る
        o.Page.ShowSample("map", null);
        o.Scope("ShowEverything");
        var plain = o.Page.Shown.First(e => !e.IsFavorite);
        o.Page.Select(plain);
        o.Find<ListBox>("MapList").ScrollIntoView(plain);
        o.Layout();
        ClickOn(InRow(plain, "◎"));
        Once();

        // 「まだ回っていないだけ」では、回ったサークルの行に、次のサークルの行が来る
        o.Scope("ShowFavorites");
        Press(o, "OnlyNotVisited");
        o.Layout();
        var first = o.Page.Shown[0];
        o.Page.Select(first);
        o.Layout();
        ClickOn(InRow(first, first.VisitedText));
        Assert.DoesNotContain(first, o.Page.Shown);
        Once();
        Press(o, "OnlyNotVisited");
        var second = o.Page.Shown.First(e => !e.IsVisited);
        o.Page.Select(second);
        o.Layout();
        ClickOn(InRow(second, second.VisitedText)); // 行が動かないときは、続けて押して戻せる
        Assert.False(o.Page.PressPage(2));

        // 回る順では、次に行く所が上に来る
        o.Page.ShowSample("route", null);
        o.Layout();
        await o.Page.RouteTask;
        var now = o.Page.Shown.Single(e => e.RouteNumber == 1);
        o.Page.Select(now);
        o.Page.SetVisited(now, true);
        await o.Page.RouteTask;
        Assert.NotSame(now, o.Page.Selected);
        Once();
    });

    /// <summary>行のダブルクリックは、1 回目で行が動いても、押したサークルの場所を開く。企業ブースは場所がないので、一覧のまま知らせる。</summary>
    [Fact]
    public void DoubleClick_OpensTheCirclePressedFirst() => UiThread.Run(async () =>
    {
        var o = await OpenAsync();
        var entry = o.Page.Shown[2];
        Assert.False(o.Page.PressPage(1));
        o.Page.PressCard(entry);
        Assert.True(o.Page.PressPage(2));
        Assert.Equal((entry, true), (o.Page.Selected, o.Find<RadioButton>("MapMode").IsChecked));

        // 図のために選んだホールは、一覧へ戻ると「すべて」に返す。自分で選んだホールなら、そのまま
        var halls = o.Find<ListBox>("HallTabs");
        Assert.Equal(entry.Circle.Hall, ((ComikeTab)halls.SelectedItem).Key);
        o.Page.ShowSample("cuts", null);
        Assert.Equal(0, halls.SelectedIndex);
        o.Page.ShowSample("map", null);
        halls.SelectedIndex = 3;
        o.Page.ShowSample("cuts", null);
        Assert.Equal(3, halls.SelectedIndex);

        o.Scope("ShowEverything");
        o.Page.ShowSample("company", null);
        o.Page.PressCard(o.Page.Shown[0]);
        o.Page.PressPage(2);
        Assert.Equal((false, "company"), (o.Find<RadioButton>("MapMode").IsChecked, ((ComikeTab)halls.SelectedItem).Key));
        Assert.Contains("企業ブース", Said(o).Status[^1]);
    });

    /// <summary>大きく見る途中で 1 枚消しても、最初の絵へ戻らず、次の絵を見せる。</summary>
    [Fact]
    public void Large_StaysAtTheSamePlace_WhenAPictureIsRemoved() => UiThread.Run(async () =>
    {
        var o = await OpenAsync();
        var entry = o.Page.Shown.First(e => o.Files.PicturesOf(ComikePictureKind.Menu, e.Circle.Id).Count == 0);
        await o.Page.AddPicturesAsync(entry, [.. Enumerable.Repeat((ComikePictureKind.Menu, Picture(300, 400)), 3)]);
        var paths = o.Files.PicturesOf(ComikePictureKind.Menu, entry.Circle.Id);
        await o.Page.ShowLargeAsync(entry, paths[1]);
        Assert.EndsWith("お品書き 2 / 3", o.Find<TextBlock>("LargeText").Text);
        await o.Page.RemoveAsync(entry, ComikePictureKind.Menu, paths[1]);
        await TextAsync("お品書き 2 / 2");
        await o.Page.RemoveAsync(entry, ComikePictureKind.Menu, paths[2]);
        await TextAsync("お品書き");

        // 消した番号は使わないので、あとから入れても、元に戻せる
        await o.Page.AddPicturesAsync(entry, [(ComikePictureKind.Menu, Picture(300, 400))]);
        await o.Shell.UndoCommand.ExecuteAsync(null);
        Assert.True(File.Exists(paths[2]));
        Assert.Equal(3, o.Files.PicturesOf(ComikePictureKind.Menu, entry.Circle.Id).Count);

        async Task TextAsync(string end)
        {
            for (var i = 0; i < 100 && !o.Find<TextBlock>("LargeText").Text.EndsWith(end, StringComparison.Ordinal); i++)
                await Task.Delay(20);
            Assert.EndsWith(end, o.Find<TextBlock>("LargeText").Text);
        }
    });

    /// <summary>大きく見ながら、印・回った・買うものを付ける。右の欄と同じ中身で、ほかのサークルへ移るときに入れる（2026-12-27）。</summary>
    [Fact]
    public void Large_MarksAndBuys_WithoutLeavingThePicture() => UiThread.Run(async () =>
    {
        var o = await OpenAsync();
        ComikeFavorite? Saved(ComikeEntry e) => o.Store.GetComikeFavorite("C109", e.Circle.Id);
        bool?[] Marks() => [.. new[] { "LargeMust", "LargeWant", "LargeMaybe" }.Select(n => o.Find<ToggleButton>(n).IsChecked)];
        var entry = o.Page.Shown.First(e => o.Files.PicturesOf(ComikePictureKind.Menu, e.Circle.Id).Count > 0 && !e.IsVisited);
        o.Page.SetPriority(entry, ComikePriority.Want);
        o.Page.Select(entry);
        await o.Page.ShowLargeAsync(entry);
        Assert.Equal([false, true, false], Marks());
        Assert.Equal(entry.Buys, o.Find<TextBox>("LargeBuys").Text);

        Press(o, "LargeMust");
        Assert.Equal((ComikePriority.Must, ComikePriority.Must), (entry.Priority, Saved(entry)!.Priority));
        Assert.Equal([true, false, false], Marks());
        Press(o, "LargeVisited");
        Assert.True(Saved(entry)!.VisitedAt is not null && o.Find<ToggleButton>("LargeVisited").IsChecked == true && o.Find<ToggleButton>("VisitedButton").IsChecked == true);

        // 書いた買うものは、次のサークルへ移ると入る。右の欄が前の文で上書きしない
        o.Find<TextBox>("LargeBuys").Text = "架空の新刊 1500\n既刊 500×2";
        Assert.Equal("合計 2,500 円", o.Find<TextBlock>("LargeTotal").Text);
        await o.Page.ShowLargeBesideAsync(1);
        Assert.NotSame(entry, o.Page.Selected);
        Assert.Equal("架空の新刊 1500\n既刊 500×2", Saved(entry)!.Buys);
        Assert.Equal(o.Page.Selected!.Buys ?? "", o.Find<TextBox>("LargeBuys").Text);
        Click(o, "LargePreviousCircle");
        for (var i = 0; i < 100 && !o.Find<TextBlock>("LargeText").Text.Contains(entry.Name); i++)
            await Task.Delay(20);
        Assert.Equal(("架空の新刊 1500\n既刊 500×2", "架空の新刊 1500\n既刊 500×2"), (o.Find<TextBox>("LargeBuys").Text, o.Find<TextBox>("BuysBox").Text));

        // 見ている間に投稿から入れた分も、下の欄に出て、閉じるときに消えない
        o.Page.SetBuys(entry, "架空の新刊 1500\nしおり 50");
        Assert.Equal("架空の新刊 1500\nしおり 50", o.Find<TextBox>("LargeBuys").Text);
        await o.Page.ShowLargeAsync(null);
        Assert.Equal("架空の新刊 1500\nしおり 50", Saved(entry)!.Buys);

        // 右の欄に書いたものも、大きい絵の下に出る
        o.Find<TextBox>("BuysBox").Text = "色紙 3000";
        await o.Page.ShowLargeAsync(entry);
        Assert.Equal(("色紙 3000", "色紙 3000"), (Saved(entry)!.Buys, o.Find<TextBox>("LargeBuys").Text));
        await o.Page.ShowLargeAsync(null);
        Assert.Equal("色紙 3000", Saved(entry)!.Buys);
    });

    /// <summary>お気に入りに入れていないサークルも、絵を見ながら入れられる。見ている間に絞り込みから外れても、続きのサークルへ進める（2026-12-27）。</summary>
    [Fact]
    public void Large_AddsTheFavorite_AndGoesOnAfterItLeavesTheList() => UiThread.Run(async () =>
    {
        var o = await OpenAsync();
        var with = o.Page.Shown.Where(e => o.Files.PicturesOf(ComikePictureKind.Menu, e.Circle.Id).Count > 0).ToList();
        var plain = o.Page.Shown.First(e => string.IsNullOrEmpty(e.Memo) && string.IsNullOrEmpty(e.Buys) && Enum.GetValues<ComikePictureKind>().Any(k => o.Files.PicturesOf(k, e.Circle.Id).Count > 0));
        o.Page.SetPriority(plain, null);
        await o.Page.ShowLargeAsync(plain);
        Assert.Equal((Visibility.Visible, Visibility.Collapsed, Visibility.Collapsed), (o.Find<TextBlock>("LargeMarkText").Visibility, o.Find<TextBox>("LargeBuys").Visibility, o.Find<ToggleButton>("LargeVisited").Visibility));
        Press(o, "LargeWant");
        Assert.Equal((ComikePriority.Want, Visibility.Collapsed, Visibility.Visible), (plain.Priority, o.Find<TextBlock>("LargeMarkText").Visibility, o.Find<TextBox>("LargeBuys").Visibility));
        Press(o, "LargeWant"); // もう一度押すと外す
        Assert.False(plain.IsFavorite);
        await o.Page.ShowLargeAsync(null);

        // 「まだ回っていないだけ」で見ながら「回った」にすると一覧から消えるが、次のサークルへ進む
        Press(o, "OnlyNotVisited");
        var (first, second) = (with.Where(e => !e.IsVisited && e.IsFavorite).ElementAt(0), with.Where(e => !e.IsVisited && e.IsFavorite).ElementAt(1));
        await o.Page.ShowLargeAsync(first, kind: ComikePictureKind.Menu);
        Press(o, "LargeVisited");
        Assert.DoesNotContain(first, o.Page.Shown);
        Assert.Contains($"「{first.Name}」を、回った", Said(o).Status.Last());
        await o.Page.ShowLargeBesideAsync(1);
        Assert.NotSame(first, o.Page.Selected);
        Assert.InRange(o.Page.Shown.ToList().IndexOf(o.Page.Selected!), 0, o.Page.Shown.ToList().IndexOf(second));
        await o.Page.ShowLargeAsync(null);

        // 右の欄で「回った」にして一覧から消えたあとに、その絵を開いても、続きへ進む
        o.Page.Select(second);
        var after = o.Page.Shown.SkipWhile(e => e != second).Skip(1).First(e => Enum.GetValues<ComikePictureKind>().Any(k => o.Files.PicturesOf(k, e.Circle.Id).Count > 0));
        Click(o, "VisitedButton");
        Assert.DoesNotContain(second, o.Page.Shown);
        await o.Page.ShowLargeAsync(second);
        await o.Page.ShowLargeBesideAsync(1);
        Assert.Same(after, o.Page.Selected);

        // 見ている間にほかの日へ移ったら、その日のサークルへ
        o.Find<ListBox>("DayTabs").SelectedIndex = 2;
        await o.Page.ShowLargeBesideAsync(1);
        Assert.Contains(o.Page.Selected, o.Page.Shown);
    });

    /// <summary>ホイールの拡大は、画面に合わせた大きさから 8 倍まで。</summary>
    [Fact]
    public void PictureZoom_StaysBetweenTheFittedSizeAndEightTimes() => UiThread.Run(() =>
    {
        var picture = new Image();
        var zoom = new MediaShelf.App.Views.PictureZoom(new Border { Child = picture }, picture, _ => { });
        zoom.Zoom(0.5, new Point(10, 10));
        Assert.True(picture.RenderTransform.Value.IsIdentity);
        zoom.Zoom(2, new Point(10, 20));
        Assert.Equal((2d, new Point(10, 20)), (zoom.Scale, picture.RenderTransform.Transform(new Point(10, 20)))); // 指した所は動かない
        zoom.Zoom(100, new Point(0, 0));
        Assert.Equal(8, zoom.Scale, 6);
        zoom.Reset();
        Assert.Equal(1, zoom.Scale);
        return Task.CompletedTask;
    });

    /// <summary>右に開いた準備・まとめて入れる・詳しい欄は、Esc で 1 つずつ閉じる（2026-12-27）。</summary>
    [Fact]
    public void Escape_ClosesTheSidePanes() => UiThread.Run(async () =>
    {
        var o = await OpenAsync();
        using var window = new HwndSource(new HwndSourceParameters("MediaShelf.Tests") { Width = 300, Height = 200, WindowStyle = 0 });
        bool Escape()
        {
            var e = new KeyEventArgs(Keyboard.PrimaryDevice, window, 0, Key.Escape) { RoutedEvent = Keyboard.PreviewKeyDownEvent };
            o.Page.RaiseEvent(e);
            return e.Handled;
        }
        foreach (var (sample, pane) in new[] { ("plan", "PlanPane"), ("bulk", "BulkPane"), ("map", "DetailPane") })
        {
            o.Page.ShowSample(sample, null);
            if (sample == "map") // 一覧の右の欄は、いつも出しておくので閉じない
            {
                Assert.False(Escape());
                o.Layout();
                Inside(o.Find<ListBox>("MapList")).OfType<Button>().First(b => b.Content is "詳しく").RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            }
            Assert.Equal(Visibility.Visible, o.Find<Border>(pane).Visibility);
            Assert.True(Escape());
            Assert.Equal(Visibility.Collapsed, o.Find<Border>(pane).Visibility);
            Assert.False(Escape()); // 閉じるものがなければ、使わない
        }
    });

    /// <summary>1 つも出せないときは、すべてのサークルから探す・いる日へ移る・絞り込みをやめるボタンを出す。言葉を消すと、前の一覧に戻る（2026-12-27）。</summary>
    [Fact]
    public void Nothing_OffersWhereToLook_AndComesBack() => UiThread.Run(async () =>
    {
        var o = await OpenAsync();
        o.Page.ShowSample("cuts", null);
        ComikeJump[] Jumps() => [.. o.Find<ItemsControl>("EmptyJumps").Items.Cast<ComikeJump>()];
        var circles = o.Files.LoadCircles();
        var ids = o.Store.GetComikeFavorites("C109").Select(f => f.Circle.Id).ToHashSet();
        o.Find<ListBox>("HallTabs").SelectedIndex = 1;
        var usual = o.Page.Shown.ToList();

        // お気に入りにいない人は、すべてのサークルから
        var other = circles.First(c => !ids.Contains(c.Id) && c.Author.Length > 0);
        await SearchAsync(o, other.Author);
        await o.Page.JumpsTask;
        var found = circles.Count(c => ComikeEntry.Matches(c, ComikeEntry.WordsOf(other.Author)));
        Assert.Equal([$"すべてのサークルから探す（{found}）", "絞り込みをやめる"], Jumps().Select(j => j.Text));
        Jumps()[0].Go();
        Assert.Equal((found, true, 0, 0), (o.Page.Shown.Count, o.Find<RadioButton>("ShowEverything").IsChecked == true, o.Find<ListBox>("DayTabs").SelectedIndex, o.Find<ListBox>("HallTabs").SelectedIndex));
        await SearchAsync(o, "");
        Assert.Equal(usual, o.Page.Shown);
        Assert.Equal((1, 1), (o.Find<ListBox>("DayTabs").SelectedIndex, o.Find<ListBox>("HallTabs").SelectedIndex));

        // どこにもない言葉
        await SearchAsync(o, "どこにもない架空の名前");
        await o.Page.JumpsTask;
        Assert.Equal(["絞り込みをやめる"], Jumps().Select(j => j.Text)); // ホールで絞っている
        Assert.Contains("すべてのサークルにもありません", o.Find<TextBlock>("EmptyText").Text);

        // お気に入りの、ほかの日にいる人
        var later = o.Store.GetComikeFavorites("C109").First(f => f.Circle.Day == 3 && f.Circle.Author.Length > 0);
        await SearchAsync(o, later.Circle.Author);
        Assert.DoesNotContain("すべてのサークルにも", o.Find<TextBlock>("EmptyText").Text); // 前に探した言葉の文
        Assert.StartsWith("3日目の", Jumps()[0].Text);
        Jumps()[0].Go();
        Assert.Equal((later.Circle.Id, 3), (o.Page.Shown.Single().Circle.Id, o.Find<ListBox>("DayTabs").SelectedIndex));
        await SearchAsync(o, "");

        // 全部回ったら、そう言う。絞り込みをやめると戻る
        o.Find<ListBox>("DayTabs").SelectedIndex = 1;
        foreach (var entry in o.Page.Shown.ToList())
            o.Page.SetVisited(entry, true);
        Press(o, "OnlyNotVisited");
        Assert.Equal("全部回りました", o.Find<TextBlock>("EmptyTitle").Text);
        Jumps().Single(j => j.Text == "絞り込みをやめる").Go();
        Assert.False(o.Find<ToggleButton>("OnlyNotVisited").IsChecked);
        Assert.NotEmpty(o.Page.Shown);
    });

    /// <summary>地図で探したサークルがほかのホールにいるときは、そこへ移って机に印を付ける（2026-12-27）。</summary>
    [Fact]
    public void Map_GoesToTheHallOfTheCircleYouLookFor() => UiThread.Run(async () =>
    {
        var o = await OpenAsync();
        o.Page.ShowSample("map", null);
        o.Layout();
        var hall = o.Page.Shown[0].Circle.Hall;
        var other = o.Store.GetComikeFavorites("C109").First(f => f.Circle.Day == 1 && f.Circle.Hall != hall && f.Circle.Author.Length > 0 && !ComikeCompanies.IsCompany(f.Circle));
        await SearchAsync(o, other.Circle.Author);
        Assert.Empty(o.Page.Shown);
        var jumps = o.Find<ItemsControl>("MapJumps").Items.Cast<ComikeJump>().ToList();
        Assert.EndsWith("を見る（1）", jumps[0].Text);
        jumps[0].Go();
        Assert.Equal(other.Circle.Id, o.Page.Selected?.Circle.Id);
        Assert.Equal(other.Circle.Hall, (o.Find<ListBox>("HallTabs").SelectedItem as ComikeTab)?.Key);

        // すべてのサークルから 1 つだけ見つかったら、それを選ぶ
        var ids = o.Store.GetComikeFavorites("C109").Select(f => f.Circle.Id).ToHashSet();
        var circles = o.Files.LoadCircles();
        int Found(string text) => circles.Count(c => ComikeEntry.Matches(c, ComikeEntry.WordsOf(text)));
        async Task SearchAllAsync(string text)
        {
            await SearchAsync(o, text);
            await o.Page.JumpsTask;
            o.Find<ItemsControl>("MapJumps").Items.Cast<ComikeJump>().Single(j => j.Text.StartsWith("すべてのサークルから探す")).Go();
        }
        var alone = circles.First(c => !ids.Contains(c.Id) && !ComikeCompanies.IsCompany(c) && c.Author.Length > 0 && Found(c.Author) == 1);
        await SearchAllAsync(alone.Author);
        Assert.Equal((alone.Id, true), (o.Page.Selected?.Circle.Id, o.Find<RadioButton>("MapMode").IsChecked));

        // 地図のない企業ブースだけが見つかったら、一覧で見せる
        await SearchAsync(o, "");
        var company = circles.First(ComikeCompanies.IsCompany);
        await SearchAllAsync(company.Name);
        Assert.Equal((false, Found(company.Name)), (o.Find<RadioButton>("MapMode").IsChecked, o.Page.Shown.Count));
        Assert.NotEmpty(o.Page.Shown);
    });

    /// <summary>ジャンルで絞るために替えた範囲・日・ホールは、ジャンルをやめると元に戻す。自分で範囲を選び直したら戻さない（2026-12-27）。</summary>
    [Fact]
    public void Genre_ComesBackToTheViewBefore() => UiThread.Run(async () =>
    {
        var o = await OpenAsync();
        o.Find<ListBox>("DayTabs").SelectedIndex = 2;
        o.Find<ListBox>("HallTabs").SelectedIndex = 3;
        var usual = o.Page.Shown.ToList();
        var genre = ComikeGenres.ByGenre(o.Files.LoadCircles(), o.Files.Info.DayCount, new HashSet<long>())[0];
        o.Page.OpenGenre(genre, isOriginal: false);
        Assert.True(o.Find<RadioButton>("ShowEverything").IsChecked);
        Assert.NotEqual(usual, o.Page.Shown);
        o.Page.PickGenre(null);
        Assert.Equal(usual, o.Page.Shown);
        Assert.True(o.Find<RadioButton>("ShowFavorites").IsChecked);

        o.Page.OpenGenre(genre, isOriginal: false);
        o.Scope("ShowKnown");
        o.Page.PickGenre(null);
        Assert.True(o.Find<RadioButton>("ShowKnown").IsChecked);
    });

    /// <summary>一覧の行の ◎○△ で、お気に入りに入れる。並びが変わらなければ、行を作り直さない（見ていた所が動かない）（2026-12-27）。</summary>
    [Fact]
    public void Rows_AddFavorites_AndStayWhereTheyAre() => UiThread.Run(async () =>
    {
        var o = await OpenAsync();
        o.Scope("ShowEverything");
        o.Page.Select(o.Page.Shown[0]);
        o.Layout();
        var cards = o.Find<ListBox>("Cards");
        var (rows, entry) = (cards.ItemsSource, o.Page.Shown.First(e => !e.IsFavorite));
        cards.ScrollIntoView(entry);
        o.Layout();
        var button = Inside(cards).OfType<ToggleButton>().First(b => b.DataContext == entry && b.Content is "◎");
        button.IsChecked = true;
        button.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
        Assert.Equal(ComikePriority.Must, o.Store.GetComikeFavorite("C109", entry.Circle.Id)?.Priority);
        Assert.Equal((false, Visibility.Collapsed, Visibility.Visible), (button.IsChecked, entry.AddVisibility, entry.MarkVisibility));
        Assert.Same(rows, cards.ItemsSource);
    });

    /// <summary>回る順で、選んでいる所を「回った」にすると、次に行く所を選ぶ（2026-12-27）。</summary>
    [Fact]
    public void Route_SelectsTheNextStop() => UiThread.Run(async () =>
    {
        var o = await OpenAsync();
        o.Page.ShowSample("route", null);
        o.Layout();
        await o.Page.RouteTask;
        var now = o.Page.Shown.Single(e => e.RouteNumber == 1);
        o.Page.Select(now);
        o.Page.SetVisited(now, true);
        await o.Page.RouteTask;
        Assert.Equal((true, 1), (now.IsVisited, o.Page.Selected?.RouteNumber));
        Assert.NotSame(now, o.Page.Selected);

        // 押し間違いを外したときと、ほかの所を見ているときは、選んだものを替えない
        o.Page.Select(now);
        o.Page.SetVisited(now, false);
        await o.Page.RouteTask;
        Assert.Same(now, o.Page.Selected);
        o.Page.SetVisited(o.Page.Shown.First(e => e.RouteNumber == 2), true);
        await o.Page.RouteTask;
        Assert.Same(now, o.Page.Selected);
    });

    /// <summary>スマホで縦に撮った写真（向きが別に書いてある）は、起こして入れる。</summary>
    [Fact]
    public void PhotosFromAPhone_AreTurnedUpright() => UiThread.Run(async () =>
    {
        var o = await OpenAsync();
        var entry = o.Page.Shown.First(e => o.Files.PicturesOf(ComikePictureKind.Menu, e.Circle.Id).Count == 0);
        var meta = new BitmapMetadata("jpg");
        meta.SetQuery("/app1/ifd/{ushort=274}", (ushort)6);
        var encoder = new JpegBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(Picture(400, 300), null, meta, null));
        var path = _temp.Combine("photo.jpg");
        using (var stream = File.Create(path))
            encoder.Save(stream);
        await o.Page.AddFilesAsync(entry, ComikePictureKind.Menu, [path]);
        var saved = (BitmapSource)ComikeCuts.Load(o.Files.PicturesOf(ComikePictureKind.Menu, entry.Circle.Id)[0], 0)!;
        Assert.Equal((300, 400), (saved.PixelWidth, saved.PixelHeight));
    });

    /// <summary>何件も貼ったとき：読んでいる途中に足しても飛ばさず、やめても続きから、2 回押しても 1 回だけ、選んだ人は覚える。</summary>
    [Fact]
    public void Tweets_AreNotSkippedOrSavedTwice() => UiThread.Run(async () =>
    {
        var o = await OpenAsync();
        var target = o.Page.Shown.First(e => o.Files.PicturesOf(ComikePictureKind.Menu, e.Circle.Id).Count == 0);
        string Count() => o.Find<TextBlock>("TweetCount").Text;
        ComikeTweet Post(string user, string text = "お品書き") => new(user, text, [new(1, Picture(300, 400), false)]);

        o.Page.StartTweets("https://x.com/a/status/2000000031");
        o.Page.StartTweets("https://x.com/a/status/2000000032 https://x.com/a/status/2000000033 https://x.com/a/status/2000000034");
        Assert.Equal("4 件中 1 件目", Count());
        o.Page.TakeTweet(Post("nobody_1"));
        o.Page.ChooseTweetCircle(target);
        await Task.WhenAll(o.Page.SaveTweetAsync(), o.Page.SaveTweetAsync());
        Assert.Single(o.Files.PicturesOf(ComikePictureKind.Menu, target.Circle.Id));
        Assert.Equal("4 件中 2 件目", Count());

        o.Page.ShowSample("cuts", null); // 途中でやめる
        Assert.Contains("残りの 3 件", Said(o).Status[^1]);
        o.Page.StartTweets(null);
        Assert.Equal("3 件中 1 件目", Count());
        o.Page.TakeTweet(Post("Nobody_1")); // 前に自分で選んだ人
        Assert.Equal(target.PlaceText + "　" + target.Name, o.Find<TextBlock>("TweetCircle").Text);

        // 「さらに表示」で文が伸びても、選んで直した値段は残る
        o.Page.TakeTweet(Post("nobody_1", "架空の新刊 500円"));
        (o.Page.TweetPickList[0].IsChecked, o.Page.TweetPickList[0].Name) = (true, "直した名前");
        o.Page.TakeTweet(Post("nobody_1", ""));
        o.Page.TakeTweet(Post("nobody_1", "架空の新刊 500円\n架空の既刊 300円"));
        Assert.Equal([("直した名前", true), ("架空の既刊", false)], o.Page.TweetPickList.Select(p => (p.Name, p.IsChecked)));

        for (var i = 0; i < 3; i++)
            Click(o, "TweetSkip");
        Assert.Equal(Visibility.Collapsed, o.Find<Border>("TweetPane").Visibility);
        Assert.Single(Said(o).Status, s => s.StartsWith("残りの", StringComparison.Ordinal)); // 最後まで見たので、残りはない
    });

    /// <summary>画面に出て、絵が読めるまで待つ。</summary>
    private static async Task ShownAsync(ComikeSlot slot)
    {
        for (var i = 0; i < 200 && slot.Image is null; i++)
            await Task.Delay(20);
        Assert.NotNull(slot.Image);
    }

    private static BitmapSource Picture(int width, int height)
    {
        var bitmap = BitmapSource.Create(width, height, 96, 96, PixelFormats.Bgr32, null, new byte[width * height * 4], width * 4);
        bitmap.Freeze();
        return bitmap;
    }

    private static byte[] Png(BitmapSource image)
    {
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(image));
        using var stream = new MemoryStream();
        encoder.Save(stream);
        return stream.ToArray();
    }

    /// <summary>コミケラボのお気に入りと同じ形（文字と、サークルのページへのリンク）の 1 ページの PDF を書く。</summary>
    internal static void WriteFavorites(string path, IReadOnlyList<string> lines, IReadOnlyList<long> circles)
    {
        var text = string.Concat(lines.Select((line, i) => $"BT /F1 12 Tf 40 {780 - i * 20} Td <{Convert.ToHexString(Encoding.BigEndianUnicode.GetBytes(line))}> Tj ET\n"));
        var links = string.Join("\n", circles.Select((id, i) =>
            $"<< /Type /Annot /Subtype /Link /Rect [300 {780 - i * 20} 400 {795 - i * 20}] /A << /S /URI /URI (https://comicmarket-labo.com/c109/circle/{id}/) >> >>"));
        string[] objects =
        [
            "<< /Type /Catalog /Pages 2 0 R >>",
            "<< /Type /Pages /Kids [3 0 R] /Count 1 >>",
            $"<< /Type /Page /Parent 2 0 R /MediaBox [0 0 595 842] /Contents 4 0 R /Resources << /Font << /F1 5 0 R >> >> /Annots [{links}] >>",
            $"<< /Length {text.Length} >>\nstream\n{text}endstream",
            "<< /Type /Font /Subtype /Type0 /BaseFont /KozMinPr6N-Regular /Encoding /UniJIS-UCS2-H /DescendantFonts [6 0 R] >>",
            "<< /Type /Font /Subtype /CIDFontType0 /BaseFont /KozMinPr6N-Regular /CIDSystemInfo << /Registry (Adobe) /Ordering (Japan1) /Supplement 6 >> /DW 1000 >>",
        ];
        var pdf = new StringBuilder("%PDF-1.7\n");
        var offsets = new List<int>();
        for (var i = 0; i < objects.Length; i++)
        {
            offsets.Add(pdf.Length);
            pdf.Append($"{i + 1} 0 obj\n{objects[i]}\nendobj\n");
        }
        var xref = pdf.Length;
        pdf.Append($"xref\n0 {objects.Length + 1}\n0000000000 65535 f \n");
        foreach (var offset in offsets)
            pdf.Append($"{offset:0000000000} 00000 n \n");
        pdf.Append($"trailer\n<< /Size {objects.Length + 1} /Root 1 0 R >>\nstartxref\n{xref}\n%%EOF\n");
        File.WriteAllBytes(path, Encoding.ASCII.GetBytes(pdf.ToString()));
    }

    private sealed class NullOpener : IFileOpener
    {
        public OpenResult Open(string fullPath) => OpenResult.Opened;

        public OpenResult Reveal(string fullPath) => OpenResult.Opened;
    }

    private sealed class Dialogs : IDialogService
    {
        public string? PickFolder(string title) => null;

        public string? PromptRename(string heading, string currentName, string? extension, Func<string, RenamePreview> preview) => null;

        public bool Confirm(string heading, string message, IReadOnlyList<string> details, string confirmText) => false;

        public string? PromptText(string heading, string message, string initial, string confirmText,
            IReadOnlyList<string> suggestions, Func<string, string?> validate) => null;
    }
}
