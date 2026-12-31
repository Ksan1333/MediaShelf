using System.IO;
using System.Security.Cryptography;
using System.Windows.Controls;
using System.Windows.Interop;
using MediaShelf.App.Collect;
using MediaShelf.App.ViewModels;
using MediaShelf.Collecting;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;

namespace MediaShelf.Tests;

/// <summary>
/// 選んだ Chrome の拡張機能（ADR 0025）を、この PC の本物の WebView2 に入れて動かす。窓は画面に出さない。
/// 拡張機能は、開いたページに印（html の data-mark）を付けるだけの架空のもの。ページも、この PC の中の架空のもの。
/// </summary>
[Collection(ViewCollection.Name)]
public sealed class ExtensionBrowserTests : IDisposable
{
    /// <summary>WS_POPUP だけ（WS_VISIBLE を付けないので、窓は画面に出ない）。</summary>
    private const int Invisible = unchecked((int)0x80000000);

    private readonly TempDirectory _temp = new();
    private readonly string _chromeBefore = SettingsPanel.ChromeData;
    private readonly string _key;
    private readonly string _id;

    public ExtensionBrowserTests()
    {
        using var rsa = RSA.Create(2048);
        _key = Convert.ToBase64String(rsa.ExportSubjectPublicKeyInfo());
        _id = ChromeExtensions.IdOf(_key)!;
        SettingsPanel.ChromeData = _temp.Combine("User Data"); // 本物の Chrome は読まない
    }

    public void Dispose()
    {
        SettingsPanel.ChromeData = _chromeBefore;
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        _temp.Dispose();
    }

    /// <summary>ウェブストアから入れたものと同じ形（鍵・更新の住所・言葉・_metadata）で、Chrome に入っていることにする。</summary>
    private void InChrome(string version, string mark)
    {
        var folder = Path.Combine(SettingsPanel.ChromeData, "Default", "Extensions", _id, version + "_0");
        void Put(string name, string text)
        {
            var file = Path.Combine(folder, name);
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            File.WriteAllText(file, text);
        }
        Put("manifest.json", $$"""
            { "manifest_version": 3, "name": "__MSG_name__", "version": "{{version}}", "default_locale": "ja", "key": "{{_key}}", "update_url": "https://clients2.google.com/service/update2/crx",
              "options_ui": { "page": "options.html" }, "action": { "default_title": "架空" }, "host_permissions": ["<all_urls>"],
              "content_scripts": [{ "matches": ["<all_urls>"], "js": ["mark.js"], "run_at": "document_start" }] }
            """);
        Put("mark.js", $"document.documentElement.dataset.mark = (document.documentElement.dataset.mark ?? '') + '{mark}';");
        Put("options.html", "<!doctype html><meta charset=\"utf-8\"><title>架空の設定</title>");
        Put(Path.Combine("_locales", "ja", "messages.json"), """{ "name": { "message": "架空の印付け" } }""");
        Put(Path.Combine("_metadata", "verified_contents.json"), "[]"); // このままでは、WebView2 が受け付けない
    }

    private ExtensionHost Host(Store store) => new(store, CollectView.CollectFolder(_temp.Combine("data")));

    private static ChromeExtension Fake() => ChromeExtensions.Find(SettingsPanel.ChromeData).Single();

    /// <summary>集めるの画面を見えない窓で開き、X のページを出す（ページは架空）。</summary>
    private CollectWindow Open(Action<Store>? prepare = null)
    {
        var collect = CollectWindow.Open(_temp, shown: true, store =>
        {
            store.SetSetting(SettingKeys.PausedSources, string.Join(',', Sources.Downloadable));
            prepare?.Invoke(store);
        }, _ => "<title>架空のページ</title><body>架空</body>");
        collect.Shell.ShowNavPage(ShellViewModel.SitesLabel);
        collect.View.Show(ShellViewModel.SitesLabel);
        collect.View.SelectTab("X");
        return collect;
    }

    /// <summary>X のページを読み直して、付いている印を見る。</summary>
    private static async Task<string> MarkAsync(CollectWindow collect)
    {
        await CollectWindow.WaitAsync(() => collect.Browsers.Any(b => b.Page == Sources.X && b.Browser.CoreWebView2 is { } core && core.Source.StartsWith("https://x.com/", StringComparison.Ordinal)), "X のページ");
        var view = collect.Browsers.Single(b => b.Page == Sources.X).Browser.CoreWebView2;
        var loaded = new TaskCompletionSource();
        ulong? reload = null; // はじめのページがまだ読み込み中なら、その終わりではなく、読み直しの終わりを待つ
        void Began(object? sender, CoreWebView2NavigationStartingEventArgs e) => reload ??= e.NavigationId;
        void Done(object? sender, CoreWebView2NavigationCompletedEventArgs e) { if (e.NavigationId == reload) loaded.TrySetResult(); }
        view.NavigationStarting += Began;
        view.NavigationCompleted += Done;
        view.Reload();
        await loaded.Task.WaitAsync(TimeSpan.FromSeconds(20));
        view.NavigationStarting -= Began;
        view.NavigationCompleted -= Done;
        return await collect.RunAsync(Sources.X, "document.documentElement.dataset.mark ?? ''") is { } json ? json.Trim('"') : "";
    }

    /// <summary>始めるときに入れたものが、サイトのページで動く。設定のページも開ける。使っている間の足す・外す・新しくするは、開き直さなくても効く。</summary>
    [Fact]
    public void Extension_RunsOnTheSites_AndFollowsChangesAtOnce() => UiThread.Run(async () =>
    {
        InChrome("1.0", "印1");
        var collect = Open(store => Host(store).Add(Fake()));
        try
        {
            Assert.Equal("印1", await MarkAsync(collect));
            var host = Host(collect.Store);
            Assert.Equal((_id, "架空の印付け", "1.0", true, "options.html"), host.List.Select(e => (e.Id, e.Name, e.Version, e.Added == e.Place, e.Page)).Single()); // Chrome と同じ ID のまま入る
            Assert.Equal("架空の設定", await TitleAsync(collect.Environment!, $"chrome-extension://{_id}/options.html"));

            // Chrome が新しい版にしたら、入れ替わる（前の版は残らない）
            InChrome("1.1", "印2");
            Assert.True(await Task.Run(() => host.Refresh(SettingsPanel.ChromeData)));
            Assert.Equal(ExtensionStart.Now, await collect.View.ApplyExtensionsAsync());
            Assert.Equal("印2", await MarkAsync(collect));

            host.Remove(host.List.Single());
            Assert.Equal(ExtensionStart.Now, await collect.View.ApplyExtensionsAsync());
            Assert.Equal("", await MarkAsync(collect));
            Assert.Null(collect.Store.GetSetting(SettingKeys.Extensions)); // ブラウザーから外せたので、覚えておかない

            host.Add(Fake());
            Assert.Equal(ExtensionStart.Now, await collect.View.ApplyExtensionsAsync());
            Assert.Equal("印2", await MarkAsync(collect));
        }
        finally
        {
            await collect.CloseAsync();
        }
    });

    /// <summary>
    /// 初めて足したときと、全部外したときは、開き直してから効く。すぐ開き直して、前のブラウザーがまだ終わりきっていなくても、待って始める。
    /// 閉じている間に Chrome が新しくしていたら、始めたあとに裏で入れ替わる。
    /// </summary>
    [Fact]
    public void TurningOnAndOff_WorksAfterReopening() => UiThread.Run(async () =>
    {
        InChrome("1.0", "印1");
        var collect = Open();
        var closing = Task.CompletedTask;
        try
        {
            Assert.Equal("", await MarkAsync(collect));
            Host(collect.Store).Add(Fake());
            Assert.Equal(ExtensionStart.AfterRestart, await collect.View.ApplyExtensionsAsync());
            Assert.Equal("", await MarkAsync(collect));

            closing = collect.CloseAsync(); // 終わるのを待たずに、すぐ開く
            collect = Open();
            Assert.Equal("印1", await MarkAsync(collect));
            await closing;

            closing = collect.CloseAsync();
            InChrome("1.1", "印2");
            collect = Open();
            await CollectWindow.WaitAsync(() => Host(collect.Store).List is [{ Version: "1.1" } used] && used.Added == used.Place, "新しい版への入れ替え");
            Assert.Equal("印2", await MarkAsync(collect));
            await closing;

            Host(collect.Store).Remove(Host(collect.Store).List.Single());
            closing = collect.CloseAsync();
            collect = Open();
            Assert.Equal("", await MarkAsync(collect));
            Assert.False(Host(collect.Store).WasUsed);
            await closing;
        }
        finally
        {
            await collect.CloseAsync();
            await closing;
        }
    });

    /// <summary>同じブラウザーの別の見えない窓で開いて、題名を見る。</summary>
    private static async Task<string> TitleAsync(CoreWebView2Environment environment, string url)
    {
        var view = new WebView2();
        using var window = new HwndSource(new HwndSourceParameters("MediaShelf.Tests") { Width = 400, Height = 300, WindowStyle = Invisible }) { RootVisual = new Grid { Width = 400, Height = 300, Children = { view } } };
        try
        {
            await view.EnsureCoreWebView2Async(environment);
            var loaded = new TaskCompletionSource();
            view.CoreWebView2.NavigationCompleted += (_, _) => loaded.TrySetResult();
            view.CoreWebView2.Navigate(url);
            await loaded.Task.WaitAsync(TimeSpan.FromSeconds(20));
            return view.CoreWebView2.DocumentTitle;
        }
        finally
        {
            view.Dispose();
        }
    }
}
