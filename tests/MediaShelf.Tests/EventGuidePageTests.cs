using System.IO;
using System.Net.Http;
using System.Text.Json.Nodes;
using System.Windows.Controls.Primitives;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows;
using MediaShelf.App.Collect;
using MediaShelf.App.Remote;
using MediaShelf.App.Diagnostics;
using MediaShelf.App.Services;
using MediaShelf.App.ViewModels;
using MediaShelf.Collecting;
using MediaShelf.Data;
using MediaShelf.Platform;
using MediaShelf.Scanning;

namespace MediaShelf.Tests;

/// <summary>「イベント › お役立ち情報」（2026-12-23 ユーザー希望「全てのページを記録してくれ」）。ガイドの中身は架空。</summary>
[Collection(ViewCollection.Name)]
public sealed class EventGuidePageTests : IDisposable
{
    private readonly CreatorLibrary _library = new();

    public void Dispose() => _library.Dispose();

    private static T Find<T>(EventGuidePage page, string name) where T : class => (T)page.FindName(name);

    private static List<GuideLinkSection> Sections(EventGuidePage page) => [.. Find<ItemsControl>(page, "Sections").Items.Cast<GuideLinkSection>()];

    private static List<Button> LinkButtons(DependencyObject at)
    {
        var found = new List<Button>();
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(at); i++)
        {
            var child = VisualTreeHelper.GetChild(at, i);
            if (child is Button { DataContext: GuideLink } button) found.Add(button);
            else found.AddRange(LinkButtons(child));
        }
        return found;
    }

    private async Task<(EventGuidePage Page, ShellViewModel Shell, List<string> Opened)> OpenAsync(bool demo = true, Browser? browser = null)
    {
        if (demo)
            DemoEventGuide.Write(ShellViewModel.EventGuideFolder(_library.Data));
        var shell = _library.Open();
        shell.ShowNavPage(ShellViewModel.EventGuideLabel);
        Assert.True(shell.IsEventGuidePage);
        var opened = new List<string>();
        var page = new EventGuidePage(shell, opened.Add, () => browser);
        await page.ReloadAsync();
        UiThread.Layout(page, 1300, 900);
        return (page, shell, opened);
    }

    /// <summary>2027-01-02 ユーザー「リンクだけ載せて、外部ブラウザを開く形に」: ページの数だけリンクが並び、押すと外のブラウザーで開く。</summary>
    [Fact]
    public void Pages_AreLinks_ThatOpenInTheBrowser() => UiThread.Run(async () =>
    {
        var (page, shell, opened) = await OpenAsync();

        Assert.Equal(["今の回", "前の回・読みもの"], Sections(page).Select(s => s.Heading));
        Assert.Equal(["総合ガイド", "入場チケット", "企業ブース", "寒さ対策"], Sections(page)[0].Links.Select(l => l.Label));
        Assert.Equal(["夏の暑さ・雨対策"], Sections(page)[1].Links.Select(l => l.Label));
        Assert.Contains("秋葉原", Find<TextBlock>(page, "TitleText").Text);
        Assert.StartsWith("5 ページ", shell.EventGuideCountText);

        var buttons = LinkButtons(page);
        Assert.Equal(5, buttons.Count);
        buttons[1].RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
        Assert.Equal([Sections(page)[0].Links[1].Url], opened);
    });

    /// <summary>ほかのサイトに置いてある絵は、直に取る。絵でないもの・家の中の機器の番地は取らない。</summary>
    [Fact]
    public async Task PicturesOnOtherSites_AreFetched_OnlyWhenTheyArePictures()
    {
        using var http = new HttpClient(new Pictures());
        async Task<int?> Get(string url) => (await EventGuideBrowser.OutsidePictureAsync(new Uri(url), CancellationToken.None, http))?.Length;

        Assert.Equal(3, await Get("https://www.example.com/map.png"));
        Assert.Null(await Get("https://www.example.com/page.html"));
        Assert.Null(await Get("https://www.example.com/gone.png"));
        Assert.Null(await Get("http://www.example.com/map.png"));
        Assert.Null(await Get("https://192.168.0.1/map.png"));
        Assert.Null(await Get("https://router/map.png"));
    }

    private sealed class Pictures : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var name = request.RequestUri!.AbsolutePath;
            var answer = new HttpResponseMessage(name == "/gone.png" ? System.Net.HttpStatusCode.NotFound : System.Net.HttpStatusCode.OK) { Content = new ByteArrayContent([1, 2, 3]) };
            answer.Content.Headers.ContentType = new(name.EndsWith(".png", StringComparison.Ordinal) ? "image/png" : "text/html");
            return Task.FromResult(answer);
        }
    }

    /// <summary>まだ読んでいなくても、入口のページは開ける。</summary>
    [Fact]
    public void Empty_StillLinksToTheTopPage() => UiThread.Run(async () =>
    {
        var (page, _, _) = await OpenAsync(demo: false);

        var link = Assert.Single(Assert.Single(Sections(page)).Links);
        Assert.Equal(EventGuideFinder.HubUrl, link.Url);
        Assert.Contains("読み直す", link.Note);
    });

    [Fact]
    public void Phone_GetsTheSameFiles() => UiThread.Run(async () =>
    {
        await OpenAsync();
        var phone = new PhoneGuide(_library.Data);

        var entry = JsonNode.Parse(phone.Index()!)!["pages"]!.AsArray()[1]!;
        Assert.Equal(("demo-entry", "入場チケット"), ((string)entry["slug"]!, (string)entry["label"]!));
        var page = JsonNode.Parse(phone.Page("demo-entry")!)!;
        Assert.Equal(GuideKinds.Text, (string)page["blocks"]![0]!["kind"]!);
        Assert.Equal((string)page["blocks"]![0]!["runs"]![0]!["text"]!, new EventGuideFiles(ShellViewModel.EventGuideFolder(_library.Data)).LoadPage("demo-entry")!.Blocks[0].Text);
        Assert.NotNull(phone.PictureFile(EventGuideFiles.PictureName("https://akihabara-bc.jp/pic/demo-map.png")));
        Assert.Null(phone.Page("../guide"));
        Assert.Null(phone.PictureFile("..\\guide.json"));
        Assert.Null(new PhoneGuide(Path.Combine(_library.Data, "none")).Index());
    });

    private sealed class Browser(bool fails = false) : IGuideBrowser
    {
        public List<string> Asked { get; } = [];
        public bool IsDisposed { get; private set; }
        public TaskCompletionSource? Hold { get; init; }
        public FrameworkElement View { get; } = new Border();

        public async Task<string> PageAsync(Uri url, CancellationToken ct)
        {
            lock (Asked) Asked.Add(url.AbsolutePath);
            if (Hold is not null) await Hold.Task.WaitAsync(ct);
            if (fails) throw new FormatException("架空のサイトが断りました。");
            return $"<html><main><nav class='g-snav'><ul><li><a href='/comiket/'>総合ガイド</a></li><li><a href='/demo-new/'>新しいページ</a></li><li><a href='/demo-entry/'>入場チケット</a></li><li><a href='/demo-booth/'>企業ブース</a></li></ul></nav><h1>{url.AbsolutePath}</h1><p>読み直した本文</p></main></html>";
        }

        public Task<byte[]?> PictureAsync(Uri url, CancellationToken ct) => Task.FromResult<byte[]?>(null);

        public void Dispose() => IsDisposed = true;
    }

    [Fact]
    public void Read_ShowsTheSite_ThenTheNewPages() => UiThread.Run(async () =>
    {
        var browser = new Browser { Hold = new TaskCompletionSource() };
        var (page, shell, _) = await OpenAsync(browser: browser);
        var read = page.ReadNowAsync();
        UiThread.Layout(page, 1300, 900);
        Assert.Equal((Visibility.Visible, Visibility.Collapsed), (Find<FrameworkElement>(page, "BrowserPane").Visibility, Find<FrameworkElement>(page, "Reader").Visibility));
        Assert.Same(browser.View, Find<Border>(page, "BrowserHost").Child);

        browser.Hold.SetResult();
        await read;
        Assert.True(browser.IsDisposed);
        Assert.Contains("/demo-new/", browser.Asked);
        Assert.Equal(Visibility.Collapsed, Find<FrameworkElement>(page, "BrowserPane").Visibility);
        Assert.Contains("新しいページ", Sections(page).SelectMany(s => s.Links).Select(l => l.Label));
        Assert.Equal("お役立ち情報を読み直しました。", shell.StatusText);
    });

    [Fact]
    public void Read_WhenRefusedOrStopped_KeepsThePages() => UiThread.Run(async () =>
    {
        var (page, _, _) = await OpenAsync(browser: new Browser(fails: true));
        await page.ReadNowAsync();
        Assert.Equal(5, Sections(page).Sum(s => s.Links.Count));
        Assert.Equal("架空のサイトが断りました。", Find<TextBlock>(page, "ErrorText").Text);

        var slow = new Browser { Hold = new TaskCompletionSource() };
        var (other, shell, _) = await OpenAsync(browser: slow);
        var read = other.ReadNowAsync();
        shell.ShowNavPage(ShellViewModel.ComikeLabel); // ほかの画面へ移ったら、やめる
        await read;
        Assert.True(slow.IsDisposed);
        Assert.StartsWith("お役立ち情報を読むのをやめました", shell.StatusText);
    });
}
