using System.IO;
using System.Text;
using System.Windows.Controls;
using System.Windows.Interop;
using MediaShelf.App.Collect;
using MediaShelf.Collecting;
using Microsoft.Web.WebView2.Core;

namespace MediaShelf.Tests;

/// <summary>お役立ち情報を読むブラウザー。この PC の WebView2 を見えない窓で動かし、架空のページを返す（外へは 1 回もつながない）。</summary>
[Collection(ViewCollection.Name)]
public sealed class EventGuideBrowserTests : IDisposable
{
    /// <summary>WS_POPUP だけ（WS_VISIBLE を付けないので、窓は画面に出ない）。</summary>
    private const int Invisible = unchecked((int)0x80000000);

    private readonly TempDirectory _temp = new();

    public void Dispose() => _temp.Dispose();

    private static string Page(string title, string body) =>
        $"<!doctype html><html><head><title>{title}</title></head><body><main><nav><ul>{string.Concat(new[] { ("/comiket/", "総合ガイド"), ("/demo-entry/", "入場チケット"), ("/demo-cold/", "寒さ対策"), ("/demo-booth/", "企業ブース") }.Select(l => $"<li><a href='{l.Item1}'>{l.Item2}</a></li>"))}</ul></nav><h1>{title}</h1>{body}</main></body></html>";

    [Fact]
    public void ReadsPagesAndPictures_AfterTheSitesOwnCheckIsDone() => UiThread.Run(async () =>
    {
        byte[] picture = [137, 80, 78, 71, 13, 10, 26, 10, 1, 2, 3];
        var asked = new List<string>();
        var visits = 0;
        var environment = await CoreWebView2Environment.CreateAsync(null, _temp.Combine("browser"), new CoreWebView2EnvironmentOptions());
        using var browser = new EventGuideBrowser(() => Task.FromResult<CoreWebView2Environment?>(environment))
        {
            Prepare = core =>
            {
                core.AddWebResourceRequestedFilter("*", CoreWebView2WebResourceContext.All);
                core.WebResourceRequested += (_, a) =>
                {
                    var url = new Uri(a.Request.Uri);
                    asked.Add(url.AbsolutePath);
                    void Give(int status, byte[] body, string type) => a.Response = core.Environment.CreateWebResourceResponse(new MemoryStream(body), status, "Demo", "Content-Type: " + type);
                    void Html(string html) => Give(200, Encoding.UTF8.GetBytes(html), "text/html; charset=utf-8");
                    switch (url.AbsolutePath)
                    {
                        // 初めの 1 回は、サイトの確認の画面（済むと、自分で本文へ移る）
                        case "/comiket/" when ++visits == 1: Html("<html><body><h1>確認しています</h1><script>setTimeout(() => location.reload(), 600)</script></body></html>"); break;
                        case "/comiket/": Html(Page("総合", "<p>はじめに</p>")); break;
                        case "/demo-entry/": Html(Page("入場", "<p>券の話</p><figure><img src='/pic/a.png' alt='絵'></figure><figure><img src='https://example.com/b.png' alt='ほかのサイト'></figure>")); break;
                        case "/demo-cold/": Give(403, [], "text/html"); break;
                        case "/pic/a.png": Give(200, picture, "image/png"); break;
                        case var path when url.Host == "akihabara-bc.jp" && path != "/favicon.ico": Html(Page(path, "<p>本文</p>")); break;
                        default: Give(404, [], "text/plain"); break;
                    }
                };
            },
        };
        var root = new Grid { Width = 1000, Height = 700 };
        root.Children.Add(browser);
        using var window = new HwndSource(new HwndSourceParameters("MediaShelf.Tests") { Width = 1000, Height = 700, WindowStyle = Invisible }) { RootVisual = root };
        UiThread.Layout(root, 1000, 700);

        var files = new EventGuideFiles(_temp.Combine("guide"));
        var index = await Task.Run(() => new EventGuideFinder(files, browser).ReadAsync(null, CancellationToken.None));

        Assert.Equal("寒さ対策を読めませんでした。", index.Error); // 断られたページだけ
        Assert.Equal(["総合ガイド", "入場チケット", "企業ブース"], index.Pages.Where(p => !p.IsOld).Select(p => p.Label));
        Assert.Equal("券の話", files.LoadPage("demo-entry")!.Blocks[0].Text);
        Assert.Equal(picture, File.ReadAllBytes(files.PicturePath(EventGuideFiles.PictureName("https://akihabara-bc.jp/pic/a.png"))!));
        Assert.DoesNotContain("/b.png", asked); // ほかのサイトの絵は取らない
        Assert.False(File.Exists(files.PicturePath(EventGuideFiles.PictureName("https://example.com/b.png"))));
    });
}
