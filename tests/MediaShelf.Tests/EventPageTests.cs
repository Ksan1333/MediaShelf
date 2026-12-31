using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using MediaShelf.App.Collect;
using MediaShelf.App.Collect.Creators;
using MediaShelf.App.Diagnostics;
using MediaShelf.App.ViewModels;
using MediaShelf.Collecting;

namespace MediaShelf.Tests;

/// <summary>コミケ以外の即売会（2026-12-23 ユーザー希望「他のイベントを自動で紐づけたり地図を作ってほしい」）。催し・サークル・作者は架空。</summary>
[Collection(ViewCollection.Name)]
public sealed class EventPageTests : IDisposable
{
    private readonly CreatorLibrary _library = new();

    public void Dispose() => _library.Dispose();

    private string Folder => CollectView.CollectFolder(_library.Data);

    private string Root => Path.Combine(Folder, "comike");

    private (ComikePage Page, List<string> Said) Open(ShellViewModel shell)
    {
        var said = new List<string>();
        var page = new ComikePage(shell, _library.Store, Root, said.Add, () => Task.FromResult<Microsoft.Web.WebView2.Core.CoreWebView2Environment?>(null), _ => { }, _ => { }, DemoComike.Thumbnails, () => new(2026, 12, 20)); // C109 が始まる前の日に決めておく
        return (page, said);
    }

    private static T Find<T>(ComikePage page, string name) where T : class => (T)page.FindName(name);

    [Fact]
    public void AnyEvent_HasAList_AndAMapDrawnFromThePlaces() => UiThread.Run(async () =>
    {
        DemoComike.WriteOther(_library.Store, Folder);
        var (page, said) = Open(_library.Open());
        await page.ReloadAsync();
        UiThread.Layout(page, 1200, 800);
        // コミケの一覧がこの PC になければ、一覧のある催しから始める
        Assert.Equal((DemoComike.OtherEvent, "架空オンリー 3"), (page.EventId, Find<TextBlock>(page, "EventText").Text));
        var days = Find<ListBox>(page, "DayTabs");
        Assert.Equal((Visibility.Visible, Visibility.Collapsed, false), (days.Visibility, Find<Button>(page, "HallPick").Visibility, page.Selected!.HasCuts));
        Assert.Equal(_library.Store.GetComikeFavorites(DemoComike.OtherEvent).Count, page.Shown.Count);
        // 1 日だけなので「すべての日」は出さない。右の「振り返り」から、「サークル」を押して戻れる
        Assert.Equal([(true, "すべての日"), (false, "サークル"), (false, "振り返り")], days.Items.Cast<ComikeTab>().Select(t => (t.IsHidden, t.Text)));
        Assert.Equal(1, days.SelectedIndex);
        var all = page.Shown;
        page.SetResult(all[1], new(ComikeOutcome.Bought, 600));
        days.SelectedIndex = 2;
        Assert.Contains(all[1], page.Shown);
        Assert.Contains("600 円", Find<TextBlock>(page, "SpentText").Text);
        days.SelectedIndex = 1;
        Assert.Equal(all, page.Shown);

        page.ShowSample("map", "B07b");
        UiThread.Layout(page, 1200, 800);
        Assert.Equal(Visibility.Visible, Find<Border>(page, "MapPane").Visibility);
        Assert.Equal(Visibility.Collapsed, Find<StackPanel>(page, "EmptyPane").Visibility);
        Assert.Equal("B07b", Find<TextBlock>(page, "PlaceText").Text);
        Assert.Empty(said);
        Assert.DoesNotContain(ComikePage.SitesOf(DemoComike.OtherEvent, page.Selected!.Circle), s => s.Url.Contains("circle.ms", StringComparison.Ordinal) || s.Url.Contains("comicmarket", StringComparison.Ordinal));
    });

    /// <summary>作者のページの札から来たら、その回に切り替えて、その人の机を見せる。</summary>
    [Fact]
    public void OpenEvent_SwitchesTheEvent_AndShowsTheDesk() => UiThread.Run(async () =>
    {
        DemoComike.Write(_library.Store, Folder);
        DemoComike.WriteOther(_library.Store, Folder);
        var shell = _library.Open();
        var (page, _) = Open(shell);
        await page.ReloadAsync();
        UiThread.Layout(page, 1200, 800);
        Assert.Equal("C109", page.EventId);
        var circle = new ComikeFiles(Root, DemoComike.OtherEvent).LoadCircles().First(c => c.Place == "D11a");
        shell.OpenEvent(DemoComike.OtherEvent, circle.Id);
        Assert.Equal(ShellViewModel.ComikeLabel, shell.SelectedNav?.Label);
        await page.ReloadAsync();
        await page.PlaceTask; // その人の机の地図は、一覧のあとに裏で読む
        UiThread.Layout(page, 1200, 800);
        Assert.Equal((DemoComike.OtherEvent, circle.Id, Visibility.Visible), (page.EventId, page.Selected?.Circle.Id, Find<FrameworkElement>(page, "PlacePane").Visibility));
        Assert.Null(shell.WantedEvent);
    });

    /// <summary>自動で足した回（一覧はまだ）: いつ取るのかを書く。一覧のないカタログの催しは、自分で入れられるようにする。</summary>
    [Fact]
    public void AutomaticEvents_WithoutAList_SayWhatHappensNext() => UiThread.Run(async () =>
    {
        DemoComike.WriteOther(_library.Store, Folder);
        var day = DateOnly.FromDateTime(DateTime.Today).AddDays(17);
        new ComikeFiles(Root, "こみトレ99").SaveInfo(new("こみトレ99", [day]) { Name = "こみトレ99", Series = EventFinder.ComicTreasure, Site = "https://fiction.example/" });
        new ComikeFiles(Root, "サンクリ2099Spring").SaveInfo(new("サンクリ2099Spring", [day.AddDays(40)]) { Name = "サンクリ 2099 Spring", Series = EventFinder.SunshineCreation, ListUrl = "https://fiction.example/list/" });
        var (page, _) = Open(_library.Open());
        await page.ReloadAsync();
        Assert.Equal(DemoComike.OtherEvent, page.EventId); // 近くても、一覧のない回からは始めない
        List<string> Menu()
        {
            var menu = new ContextMenu();
            page.FillEventMenu(menu);
            return [.. menu.Items.OfType<MenuItem>().Select(i => (string)i.Header)];
        }

        await page.ShowEventAsync("こみトレ99");
        UiThread.Layout(page, 1200, 800);
        Assert.Equal("サークルの一覧は、まだありません", Find<TextBlock>(page, "EmptyTitle").Text);
        Assert.Contains("写した文字を入れると", Find<TextBlock>(page, "EmptyText").Text);
        Assert.Contains("このイベントを直す…", Menu());
        Assert.DoesNotContain("このイベントを消す…", Menu());

        await page.ShowEventAsync("サンクリ2099Spring");
        UiThread.Layout(page, 1200, 800);
        Assert.Contains("公開されたら、自動で取ります", Find<TextBlock>(page, "EmptyText").Text);
        Assert.Contains("一覧を今すぐ取る", Menu());
        Assert.DoesNotContain("このイベントを直す…", Menu());
    });

    /// <summary>裏の見張りが一覧を取り直したら、次に開いたときに新しい場所で出す。書きかけのメモは残す。</summary>
    [Fact]
    public void ListTakenAgainInTheBackground_IsReadOnTheNextOpen() => UiThread.Run(async () =>
    {
        DemoComike.WriteOther(_library.Store, Folder);
        var (page, _) = Open(_library.Open());
        await page.ReloadAsync();
        UiThread.Layout(page, 1200, 800);
        var entry = page.Shown.First(e => e.IsFavorite);
        page.Select(entry);
        Find<TextBox>(page, "MemoBox").Text = "新刊 2 冊";

        var list = Directory.EnumerateFiles(new ComikeFiles(Root, DemoComike.OtherEvent).Folder, "*.json", SearchOption.AllDirectories).Single(f => File.ReadAllText(f).Contains(entry.Circle.Place, StringComparison.Ordinal));
        File.WriteAllText(list, File.ReadAllText(list).Replace($"\"{entry.Circle.Place}\"", "\"Z99a\"", StringComparison.Ordinal));
        File.SetLastWriteTime(list, DateTime.Now.AddMinutes(1));
        await page.ReloadAsync();
        Assert.Same(entry, page.Selected);
        Assert.Equal(("Z99a", "Z99a", "新刊 2 冊", "新刊 2 冊"), (entry.Circle.Place, Find<TextBlock>(page, "PlaceText").Text, entry.Memo, Find<TextBox>(page, "MemoBox").Text));
    });

    [Fact]
    public void Menu_IsSaved_ShownOnTheCircle_AndRemoved() => UiThread.Run(async () =>
    {
        DemoComike.WriteOther(_library.Store, Folder);
        var (page, _) = Open(_library.Open());
        await page.ReloadAsync();
        UiThread.Layout(page, 1200, 800);
        var files = new ComikeFiles(Root, DemoComike.OtherEvent);
        var entry = page.Shown.First(e => files.PicturesOf(ComikePictureKind.Menu, e.Circle.Id).Count == 0);
        page.Select(entry);
        Assert.Equal(Visibility.Visible, Find<TextBlock>(page, "MenuHint").Visibility);

        // 透けた地は白になる
        var clear = BitmapSource.Create(400, 600, 96, 96, PixelFormats.Bgra32, null, new byte[400 * 600 * 4], 1600);
        Assert.True(await page.AddPicturesAsync(entry, [(ComikePictureKind.Menu, clear), (ComikePictureKind.Menu, clear)]));
        var saved = files.PicturesOf(ComikePictureKind.Menu, entry.Circle.Id);
        Assert.Equal([$"{entry.Circle.Id}-1.jpg", $"{entry.Circle.Id}-2.jpg"], saved.Select(Path.GetFileName));
        var pixel = new byte[4];
        new FormatConvertedBitmap(BitmapFrame.Create(new Uri(saved[0]), BitmapCreateOptions.None, BitmapCacheOption.OnLoad), PixelFormats.Bgr32, null, 0).CopyPixels(new Int32Rect(10, 10, 1, 1), pixel, 4, 0);
        Assert.True(pixel[0] > 250 && pixel[1] > 250 && pixel[2] > 250);
        for (var i = 0; i < 100 && Find<ItemsControl>(page, "MenuShots").Items.Count == 0; i++)
            await Task.Delay(20);
        Assert.Equal(["お品書き 1 / 2", "お品書き 2 / 2"], Find<ItemsControl>(page, "MenuShots").Items.Cast<ComikeShot>().Select(s => s.Label));
        Assert.Equal(Visibility.Collapsed, Find<TextBlock>(page, "MenuHint").Visibility);
        Assert.EndsWith("-3.jpg", files.NextPicturePath(ComikePictureKind.Menu, entry.Circle.Id));
        Assert.Equal(["お品書き", "新刊"], entry.Slots.Select(s => s.Label)); // カットは、コミケだけ
    });

    /// <summary>コスプレなど、ジャンルで絞る（お気に入りにいなければ、すべてのサークルから）。</summary>
    [Fact]
    public void Genre_NarrowsTheCircles() => UiThread.Run(async () =>
    {
        DemoComike.Write(_library.Store, Folder, favorites: false);
        var (page, _) = Open(_library.Open());
        await page.ReloadAsync();
        UiThread.Layout(page, 1200, 800);
        Assert.Equal(Visibility.Visible, Find<Button>(page, "GenreButton").Visibility);
        page.PickGenre("ゲーム(その他)");
        UiThread.Layout(page, 1200, 800);
        Assert.True(Find<RadioButton>(page, "ShowEverything").IsChecked);
        Assert.NotEmpty(page.Shown);
        Assert.All(page.Shown, e => Assert.Equal("ゲーム(その他)", e.Circle.Genre));
        page.PickGenre(null);
        Assert.Contains(page.Shown, e => e.Circle.Genre != "ゲーム(その他)");
    });

    /// <summary>ジャンルの表（2026-12-23 ユーザー希望「コミケをジャンルで一覧表示」）: 数えて並べ、選ぶとその日のサークルを出す。原作は日をまたぐ。</summary>
    [Fact]
    public void GenreTable_CountsEverything_AndOpensTheCircles() => UiThread.Run(async () =>
    {
        DemoComike.Write(_library.Store, Folder);
        var (page, _) = Open(_library.Open());
        await page.ReloadAsync();
        UiThread.Layout(page, 1300, 900);
        List<ComikeGenreTile> Tiles() => [.. Find<ItemsControl>(page, "GenreGroups").Items.Cast<ComikeGenreGroup>().SelectMany(g => g.Tiles)];

        page.ShowSample("genres", null);
        UiThread.Layout(page, 1300, 900);
        var all = new ComikeFiles(Path.Combine(Folder, "comike"), ComikePage.DefaultEvent).LoadCircles();
        Assert.Equal(all.Count, Tiles().Sum(t => t.Genre.Count));
        Assert.Contains(Tiles(), t => t.Genre.Favorites > 0);
        Assert.Equal((Visibility.Visible, Visibility.Collapsed, false), (Find<FrameworkElement>(page, "GenrePane").Visibility, Find<FrameworkElement>(page, "DetailPane").Visibility, Find<ListBox>(page, "DayTabs").IsHitTestVisible));

        var second = Tiles().First(t => t.Genre.MainDay == 2);
        page.OpenGenre(second.Genre, isOriginal: false);
        UiThread.Layout(page, 1300, 900);
        Assert.False(Find<System.Windows.Controls.Primitives.ToggleButton>(page, "MapMode").IsChecked);
        Assert.Equal(second.Name, Find<TextBlock>(page, "GenreText").Text);
        // いくつもの日にいるジャンルは「すべての日」、1 日だけならその日を出す
        Assert.Equal((true, second.Genre.PerDay.Count(n => n > 0) > 1 ? 0 : 2), (Find<ListBox>(page, "DayTabs").IsHitTestVisible, Find<ListBox>(page, "DayTabs").SelectedIndex));
        Assert.Equal(second.Genre.Count, page.Shown.Count);
        Assert.All(page.Shown, e => Assert.Equal(second.Name, e.Circle.Genre));

        page.ShowSample("originals", null);
        UiThread.Layout(page, 1300, 900);
        var original = Tiles()[0];
        Assert.Equal(all.Count(c => c.Originals.Contains(original.Name)), original.Genre.Count);
        page.OpenGenre(original.Genre, isOriginal: true);
        Assert.Equal(original.Name, Find<TextBlock>(page, "GenreText").Text); // ジャンルの絞り込みは外れる
        Assert.All(page.Shown, e => Assert.Contains(original.Name, e.Circle.Originals));
        page.PickGenre(null);
        Assert.Contains(page.Shown, e => !e.Circle.Originals.Contains(original.Name));
    });

    // ───────────── 足す窓 ─────────────

    [Fact]
    public void Dialog_AddsAnEventFromCopiedText_AndTellsWhatIsWrong() => UiThread.Run(async () =>
    {
        Directory.CreateDirectory(Root);
        var dialog = new EventDialog(null, new EventFinder(Root), null);
        Assert.False(await dialog.SaveAsync());
        Assert.Contains("名前", dialog.Error, StringComparison.Ordinal);
        dialog.Fill("架空の会 2", "2027年2月30日", listText: "A01a\t架空工房\t架空太郎\nA01b\t架空堂\t架空花子\nA02a\t架空社\t架空次郎");
        Assert.False(await dialog.SaveAsync());
        Assert.Contains("開催日", dialog.Error, StringComparison.Ordinal);
        dialog.Fill(days: "2027年2月14日");
        Assert.True(await dialog.SaveAsync());
        Assert.Equal(("架空の会2", "架空の会 2", 3), (dialog.Saved!.Id, dialog.Saved.Title, dialog.Saved.CircleCount));
        Assert.Equal([new DateOnly(2027, 2, 14)], new ComikeFiles(Root, "架空の会2").Info.Days);

        // 名前と日だけを直しても、一覧はそのまま
        var edit = new EventDialog(null, new EventFinder(Root), dialog.Saved);
        edit.Fill("架空の会 2（延期）", "2027/3/1");
        Assert.True(await edit.SaveAsync());
        var files = new ComikeFiles(Root, "架空の会2");
        Assert.Equal(("架空の会 2（延期）", 3), (files.Info.Title, files.LoadCircles().Count));
    });

    // ───────────── 作者との結び付け ─────────────

    private sealed class NoWeb : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound) { Content = new StringContent("", Encoding.UTF8), RequestMessage = request });
    }

    /// <summary>機能をあとから入れると、起動し直さずに結び付ける。</summary>
    [Fact]
    public async Task TurningTheFeatureOnLater_LinksAuthors()
    {
        DemoComike.WriteOther(_library.Store, Folder);
        var shell = _library.Open();
        Assert.True(shell.SetFeature(Core.Features.Feature.Comike, false));
        shell.StartEventWatch(TimeSpan.FromHours(1), new EventWatcher(_library.Data, new NoWeb()));
        await shell.EventRound;
        Assert.Empty(shell.EventState.Links);
        Assert.True(shell.SetFeature(Core.Features.Feature.Comike, true));
        await shell.EventRound;
        Assert.NotEmpty(shell.EventState.Links);
        shell.SetFeature(Core.Features.Feature.Comike, false); // 切ると、調べるのも止まる
    }

    [Fact]
    public async Task Watch_LinksAuthors_ForTheHomeCard_ThePills_AndTheFilter()
    {
        DemoComike.WriteOther(_library.Store, Folder);
        var attending = _library.Store.GetCreators().Count;
        var stranger = _library.Register("だれとも合わない作者", urls: "https://x.com/fic_nobody");
        var shell = _library.Open();
        shell.StartEventWatch(TimeSpan.FromHours(1), new EventWatcher(_library.Data, new NoWeb()));
        await shell.EventRound;

        Assert.Equal(attending, shell.EventState.Links.Select(l => l.CreatorId).Distinct().Count());
        var link = shell.EventState.Links[0];
        Assert.Equal((DemoComike.OtherEvent, link.Circle.Place), (shell.EventsOf(link.CreatorId).Single().Event.Id, shell.EventsOf(link.CreatorId).Single().Link.Circle.Place));
        Assert.Empty(shell.EventsOf(stranger));
        Assert.Contains(DemoComike.OtherEvent, _library.Store.GetCreators().Single(c => c.Id == link.CreatorId).Tags);

        // 作者別の絞り込み
        var book = _library.Book(shell);
        Assert.Equal([(DemoComike.OtherEvent, attending)], book.Events.Select(e => (e.Event.Id, e.Count)));
        book.Filter = new CreatorFilter(Event: DemoComike.OtherEvent);
        book.Arrange();
        Assert.Equal(attending, book.Shown.Count);
        Assert.DoesNotContain(book.Shown, p => p.Data!.Id == stranger);

        // ホームのカード: 見るまで目立たせる
        var today = DateOnly.FromDateTime(DateTime.Today);
        var next = ShellViewModel.NextEvent(shell.EventState, today);
        Assert.Equal((DemoComike.OtherEvent, attending, true), (next!.Value.Event.Id, next.Value.People, next.Value.IsNew));
        var card = HomeViewModel.Describe(HomeNumbers.Unknown, null, DateTime.UtcNow, nextEvent: next)[^1];
        Assert.Equal((ShellViewModel.EventNewsLabel, $"架空オンリー 3　{attending} 人", true), (card.Page, card.Title, card.NeedsAttention));
        shell.OpenHomeLinkCommand.Execute(ShellViewModel.EventNewsLabel);
        Assert.Equal(DemoComike.OtherEvent, shell.WantedEvent?.Event);
        Assert.False(ShellViewModel.NextEvent(shell.EventState, today)!.Value.IsNew);
        Assert.Null(ShellViewModel.NextEvent(shell.EventState, today.AddDays(60))); // 終わった催しは出さない

        // 「この人ではない」は、結び付け直しても戻らない
        await shell.RejectEventAsync(link);
        Assert.Empty(shell.EventsOf(link.CreatorId));
        var (again, _) = new EventWatcher(_library.Data, new NoWeb()).Link();
        Assert.DoesNotContain(again.Links, l => l.CreatorId == link.CreatorId);
        for (var i = 0; i < 1500 && _library.Store.GetSetting("event_links_seen")?.Contains(DemoComike.OtherEvent, StringComparison.Ordinal) != true; i++) // 裏で書くので、まだないこともある
            await Task.Delay(20);
        Assert.Equal(attending, again.SeenCount.Count == 0 ? attending : again.SeenCount[DemoComike.OtherEvent]);
    }
}
