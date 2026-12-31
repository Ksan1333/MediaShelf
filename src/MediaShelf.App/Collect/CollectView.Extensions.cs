using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using MediaShelf.Collecting;
using Microsoft.Web.WebView2.Core;

namespace MediaShelf.App.Collect;

// アプリの中のブラウザーで Chrome の拡張機能を使う（ADR 0025）。選ぶのは設定の「集める」。
public sealed partial class CollectView
{
    /// <summary>前に動いていたブラウザーが終わりきる前に、違う形で始めようとした（HRESULT_FROM_WIN32(ERROR_INVALID_STATE)）。</summary>
    const int StillRunning = unchecked((int)0x8007139F);

    ExtensionHost? extensions;

    /// <summary>ブラウザーを、拡張機能を使える形で始めたか（始めたあとは変えられない）。</summary>
    bool takesExtensions;

    readonly SemaphoreSlim syncing = new(1, 1);

    ExtensionHost Extensions => extensions ??= new ExtensionHost(store!, CollectFolder(dataFolder));

    /// <summary>
    /// ブラウザーの環境を作り、拡張機能を使うなら、ページを開く前に入れておく。
    /// 拡張機能の入切が前と違うときは、前のブラウザーが終わりきるまで始められないので、少しずつ待ってやり直す。
    /// </summary>
    async Task<CoreWebView2Environment> CreateEnvironmentAsync(string browser, CoreWebView2EnvironmentOptions options)
    {
        takesExtensions = options.AreBrowserExtensionsEnabled = Extensions.List.Count > 0;
        for (var attempt = 1; ; attempt++)
        {
            var made = await CoreWebView2Environment.CreateAsync(null, browser, options);
            if (!takesExtensions && !Extensions.WasUsed)
                return made;
            try
            {
                var controller = await made.CreateCoreWebView2ControllerAsync(BrowserOwner());
                if (takesExtensions)
                    await SyncExtensionsAsync(controller.CoreWebView2.Profile);
                Extensions.RememberUse(takesExtensions);
                _ = CloseLaterAsync(controller);
                if (takesExtensions)
                    _ = RefreshExtensionsAsync(made);
                return made;
            }
            catch (COMException ex) when (ex.HResult == StillRunning && attempt < 20)
            {
                await Task.Delay(500);
            }
        }
    }

    /// <summary>すぐ閉じるとブラウザーごと終わって、最初のページが遅くなるので、ページが開いたころに閉じる。</summary>
    static async Task CloseLaterAsync(CoreWebView2Controller controller)
    {
        await Task.Delay(TimeSpan.FromSeconds(20));
        try { controller.Close(); }
        catch (InvalidOperationException) { }
    }

    /// <summary>ブラウザーに入っている拡張機能を、設定に合わせる。入れられなくても、サイトは開けるようにする。</summary>
    async Task SyncExtensionsAsync(CoreWebView2Profile profile)
    {
        await syncing.WaitAsync();
        try
        {
            if (await Extensions.SyncAsync(profile) is { Count: > 0 } failed)
                SetStatus("入れられない拡張機能があります：" + string.Join("・", failed));
        }
        catch (Exception ex) when (ex is COMException { HResult: not StillRunning } or InvalidOperationException or NotSupportedException or InvalidCastException)
        {
            SetStatus("拡張機能を使えません：" + ex.Message);
        }
        finally { syncing.Release(); }
    }

    /// <summary>始めたあとに裏で、Chrome が新しくした拡張機能を写し直し、使わなくなった写しを消す。</summary>
    async Task RefreshExtensionsAsync(CoreWebView2Environment environment)
    {
        var host = Extensions;
        try
        {
            if (await Task.Run(() => host.Refresh(ChromeExtensions.UserData)))
                await WithProfileAsync(environment, SyncExtensionsAsync);
            await Task.Run(host.CleanUp);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or COMException or Microsoft.Data.Sqlite.SqliteException)
        {
            downloads?.Log($"拡張機能を新しくできない：{ex.GetType().Name} {ex.Message}");
        }
    }

    async Task WithProfileAsync(CoreWebView2Environment environment, Func<CoreWebView2Profile, Task> act)
    {
        var controller = await environment.CreateCoreWebView2ControllerAsync(BrowserOwner());
        try { await act(controller.CoreWebView2.Profile); }
        finally { controller.Close(); }
    }

    /// <summary>設定で拡張機能を足した・外したとき。動いているブラウザーに、すぐ効くならここで効かせる。</summary>
    internal async Task<ExtensionStart> ApplyExtensionsAsync()
    {
        if (environment is not { } env)
            return ExtensionStart.WhenOpened;
        if (!takesExtensions)
            return ExtensionStart.AfterRestart;
        await WithProfileAsync(env, SyncExtensionsAsync);
        return ExtensionStart.Now;
    }

    /// <summary>拡張機能の設定のページを、小さい窓で開く。</summary>
    internal async Task OpenExtensionPageAsync(UsedExtension extension)
    {
        if (await BrowserEnvironmentAsync() is not { } env)
            return;
        var now = Extensions.List.FirstOrDefault(e => e.Place == extension.Place) ?? extension;
        if (!takesExtensions || now is not { Id.Length: > 0, Page: { } page })
        {
            SetStatus("この拡張機能は、MediaShelf を開き直すと動きます。設定のページも、そのあとに開けます。");
            return;
        }
        var window = new ExtensionWindow(now.Name) { Owner = Application.Current?.MainWindow };
        window.Show();
        try { await window.OpenAsync(env, $"chrome-extension://{now.Id}/{page}"); }
        catch (Exception ex) when (ex is COMException or InvalidOperationException or ArgumentException)
        {
            window.Close();
            SetStatus($"「{now.Name}」の設定のページを開けません：{ex.Message}");
        }
    }
}
