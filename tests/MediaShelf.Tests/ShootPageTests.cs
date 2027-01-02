using System.IO;
using System.Net;
using System.Net.Http;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using MediaShelf.App.Collect;
using MediaShelf.App.Diagnostics;
using MediaShelf.App.ViewModels;
using MediaShelf.Collecting;

namespace MediaShelf.Tests;

/// <summary>「イベント › 撮影会」（2026-12-23 ユーザー希望「あとヌード撮影会の情報も得たい」）。主催者・人・場所は架空。</summary>
[Collection(ViewCollection.Name)]
public sealed class ShootPageTests : IDisposable
{
    private readonly CreatorLibrary _library = new();

    public void Dispose() => _library.Dispose();

    private sealed class Web(Dictionary<string, string> pages) : HttpMessageHandler
    {
        public List<string> Asked { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            lock (Asked) Asked.Add(request.RequestUri!.AbsoluteUri);
            return Task.FromResult(pages.TryGetValue(request.RequestUri!.AbsoluteUri, out var body)
                ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body) } : new HttpResponseMessage(HttpStatusCode.NotFound));
        }
    }

    private static DateOnly Today => DateOnly.FromDateTime(DateTime.Today);

    private static string Line(int days, string name) => $"<p>{Today.AddDays(days):yyyy年M月d日} {name}</p>";

    private (ShootPage Page, List<string> Opened, List<string> Registered) Open(ShellViewModel shell)
    {
        var (opened, registered) = (new List<string>(), new List<string>());
        return (new ShootPage(shell, opened.Add, id => _library.Store.GetCreators().Find(c => c.Id == id), registered.Add, name => name == "架空 花子" ? "@fic_hanako" : null), opened, registered);
    }

    private static T Find<T>(ShootPage page, string name) where T : class => (T)page.FindName(name);

    private static List<ShootRow> Rows(ShootPage page) => [.. Find<ListBox>(page, "List").Items.OfType<ShootCards>().SelectMany(c => c.Rows)];

    private ShellViewModel OpenShell(HttpMessageHandler? web = null)
    {
        var shell = _library.Open();
        shell.StartShootWatch(TimeSpan.FromHours(1), new ShootWatcher(_library.Data, web ?? new Web([])));
        return shell;
    }

    private sealed class Pictures(byte[] picture) : HttpMessageHandler
    {
        public List<string> Asked { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var path = request.RequestUri!.AbsolutePath;
            lock (Asked) Asked.Add(path);
            var content = new ByteArrayContent(path == "/broken.png" ? "<html>"u8.ToArray() : picture);
            content.Headers.ContentType = new(path == "/broken.png" ? "text/html" : "image/png");
            if (path == "/events/")
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(Line(5, "架空コスフェス（東京都）")) });
            return Task.FromResult(path == "/robots.txt" ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("User-agent: *\nDisallow: /private/") }
                : new HttpResponseMessage(HttpStatusCode.OK) { Content = content });
        }
    }

    /// <summary>絵は 1 回だけ取って取っておき、断られた場所・絵でないものは取らない。もう出さない日程の絵は、次に読んだときに消す（2026-12-23 ユーザー希望「コスプレイベントはサムネも載せてほしい。あと撮影会」）。</summary>
    [Fact]
    public async Task Pictures_AreFetchedOnce_AndOldOnesAreRemoved()
    {
        var web = new Pictures([1, 2, 3]);
        _library.Open();
        var store = _library.Store;
        var source = store.AddShootSource(ShootKind.Cosplay, "架空の一覧", ShootFinder.CosplayUrl, null);
        store.SaveShoots(source, [new(Today.AddDays(2), "架空の会", "https://example.com/e/1", Image: "https://example.com/a.png")]);
        var watcher = new ShootWatcher(_library.Data, web);
        Assert.Null(await watcher.PictureAsync("https://example.com/a.png", CancellationToken.None, fetch: false)); // 設定で止めている
        Assert.Empty(web.Asked);
        var path = await watcher.PictureAsync("https://example.com/a.png", CancellationToken.None);
        Assert.Equal([1, 2, 3], await File.ReadAllBytesAsync(path!));
        Assert.Equal(path, await watcher.PictureAsync("https://example.com/a.png", CancellationToken.None));
        Assert.Null(await watcher.PictureAsync("https://example.com/private/b.png", CancellationToken.None));
        Assert.Null(await watcher.PictureAsync("https://example.com/broken.png", CancellationToken.None));
        Assert.Null(await watcher.PictureAsync("https://example.com/broken.png", CancellationToken.None));
        Assert.Equal(["/robots.txt", "/a.png", "/broken.png"], web.Asked);

        var old = Path.Combine(Path.GetDirectoryName(path)!, "old.img");
        await File.WriteAllTextAsync(old, "x");
        await watcher.CheckAsync(true, CancellationToken.None);
        Assert.False(File.Exists(old));
        Assert.False(File.Exists(path)); // 新しい一覧に、前の催しはもうない
    }

    /// <summary>撮影会の絵は「ぼかし」に従い、コスプレイベントの絵はぼかさない。</summary>
    [Fact]
    public void Pictures_FollowTheBlurSetting_OnlyForStudios() => UiThread.Run(async () =>
    {
        ShootPage.PicturesForSnapshot = DemoShoots.Picture;
        try
        {
            DemoShoots.Write(_library.Store, Today);
            var shell = OpenShell();
            shell.BlurEnabled = true;
            await shell.LoadShootsAsync();
            shell.ShowNavPage(ShellViewModel.ShootLabel);
            var (page, _, _) = Open(shell);
            UiThread.Layout(page, 1200, 800);
            Assert.All(Rows(page).Where(r => r.Item.Entry.Image.Length > 0), r => Assert.True(r.Picture is not null && r.IsBlurred));
            Assert.All(Rows(page).Where(r => r.Item.Entry.Image.Length == 0), r => Assert.True(r.Picture is null && r.NoPictureVisibility == Visibility.Visible));
            page.ShowKind(ShootKind.Cosplay);
            Assert.NotEmpty(Rows(page));
            Assert.All(Rows(page), r => Assert.True(r.Picture is not null && !r.IsBlurred));
            shell.ShowNavPage(ShellViewModel.AuthorsLabel);
            Assert.Empty(Rows(page));
        }
        finally { ShootPage.PicturesForSnapshot = null; }
    });

    [Fact]
    public void Page_ListsTheDays_NarrowsThem_AndOpensTheOrganisersPage() => UiThread.Run(async () =>
    {
        DemoShoots.Write(_library.Store, Today);
        var shell = OpenShell();
        await shell.LoadShootsAsync();
        shell.ShowNavPage(ShellViewModel.ShootLabel);
        var (page, _, registered) = Open(shell);
        UiThread.Layout(page, 1200, 800);
        Assert.Equal(8, Rows(page).Count);
        Assert.Equal([3, 4, 10, 11, 18], Find<ListBox>(page, "List").Items.OfType<ShootDay>().Select(d => d.Date.DayNumber - Today.DayNumber));
        Assert.Equal((true, false), (Rows(page)[4].IsCancelled, Rows(page)[0].IsCancelled));

        // 登録した人が出る日程だけ
        var people = Find<ToggleButton>(page, "OnlyPeople");
        people.IsChecked = true;
        people.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
        Assert.Equal([DemoShoots.Person, DemoShoots.Person], Rows(page).Select(r => r.Title));
        Assert.Contains(page.MenuOf(Rows(page)[0]).Items.OfType<MenuItem>(), i => i.Header is string text && text.Contains(DemoShoots.Person, StringComparison.Ordinal));
        people.IsChecked = false;
        people.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));

        page.Pick("見本フォトセッション");
        Assert.Equal(2, Rows(page).Count);
        page.Pick(null);
        page.SearchBox.Text = "渋谷";
        Assert.Equal(2, Rows(page).Count);
        page.SearchBox.Text = "";

        // コスプレイベントに切り替える（都道府県で絞る）
        page.ShowKind(ShootKind.Cosplay);
        Assert.Equal(4, Rows(page).Count);
        page.Pick("東京都");
        Assert.Equal(2, Rows(page).Count);
        Assert.Equal((Visibility.Collapsed, Visibility.Collapsed), (Find<ToggleButton>(page, "OnlyPeople").Visibility, Find<Button>(page, "AddButton").Visibility));
        Assert.Empty(registered);
    });

    /// <summary>日程にない人も、検索欄に名前を入れると、X の告知を探せる（2026-12-23 ユーザー決定）。</summary>
    [Fact]
    public void Search_OffersToLookOnX() => UiThread.Run(async () =>
    {
        DemoShoots.Write(_library.Store, Today);
        var shell = OpenShell();
        await shell.LoadShootsAsync();
        shell.ShowNavPage(ShellViewModel.ShootLabel);
        var (page, opened, _) = Open(shell);
        UiThread.Layout(page, 1200, 800);
        var button = Find<Button>(page, "FindOnX");
        Assert.Equal(Visibility.Collapsed, button.Visibility);
        page.SearchBox.Text = "日程にない人";
        Assert.Equal((Visibility.Visible, 0), (button.Visibility, Rows(page).Count));
        button.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
        page.SearchBox.Text = "架空 花子";
        button.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
        Assert.Equal([CreatorSearch.ShootUrl("日程にない人", null), CreatorSearch.ShootUrl("架空 花子", "fic_hanako")], opened);
        page.ShowKind(ShootKind.Cosplay);
        Assert.Equal(Visibility.Collapsed, button.Visibility);
    });

    /// <summary>ホームのカードは、登録した人が出る新しい日程があるときだけ。画面を見たら消え、画面の「新着」の札は、離れるまで残る。</summary>
    [Fact]
    public void NewDatesWithRegisteredPeople_AreOnHome_UntilThePageIsSeen() => UiThread.Run(async () =>
    {
        DemoShoots.Write(_library.Store, Today);
        // 2 回目に読んだときに増えた日程（1 時間後）
        _library.Now += TimeSpan.FromHours(1);
        var studio = _library.Store.GetShootSources().Single(s => s.Name == "架空スタジオ撮影会");
        var before = _library.Store.GetShoots(Today).Where(s => s.SourceId == studio.Id).Select(s => s.Entry).ToList();
        _library.Store.SaveShoots(studio.Id, [.. before, new ShootEntry(Today.AddDays(20), DemoShoots.Person, "https://example.com/shoot/20"), new ShootEntry(Today.AddDays(20), "空野 仮子", "https://example.com/shoot/20")]);
        var shell = OpenShell();
        await shell.LoadShootsAsync();
        Assert.Equal(1, shell.ShootState.NewWithPeople.Count(i => i.Entry.Date == Today.AddDays(20)));
        var cards = HomeViewModel.Describe(HomeNumbers.Unknown, null, DateTime.UtcNow, newShoots: shell.ShootState.NewWithPeople);
        Assert.Equal((ShellViewModel.ShootNewsLabel, true), (cards[^1].Page, cards[^1].NeedsAttention));

        shell.OpenHomeLinkCommand.Execute(ShellViewModel.ShootNewsLabel);
        Assert.True(shell.IsShootPage);
        var (page, _, _) = Open(shell);
        await System.Windows.Threading.Dispatcher.Yield(System.Windows.Threading.DispatcherPriority.Background);
        UiThread.Layout(page, 1200, 800);
        Assert.Empty(shell.ShootState.NewWithPeople);
        Assert.Contains(Rows(page), r => r.Title == "空野 仮子" && r.NewVisibility == Visibility.Visible);
        Assert.DoesNotContain(HomeViewModel.Describe(HomeNumbers.Unknown, null, DateTime.UtcNow, newShoots: shell.ShootState.NewWithPeople), c => c.Page == ShellViewModel.ShootNewsLabel);
        for (var i = 0; i < 100 && _library.Store.GetSetting("shoots_seen_at") is null; i++)
            await Task.Delay(20);
        Assert.NotNull(_library.Store.GetSetting("shoots_seen_at"));
    });

    [Fact]
    public void Dialog_RegistersOnlyOrganisersWhoSayTheirModelsAreAdults() => UiThread.Run(async () =>
    {
        var web = new Web(new()
        {
            ["https://example.com/ok"] = "<title>架空撮影会</title>" + Line(5, "架空 花子") + "<p>出演モデルは全員18歳以上です。</p>",
            ["https://example.com/none"] = "<title>別の撮影会</title>" + Line(5, "架空 月子"),
        });
        _library.Open(); // 集めるを始めたあと
        var watcher = new ShootWatcher(_library.Data, web);
        var dialog = new ShootDialog(null, watcher);
        Assert.False(await dialog.SaveAsync("example"));
        Assert.Contains("https://", dialog.Message, StringComparison.Ordinal);
        Assert.False(dialog.AsksForRules); // 書いてあるページの欄は、自動で見つからなかったときだけ（2027-01-02）
        Assert.False(await dialog.SaveAsync("https://example.com/none"));
        Assert.Contains("18 歳以上", dialog.Message, StringComparison.Ordinal);
        Assert.True(dialog.AsksForRules);
        Assert.Empty(_library.Store.GetShootSources());
        Assert.True(await dialog.SaveAsync("https://example.com/ok"));
        Assert.Equal("架空撮影会", dialog.Saved);
        Assert.Equal(["架空 花子"], watcher.Load().Items.Select(i => i.Entry.Title));
        Assert.False(watcher.Load().Items[0].IsNew); // 登録したときからあったものは、新着にしない
    });

    /// <summary>コスプレイベントの一覧は、その画面を初めて開いたときから読む。1 日に 1 回だけ。</summary>
    [Fact]
    public void CosplayList_IsReadFromTheFirstTimeItIsOpened_OnceADay() => UiThread.Run(async () =>
    {
        var web = new Web(new() { [ShootFinder.CosplayUrl] = Line(5, "架空コスフェス（東京都）") });
        var shell = OpenShell(web);
        shell.ShowNavPage(ShellViewModel.ShootLabel);
        var (page, _, _) = Open(shell);
        Assert.Equal(Visibility.Visible, Find<Button>(page, "EmptyAdd").Visibility);
        Assert.Empty(web.Asked);
        page.ShowKind(ShootKind.Cosplay);
        for (var i = 0; i < 200 && Rows(page).Count == 0; i++)
            await Task.Delay(20);
        Assert.Single(Rows(page));
        var asked = web.Asked.Count;
        await shell.ReadShootsAsync(force: false);
        Assert.Equal(asked, web.Asked.Count);
        await shell.ReadShootsAsync(force: true);
        Assert.True(web.Asked.Count > asked);
    });
}
