using System.Globalization;
using System.Text.Json;
using System.Windows;
using MediaShelf.App.Collect;
using MediaShelf.App.ViewModels;
using MediaShelf.Collecting;
using Microsoft.Web.WebView2.Core;

namespace MediaShelf.Tests;

/// <summary>
/// サイトの画面から、ほかのサイトへ（2026-12-30 ユーザー希望「サイト画面で指定のドメイン意外に飛べないのちょっとゆるくできない？」）。
/// 自分で押したリンクは開き、広告（押していない移動・横取り・透明なリンク）は止める。
/// </summary>
[Collection(ViewCollection.Name)]
public sealed class SiteLinksTests : IDisposable
{
    private const string Arguments = "WEBVIEW2_ADDITIONAL_BROWSER_ARGUMENTS";
    private readonly TempDirectory _temp = new();
    private readonly string? _arguments = Environment.GetEnvironmentVariable(Arguments);

    public SiteLinksTests() => Environment.SetEnvironmentVariable(Arguments, "--host-resolver-rules=\"MAP * ~NOTFOUND\""); // 外へは出さない

    public void Dispose()
    {
        Environment.SetEnvironmentVariable(Arguments, _arguments);
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        _temp.Dispose();
    }

    private const string Own = "https://x.com/home", Out = "https://example.com/a", Ad = "https://ad.example.net/x";

    private static LinkGate Gate(List<string>? opened = null) => new(url => url.StartsWith("https://x.com/", StringComparison.Ordinal), url => opened?.Add(url));

    [Fact]
    public void OnlyPressedLinks_LeaveTheSite()
    {
        var gate = Gate();
        Assert.True(gate.Passes("https://x.com/b", Own));
        Assert.True(gate.Passes("about:blank", Own));
        Assert.False(gate.Passes(Out, Own));
        Assert.False(gate.Passes(Out, Own, isClicked: true)); // どこかを押しただけでは通さない（広告は、押したのを横取りして移る）
        Assert.True(gate.Passes(Out, Own, isRedirected: true));
        Assert.True(gate.Passes(Out, Own, isHistory: true));
        Assert.False(gate.Opens(Out, Own));

        gate.Pressed(Out + "#top");
        Assert.True(gate.Passes(Out, Own));
        Assert.True(gate.Opens(Out, Own));
        Assert.False(gate.Passes(Ad, Own)); // 押したリンクのほかへは行かせない
    }

    [Fact]
    public void AMoveThatCameBeforeThePress_IsOpenedWhenThePressIsKnown()
    {
        var opened = new List<string>();
        var gate = Gate(opened);
        Assert.False(gate.Passes(Out, Own));
        gate.Pressed(Ad);
        Assert.Empty(opened);
        gate.Pressed(Out);
        gate.Pressed(Out);
        Assert.Equal([Out], opened); // 1 度だけ
    }

    [Fact]
    public void AwayFromTheSite_MovesInsideThatSite_AndForwarding_Pass()
    {
        var gate = Gate();
        Assert.True(gate.IsAway(Out));
        Assert.False(gate.IsAway(Own));
        Assert.False(gate.IsAway("about:blank"));
        Assert.False(gate.IsAway(null));
        Assert.True(gate.Passes("https://www.example.com/b", Out));
        Assert.False(gate.Passes(Ad, Out)); // 押してもいないのに、別のサイトへは行かせない
        Assert.True(gate.Passes(Ad, Out, isClicked: true));
        Assert.True(gate.Opens("https://example.com/new", Out));
        Assert.False(gate.Opens(Ad, Out));
        Assert.True(gate.Passes(Own, Out)); // 元のサイトへは、いつでも

        // 短くした URL：押したリンクのページが、すぐ次のページへ送る
        gate.Pressed("https://short.example/1");
        Assert.True(gate.Passes("https://short.example/1", Own));
        Assert.True(gate.Passes("https://long.example.org/page", "https://short.example/1"));
    }

    /// <summary>「外部のサイトへ移動します」のページは、行き先を URL の中に書いている。そのページが自分で移っても通す。</summary>
    [Fact]
    public void AJumpPage_MayForwardToThePageInItsAddress()
    {
        Assert.Equal("https://example.com/a?b=c", LinkGate.Inner("https://x.com/jump.php?https%3A%2F%2Fexample.com%2Fa%3Fb%3Dc"));
        Assert.Equal(Out, LinkGate.Inner("https://x.com/go?from=1&url=https%3A%2F%2Fexample.com%2Fa&n=2"));
        Assert.Null(LinkGate.Inner("https://x.com/search?q=https"));
        Assert.Null(LinkGate.Inner("架空"));
        var gate = Gate();
        gate.Pressed("https://x.com/jump.php?https%3A%2F%2Fexample.com%2Fa");
        Assert.True(gate.Passes(Out, "https://x.com/jump.php?https%3A%2F%2Fexample.com%2Fa"));
        Assert.False(gate.Passes(Ad, Own));
    }

    /// <summary>止めた行き先は覚えておき（帯の「…」から開ける）、開いたら忘れる。</summary>
    [Fact]
    public void TheStoppedPage_IsRemembered_UntilItIsOpened()
    {
        var gate = Gate();
        Assert.Null(gate.Stopped);
        Assert.False(gate.Opens(Ad, Own));
        Assert.Equal(Ad, gate.Stopped);
        gate.Allow(Out);
        Assert.Equal(Ad, gate.Stopped);
        gate.Allow(Ad);
        Assert.Null(gate.Stopped);
        Assert.True(gate.Passes(Ad, Own));
        Assert.False(gate.Passes("mailto:someone", Own));
        Assert.Null(gate.Stopped);
    }

    private const string Links = """
        <!doctype html><title>架空のページ</title><style>body{margin:0} a,button{display:block;width:300px;height:40px}</style>
        <script>window.presses = 0; addEventListener('pointerdown', () => window.presses++, true);</script>
        <a id="out" href="https://example.com/out">外のページ</a>
        <a id="tab" href="https://example.com/tab" target="_blank">新しい窓で開く外のページ</a>
        <button id="ad" onclick="window.open('https://ad.example.net/pop')">再生</button>
        <a id="swap" href="https://example.com/swap" onpointerdown="this.href='https://ad.example.net/swap'">押すと行き先が替わる</a>
        <a id="cover" href="https://ad.example.net/cover" style="height:200px"></a>
        <a id="art" href="https://www.pixiv.net/artworks/123">pixiv の作品</a>
        """;

    [Fact]
    public void PressedLinks_OpenHere_AndAdsDoNot() => UiThread.Run(async () =>
    {
        var collect = CollectWindow.Open(_temp, shown: true, store =>
        {
            store.SetSetting(SettingKeys.PausedSources, string.Join(',', Sources.Downloadable));
            store.SetSetting(SettingKeys.SaveFolder, _temp.Combine("saved"));
        }, _ => Links, width: 1600);
        try
        {
            collect.Shell.ShowNavPage(ShellViewModel.SitesLabel);
            collect.View.Show(ShellViewModel.SitesLabel);
            collect.View.SelectTab("X");
            CoreWebView2 Core() => collect.Browsers.Single(b => b.Page == Sources.X).Browser.CoreWebView2;
            async Task ReadyAsync(string source, string url)
            {
                await CollectWindow.WaitAsync(() => collect.Browsers.Any(b => b.Page == source && b.Browser.CoreWebView2 is { } core && core.Source.StartsWith(url, StringComparison.Ordinal)), url);
                for (var i = 0; i < 200 && await collect.RunAsync(source, "document.readyState + !!document.querySelector('#art')") != "\"completetrue\""; i++)
                    await Task.Delay(50);
            }
            async Task PressAsync(string id)
            {
                using var box = JsonDocument.Parse(await collect.RunAsync(Sources.X, $"(() => {{ const r = document.getElementById('{id}').getBoundingClientRect(); return [r.x + 20, r.y + 20]; }})()"));
                var (x, y) = (box.RootElement[0].GetDouble(), box.RootElement[1].GetDouble());
                foreach (var type in new[] { "mousePressed", "mouseReleased" }) // 本物の操作と同じに扱われる押し方
                    await Core().CallDevToolsProtocolMethodAsync("Input.dispatchMouseEvent", string.Create(CultureInfo.InvariantCulture, $"{{\"type\":\"{type}\",\"x\":{x},\"y\":{y},\"button\":\"left\",\"clickCount\":1}}"));
            }
            async Task ReadyToPressAsync(string url) // 描き終わる前のページには、押したことが届かない
            {
                await ReadyAsync(Sources.X, url);
                for (var i = 0; i < 100 && await collect.RunAsync(Sources.X, "window.presses") is "0" or "null"; i++)
                {
                    await Core().CallDevToolsProtocolMethodAsync("Input.dispatchMouseEvent", """{"type":"mousePressed","x":700,"y":500,"button":"left","clickCount":1}""");
                    await Core().CallDevToolsProtocolMethodAsync("Input.dispatchMouseEvent", """{"type":"mouseReleased","x":700,"y":500,"button":"left","clickCount":1}""");
                    await Task.Delay(50);
                }
            }
            await ReadyToPressAsync("https://x.com/");
            var home = Core().Source;

            // 広告：窓を開くもの・透明なリンク・勝手に移るもの。止めた知らせは、読み込みの失敗の知らせで消えない
            foreach (var (id, path) in new[] { ("ad", "pop"), ("cover", "cover"), ("", "auto") })
            {
                collect.Shell.StatusText = "";
                if (id.Length > 0)
                    await PressAsync(id);
                else
                    await collect.RunAsync(Sources.X, $"location.href = 'https://ad.example.net/{path}'");
                await CollectWindow.WaitAsync(() => collect.Shell.StatusText.Contains("ad.example.net", StringComparison.Ordinal), id + path);
                await Task.Delay(300);
                Assert.Contains("止めました", collect.Shell.StatusText);
                Assert.Equal((home, $"https://ad.example.net/{path}"), (Core().Source, ((SitePage)collect.Created["X"]).Stopped));
            }

            // 押した瞬間に行き先を差し替えるリンク：差し替える前のページを開く（差し替えられたまま、もう一度押しても）
            for (var i = 0; i < 2; i++)
            {
                await PressAsync("swap");
                await ReadyToPressAsync("https://example.com/swap");
                collect.View.GoBack();
                await ReadyToPressAsync(home);
            }

            // 自分で押したリンク：この画面で開き、帯の「X に戻る」で戻る
            await PressAsync("out");
            await ReadyAsync(Sources.X, "https://example.com/out");
            await CollectWindow.WaitAsync(() => collect.Bar.SiteReturnButton.Visibility == Visibility.Visible, "戻るボタン");
            Assert.Equal("Xに戻る", collect.Bar.SiteReturnText.Text);
            await collect.RunAsync(Sources.X, "location.href = 'https://example.com/inner'"); // そのサイトの中は、自由に
            await ReadyAsync(Sources.X, "https://example.com/inner");
            await CollectWindow.PressAsync(collect.Bar.SiteReturnButton, "X に戻る");
            await ReadyToPressAsync(home);
            await CollectWindow.WaitAsync(() => collect.Bar.SiteReturnButton.Visibility != Visibility.Visible, "戻った");

            await PressAsync("tab");
            await ReadyAsync(Sources.X, "https://example.com/tab");
            collect.View.GoBack(); // 上の段の「戻る」でも
            await ReadyToPressAsync(home);

            // 対応サイトのリンクは、保存のボタンが出るそのサイトの画面で開く。「戻る」で元のサイトへ
            await PressAsync("art");
            await CollectWindow.WaitAsync(() => collect.ShownPages.SequenceEqual(["pixiv"]), "pixiv の画面");
            await ReadyAsync(Sources.Pixiv, "https://www.pixiv.net/artworks/123");
            await CollectWindow.WaitAsync(() => collect.Bar.SiteReturnButton.Visibility == Visibility.Visible, "戻るボタン");
            Assert.Equal(("Xに戻る", true), (collect.Bar.SiteReturnText.Text, collect.View.CanGoBack));
            Assert.Equal(home, Core().Source);
            collect.View.GoBack();
            Assert.Equal(["X"], collect.ShownPages);
        }
        finally
        {
            await collect.CloseAsync();
        }
    });
}
