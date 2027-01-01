using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Controls;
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
using Microsoft.Web.WebView2.Core;

namespace MediaShelf.Tests;

/// <summary>
/// コミケモードの「サイト」とサークルカットの保存（2026-12-15 ユーザー希望「サークルカットは必須」）。この PC の WebView2 を見えない窓で動かし、
/// 公式カタログと同じ形に作った架空のページを、テストの中から返す（外へは 1 回もつながない）。
/// </summary>
[Collection(ViewCollection.Name)]
public sealed class ComikeBrowserTests : IDisposable
{
    /// <summary>WS_POPUP だけ（WS_VISIBLE を付けないので、窓は画面に出ない）。</summary>
    private const int Invisible = unchecked((int)0x80000000);

    private readonly TempDirectory _temp = new();

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        _temp.Dispose();
    }

    private static ComikeCircle Circle(long id, string place, string name) => new(id, 1, "east123", place, name, "", "");

    /// <summary>一覧のページのカットは、リンクの番号か、場所と名前の両方が合うサークルのものとして保存する。決まらなければ保存しない。</summary>
    [Fact]
    public void CutOnAListPage_BelongsToTheCircle_WithTheSamePlaceAndName()
    {
        var picture = BitmapSource.Create(1, 1, 96, 96, PixelFormats.Bgr32, null, new byte[4], 4);
        ComikeCircle[] circles = [Circle(1, "東ア05a", "架空の店"), Circle(2, "東ア05b", "架空の店 二号"), Circle(3, "西ア05a", "ほかの店"), Circle(4, "東イ10ab", "ＡＢＣ本舗"), Circle(5, "東ウ01a", "banana"), Circle(6, "西ア05a", "架空の店")];
        var byId = circles.ToDictionary(c => c.Id);
        var byPlace = ComikeBrowser.ByPlace(circles);
        long? Of(string text, long? id = null, IReadOnlyCollection<long>? only = null) =>
            ComikeBrowser.CircleOf(new(id, text, picture), byId, only is null ? byPlace : ComikeBrowser.ByPlace(circles.Where(c => only.Contains(c.Id))))?.Id;

        Assert.Equal(3, Of("", id: 3));
        Assert.Null(Of("東ア05a 架空の店", id: 999)); // 一覧にない番号
        Assert.Equal(2, Of("東1ホール\nア-05b\n架空の店　二号"));
        Assert.Equal(4, Of("イ10ab\nabc本舗")); // 全角・大文字の違いは見ない
        Assert.Equal(5, Of("ウ01a\nbanana")); // 「a」のあとの名前が「b」で始まると「ab」に見える
        Assert.Null(Of("ア05a\n知らない店"));
        Assert.Null(Of("架空の店")); // 場所がない
        Assert.Null(Of("ア05a\n架空の店")); // 東と西に同じ場所と名前がある → 決まらない
        Assert.Equal(1, Of("ア05a\n架空の店", only: [1, 2, 3]));
    }

    [Fact]
    public void Cuts_AreSavedFromTheOfficialPages_WithoutFetchingAgain() => UiThread.Run(async () =>
    {
        var folder = _temp.Combine("collect");
        Directory.CreateDirectory(folder);
        var store = new Store(Path.Combine(folder, "collect.db"));
        DemoComike.Write(store, folder, favorites: false);
        var files = new ComikeFiles(Path.Combine(folder, "comike"), ComikePage.DefaultEvent);
        var circles = files.LoadCircles().Where(c => c is { Day: 1, Hall: "east123" }).Take(6).ToList();
        store.SaveComikeFavorites("C109", circles.Take(5).Select(c => (c, ComikePriority.Want)));

        var database = new CatalogDatabase(_temp.Combine("library.db"));
        database.Migrate();
        var shell = new ShellViewModel(new LibraryService(new CatalogStore(database), new FakeVolumeCatalog(), new DirectoryWalker(new ZipInspector())), new NullOpener(), new Dialogs());
        var status = new List<string>();
        var environment = await CoreWebView2Environment.CreateAsync(null, _temp.Combine("browser"), new CoreWebView2EnvironmentOptions());
        var page = new ComikePage(shell, store, Path.Combine(folder, "comike"), status.Add, () => Task.FromResult<CoreWebView2Environment?>(environment), _ => { }, _ => { }, DemoComike.Thumbnails, () => new(2026, 12, 20)); // C109 が始まる前の日に決めておく
        var root = new Grid { Width = 1200, Height = 800 };
        root.Children.Add(page);
        var window = new HwndSource(new HwndSourceParameters("MediaShelf.Tests") { Width = 1200, Height = 800, WindowStyle = Invisible }) { RootVisual = root };
        var requests = new List<string>();
        var login = false;
        page.Browser.View.CoreWebView2InitializationCompleted += (_, _) =>
        {
            var core = page.Browser.View.CoreWebView2;
            core.AddWebResourceRequestedFilter("*", CoreWebView2WebResourceContext.All);
            core.WebResourceRequested += (_, a) =>
            {
                requests.Add(a.Request.Uri);
                var path = new Uri(a.Request.Uri).AbsolutePath;
                var (type, body) = path.StartsWith("/cut/", StringComparison.Ordinal) ? ("image/png", Png(int.Parse(path.Split('/')[^1])))
                    : path.StartsWith("/Circle/", StringComparison.Ordinal) ? ("text/html; charset=utf-8", Encoding.UTF8.GetBytes(login ? DetailPage(long.Parse(path.Split('/')[^1])) : "<html><body>架空のログインの案内</body></html>"))
                    : path == "/circle/list" ? ("text/html; charset=utf-8", Encoding.UTF8.GetBytes(ListPage(circles)))
                    : path == "/search" ? ("text/html; charset=utf-8", Encoding.UTF8.GetBytes("<a href='/fic_author/status/3000000001'>投稿</a>"))
                    : path.StartsWith("/media/", StringComparison.Ordinal) ? ("image/png", Png(1))
                    : path.Contains("/status/", StringComparison.Ordinal) ? ("text/html; charset=utf-8", Encoding.UTF8.GetBytes(TweetPage.Replace("/photo/3\" id=\"late\"", path.EndsWith('2') ? "\"" : "/photo/3\" id=\"late\"", StringComparison.Ordinal).Replace("3000000001", path.Split('/')[^1], StringComparison.Ordinal)))
                    : ("text/plain", Array.Empty<byte>());
                a.Response = environment.CreateWebResourceResponse(new MemoryStream(body), 200, "OK", $"Content-Type: {type}");
            };
        };
        try
        {
            await page.ReloadAsync();
            Assert.Equal(circles[0].Id, page.Selected!.Circle.Id);
            page.ShowSample("site", null);
            await LoadedAsync(page, $"/Circle/{circles[0].Id}");

            // ログインする前のページにはカットがないので、どうすればよいかを出すだけ
            await page.SaveCutsAsync(next: false);
            Assert.False(Directory.Exists(files.CutFolder));
            Assert.Contains("ログイン", status.Last());

            login = true;
            page.Browser.Reload();
            await page.Browser.View.CoreWebView2.ExecuteScriptAsync("1");
            await UntilAsync(async () => await Script(page, "document.querySelectorAll('img.native-cut-image').length") == "1" && await Script(page, "document.images[0].complete") == "true");

            // 「保存して次へ」：今のサークルのカットを保存して、まだカットのない次のサークルのページを開く
            await page.SaveCutsAsync(next: true);
            Assert.Equal((240, 340), SizeOf(files.CutPath(circles[0].Id)));
            Assert.Single(requests, r => r.EndsWith($"/cut/{circles[0].Id % 1000}", StringComparison.Ordinal)); // 保存するのに、もう一度は取りに行かない
            Assert.Equal(circles[1].Id, page.Selected!.Circle.Id);
            await LoadedAsync(page, $"/Circle/{circles[1].Id}");

            // 一覧のページ：どのサークルか分かるものを全部。読めなかった絵・知らないサークルの絵は保存しない
            page.Browser.Open("https://webcatalog.circle.ms/circle/list?page=1");
            await LoadedAsync(page, "/circle/list");
            await UntilAsync(async () => await Script(page, "[...document.images].every(i => i.complete)") == "true");
            var listed = requests.Count(r => r.Contains("/cut/"));
            await page.SaveCutsAsync(next: false);
            Assert.Equal(listed, requests.Count(r => r.Contains("/cut/")));
            Assert.Equal(circles.Take(4).Select(c => c.Id).Order(), Directory.GetFiles(files.CutFolder).Select(f => long.Parse(Path.GetFileNameWithoutExtension(f))).Order());
            Assert.Contains("枚のうち、4 枚を保存しました", status.Last());
            Assert.DoesNotContain(requests, r => !r.StartsWith("https://webcatalog.circle.ms/", StringComparison.Ordinal)); // ほかのサイトへは行っていない

            // どこから開いた X のページでも、投稿を押すと右が保存の欄になる。保存しても、投稿のページのまま動かさない（2026-12-28）
            var target = page.Shown.First(e => e.Circle.Id == circles[4].Id);
            Visibility Seen(string name) => ((FrameworkElement)page.FindName(name)).Visibility;
            page.OpenPage(new(Sources.X, "X", "https://x.com/search"));
            await UntilAsync(async () => page.Browser.View.CoreWebView2.Source == "https://x.com/search" && await Script(page, "document.links.length") == "1");
            await UntilAsync(() => Task.FromResult(Seen("SaveHint") == Visibility.Visible)); // 保存のしかたを書いておく
            Assert.Equal((Visibility.Visible, Visibility.Collapsed), (Seen("DetailPane"), Seen("TweetPane")));
            await page.Browser.View.CoreWebView2.ExecuteScriptAsync("document.links[0].click()");
            await UntilAsync(() => Task.FromResult(((ItemsControl)page.FindName("TweetShots")).Items.Count == 2));
            page.ChooseTweetCircle(target);
            await page.SaveTweetAsync();
            Assert.Equal(2, files.PicturesOf(ComikePictureKind.Menu, target.Circle.Id).Count);
            Assert.True(files.HasSource("3000000001"));
            await Task.Delay(700); // 前は、ここで前のページへ戻っていた
            Assert.Contains("/status/3000000001", page.Browser.View.CoreWebView2.Source);
            Assert.Equal((Visibility.Visible, "✓ 保存しました"), (Seen("TweetPane"), ((Button)page.FindName("TweetSave")).Content));
            await page.BackInSiteAsync(); // 自分で戻れば探していた一覧へ。右も、サークルの欄に戻る
            await UntilAsync(() => Task.FromResult(page.Browser.View.CoreWebView2.Source == "https://x.com/search" && Seen("DetailPane") == Visibility.Visible));
            Assert.Equal((Visibility.Collapsed, Visibility.Visible), (Seen("TweetPane"), Seen("SaveHint")));

            // 「登録」：貼った投稿を開き、絵がそろったら、押さなくても保存する
            page.Select(page.Shown.First(e => e.Circle.Id == circles[3].Id));
            ((TextBox)page.FindName("PostBox")).Text = "https://x.com/fic_author/status/3000000002";
            page.RegisterPosts();
            await UntilAsync(() => Task.FromResult(((Button)page.FindName("TweetSave")).Content is "✓ 保存しました"));
            Assert.Equal(2, files.PicturesOf(ComikePictureKind.Menu, circles[3].Id).Count + files.PicturesOf(ComikePictureKind.New, circles[3].Id).Count);
        }
        finally
        {
            var exited = new TaskCompletionSource();
            environment.BrowserProcessExited += (_, _) => exited.TrySetResult();
            page.Browser.Close();
            window.Dispose();
            await Task.WhenAny(exited.Task, Task.Delay(TimeSpan.FromSeconds(10)));
        }
    });

    /// <summary>
    /// 「出ている投稿をまとめて入れる」（2026-12-31 ユーザー希望「外したけど、自動で新しく登録してくれないの？」）：
    /// 今出ている本人の投稿のうち、この回のお品書きと新刊だけを順に開いて入れる。ほかの人・ふだんの絵・前の回の投稿は入れない。
    /// </summary>
    [Fact]
    public void PostsOnTheList_AreAddedInOnePress() => UiThread.Run(async () =>
    {
        var folder = _temp.Combine("collect");
        Directory.CreateDirectory(folder);
        var store = new Store(Path.Combine(folder, "collect.db"));
        DemoComike.Write(store, folder, favorites: false);
        var files = new ComikeFiles(Path.Combine(folder, "comike"), ComikePage.DefaultEvent);
        var circle = files.LoadCircles().First(c => c is { Day: 1, Hall: "east123", X: not null });
        store.SaveComikeFavorites("C109", [(circle, ComikePriority.Want)]);
        static string Id(int month, int day, int n = 0, int year = 2026) => ((new DateTimeOffset(year, month, day, 12, 0, 0, TimeSpan.Zero).ToUnixTimeMilliseconds() - 1_288_834_974_657 + n) << 22).ToString();
        string Post(string user, string id, string text, int photos = 1, string more = "") => $"""
            <article><a href="/{user}">架空の作者</a><div data-testid="tweetText">{text}</div>{string.Concat(Enumerable.Range(1, photos).Select(i => $"<a href=\"/{user}/status/{id}/photo/{i}\"><img src=\"https://pbs.twimg.com/media/{id}{i}?format=png&name=small\"></a>"))}{more}
            <a href="/{user}/status/{id}"><time datetime="2026-12-26">12月26日</time></a></article>
            """;
        var (menu, sample, daily, old, bare) = (Id(12, 27), Id(12, 20), Id(12, 21), Id(8, 10), Id(12, 22));
        var quoted = $"<div role=\"link\"><a href=\"/fic_other/status/{Id(12, 1)}/photo/1\"><img></a></div>";
        var pages = new Dictionary<string, string>
        {
            [menu] = Post(circle.X!, menu, "【C109】お品書きです", 2), [sample] = Post(circle.X!, sample, "新刊のサンプルです", 1, quoted), [daily] = Post(circle.X!, daily, "今日の落書き"),
            [old] = Post(circle.X!, old, "夏のお品書き"), [bare] = Post(circle.X!, bare, "お品書きは明日出します", 0, quoted), [Id(12, 23)] = Post("fic_other", Id(12, 23), "お品書きです"),
        };

        var database = new CatalogDatabase(_temp.Combine("library.db"));
        database.Migrate();
        var shell = new ShellViewModel(new LibraryService(new CatalogStore(database), new FakeVolumeCatalog(), new DirectoryWalker(new ZipInspector())), new NullOpener(), new Dialogs());
        var status = new List<string>();
        var environment = await CoreWebView2Environment.CreateAsync(null, _temp.Combine("browser"), new CoreWebView2EnvironmentOptions());
        var page = new ComikePage(shell, store, Path.Combine(folder, "comike"), status.Add, () => Task.FromResult<CoreWebView2Environment?>(environment), _ => { }, _ => { }, DemoComike.Thumbnails, () => new(2026, 12, 29));
        var root = new Grid { Width = 1200, Height = 800 };
        root.Children.Add(page);
        var window = new HwndSource(new HwndSourceParameters("MediaShelf.Tests") { Width = 1200, Height = 800, WindowStyle = Invisible }) { RootVisual = root };
        var opened = new List<string>();
        page.Browser.View.CoreWebView2InitializationCompleted += (_, _) =>
        {
            var core = page.Browser.View.CoreWebView2;
            core.AddWebResourceRequestedFilter("*", CoreWebView2WebResourceContext.All);
            core.WebResourceRequested += (_, a) =>
            {
                var path = new Uri(a.Request.Uri).AbsolutePath;
                var post = path.Contains("/status/", StringComparison.Ordinal) ? path.Split('/')[3] : null;
                if (post is not null)
                    opened.Add(post);
                var (type, body) = path.StartsWith("/media/", StringComparison.Ordinal) ? ("image/png", Png(1))
                    : ("text/html; charset=utf-8", Encoding.UTF8.GetBytes("<html><body>" + (post is null ? string.Concat(pages.Values) : pages[post]) + "</body></html>"));
                a.Response = environment.CreateWebResourceResponse(new MemoryStream(body), 200, "OK", $"Content-Type: {type}");
            };
        };
        try
        {
            await page.ReloadAsync();
            var entry = page.Shown.First(e => e.Circle.Id == circle.Id);
            page.Select(entry);
            page.OpenPage(new(Sources.X, "X", Comike.MenuSearchUrl("C109", circle)));
            await LoadedAsync(page, "/search");
            await UntilAsync(async () => await Script(page, "document.querySelectorAll('article').length") == "6");
            var button = (Button)page.FindName("SaveShown");
            await UntilAsync(() => Task.FromResult(button.Visibility == Visibility.Visible));

            await page.SaveShownAsync();
            Assert.Contains("2 件、順に開いて", status.Last());
            await UntilAsync(() => Task.FromResult(files.PicturesOf(ComikePictureKind.Menu, circle.Id).Count == 2 && files.PicturesOf(ComikePictureKind.New, circle.Id).Count == 1));
            Assert.Equal([menu, sample], opened.Distinct()); // 出ている順に。ほかの投稿は開かない
            Assert.True(files.HasSource(menu) && files.HasSource(sample));

            // もう入れたものは、もう一度開かない
            page.OpenPage(new(Sources.X, "X", Comike.MenuSearchUrl("C109", circle)));
            await LoadedAsync(page, "/search");
            await UntilAsync(() => Task.FromResult(button.Visibility == Visibility.Visible && button.IsVisible));
            await page.SaveShownAsync();
            Assert.Contains("もう入れてあります", status.Last());
        }
        finally
        {
            var exited = new TaskCompletionSource();
            environment.BrowserProcessExited += (_, _) => exited.TrySetResult();
            page.Browser.Close();
            window.Dispose();
            await Task.WhenAny(exited.Task, Task.Delay(TimeSpan.FromSeconds(10)));
        }
    });

    /// <summary>戻るは、最後に開いたページまで。前に開いたサークルのページへは戻らず、マウスの戻るボタンなら知らせる。</summary>
    [Fact]
    public void Back_StopsAtThePageOpenedLast() => UiThread.Run(async () =>
    {
        var environment = await CoreWebView2Environment.CreateAsync(null, _temp.Combine("browser"), new CoreWebView2EnvironmentOptions());
        var browser = new ComikeBrowser(_ => { }, () => Task.FromResult<CoreWebView2Environment?>(environment));
        var root = new Grid { Width = 900, Height = 700 };
        root.Children.Add(browser);
        var window = new HwndSource(new HwndSourceParameters("MediaShelf.Tests") { Width = 900, Height = 700, WindowStyle = Invisible }) { RootVisual = root };
        browser.View.CoreWebView2InitializationCompleted += (_, _) =>
        {
            var core = browser.View.CoreWebView2;
            core.AddWebResourceRequestedFilter("*", CoreWebView2WebResourceContext.All);
            core.WebResourceRequested += (_, a) => a.Response = environment.CreateWebResourceResponse(new MemoryStream(Encoding.UTF8.GetBytes("<!doctype html><title>架空</title><body>架空のページ")), 200, "OK", "Content-Type: text/html; charset=utf-8");
        };
        var left = 0;
        browser.LeavingBack += () => left++;
        Task PressAsync() => browser.View.CoreWebView2.ExecuteScriptAsync("document.body.dispatchEvent(new MouseEvent('mousedown', { button: 3, bubbles: true }))");
        Task AtAsync(string url) => UntilAsync(async () => browser.View.CoreWebView2?.Source == url && !browser.IsLoading && await browser.View.CoreWebView2.ExecuteScriptAsync("document.readyState") == "\"complete\"");
        try
        {
            browser.Open("https://x.com/fic_first");
            await AtAsync("https://x.com/fic_first");
            browser.Open("https://x.com/fic_second"); // 別のサークル
            await AtAsync("https://x.com/fic_second");
            Assert.True(browser.CanGoBack);
            await browser.View.CoreWebView2.ExecuteScriptAsync("history.pushState(null, '', '/fic_second/media')"); // ページの中で移った
            await AtAsync("https://x.com/fic_second/media");
            await PressAsync();
            Assert.True(await browser.GoBackAsync());
            await AtAsync("https://x.com/fic_second");
            Assert.Equal(0, left);
            Assert.False(await browser.GoBackAsync());
            Assert.Equal("https://x.com/fic_second", browser.Url);
            await PressAsync();
            await UntilAsync(() => Task.FromResult(left == 1));
        }
        finally
        {
            var exited = new TaskCompletionSource();
            environment.BrowserProcessExited += (_, _) => exited.TrySetResult();
            browser.Close();
            window.Dispose();
            await Task.WhenAny(exited.Task, Task.Delay(TimeSpan.FromSeconds(10)));
        }
    });

    /// <summary>X と同じ形の架空のページから、投稿の絵を大きいほうで受け取る（引用した投稿の絵は入れない・まだ出ていない絵は待つ）。</summary>
    [Fact]
    public void Tweet_IsReadFromThePage() => UiThread.Run(async () =>
    {
        var environment = await CoreWebView2Environment.CreateAsync(null, _temp.Combine("browser"), new CoreWebView2EnvironmentOptions());
        var browser = new ComikeBrowser(_ => { }, () => Task.FromResult<CoreWebView2Environment?>(environment));
        var root = new Grid { Width = 900, Height = 700 };
        root.Children.Add(browser);
        var window = new HwndSource(new HwndSourceParameters("MediaShelf.Tests") { Width = 900, Height = 700, WindowStyle = Invisible }) { RootVisual = root };
        var requests = new List<string>();
        browser.View.CoreWebView2InitializationCompleted += (_, _) =>
        {
            var core = browser.View.CoreWebView2;
            core.AddWebResourceRequestedFilter("*", CoreWebView2WebResourceContext.All);
            core.WebResourceRequested += (_, a) =>
            {
                requests.Add(a.Request.Uri);
                var url = new Uri(a.Request.Uri);
                var gone = url.AbsolutePath == "/media/B" && url.Query.Contains("large", StringComparison.Ordinal); // 大きいほうが取れない絵
                var (type, body) = url.Host == "pbs.twimg.com" ? ("image/png", gone ? [] : Png(1, url.Query.Contains("large", StringComparison.Ordinal) ? 480 : 120))
                    : ("text/html; charset=utf-8", Encoding.UTF8.GetBytes(TweetPage));
                a.Response = environment.CreateWebResourceResponse(new MemoryStream(body), gone ? 404 : 200, gone ? "Not Found" : "OK", $"Content-Type: {type}");
            };
        };
        try
        {
            Assert.Null(await browser.ReadPostAsync(Post("3000000001"), new HashSet<int>()));
            browser.Open("https://x.com/i/status/3000000001");
            var photos = new Dictionary<int, BitmapSource>();
            ComikeTweet? tweet = null;
            await UntilAsync(async () =>
            {
                tweet = await browser.ReadPostAsync(Post("3000000001"), photos.Keys.ToHashSet());
                foreach (var p in tweet?.Photos ?? [])
                    if (p.Image is not null)
                        photos[p.Number] = p.Image;
                return photos.Count == 2;
            });
            Assert.Equal(("fic_author", "架空の作者@土曜東ア12a", "【架空】お品書きです"), (tweet!.User, tweet.Shown, tweet.Text));
            Assert.Equal([(1, 480), (2, 120)], photos.OrderBy(p => p.Key).Select(p => (p.Key, p.Value.PixelWidth))); // 2 枚目は、出ている小さい絵で代わりにする
            var files = new ComikeFiles(_temp.Combine("comike"), "C109");
            await Task.Run(() => { foreach (var kind in Enum.GetValues<ComikePictureKind>()) ComikeCuts.SavePicture(files, kind, 7, photos[1]); }); // 裏で保存できる
            Assert.Equal(1 + 2 + 1, files.CountPictures().Values.Sum()); // 前に「サンプル」として入れた絵は、新刊に数える
            await Script("document.querySelector('#late').innerHTML = '<img src=\"https://pbs.twimg.com/media/C?format=png&name=small\">'"); // 「表示」を押して出た絵
            await UntilAsync(async () => (await browser.ReadPostAsync(Post("3000000001"), photos.Keys.ToHashSet()))?.Photos is [{ Number: 3, Image: not null }]);
            Assert.DoesNotContain(requests, r => r.Contains("/media/Q", StringComparison.Ordinal) && r.Contains("large", StringComparison.Ordinal)); // 引用した投稿の絵
            Assert.Null(await browser.ReadPostAsync(Post("3000000002"), new HashSet<int>())); // ページにない投稿

            // 右クリックで入れるときも、大きいほうを受け取る。取れなければ、出ている絵
            var picked = new List<int>();
            browser.ImagePicked += (image, _, _) => picked.Add(image.PixelWidth);
            await Script("document.body.insertAdjacentHTML('beforeend', '<img src=\"https://pbs.twimg.com/media/D?format=webp&name=small\">')");
            await UntilAsync(() => Task.FromResult(requests.Exists(r => r.Contains("/media/D", StringComparison.Ordinal))));
            await browser.PickAsync("https://pbs.twimg.com/media/D?format=webp&name=small", ComikePictureKind.Menu, null);
            await browser.PickAsync("https://pbs.twimg.com/media/B?format=png&name=small", ComikePictureKind.Menu, null);
            Assert.Equal([480, 120], picked);

            // 長い文を切る所が、絵文字の途中でも読める
            await Script("document.querySelector('[data-testid=\"tweetText\"]').textContent = 'あ'.repeat(1999) + '😀😀'");
            Assert.EndsWith("あ😀", (await browser.ReadPostAsync(Post("3000000001"), photos.Keys.ToHashSet()))!.Text);
        }
        finally
        {
            var exited = new TaskCompletionSource();
            environment.BrowserProcessExited += (_, _) => exited.TrySetResult();
            browser.Close();
            window.Dispose();
            await Task.WhenAny(exited.Task, Task.Delay(TimeSpan.FromSeconds(10)));
        }

        Task<string> Script(string script) => browser.View.CoreWebView2.ExecuteScriptAsync(script);
    });

    /// <summary>pixiv と同じ形の架空のページから、題・説明・作者と絵を読む（何枚もある作品は、頼んだ枚数だけ。ログインが要る作品は絵がない）。</summary>
    [Fact]
    public void PixivWork_IsReadFromThePage() => UiThread.Run(async () =>
    {
        var environment = await CoreWebView2Environment.CreateAsync(null, _temp.Combine("browser"), new CoreWebView2EnvironmentOptions());
        var browser = new ComikeBrowser(_ => { }, () => Task.FromResult<CoreWebView2Environment?>(environment));
        var root = new Grid { Width = 900, Height = 700 };
        root.Children.Add(browser);
        var window = new HwndSource(new HwndSourceParameters("MediaShelf.Tests") { Width = 900, Height = 700, WindowStyle = Invisible }) { RootVisual = root };
        var requests = new List<string>();
        browser.View.CoreWebView2InitializationCompleted += (_, _) =>
        {
            var core = browser.View.CoreWebView2;
            core.AddWebResourceRequestedFilter("*", CoreWebView2WebResourceContext.All);
            core.WebResourceRequested += (_, a) =>
            {
                requests.Add(a.Request.Uri);
                var url = new Uri(a.Request.Uri);
                var (type, body) = url.Host == "i.pximg.net" ? ("image/png", Png(1, url.AbsolutePath.Contains("original", StringComparison.Ordinal) ? 480 : 120))
                    : url.AbsolutePath == "/ajax/illust/1000001" ? ("application/json", Encoding.UTF8.GetBytes("""{"error":false,"body":{"illustTitle":"架空の新刊サンプル","description":"お品書き &amp; 通販<br />新刊セット 1,500円<br><a href=\"/jump.php?x\">案内</a>","userId":"77","userName":"架空の作者","tags":{"tags":[{"tag":"C109"}]}}}"""))
                    : url.AbsolutePath == "/ajax/illust/1000001/pages" ? ("application/json", Encoding.UTF8.GetBytes($$"""{"error":false,"body":[{{string.Join(",", Enumerable.Range(0, 12).Select(PixivPage))}}]}"""))
                    : url.AbsolutePath == "/ajax/illust/1000002" ? ("application/json", Encoding.UTF8.GetBytes("""{"error":false,"body":{"illustTitle":"ログインの要る架空の作品","userId":"77","userName":"架空の作者"}}"""))
                    : url.AbsolutePath == "/ajax/illust/1000002/pages" ? ("application/json", Encoding.UTF8.GetBytes("""{"error":false,"body":[{"urls":{"regular":null,"original":null},"width":100,"height":100}]}"""))
                    : url.AbsolutePath.StartsWith("/ajax/", StringComparison.Ordinal) ? ("application/json", Encoding.UTF8.GetBytes("""{"error":true,"message":"","body":[]}"""))
                    : ("text/html; charset=utf-8", Encoding.UTF8.GetBytes("<!doctype html><title>架空</title><body>架空の作品のページ"));
                a.Response = environment.CreateWebResourceResponse(new MemoryStream(body), 200, "OK", $"Content-Type: {type}");
            };
        };
        try
        {
            var post = PostLink.Find("https://www.pixiv.net/artworks/1000001")[0];
            var photos = new Dictionary<int, ComikeTweetPhoto>();
            ComikeTweet? work = null;
            async Task<bool> ReadAsync(int most)
            {
                work = await browser.ReadPostAsync(post, photos.Keys.ToHashSet(), most);
                foreach (var p in work?.Photos ?? [])
                    if (p.Image is not null)
                        photos[p.Number] = p;
                return photos.Count == Math.Min(most, 12);
            }

            browser.Open(post.Url);
            await UntilAsync(() => ReadAsync(4));
            Assert.Equal(("77", "架空の作者", 12), (work!.User, work.Name, work.Total));
            Assert.Equal("架空の新刊サンプル\nC109\nお品書き & 通販\n新刊セット 1,500円\n案内", work.Text);
            Assert.Equal(4, requests.Count(r => r.Contains("pximg", StringComparison.Ordinal))); // 頼んだ枚数だけ
            Assert.All(photos.Values, p => Assert.Equal(120, p.Image!.PixelWidth));
            Assert.Equal([true, false], new[] { photos[1].Large is not null, photos[2].Large is not null }); // 1200px より大きい絵だけ、元の絵がある
            Assert.Equal(480, (await browser.ReadLargeAsync(photos[1].Large!))!.PixelWidth);
            await UntilAsync(() => ReadAsync(int.MaxValue)); // 残りも出す
            Assert.Equal(2, requests.Count(r => r.Contains("/ajax/", StringComparison.Ordinal))); // 作品の情報を読むのは 1 回だけ
            Assert.Null(await browser.ReadPostAsync(PostLink.Find("https://www.pixiv.net/artworks/100000")[0], new HashSet<int>())); // 開いていない作品

            post = PostLink.Find("https://www.pixiv.net/artworks/1000002")[0]; // ログインが要る作品
            browser.Open(post.Url);
            await UntilAsync(async () => (work = await browser.ReadPostAsync(post, new HashSet<int>())) is not null);
            Assert.Equal(("架空の作者", 0, 0), (work!.Name, work.Total, work.Photos.Count));
            post = PostLink.Find("https://www.pixiv.net/artworks/1000003")[0]; // 消えた作品
            browser.Open(post.Url);
            await UntilAsync(async () =>
            {
                work = await browser.ReadPostAsync(post, new HashSet<int>());
                return requests.Exists(r => r.Contains("/ajax/illust/1000003", StringComparison.Ordinal));
            });
            Assert.Null(work);
            Assert.Null(await browser.ReadPostAsync(post, new HashSet<int>()));
        }
        finally
        {
            var exited = new TaskCompletionSource();
            environment.BrowserProcessExited += (_, _) => exited.TrySetResult();
            browser.Close();
            window.Dispose();
            await Task.WhenAny(exited.Task, Task.Delay(TimeSpan.FromSeconds(10)));
        }

        static string PixivPage(int n) => $$"""{"urls":{"regular":"https://i.pximg.net/img-master/img/2026/12/27/00/00/00/1000001_p{{n}}_master1200.jpg","original":"https://i.pximg.net/img-original/img/2026/12/27/00/00/00/1000001_p{{n}}.png"},"width":{{(n == 1 ? 800 : 2000)}},"height":1100}""";
    });

    private static PostLink Post(string id) => new(Sources.X, null, id);

    [Theory]
    [InlineData("https://i.pximg.net/c/250x250_80_a2/img-master/img/2026/12/27/00/00/00/1000001_p0_square1200.jpg", "https://i.pximg.net/img-master/img/2026/12/27/00/00/00/1000001_p0_master1200.jpg")]
    [InlineData("https://i.pximg.net/c/250x250_80_a2/custom-thumb/img/2026/12/27/00/00/00/1000001_p3_custom1200.jpg", "https://i.pximg.net/img-master/img/2026/12/27/00/00/00/1000001_p3_master1200.jpg")]
    [InlineData("https://i.pximg.net/img-master/img/2026/12/27/00/00/00/1000001_p0_master1200.jpg", null)]
    [InlineData("https://i.pximg.net/user-profile/img/2026/12/27/00/00/00/1_170.jpg", null)]
    [InlineData("https://pbs.twimg.com/media/A?format=webp&name=small", "https://pbs.twimg.com/media/A?format=jpg&name=large")]
    [InlineData("https://pbs.twimg.com/media/A?name=360x360&format=png", "https://pbs.twimg.com/media/A?name=large&format=png")]
    [InlineData("https://pbs.twimg.com/media/A?format=jpg&name=orig", null)]
    [InlineData("https://pbs.twimg.com/profile_images/1/a.jpg?name=small", null)]
    [InlineData("https://example.com/media/A?format=jpg&name=small", null)]
    public void SmallPictures_HaveALargerOne(string source, string? large) => Assert.Equal(large, ComikeBrowser.LargeOf(source));

    private const string TweetPage = """
        <html><body><article>
        <div data-testid="User-Name"><a href="/fic_author">架空の作者@土曜東ア12a</a><a href="/fic_author">@fic_author</a></div>
        <div data-testid="tweetText">【架空】お品書きです</div>
        <a href="/fic_author/status/3000000001/photo/1"><img src="https://pbs.twimg.com/media/A?format=png&name=small"></a>
        <a href="/fic_author/status/3000000001/photo/2"><img src="https://pbs.twimg.com/media/B?format=png&name=small"></a>
        <a href="/fic_author/status/3000000001/photo/3" id="late"></a>
        <div role="link"><div data-testid="User-Name"><a href="/other">引用した別の人</a></div><div data-testid="tweetText">引用した別の投稿</div><a href="/other/status/3000000009/photo/1"><img src="https://pbs.twimg.com/media/Q?format=png&name=small"></a></div>
        <a href="/fic_author/status/3000000001"><time datetime="2026-12-26">12月26日</time></a>
        <a href="/fic_author/status/3000000001/analytics">123 件の表示</a>
        </article></body></html>
        """;

    private static Task<string> Script(ComikePage page, string script) => page.Browser.View.CoreWebView2.ExecuteScriptAsync(script);

    private static async Task LoadedAsync(ComikePage page, string path)
    {
        await UntilAsync(async () => page.Browser.View.CoreWebView2 is { } core && new Uri(core.Source).AbsolutePath == path && !page.Browser.IsLoading && await Script(page, "document.readyState") == "\"complete\"");
    }

    private static async Task UntilAsync(Func<Task<bool>> done)
    {
        for (var i = 0; i < 300; i++)
        {
            if (await done())
                return;
            await Task.Delay(100);
        }
        Assert.Fail("30 秒待っても終わらない");
    }

    private static (int, int) SizeOf(string path)
    {
        using var file = File.OpenRead(path);
        var frame = BitmapDecoder.Create(file, BitmapCreateOptions.None, BitmapCacheOption.OnLoad).Frames[0];
        return (frame.PixelWidth, frame.PixelHeight);
    }

    /// <summary>サークルのページと同じ形（カットは .circle-image-list の中の img.native-cut-image）。ほかの絵（作品・アイコン）もある。</summary>
    private static string DetailPage(long id) => $"""
        <html><body><h1>架空のサークル</h1>
        <div class="circle-image-list"><img class="native-cut-image" src="/cut/{id % 1000}" width="180" height="255"></div>
        <div class="works"><a href="/Circle/1"><img src="/cut/999"></a></div></body></html>
        """;

    /// <summary>一覧のページと同じ形：リンクに番号があるもの・場所と名前だけのもの・知らないサークル・読めなかった絵。</summary>
    private static string ListPage(IReadOnlyList<ComikeCircle> circles) => $"""
        <html><body><ul>
        <li><a href="/Circle/{circles[1].Id}"><div class="circle-image-list"><img class="native-cut-image" src="/cut/1" width="120"></div></a><span>{circles[1].Name}</span></li>
        <li><div class="circle-image-list"><img class="native-cut-image" src="/cut/2" width="120"></div><div class="circle-favorite-space-label"><span>東1</span><span>{circles[2].Place[1..]}</span></div><p>{circles[2].Name}</p></li>
        <li><div class="circle-image-list"><img class="native-cut-image" src="/cut/3" width="120"></div><p>{circles[3].Place[1..]}</p><p>{circles[3].Name}</p></li>
        <li><div class="circle-image-list"><img class="native-cut-image" src="/cut/4" width="120"></div><p>{circles[0].Place[1..]}</p><p>{circles[0].Name}</p></li>
        <li><div class="circle-image-list"><img class="native-cut-image" src="/cut/5" width="120"></div><p>ア99a</p><p>知らない店</p></li>
        <li><div class="circle-image-list"><img class="native-cut-image" src="/cut/failed_loading/6" width="120"></div><p>{circles[4].Place[1..]}</p><p>{circles[4].Name}</p></li>
        </ul></body></html>
        """;

    private static byte[] Png(int seed, int width = 240)
    {
        var pixels = new byte[width * 340 * 4];
        Array.Fill(pixels, (byte)(seed * 37));
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(BitmapSource.Create(width, 340, 96, 96, PixelFormats.Bgr32, null, pixels, width * 4)));
        using var stream = new MemoryStream();
        encoder.Save(stream);
        return stream.ToArray();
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
