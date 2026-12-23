using System.IO;
using System.Net.Http;
using System.Text.Json.Nodes;
using System.Windows.Controls.Primitives;
using System.Windows.Controls;
using System.Windows.Documents;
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

    private static List<GuideNavRow> Rows(EventGuidePage page) => [.. Find<ListBox>(page, "Nav").Items.Cast<GuideNavRow>()];

    private static List<GuideBlock> Shown(EventGuidePage page) => [.. Find<ListBox>(page, "List").Items.Cast<GuideBlock>()];

    private static IEnumerable<DependencyObject> Below(DependencyObject at)
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(at); i++)
        {
            var child = VisualTreeHelper.GetChild(at, i);
            yield return child;
            foreach (var deeper in Below(child)) yield return deeper;
        }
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

    [Fact]
    public void Pages_AreListed_AndLinksInsideTheGuideStayHere() => UiThread.Run(async () =>
    {
        var (page, shell, opened) = await OpenAsync();

        Assert.Equal(["総合ガイド", "入場チケット", "企業ブース", "寒さ対策", "前の回・読みもの", "夏の暑さ・雨対策"], Rows(page).Select(r => r.Label));
        Assert.Equal("架空の即売会 総合ガイド", Find<TextBlock>(page, "TitleText").Text);
        Assert.Contains("秋葉原", Find<TextBlock>(page, "MetaText").Text);
        Assert.StartsWith("5 ページ", shell.EventGuideCountText);
        Assert.Equal(Visibility.Visible, Find<FrameworkElement>(page, "HeadingPane").Visibility);

        page.OpenLink("https://akihabara-bc.jp/demo-entry/#gate");
        Assert.Equal("入場チケットの種類と買い方", Find<TextBlock>(page, "TitleText").Text);
        Assert.Equal("demo-entry", ((GuideNavRow)Find<ListBox>(page, "Nav").SelectedItem).Target);
        Assert.Empty(opened);
        page.OpenLink("https://example.com/shop");
        Assert.Equal(["https://example.com/shop"], opened);

        UiThread.Layout(page, 800, 600); // 狭い窓では、右の見出しを引っ込める
        Assert.Equal(Visibility.Collapsed, Find<FrameworkElement>(page, "HeadingPane").Visibility);
    });

    [Fact]
    public void Search_KeepsTheHeading_CountsPages_AndMarksTheWord() => UiThread.Run(async () =>
    {
        var (page, _, _) = await OpenAsync();
        var box = Find<TextBox>(page, "SearchBox");

        box.Text = "アクリル";
        await Task.Delay(400);
        UiThread.Layout(page, 1300, 900);

        Assert.Equal("企業ブースの一覧", Find<TextBlock>(page, "TitleText").Text); // 今のページにないので、あるページへ
        Assert.Equal(["南1ホール", "見本ゲームス"], Shown(page).Select(b => b.Kind == GuideKinds.Card ? b.Blocks![0].Text : b.Text));
        Assert.Equal(["", "", "1", "", "", ""], Rows(page).Select(r => r.Note));
        Assert.True(Rows(page)[0].IsFaint);
        Assert.Contains(Below(page).OfType<TextBlock>().SelectMany(t => t.Inlines.OfType<Run>()), r => r.Text == "アクリル" && r.Background is not null);

        box.Text = "どこにもない言葉";
        await Task.Delay(400);
        Assert.Contains("どこにもない言葉", Find<TextBlock>(page, "NothingText").Text);
        page.OpenLink("https://akihabara-bc.jp/demo-entry/#gate"); // 行き先が絞り込みで隠れていれば、検索をやめて見せる
        Assert.Equal("", box.Text);
        Assert.NotEmpty(Shown(page));
    });

    [Fact]
    public void Fold_OpensInPlace() => UiThread.Run(async () =>
    {
        var (page, _, _) = await OpenAsync();
        page.Show("demo-booth", null);
        UiThread.Layout(page, 1300, 900);
        bool Has(string text) => Below(page).OfType<TextBlock>().Any(t => new TextRange(t.ContentStart, t.ContentEnd).Text.Contains(text, StringComparison.Ordinal));

        Assert.False(Has("新作の発表"));
        var fold = Below(page).OfType<ToggleButton>().Single(b => System.Windows.Automation.AutomationProperties.GetName(b) == "ステージの予定 2 件");
        fold.IsChecked = true;
        fold.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
        UiThread.Layout(page, 1300, 900);
        Assert.True(Has("新作の発表"));
    });

    /// <summary>2026-12-23 ユーザー希望「お役立ち情報は画像も欲しい」: 文章だけがあって絵を 1 枚も取っていないときは、取り方を出す。</summary>
    [Fact]
    public void PagesWithoutAnyPicture_SayHowToGetThem() => UiThread.Run(async () =>
    {
        var (page, _, _) = await OpenAsync();
        var note = Find<TextBlock>(page, "NoPicturesText");
        Assert.Equal(Visibility.Collapsed, note.Visibility);

        var pictures = Path.Combine(ShellViewModel.EventGuideFolder(_library.Data), "pictures");
        for (var i = 0; Directory.Exists(pictures); i++)
        {
            try { Directory.Delete(pictures, true); }
            catch (IOException) when (i < 250) { await Task.Delay(20); } // 画面が、まだ絵を読んでいる
        }
        await page.ReloadAsync();
        Assert.Equal(Visibility.Visible, note.Visibility);
        Assert.Contains("読み直す", note.Text);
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

    [Fact]
    public void Empty_ExplainsWhatIsRead() => UiThread.Run(async () =>
    {
        var (page, _, _) = await OpenAsync(demo: false);

        Assert.Equal(Visibility.Visible, Find<FrameworkElement>(page, "EmptyPane").Visibility);
        Assert.Equal("まだ読んでいません", Find<TextBlock>(page, "EmptyTitle").Text);
        Assert.Equal(Visibility.Visible, Find<Button>(page, "EmptyRead").Visibility);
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
        Assert.Contains("新しいページ", Rows(page).Select(r => r.Label));
        Assert.Contains(Shown(page), b => b.Text == "読み直した本文");
        Assert.Equal("お役立ち情報を読み直しました。", shell.StatusText);
    });

    [Fact]
    public void Read_WhenRefusedOrStopped_KeepsThePages() => UiThread.Run(async () =>
    {
        var (page, _, _) = await OpenAsync(browser: new Browser(fails: true));
        await page.ReadNowAsync();
        Assert.Equal(6, Rows(page).Count);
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
